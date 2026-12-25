using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// Ragequeue: one click creates a lobby of the chosen queue, starts
    /// matchmaking and instantly accepts the ready check; auto pick/ban then
    /// hover, lock and ban the configured champions in champ select. The
    /// pick/ban automation runs off the champ-select websocket events, so it
    /// works in every champ select while enabled - not just ragequeued ones.
    /// </summary>
    public partial class MainForm
    {
        private volatile bool ragequeueActive;
        private int ragequeueArmedAt;

        /// <summary>True while an auto-dodge is waiting out the penalty timer
        /// to re-queue, so the leave-the-queue disarm logic stays quiet.</summary>
        private volatile bool requeuePending;

        private CheckBox autoDodgeCheckBox;
        private volatile bool suppressAutoDodgeEvent;

        private readonly object pickBanLock = new object();
        private readonly Dictionary<string, int> pickBanAttempted = new Dictionary<string, int>();
        private readonly HashSet<long> pickBanDone = new HashSet<long>();

        // Session updates arrive faster than the requests they trigger. Only
        // the newest one matters, so it is parked here and a single worker
        // drains it - an update is never dropped just because the previous
        // one was still being handled (which used to skip the moment a turn
        // opened and leave the pick/ban hanging).
        private JsonObject pendingPickBanSession;
        private int pickBanWorkerRunning;

        private static readonly (string Label, string Value)[] Roles =
        {
            ("Top", "TOP"), ("Jungle", "JUNGLE"), ("Mid", "MIDDLE"),
            ("Bot", "BOTTOM"), ("Support", "UTILITY"), ("Fill", "FILL"),
        };

        // Shown until the real queue list is loaded from the client.
        private static readonly QueueChoice[] FallbackQueues =
        {
            new QueueChoice("Ranked Solo/Duo", 420, roles: true),
            new QueueChoice("Ranked Flex", 440, roles: true),
            new QueueChoice("Normal (Draft)", 400, roles: true),
            new QueueChoice("Swiftplay", 480, roles: false),
            new QueueChoice("ARAM", 450, roles: false),
        };

        private sealed class QueueChoice
        {
            public string Label { get; }
            public int Id { get; }
            public bool Roles { get; }

            public QueueChoice(string label, int id, bool roles)
            {
                Label = label;
                Id = id;
                Roles = roles;
            }

            public override string ToString() => Label;
        }

        private sealed class ChampChoice
        {
            public string Name { get; }
            public long Id { get; }

            public ChampChoice(string name, long id)
            {
                Name = name;
                Id = id;
            }

            public override string ToString() => Name;
        }

        private void InitRagequeue()
        {
            league.GameflowPhaseChanged += OnRagequeuePhase;
            league.OnDisconnected += () => OnRagequeuePhase("None");
            league.ChampSelectSessionChanged += OnRagequeueChampSelect;
        }

        // ---------- Armed-state handling ----------

        private void OnRagequeuePhase(string phase)
        {
            if (phase != "ChampSelect")
            {
                lock (pickBanLock) { pickBanAttempted.Clear(); pickBanDone.Clear(); }
                ResetAutoRunes();
            }

            if (!ragequeueActive) return;

            if (phase == "ReadyCheck")
            {
                // Instant accept, independent of the auto-accept setting/delay.
                Task.Run(async () =>
                {
                    try { await league.Post("/lol-matchmaking/v1/ready-check/accept", "{}"); }
                    catch { }
                });
            }
            else if (phase == "InProgress" || phase == "None" || phase == "EndOfGame")
            {
                ragequeueActive = false;
            }
            else if (phase == "Lobby" && !requeuePending && Environment.TickCount - ragequeueArmedAt > 3000)
            {
                // Back in the lobby without a game start = the queue was left
                // on purpose; stop force-accepting.
                ragequeueActive = false;
                SetStatusSafe("Ragequeue disarmed (left the queue).", StatusKind.Info);
            }
        }

        // ---------- Auto pick / ban ----------

        private void OnRagequeueChampSelect(JsonObject session)
        {
            if (session == null) return;
            if (!liveSettings.AutoPick && !liveSettings.AutoBan && !liveSettings.AutoDodge && !liveSettings.AutoRunes) return;

            Interlocked.Exchange(ref pendingPickBanSession, session);
            if (Interlocked.CompareExchange(ref pickBanWorkerRunning, 1, 0) != 0) return;   // the running worker picks it up

            Task.Run(async () =>
            {
                while (true)
                {
                    var next = Interlocked.Exchange(ref pendingPickBanSession, null);
                    if (next != null)
                    {
                        try { await DoAutoPickBan(next); }
                        catch (Exception ex) { Log.Write("auto pick/ban: " + ex.Message); }
                        continue;
                    }

                    Interlocked.Exchange(ref pickBanWorkerRunning, 0);
                    // An update may have slipped in between the last check and
                    // the release; take the worker back if nobody else did.
                    if (Volatile.Read(ref pendingPickBanSession) == null ||
                        Interlocked.CompareExchange(ref pickBanWorkerRunning, 1, 0) != 0)
                        return;
                }
            });
        }

        private async Task DoAutoPickBan(JsonObject session)
        {
            long myCell = LongOf(session, "localPlayerCellId");

            string phase = "";
            if (session.TryGetValue("timer", out var timerValue) && timerValue is JsonObject timer)
                phase = StringOf(timer, "phase");

            if (!(session.TryGetValue("actions", out var actionsValue) && actionsValue is JsonArray rounds)) return;

            if (await TryAutoDodge(rounds, myCell, LongOf(session, "queueId"))) return;

            if (liveSettings.AutoRunes) QueueAutoRunes(session, myCell);

            // First champion of the pick list that is still available; worked
            // out lazily, since it costs a request.
            long pickChampion = -1;
            async Task<long> PickChampionAsync()
            {
                if (pickChampion < 0) pickChampion = await FirstAvailablePickAsync(session, rounds, myCell);
                return pickChampion;
            }

            foreach (var roundValue in rounds)
            {
                if (!(roundValue is JsonArray round)) continue;
                foreach (var actionValue in round)
                {
                    if (!(actionValue is JsonObject action)) continue;
                    if (LongOf(action, "actorCellId") != myCell) continue;
                    if (BoolOf(action, "completed")) continue;

                    long actionId = LongOf(action, "id");
                    string type = StringOf(action, "type");
                    bool inProgress = BoolOf(action, "isInProgress");
                    lock (pickBanLock) { if (pickBanDone.Contains(actionId)) continue; }

                    // Locking and banning get several tries: the client rejects
                    // them for a moment right as the turn opens, and a single
                    // shot would silently give up.
                    if (type == "pick" && liveSettings.AutoPick && liveSettings.PickChampionIds.Count > 0)
                    {
                        long champion = await PickChampionAsync();
                        if (champion <= 0)
                        {
                            if (inProgress && Attempt(actionId + ":none"))
                                SetStatusSafe("Auto pick: every champion on the pick list is banned or taken - pick manually.", StatusKind.Error);
                            continue;
                        }

                        // Per champion, so a ban that knocks out the first
                        // choice lets the next one be hovered and locked.
                        if (inProgress && Attempt(actionId + ":lock:" + champion, 4))
                            await CompleteChampSelectAction(actionId, champion, "pick");
                        else if (!inProgress && (phase == "PLANNING" || phase == "BAN_PICK") &&
                                 LongOf(action, "championId") != champion &&
                                 Attempt(actionId + ":hover:" + champion, 3))
                            await HoverChampSelectAction(actionId, champion);
                    }
                    else if (type == "ban" && liveSettings.AutoBan && liveSettings.BanChampionId > 0 &&
                             inProgress && Attempt(actionId + ":ban", 4))
                    {
                        await CompleteChampSelectAction(actionId, liveSettings.BanChampionId, "ban");
                    }
                }
            }
        }

        /// <summary>
        /// The first champion of the pick list that can still be picked: not
        /// banned (or being banned right now), not locked by anyone else, and
        /// - when the client says so - in its pickable list. 0 when none is left.
        /// </summary>
        private async Task<long> FirstAvailablePickAsync(JsonObject session, JsonArray rounds, long myCell)
        {
            var taken = new HashSet<long>();
            foreach (var roundValue in rounds)
            {
                if (!(roundValue is JsonArray round)) continue;
                foreach (var actionValue in round)
                {
                    if (!(actionValue is JsonObject action)) continue;
                    long championId = LongOf(action, "championId");
                    if (championId <= 0) continue;
                    string type = StringOf(action, "type");
                    bool completed = BoolOf(action, "completed");

                    if (type == "ban" && (completed || BoolOf(action, "isInProgress"))) taken.Add(championId);
                    else if (type == "pick" && completed && LongOf(action, "actorCellId") != myCell) taken.Add(championId);
                }
            }

            if (session.TryGetValue("bans", out var bv) && bv is JsonObject bans)
                foreach (string side in new[] { "myTeamBans", "theirTeamBans" })
                    if (bans.TryGetValue(side, out var sv) && sv is JsonArray sideBans)
                        foreach (var id in sideBans)
                            try { taken.Add(Convert.ToInt64(id)); } catch { }

            HashSet<long> pickable = null;
            try
            {
                if (await league.Get("/lol-champ-select/v1/pickable-champion-ids") is JsonArray ids && ids.Count > 0)
                    pickable = new HashSet<long>(ids.Select(Convert.ToInt64));
            }
            catch { }

            foreach (long id in liveSettings.PickChampionIds)
                if (!taken.Contains(id) && (pickable == null || pickable.Contains(id)))
                    return id;
            return 0;
        }

        /// <summary>Reflects the auto-dodge flag on screen after it disarms itself.</summary>
        private void UpdateAutoDodgeUi()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)UpdateAutoDodgeUi); } catch { }
                return;
            }

            var box = autoDodgeCheckBox;
            if (box == null || box.IsDisposed || box.Checked == liveSettings.AutoDodge) return;

            suppressAutoDodgeEvent = true;
            box.Checked = liveSettings.AutoDodge;
            suppressAutoDodgeEvent = false;
        }

        /// <summary>
        /// Rate-limits an action to <paramref name="maxTries"/> attempts per champ
        /// select, so a transient failure can be retried on the next session
        /// update without ever turning into request spam.
        /// </summary>
        private bool Attempt(string key, int maxTries = 1)
        {
            lock (pickBanLock)
            {
                pickBanAttempted.TryGetValue(key, out int tries);
                if (tries >= maxTries) return false;
                pickBanAttempted[key] = tries + 1;
                return true;
            }
        }

        /// <summary>
        /// Dodges (and later re-queues) when anyone else has locked in one of
        /// the champions on the dodge list. Returns true when the dodge fired.
        /// </summary>
        private async Task<bool> TryAutoDodge(JsonArray rounds, long myCell, long queueId)
        {
            if (!liveSettings.AutoDodge || liveSettings.DodgeChampionIds.Count == 0) return false;

            foreach (var roundValue in rounds)
            {
                if (!(roundValue is JsonArray round)) continue;
                foreach (var actionValue in round)
                {
                    if (!(actionValue is JsonObject action)) continue;
                    if (StringOf(action, "type") != "pick") continue;
                    if (!BoolOf(action, "completed")) continue;
                    if (LongOf(action, "actorCellId") == myCell) continue;

                    long championId = LongOf(action, "championId");
                    if (championId <= 0 || !liveSettings.DodgeChampionIds.Contains(championId)) continue;
                    if (!Attempt("dodge")) return true;   // already dodging this champ select

                    string name = await ChampionNameById(championId);
                    SetStatusSafe(name + " was locked - dodging...", StatusKind.Info);
                    requeuePending = true;
                    ragequeueActive = false;

                    // "Dodge only once" stops after a single dodge instead of
                    // dodging every champ select that matches.
                    bool once = liveSettings.DodgeOnce;
                    if (once)
                    {
                        liveSettings.AutoDodge = false;
                        liveSettings.Save();
                        UpdateAutoDodgeUi();
                    }

                    var outcome = await DodgeAsync(allowRestart: true, gracefulMs: await GracefulCloseMsAsync());
                    if (!Dodged(outcome))
                    {
                        requeuePending = false;
                        SetStatusSafe(DodgeOutcomeText(outcome, "Auto-dodge of " + name), DodgeOutcomeKind(outcome));
                        return true;
                    }

                    if (!once) _ = Task.Run(() => RequeueAfterDodgeAsync(queueId));
                    else
                    {
                        requeuePending = false;
                        SetStatusSafe(DodgeOutcomeText(outcome, "Dodged " + name) + " Auto-dodge turned itself off (dodge only once).",
                                      DodgeOutcomeKind(outcome));
                    }
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// After an auto-dodge: get back into the configured queue as soon as
        /// the dodge penalty allows. The penalty length is read from the
        /// matchmaking search-state errors, so the re-queue fires the moment
        /// the timer runs out. A restart-dodge takes the client away for
        /// 15-30 s and it then needs a moment to log back in, so failures in
        /// that window are retried instead of giving up. Unticking auto-dodge
        /// cancels the wait.
        /// </summary>
        private async Task RequeueAfterDodgeAsync(long dodgedQueueId)
        {
            // Back into the queue that was dodged, not whatever the Ragequeue
            // view has selected (a restart-dodge loses the lobby).
            long queueId = dodgedQueueId > 0 ? dodgedQueueId : liveSettings.QueueId;
            try
            {
                var giveUpAt = DateTime.UtcNow.AddMinutes(3);
                string lastProblem = "";

                while (DateTime.UtcNow < giveUpAt)
                {
                    await Task.Delay(3000);
                    if (!liveSettings.AutoDodge) return;

                    if (!league.IsConnected)
                    {
                        SetStatusSafe("Dodged - waiting for League to come back to re-queue...", StatusKind.Info);
                        continue;
                    }

                    // Only keep going while sitting in (or just out of) a lobby;
                    // anything else means the player moved on.
                    if (!(await league.Get("/lol-gameflow/v1/gameflow-phase") is string phase)) continue;
                    if (phase == "Matchmaking" || phase == "ReadyCheck" || phase == "ChampSelect" || phase == "InProgress") return;
                    if (phase != "Lobby" && phase != "None") continue;

                    if (await league.Get("/lol-lobby/v2/lobby") == null)
                    {
                        var (lobbyStatus, lobbyContent) = await league.Request("POST", "/lol-lobby/v2/lobby",
                            "{\"queueId\": " + queueId + "}");
                        if (lobbyStatus < 200 || lobbyStatus >= 300)
                        {
                            lastProblem = "could not recreate the lobby (HTTP " + lobbyStatus + ErrorDetail(lobbyContent) + ")";
                            continue;   // usually the client is still logging in
                        }
                        // Positional queues need roles; harmless elsewhere.
                        await league.Put("/lol-lobby/v2/lobby/members/localMember/position-preferences",
                            "{\"firstPreference\": \"" + liveSettings.RoleFirst + "\", \"secondPreference\": \"" + liveSettings.RoleSecond + "\"}");
                        await Task.Delay(300);
                    }

                    await league.Request("POST", "/lol-lobby/v2/lobby/matchmaking/search", "{}");
                    await Task.Delay(1000);

                    var state = await league.Get("/lol-lobby/v2/lobby/matchmaking/search-state") as JsonObject;
                    if (StringOf(state, "searchState") == "Searching")
                    {
                        ragequeueArmedAt = Environment.TickCount;
                        ragequeueActive = true;
                        SetStatusSafe("Dodged and back in the queue.", StatusKind.Success);
                        return;
                    }

                    double penalty = PenaltySecondsOf(state);
                    if (penalty <= 0)
                    {
                        lastProblem = "the queue did not start";
                        continue;   // transient state; try again in a few seconds
                    }

                    // Sit out the penalty, then loop around and search again.
                    var until = DateTime.UtcNow.AddSeconds(penalty + 1);
                    giveUpAt = until.AddMinutes(1);
                    while (true)
                    {
                        var left = until - DateTime.UtcNow;
                        if (left <= TimeSpan.Zero) break;
                        if (!liveSettings.AutoDodge) return;

                        SetStatusSafe("Dodge timer: " + left.ToString(left.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss") +
                                      " - re-queueing automatically.", StatusKind.Info);
                        await Task.Delay(left > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : left);
                    }
                }

                SetStatusSafe("Re-queue failed" + (lastProblem.Length > 0 ? ": " + lastProblem : "") + " - start the queue manually.", StatusKind.Error);
            }
            catch (Exception ex)
            {
                // Client closed mid-wait, or a request failed outright.
                Log.Write("re-queue after dodge: " + ex.Message);
            }
            finally
            {
                requeuePending = false;
            }
        }

        private static double PenaltySecondsOf(JsonObject searchState)
        {
            if (searchState == null || !searchState.TryGetValue("errors", out var errorsValue) ||
                !(errorsValue is JsonArray errors)) return 0;

            double max = 0;
            foreach (var errorValue in errors)
            {
                if (!(errorValue is JsonObject error)) continue;
                if (error.TryGetValue("penaltyTimeRemaining", out var remaining) && remaining != null)
                {
                    try { max = Math.Max(max, Convert.ToDouble(remaining)); } catch { }
                }
            }
            return max;
        }

        /// <summary>Hovers a champion on the action (the pick intent in planning).</summary>
        private async Task HoverChampSelectAction(long actionId, long championId)
        {
            var (status, content) = await league.Request("PATCH", "/lol-champ-select/v1/session/actions/" + actionId,
                                                        "{\"championId\": " + championId + "}");
            Log.Write("hover action " + actionId + " champion " + championId + " -> HTTP " + status + " " + Log.Snippet(content));
        }

        /// <summary>
        /// Locks in a pick or a ban: one PATCH with completed=true - exactly
        /// what the client's own Lock In / Ban button sends. (POST .../complete
        /// answers 204 but leaves the action open; trusting that 204 is what
        /// left picks and bans stuck on hover.) Success is only reported once
        /// the session really shows the action completed.
        /// </summary>
        private async Task CompleteChampSelectAction(long actionId, long championId, string verb)
        {
            string url = "/lol-champ-select/v1/session/actions/" + actionId;
            string body = "{\"championId\": " + championId + ", \"completed\": true}";
            int status = 0;
            string content = "";
            var result = (Found: true, Completed: false, ChampionId: 0L);

            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) await Task.Delay(400);

                (status, content) = await league.Request("PATCH", url, body);
                Log.Write(verb + " action " + actionId + " champion " + championId + " (try " + (attempt + 1) + ") -> HTTP " +
                          status + " " + Log.Snippet(content));

                // The session takes a moment to reflect the lock.
                for (int check = 0; check < 4; check++)
                {
                    await Task.Delay(150);
                    result = await ChampSelectActionStateAsync(actionId);
                    if (result.Completed || !result.Found) break;
                }
                if (result.Completed || !result.Found) break;
            }

            if (result.Completed)
            {
                lock (pickBanLock) pickBanDone.Add(actionId);
                string name = await ChampionNameById(result.ChampionId > 0 ? result.ChampionId : championId);
                SetStatusSafe((verb == "ban" ? "Banned " : "Locked in ") + name + ".", StatusKind.Success);
                return;
            }

            string wanted = await ChampionNameById(championId);
            SetStatusSafe("Auto-" + verb + " of " + wanted + " failed (HTTP " + status + ErrorDetail(content) +
                          (result.Found ? "" : ", the turn already ended") + ") - do it manually.", StatusKind.Error);
        }

        /// <summary>Reads one action back from a fresh champ-select session.</summary>
        private async Task<(bool Found, bool Completed, long ChampionId)> ChampSelectActionStateAsync(long actionId)
        {
            try
            {
                if (!(await league.Get("/lol-champ-select/v1/session") is JsonObject session) ||
                    !(session.TryGetValue("actions", out var av) && av is JsonArray rounds))
                    return (false, false, 0);

                foreach (var roundValue in rounds)
                {
                    if (!(roundValue is JsonArray round)) continue;
                    foreach (var actionValue in round)
                    {
                        if (actionValue is JsonObject action && LongOf(action, "id") == actionId)
                            return (true, BoolOf(action, "completed"), LongOf(action, "championId"));
                    }
                }
            }
            catch { }
            return (false, false, 0);
        }

        private static string ErrorDetail(string content)
        {
            try
            {
                if (SimpleJson.DeserializeObject(content) is JsonObject error)
                {
                    string message = StringOf(error, "message");
                    if (message.Length > 0)
                        return ", " + (message.Length > 120 ? message.Substring(0, 120) : message);
                }
            }
            catch { }
            return "";
        }

        private static async Task<string> ChampionNameById(long championId)
        {
            try
            {
                var champions = await DataDragon.GetChampionsAsync();
                return champions.FirstOrDefault(c => c.Key == championId)?.Name ?? "champion " + championId;
            }
            catch
            {
                return "champion " + championId;
            }
        }

        // ---------- MENTAL mode ----------

        private const int SoloQueueId = 420;

        /// <summary>
        /// MENTAL mode: the moment a Ranked Solo/Duo search starts, it is
        /// cancelled and you're back in the lobby. Other queues are untouched.
        /// </summary>
        private async Task MentalCheckAsync()
        {
            if (liveSettings == null || !liveSettings.MentalMode || !league.IsConnected) return;
            try
            {
                if (!(await league.Get("/lol-lobby/v2/lobby") is JsonObject lobby) ||
                    !(lobby.TryGetValue("gameConfig", out var gv) && gv is JsonObject config) ||
                    LongOf(config, "queueId") != SoloQueueId)
                    return;

                var (status, content) = await league.Request("DELETE", "/lol-lobby/v2/lobby/matchmaking/search", null);
                Log.Write("MENTAL: cancelled a Solo/Duo search -> HTTP " + status + " " + Log.Snippet(content));
                bool ok = status >= 200 && status < 300;
                SetStatusSafe(ok ? "MENTAL: Solo/Duo is off limits today. Back to the lobby - touch some grass."
                                 : "MENTAL: could not cancel the Solo/Duo queue (HTTP " + status + ").",
                              ok ? StatusKind.Info : StatusKind.Error);
            }
            catch (Exception ex)
            {
                Log.Write("MENTAL: " + ex.Message);
            }
        }

        // ---------- Starting the queue ----------

        private async Task RagequeueNowAsync(QueueChoice queue)
        {
            if (!EnsureConnected()) return;
            if (liveSettings.MentalMode && queue.Id == SoloQueueId)
            {
                SetStatus("MENTAL mode is on - no Solo/Duo for you. Turn it off here to play ranked again.", StatusKind.Info);
                return;
            }

            try
            {
                SetStatus("Creating a " + queue.Label + " lobby...");
                var (lobbyStatus, _) = await league.Request("POST", "/lol-lobby/v2/lobby", "{\"queueId\": " + queue.Id + "}");
                if (lobbyStatus < 200 || lobbyStatus >= 300)
                {
                    SetStatus("Creating the lobby failed (HTTP " + lobbyStatus + ").", StatusKind.Error);
                    return;
                }

                if (queue.Roles)
                {
                    string roles = "{\"firstPreference\": \"" + liveSettings.RoleFirst +
                                   "\", \"secondPreference\": \"" + liveSettings.RoleSecond + "\"}";
                    await league.Put("/lol-lobby/v2/lobby/members/localMember/position-preferences", roles);
                }

                await Task.Delay(300);   // let the lobby settle before searching

                var (searchStatus, searchContent) = await league.Request("POST", "/lol-lobby/v2/lobby/matchmaking/search", "{}");
                if (searchStatus < 200 || searchStatus >= 300)
                {
                    string detail = "";
                    if (SimpleJson.DeserializeObject(searchContent) is JsonObject error)
                        detail = " - " + StringOf(error, "message");
                    SetStatus("Starting the queue failed (HTTP " + searchStatus + detail + ").", StatusKind.Error);
                    return;
                }

                ragequeueArmedAt = Environment.TickCount;
                ragequeueActive = true;
                SetStatusSafe("Ragequeue armed: in the " + queue.Label + " queue. Ready check will be accepted instantly.", StatusKind.Success);
            }
            catch (Exception ex)
            {
                SetStatus("Ragequeue failed: " + ex.Message, StatusKind.Error);
            }
        }

        // ---------- View ----------

        private void BuildRagequeueView(Panel panel)
        {
            var token = viewCts.Token;
            // Sized up front: everything is laid out once, before it has window
            // handles, which is what makes opening the tab quick.
            var row = new RagequeueColumns { Size = panel.DisplayRectangle.Size };
            row.SuspendLayout();

            // ----- Queue -----

            var queueBox = new PoroComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            Theme.StyleComboBox(queueBox);
            var firstRoleBox = new PoroComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            Theme.StyleComboBox(firstRoleBox);
            var secondRoleBox = new PoroComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            Theme.StyleComboBox(secondRoleBox);
            foreach (var role in Roles)
            {
                firstRoleBox.Items.Add(new Choice(role.Label, role.Value));
                secondRoleBox.Items.Add(new Choice(role.Label, role.Value));
            }
            SelectChoice(firstRoleBox, liveSettings.RoleFirst);
            SelectChoice(secondRoleBox, liveSettings.RoleSecond);

            var goButton = new PoroButton { Text = "Ragequeue now", Height = 46 };
            Theme.StylePrimaryButton(goButton);
            goButton.Font = Theme.TitleFont;
            goButton.Click += async (s, e) =>
            {
                if (!(queueBox.SelectedItem is QueueChoice queue)) return;
                goButton.Enabled = false;
                try { await RagequeueNowAsync(queue); }
                finally { if (!goButton.IsDisposed) goButton.Enabled = true; }
            };

            var mentalCheck = MakeSwitch("MENTAL mode", liveSettings.MentalMode);
            mentalCheck.CheckedChanged += (s, e) =>
            {
                liveSettings.MentalMode = mentalCheck.Checked;
                liveSettings.Save();
                SetStatus(mentalCheck.Checked ? "MENTAL on: Solo/Duo is blocked. Every other queue still works."
                                              : "MENTAL off: Solo/Duo is allowed again.",
                          mentalCheck.Checked ? StatusKind.Success : StatusKind.Info);
                // Already searching for Solo/Duo when it was switched on.
                if (mentalCheck.Checked && currentPhase == "Matchmaking") _ = MentalCheckAsync();
            };

            var rolesLabel = TextBlock.Plain("");
            queueBox.SelectedIndexChanged += (s, e) =>
            {
                if (!(queueBox.SelectedItem is QueueChoice queue)) return;
                firstRoleBox.Enabled = secondRoleBox.Enabled = queue.Roles;
                rolesLabel.Text = queue.Roles ? "Roles, first and second choice" : "Roles (this queue has none)";
                liveSettings.QueueId = queue.Id;
                liveSettings.Save();
            };
            firstRoleBox.SelectedIndexChanged += (s, e) =>
            {
                if (firstRoleBox.SelectedItem is Choice c) { liveSettings.RoleFirst = c.Value; liveSettings.Save(); }
            };
            secondRoleBox.SelectedIndexChanged += (s, e) =>
            {
                if (secondRoleBox.SelectedItem is Choice c) { liveSettings.RoleSecond = c.Value; liveSettings.Save(); }
            };

            var queueCard = new StackCard("Queue");
            queueCard.Stack(TextBlock.Plain("Queue type"), 0);
            queueCard.Stack(new StretchRow(queueBox), 3);
            queueCard.Stack(rolesLabel, 10);
            queueCard.Stack(new StretchRow(firstRoleBox, secondRoleBox), 3);
            queueCard.Stack(goButton, 16);
            queueCard.Stack(TextBlock.Plain("Creates the lobby, starts the search and accepts the ready check instantly."), 6);
            queueCard.Stack(mentalCheck, 18);
            queueCard.Stack(TextBlock.UnderSwitch("Blocks Ranked Solo/Duo: queueing for it puts you straight back in the lobby."), 0);
            queueCard.StackFill(new Panel { BackColor = Theme.Surface }, 0, 16);   // keeps the note at the bottom, level with the one on the right
            queueCard.Stack(TextBlock.Boxed("Auto pick, ban and dodge work in every champ select while they are on, not only after Ragequeue. " +
                                        "ARAM and Swiftplay have no pick phase, so they do nothing there. " +
                                        "Normal queue rules still apply (dodge timers, autofill)."), 0);

            // ----- Pick and ban -----

            // Pick list: tried top to bottom, skipping banned or taken champions.
            var pickBox = MakeChampionBox();
            var addPickButton = MakeSmallButton("Add");
            var pickList = new ChampionList
            {
                Numbered = true, AccessibleName = "Champions to pick",
                EmptyText = "No champions yet. Add a few: when one is banned or taken, the next one is picked."
            };
            pickList.SetItems(liveSettings.PickChampionIds);
            // Always a new list: the automation may be reading the old one right now.
            pickList.Changed += () => { liveSettings.PickChampionIds = pickList.Ids; liveSettings.Save(); };
            addPickButton.Click += (s, e) => AddFromBox(pickBox, pickList);
            AddOnEnter(pickBox, pickList);

            var upPickButton = MakeSmallButton("Up");
            var downPickButton = MakeSmallButton("Down");
            var removePickButton = MakeSmallButton("Remove");
            upPickButton.Click += (s, e) => pickList.MoveSelected(-1);
            downPickButton.Click += (s, e) => pickList.MoveSelected(1);
            removePickButton.Click += (s, e) => pickList.RemoveSelected();
            EnableWithSelection(pickList, upPickButton, downPickButton, removePickButton);

            var banBox = MakeChampionBox();
            var banIcon = new ChampionIcon { Width = 26, ChampionId = liveSettings.BanChampionId };
            banBox.SelectedIndexChanged += (s, e) =>
            {
                // Id 0 is also the loading entry, which is no choice.
                if (banBox.Enabled && banBox.SelectedItem is ChampChoice c) banIcon.ChampionId = c.Id;
            };

            var autoPickCheck = MakeSwitch("Auto pick && lock", liveSettings.AutoPick);
            autoPickCheck.CheckedChanged += (s, e) => { liveSettings.AutoPick = autoPickCheck.Checked; liveSettings.Save(); };
            var autoBanCheck = MakeSwitch("Auto ban", liveSettings.AutoBan);
            autoBanCheck.CheckedChanged += (s, e) => { liveSettings.AutoBan = autoBanCheck.Checked; liveSettings.Save(); };
            var autoRunesCheck = MakeSwitch("Auto runes", liveSettings.AutoRunes);
            autoRunesCheck.CheckedChanged += (s, e) => { liveSettings.AutoRunes = autoRunesCheck.Checked; liveSettings.Save(); };

            var pickCard = new StackCard("Pick and ban");
            pickCard.Stack(TextBlock.Plain("Champions to pick, best first"), 0);
            pickCard.Stack(new StretchRow(pickBox, addPickButton), 3);
            pickCard.StackFill(pickList, 8, RowsHeight(3));
            pickCard.Stack(new StretchRow(upPickButton, downPickButton, removePickButton) { StretchButtons = true }, 8);
            pickCard.Stack(TextBlock.Plain("Champion to ban"), 10);
            pickCard.Stack(new StretchRow(banIcon, banBox), 3);
            pickCard.Stack(autoPickCheck, 12);
            pickCard.Stack(TextBlock.UnderSwitch("Shows your pick early and locks it in on your turn."), 0);
            pickCard.Stack(autoBanCheck, 6);
            pickCard.Stack(autoRunesCheck, 6);
            pickCard.Stack(TextBlock.UnderSwitch("The u.gg page for your champion and assigned role."), 0);

            // ----- Auto dodge -----

            // Dodge list: champions that trigger an auto-dodge when locked.
            var dodgeBox = MakeChampionBox();
            var addDodgeButton = MakeSmallButton("Add");
            var dodgeList = new ChampionList
            {
                AccessibleName = "Champions to dodge",
                EmptyText = "No champions yet. Add the ones you never want to play with or against."
            };
            dodgeList.SetItems(liveSettings.DodgeChampionIds);
            dodgeList.Changed += () => { liveSettings.DodgeChampionIds = dodgeList.Ids; liveSettings.Save(); };
            addDodgeButton.Click += (s, e) => AddFromBox(dodgeBox, dodgeList);
            AddOnEnter(dodgeBox, dodgeList);

            var removeDodgeButton = MakeSmallButton("Remove");
            removeDodgeButton.Click += (s, e) => dodgeList.RemoveSelected();
            EnableWithSelection(dodgeList, removeDodgeButton);

            var autoDodgeCheck = MakeSwitch("Auto dodge", liveSettings.AutoDodge);
            autoDodgeCheck.CheckedChanged += (s, e) =>
            {
                if (suppressAutoDodgeEvent) return;
                liveSettings.AutoDodge = autoDodgeCheck.Checked;
                liveSettings.Save();
            };
            autoDodgeCheckBox = autoDodgeCheck;
            var dodgeOnceCheck = MakeSwitch("Dodge only once", liveSettings.DodgeOnce);
            dodgeOnceCheck.CheckedChanged += (s, e) => { liveSettings.DodgeOnce = dodgeOnceCheck.Checked; liveSettings.Save(); };

            var dodgeCard = new StackCard("Auto dodge");
            dodgeCard.Stack(TextBlock.Plain("Champions to dodge"), 0);
            dodgeCard.Stack(new StretchRow(dodgeBox, addDodgeButton), 3);
            dodgeCard.StackFill(dodgeList, 8, RowsHeight(3));
            dodgeCard.Stack(new StretchRow(removeDodgeButton) { StretchButtons = true }, 8);
            dodgeCard.Stack(autoDodgeCheck, 12);
            dodgeCard.Stack(TextBlock.UnderSwitch("Leaves when someone else locks one of these, then queues again after the dodge timer."), 0);
            dodgeCard.Stack(dodgeOnceCheck, 6);
            dodgeCard.Stack(TextBlock.UnderSwitch("Turns auto dodge off after the first dodge."), 0);
            dodgeCard.Stack(TextBlock.Boxed("Riot no longer lets apps leave ranked or normal champ select, so a dodge there closes League and starts it again."), 12);

            row.Controls.Add(queueCard);
            row.Controls.Add(pickCard);
            row.Controls.Add(dodgeCard);
            foreach (var box in new[] { queueBox, firstRoleBox, secondRoleBox, pickBox, banBox, dodgeBox }) ScrollPageNotBox(box, row);

            FillQueueBox(queueBox, FallbackQueues);
            row.ResumeLayout(true);
            panel.Controls.Add(row);
            _ = LoadQueuesAsync(queueBox, token);
            _ = LoadChampionBoxesAsync(pickBox, pickList, banBox, dodgeBox, dodgeList, token);
        }

        /// <summary>Height of a champion list showing this many rows.</summary>
        private static int RowsHeight(int count) => count * ChampionList.RowHeight + 6;

        private static CheckBox MakeSwitch(string text, bool on)
        {
            var toggle = new ToggleSwitch { Text = text, Checked = on };
            Theme.StyleCheckBox(toggle);
            return toggle;
        }

        /// <summary>Puts the champion picked or typed in the box on the list and empties the box for the next one.</summary>
        private void AddFromBox(ComboBox box, ChampionList list)
        {
            if (!box.Enabled) return;
            var choice = ChampionFromBox(box);
            if (choice == null)
            {
                SetStatus(box.Text.Trim().Length == 0 ? "Pick or type a champion first." : "No champion called \"" + box.Text.Trim() + "\" to add.");
                return;
            }
            list.Add(choice.Id, choice.Name);
            box.SelectedIndex = -1;
            box.Text = "";
        }

        private void AddOnEnter(ComboBox box, ChampionList list)
        {
            box.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.Handled = e.SuppressKeyPress = true;
                box.DroppedDown = false;
                AddFromBox(box, list);
            };
        }

        /// <summary>Greys the buttons out while nothing is selected in the list.</summary>
        private static void EnableWithSelection(ChampionList list, params Button[] buttons)
        {
            void Update()
            {
                // Greying out the focused button would hand the focus to whatever comes next.
                if (!list.HasSelection && buttons.Any(b => b.Focused)) list.Focus();
                foreach (var button in buttons) button.Enabled = list.HasSelection;
            }
            list.SelectionChanged += Update;
            Update();
        }

        /// <summary>
        /// The wheel changes a box only while it has the focus and the page has
        /// nothing to scroll - otherwise passing over it would switch the queue.
        /// </summary>
        private static void ScrollPageNotBox(ComboBox box, CardRow page)
        {
            box.MouseWheel += (s, e) =>
            {
                bool scrolls = page.VerticalScroll.Visible;
                if (box.DroppedDown || (box.Focused && !scrolls)) return;
                if (e is HandledMouseEventArgs handled) handled.Handled = true;
                if (scrolls) page.AutoScrollPosition = new Point(0, -page.AutoScrollPosition.Y - e.Delta);
            };
        }

        // ---------- Layout parts ----------

        /// <summary>A control whose height follows from the width it gets.</summary>
        private interface IWrapping
        {
            int HeightFor(int width);
        }

        /// <summary>
        /// The three columns. Full height while they fit side by side; as high
        /// as the tallest card needs when the window is too small for that, so
        /// only the page scrolls and never a card inside it.
        /// </summary>
        private sealed class RagequeueColumns : CardRow
        {
            protected override void Place(LayoutEventArgs e)
            {
                // The scroll bar takes its width away while the cards are being
                // placed; place them again or they would reach under it.
                for (int pass = 0; pass < 3; pass++)
                    if (PlaceOnce(e) == ClientSize.Width - Padding.Horizontal) return;
            }

            private int PlaceOnce(LayoutEventArgs e)
            {
                const int gap = Theme.Space3;
                int width = ClientSize.Width - Padding.Horizontal;
                int columns = Math.Max(1, Math.Min(Controls.Count, (width + gap) / (MinColumnWidth + gap)));
                int each = (width - gap * (columns - 1)) / columns, needed = 0;
                foreach (Control control in Controls)
                    if (control is StackCard card) needed = Math.Max(needed, card.HeightFor(each));
                bool fits = columns == Controls.Count && needed <= ClientSize.Height - Padding.Vertical;
                RowHeight = fits ? 0 : needed;
                base.Place(e);
                return width;
            }
        }

        /// <summary>
        /// A card whose children take its full width. One of them can take the
        /// height that is left over.
        /// </summary>
        private sealed class StackCard : Card, IWrapping
        {
            private Control fill;
            private int fillMinimum;

            public StackCard(string title) : base(title)
            {
                Body.AutoScroll = false;   // the page is always high enough, see RagequeueColumns
                Body.ClientSizeChanged += (s, e) => Arrange();
            }

            public void Stack(Control child, int above)
            {
                child.Margin = new Padding(0, above, 0, 0);
                Body.Controls.Add(child);
            }

            public void StackFill(Control child, int above, int minimum)
            {
                fill = child;
                fillMinimum = minimum;
                Stack(child, above);
            }

            public int HeightFor(int width)
            {
                return Padding.Vertical + ContentHeight(InnerWidth(width - Padding.Horizontal)) + 1;
            }

            // The card's right padding leaves room for a scroll bar; make both sides look the same.
            private int InnerWidth(int bodyWidth) => Math.Max(80, bodyWidth - (Padding.Left - Padding.Right));

            private static int HeightOf(Control child, int width) => child is IWrapping wrapping ? wrapping.HeightFor(width) : child.Height;

            private int ContentHeight(int width)
            {
                int height = 0;
                foreach (Control child in Body.Controls)
                    height += child.Margin.Vertical + (child == fill ? fillMinimum : HeightOf(child, width));
                return height;
            }

            private void Arrange()
            {
                if (Body.ClientSize.Width <= 0 || Body.ClientSize.Height <= 0) return;
                int width = InnerWidth(Body.ClientSize.Width);
                int left = Math.Max(0, Body.ClientSize.Height - ContentHeight(width) - 1);
                Body.SuspendLayout();
                foreach (Control child in Body.Controls)
                    child.Size = new Size(width, child == fill ? fillMinimum + left : HeightOf(child, width));
                Body.ResumeLayout(true);
            }
        }

        /// <summary>Controls side by side: the boxes share the width, buttons and icons keep theirs.</summary>
        private sealed class StretchRow : Panel
        {
            /// <summary>For a row of buttons only: always thirds, so rows of one and of three line up.</summary>
            public bool StretchButtons;

            public StretchRow(params Control[] children)
            {
                BackColor = Theme.Surface;
                Height = 27;
                SuspendLayout();   // a layout with only some of the children would stretch the wrong one
                foreach (var child in children)
                {
                    child.Margin = Padding.Empty;
                    Controls.Add(child);
                }
                ResumeLayout(false);
            }

            protected override void OnLayout(LayoutEventArgs e)
            {
                const int gap = Theme.Space2;
                int fixedWidth = gap * (Controls.Count - 1), boxes = 0;
                foreach (Control child in Controls)
                    if (child is ComboBox) boxes++; else fixedWidth += child.Width;
                int third = (Width - gap * 2) / 3, box = boxes > 0 ? (Width - fixedWidth) / boxes : 0;

                int x = 0;
                foreach (Control child in Controls)
                {
                    int width = StretchButtons ? third : child is ComboBox ? box : child.Width;
                    if (child == Controls[Controls.Count - 1] && (Controls.Count > 1 || !StretchButtons)) width = Width - x;
                    child.SetBounds(x, 0, width, child is ComboBox ? child.Height : Height);
                    x += width + gap;
                    // Windows selects the text of an editable box whenever it is resized.
                    if (child is ComboBox typed && typed.DropDownStyle == ComboBoxStyle.DropDown && typed.IsHandleCreated && !typed.Focused)
                        typed.SelectionLength = 0;
                }
            }
        }

        /// <summary>
        /// Wrapping muted text: a heading over a field, the explanation under a
        /// switch (lined up with the switch's label), or background information
        /// set apart in a darker block.
        /// </summary>
        private sealed class TextBlock : Control, IWrapping
        {
            private const TextFormatFlags Flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            private readonly Padding inset;
            private readonly bool boxed;
            private int measuredWidth = -1, measuredHeight;

            private TextBlock(string text, Padding inset, bool boxed)
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                SetStyle(ControlStyles.Selectable, false);
                AccessibleRole = AccessibleRole.StaticText;
                this.inset = inset;
                this.boxed = boxed;
                Font = Theme.CardFont;
                Text = text;
            }

            public static TextBlock Plain(string text) => new TextBlock(text, new Padding(0, 0, 0, 2), false);
            public static TextBlock UnderSwitch(string text) => new TextBlock(text, new Padding(43, 0, 0, 2), false);
            public static TextBlock Boxed(string text) => new TextBlock(text, new Padding(10, 8, 10, 9), true);

            protected override void OnTextChanged(EventArgs e)
            {
                base.OnTextChanged(e);
                measuredWidth = -1;
                Invalidate();
            }

            public int HeightFor(int width)
            {
                if (width != measuredWidth)
                {
                    measuredWidth = width;
                    measuredHeight = inset.Vertical + TextRenderer.MeasureText(Text, Font,
                        new Size(Math.Max(40, width - inset.Horizontal), int.MaxValue), Flags).Height;
                }
                return measuredHeight;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(Theme.Surface);
                if (boxed) Draw.RoundedBox(e.Graphics, ClientRectangle, Theme.Radius, Theme.SurfaceAlt, Color.Empty);
                TextRenderer.DrawText(e.Graphics, Text, Font,
                    new Rectangle(inset.Left, inset.Top, Width - inset.Horizontal, Height - inset.Vertical + 1), Theme.TextMuted, Flags);
            }
        }

        private static Button MakeSmallButton(string text)
        {
            var button = new PoroButton { Text = text, Size = new Size(70, 27) };
            Theme.StyleButton(button);
            button.TextAlign = ContentAlignment.MiddleCenter;
            button.Padding = Padding.Empty;
            return button;
        }

        /// <summary>The champion picked or typed into a champion box, or null.</summary>
        private static ChampChoice ChampionFromBox(ComboBox box)
        {
            string text = box.Text.Trim();
            var choice = box.SelectedItem as ChampChoice;
            if (choice == null || !string.Equals(choice.Name, text, StringComparison.OrdinalIgnoreCase))
                choice = box.Items.OfType<ChampChoice>()
                    .FirstOrDefault(c => string.Equals(c.Name, text, StringComparison.OrdinalIgnoreCase));
            return choice != null && choice.Id > 0 ? choice : null;
        }

        private ComboBox MakeChampionBox()
        {
            var box = new PoroComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDown,
                DropDownHeight = 262   // 13 rows; Windows would show 30, taller than the window
            };
            Theme.StyleComboBox(box);
            box.Items.Add(new ChampChoice("(loading...)", 0));
            box.SelectedIndex = 0;
            box.Enabled = false;
            AttachChampionSearch(box);
            return box;
        }

        /// <summary>
        /// Type-to-find for a champion box: typing opens the list, highlights
        /// the first champion starting with the text and completes the rest of
        /// its name (selected, so typing on replaces it). This replaces the
        /// Windows autocomplete, which cost ~65 ms per box to set up and opened
        /// a second suggestion popup over the list - a click on a suggestion
        /// then landed on the list item underneath.
        /// </summary>
        private static void AttachChampionSearch(ComboBox box)
        {
            bool erasing = false;
            box.KeyDown += (s, e) => erasing = e.KeyCode == Keys.Back || e.KeyCode == Keys.Delete;

            box.TextUpdate += (s, e) =>
            {
                string typed = box.Text;
                if (typed.Length == 0 || erasing) return;   // let Backspace remove the completed part

                int match = -1;
                for (int i = 0; i < box.Items.Count; i++)
                {
                    if (box.Items[i] is ChampChoice c && c.Id > 0 &&
                        c.Name.StartsWith(typed, StringComparison.OrdinalIgnoreCase)) { match = i; break; }
                }
                if (match < 0) return;

                void Complete() => CompleteChampion(box, match, typed.Length);

                Complete();
                if (box.DroppedDown) return;
                // Windows takes ~200 ms to roll the list out: show the letter first.
                box.Update();
                box.DroppedDown = true;
                Cursor.Current = Cursors.Default;   // opening the list hides the mouse pointer
                Complete();                         // opening it also selects the whole text
            };
        }

        /// <summary>
        /// Puts the item's name in the box, the part after the typed letters
        /// selected, and highlights it in the list. The open list stands still
        /// meanwhile: Windows would glide to the item and hold up the next
        /// letter for ~300 ms.
        /// </summary>
        private static void CompleteChampion(ComboBox box, int index, int typedLength)
        {
            const int setRedraw = 0x000B, listSetSelection = 0x0186;
            const uint invalidateWithFrame = 0x0401;
            var info = new ListNativeMethods.ComboBoxInfo { Size = Marshal.SizeOf(typeof(ListNativeMethods.ComboBoxInfo)) };
            bool open = box.DroppedDown && ListNativeMethods.GetComboBoxInfo(box.Handle, ref info);
            if (open) ListNativeMethods.SendMessage(info.List, setRedraw, IntPtr.Zero, IntPtr.Zero);

            box.SelectedIndex = index;
            // Re-selecting the same item leaves the typed text as it is.
            string name = ((ChampChoice)box.Items[index]).Name;
            if (box.Text != name) box.Text = name;
            box.Select(typedLength, Math.Max(0, name.Length - typedLength));

            if (!open) return;
            ListNativeMethods.SendMessage(info.List, setRedraw, (IntPtr)1, IntPtr.Zero);
            ListNativeMethods.RedrawWindow(info.List, IntPtr.Zero, IntPtr.Zero, invalidateWithFrame);
            // Windows drops the selection once it is done with the typed letter;
            // put it back, so it shows and the arrow keys go on from there.
            box.BeginInvoke((Action)(() =>
            {
                if (box.DroppedDown && box.Text == name) ListNativeMethods.SendMessage(info.List, listSetSelection, (IntPtr)index, IntPtr.Zero);
            }));
        }

        private static class ListNativeMethods
        {
            [StructLayout(LayoutKind.Sequential)]
            public struct ComboBoxInfo
            {
                public int Size;
                public Rectangle Item, Button;   // never read
                public int ButtonState;
                public IntPtr Combo, Edit, List;
            }

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetComboBoxInfo(IntPtr combo, ref ComboBoxInfo info);

            [DllImport("user32.dll")]
            public static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool RedrawWindow(IntPtr window, IntPtr area, IntPtr region, uint flags);
        }

        /// <summary>Replaces a champion box's items in one go.</summary>
        private static void SetChampionItems(ComboBox box, IEnumerable<ChampChoice> items)
        {
            box.BeginUpdate();
            try
            {
                box.Items.Clear();
                box.Items.AddRange(items.Cast<object>().ToArray());
            }
            finally
            {
                box.EndUpdate();
            }
        }

        /// <summary>
        /// Readies a champion box: it shows the current champion right away and
        /// gets the full list the first time it is entered. Filling a box takes
        /// Windows ~20 ms, and three of them would stutter the opening tab.
        /// </summary>
        private static void SetChampionItemsOnEnter(ComboBox box, ChampChoice current, List<ChampChoice> items)
        {
            SetChampionItems(box, current == null ? new ChampChoice[0] : new[] { current });
            box.SelectedIndex = current == null ? -1 : 0;
            if (current == null) box.Text = "";
            box.Enabled = true;

            void Fill(object sender, EventArgs e)
            {
                box.Enter -= Fill;
                int index = items.IndexOf(current);
                SetChampionItems(box, items);
                box.SelectedIndex = index;
            }
            box.Enter += Fill;
        }

        private static void SelectChoice(ComboBox box, string value)
        {
            for (int i = 0; i < box.Items.Count; i++)
                if (box.Items[i] is Choice c && c.Value == value) { box.SelectedIndex = i; return; }
            if (box.Items.Count > 0) box.SelectedIndex = 0;
        }

        private void FillQueueBox(ComboBox queueBox, IReadOnlyList<QueueChoice> queues)
        {
            queueBox.Items.Clear();
            foreach (var queue in queues) queueBox.Items.Add(queue);

            int saved = -1;
            for (int i = 0; i < queueBox.Items.Count; i++)
                if (((QueueChoice)queueBox.Items[i]).Id == liveSettings.QueueId) { saved = i; break; }
            queueBox.SelectedIndex = saved >= 0 ? saved : 0;
        }

        private async Task LoadQueuesAsync(ComboBox queueBox, CancellationToken token)
        {
            if (!league.IsConnected) return;
            try
            {
                if (!(await league.Get("/lol-game-queues/v1/queues") is JsonArray queues)) return;

                var available = new List<QueueChoice>();
                foreach (JsonObject queue in queues)
                {
                    if (StringOf(queue, "queueAvailability") != "Available") continue;
                    if (StringOf(queue, "category") != "PvP") continue;

                    string gameMode = StringOf(queue, "gameMode");
                    string name = StringOf(queue, "name");
                    if (name.Length == 0 || gameMode == "TFT" || gameMode.StartsWith("TUTORIAL")) continue;
                    if (name.IndexOf("Clash", StringComparison.OrdinalIgnoreCase) >= 0) continue;   // needs a team

                    available.Add(new QueueChoice(name, (int)LongOf(queue, "id"), BoolOf(queue, "showPositionSelector")));
                }
                if (available.Count == 0) return;

                // The everyday queues first, rotating modes after them.
                int[] preferred = { 420, 440, 400, 480, 450 };
                available = available
                    .OrderBy(q => { int i = Array.IndexOf(preferred, q.Id); return i < 0 ? preferred.Length : i; })
                    .ThenBy(q => q.Label, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (token.IsCancellationRequested || queueBox.IsDisposed) return;
                FillQueueBox(queueBox, available);
            }
            catch
            {
                // The fallback list stays in place.
            }
        }

        private async Task LoadChampionBoxesAsync(ComboBox pickBox, ChampionList pickList, ComboBox banBox, ComboBox dodgeBox, ChampionList dodgeList, CancellationToken token)
        {
            try
            {
                var champions = await DataDragon.GetChampionsAsync();

                // Only owned champions can be locked in; fall back to the full
                // list when the inventory can't be read.
                HashSet<long> owned = null;
                try
                {
                    if (league.IsConnected &&
                        await league.Get("/lol-summoner/v1/current-summoner") is JsonObject summoner)
                    {
                        long summonerId = LongOf(summoner, "summonerId");
                        if (summonerId > 0 &&
                            await league.Get("/lol-champions/v1/inventories/" + summonerId + "/champions-minimal") is JsonArray inventory)
                        {
                            owned = new HashSet<long>();
                            foreach (JsonObject champion in inventory)
                            {
                                long id = LongOf(champion, "id");
                                if (id <= 0) continue;
                                if (champion.TryGetValue("ownership", out var ov) && ov is JsonObject ownership &&
                                    BoolOf(ownership, "owned"))
                                    owned.Add(id);
                            }
                            if (owned.Count == 0) owned = null;
                        }
                    }
                }
                catch { }

                if (token.IsCancellationRequested || pickBox.IsDisposed || banBox.IsDisposed || dodgeBox.IsDisposed) return;

                var pickable = champions.Where(c => owned == null || owned.Contains(c.Key)).ToList();
                SetChampionItemsOnEnter(pickBox, null, pickable.Select(c => new ChampChoice(c.Name, c.Key)).ToList());
                SetChampionItemsOnEnter(dodgeBox, null, champions.Select(c => new ChampChoice(c.Name, c.Key)).ToList());

                string NameOf(long id) => champions.FirstOrDefault(c => c.Key == id)?.Name ?? "Champion " + id;
                pickList.SetNames(NameOf);
                dodgeList.SetNames(NameOf);
                FillChampionBox(banBox, champions, () => liveSettings.BanChampionId, id => liveSettings.BanChampionId = id);
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested || pickList.IsDisposed || dodgeList.IsDisposed) return;
                pickList.SetNames(id => "Champion " + id);
                dodgeList.SetNames(id => "Champion " + id);
                foreach (var box in new[] { pickBox, banBox, dodgeBox }.Where(b => !b.Enabled))
                {
                    SetChampionItems(box, new[] { new ChampChoice("(could not load)", 0) });
                    box.SelectedIndex = 0;
                }
                SetStatus("Loading the champion list failed: " + ex.Message + " Open this tab again to retry.", StatusKind.Error);
            }
        }

        private void FillChampionBox(ComboBox box, List<DataDragon.ChampionEntry> champions, Func<long> get, Action<long> set)
        {
            var items = new List<ChampChoice> { new ChampChoice("(none)", 0) };
            items.AddRange(champions.Select(c => new ChampChoice(c.Name, c.Key)));
            SetChampionItemsOnEnter(box, items.FirstOrDefault(c => c.Id == get()) ?? items[0], items);

            box.SelectedIndexChanged += (s, e) =>
            {
                if (box.SelectedItem is ChampChoice c) { set(c.Id); liveSettings.Save(); }
            };
            // Everything selected on entering, so typing replaces the old name.
            // Posted: a click would otherwise put the caret in afterwards.
            box.Enter += (s, e) => box.BeginInvoke((Action)(() => { if (box.Focused) box.SelectAll(); }));
            // Typing filters via autocomplete; on leave, snap the text back to
            // a real champion (or the saved one) so no garbage sticks around.
            box.Leave += (s, e) =>
            {
                string text = box.Text.Trim();
                var match = box.Items.OfType<ChampChoice>()
                    .FirstOrDefault(c => string.Equals(c.Name, text, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    if (!ReferenceEquals(box.SelectedItem, match)) box.SelectedItem = match;
                }
                else
                {
                    var current = box.Items.OfType<ChampChoice>().FirstOrDefault(c => c.Id == get());
                    box.SelectedItem = current ?? box.Items[0];
                }
            };
        }

        private static bool BoolOf(JsonObject obj, string key)
        {
            return obj != null && obj.TryGetValue(key, out var value) && true.Equals(value);
        }
    }
}
