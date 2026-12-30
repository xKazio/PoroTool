using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// The Live tab: cards for everyone in the lobby, champ select or game.
    /// Also auto-accepts the ready check, reveals your champ-select teammates'
    /// Riot IDs from the local chat service and opens a multi-search page for
    /// them. All of that runs in the background off the client's events, so it
    /// works whether or not the Live tab is the one on screen. The only thing
    /// sent out is what the lookups need: Riot IDs to u.gg, unless that is
    /// turned off (LiveSettings.UggPlayerStats).
    /// </summary>
    public partial class MainForm
    {
        private LiveSettings liveSettings;

        private readonly object revealLock = new object();
        private List<string> revealedPlayers = new List<string>();
        private bool multiOpened;
        private CancellationTokenSource revealCts;
        private volatile string currentPhase = "";

        private volatile bool suppressDodgeEvent;

        // Live view controls; null while the view is not on screen.
        private LiveBoard liveBoard;
        private BuildPanel liveBuildPanel;
        private LiveLayout liveLayout;
        private Label revealPhaseLabel;
        private CheckBox dodgeArmCheckBox;

        private LiveRoster roster;
        private int rosterUpdatePending;
        private void InitLive()
        {
            liveSettings = LiveSettings.Load();
            roster = new LiveRoster(league, liveSettings);
            roster.Changed += OnRosterChanged;
            roster.LoggedIn += OnLoggedIn;
            league.OnConnected += roster.Connected;
            league.ChampSelectSessionChanged += roster.SetSession;
            league.OnConnected += OnLiveConnected;
            league.GameflowPhaseChanged += OnGameflowPhase;
            // A closed client sends no phase event; without this the app would
            // still think it is in champ select (reveal, last-second dodge).
            league.OnDisconnected += () => OnGameflowPhase("None");
            InitRagequeue();
            _ = LoadGameAssetsAsync();
        }

        /// <summary>Champion names and icon paths, so the first cards have them.</summary>
        private async Task LoadGameAssetsAsync()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    await GameAssets.EnsureLoadedAsync();
                    liveBoard?.RedrawAll();
                    return;
                }
                catch (Exception ex) { Log.Write("live: game assets not loaded: " + ex.Message); }
                await Task.Delay(15000);
            }
        }

        private void OnLiveConnected()
        {
            UpdateLiveUi();
            // The websocket only fires on changes, so grab the current phase in
            // case the app started while already in queue or champ select.
            Task.Run(async () =>
            {
                try
                {
                    if (await league.Get("/lol-gameflow/v1/gameflow-phase") is string phase)
                        OnGameflowPhase(phase);
                }
                catch { }
            });
        }

        private void OnGameflowPhase(string phase)
        {
            currentPhase = phase ?? "";

            if (phase == "ReadyCheck") _ = AutoAcceptAsync();
            if (phase == "Matchmaking") _ = MentalCheckAsync();

            if (phase == "ChampSelect") StartReveal();
            else StopReveal();
            roster.SetPhase(currentPhase);
            FollowPhase(currentPhase);

            OnDodgePhase(currentPhase);
            UpdateLiveUi();
        }

        // ---------- Auto accept ----------

        private async Task AutoAcceptAsync()
        {
            if (liveSettings == null || !liveSettings.AutoAccept) return;

            try
            {
                int delay = Math.Max(0, liveSettings.AcceptDelay - 1000);
                await Task.Delay(delay);
                if (!league.IsConnected) return;

                await league.Post("/lol-matchmaking/v1/ready-check/accept", "{}");
                SetStatusSafe("Auto-accepted the match.", StatusKind.Success);
            }
            catch
            {
                // Ready-check may have ended already; nothing to do.
            }
        }

        // ---------- Reveal ----------

        private void StartReveal()
        {
            CancellationToken token;
            lock (revealLock)
            {
                // The phase can be reported twice (event and first read); the
                // page must open only once per champ select.
                if (revealCts != null) return;
                if (league.HasRiotClient)
                {
                    revealCts = new CancellationTokenSource();
                    multiOpened = false;
                }
                token = revealCts?.Token ?? CancellationToken.None;
            }

            if (!token.CanBeCanceled)
            {
                SetStatusSafe("Lobby reveal needs the Riot Client - try running Poro Tool as administrator.", StatusKind.Error);
                return;
            }
            Task.Run(() => RevealLoop(token));
        }

        private void StopReveal()
        {
            lock (revealLock)
            {
                revealCts?.Cancel();
                revealCts = null;
                revealedPlayers = new List<string>();
            }
        }

        private async Task RevealLoop(CancellationToken token)
        {
            try
            {
                int quiet = 0;              // rounds without a new name
                bool openNow = false;
                while (!token.IsCancellationRequested)
                {
                    List<LiveRoster.Person> people = null;
                    try
                    {
                        if (!(await league.Get("/lol-gameflow/v1/gameflow-phase") is string phase) || phase != "ChampSelect")
                            break;
                        people = ExtractChampSelectPlayers(await league.GetRiotClient("/chat/v5/participants") as JsonObject);
                    }
                    catch { }   // busy for a moment: ask again

                    int known;
                    bool changed = false;
                    if (people != null)
                    {
                        var names = people.ConvertAll(p => p.TagLine.Length == 0 ? p.GameName : p.GameName + "#" + p.TagLine);
                        lock (revealLock)
                        {
                            token.ThrowIfCancellationRequested();
                            changed = !revealedPlayers.SequenceEqual(names);
                            if (changed) revealedPlayers = names;
                        }

                        if (changed || names.Count == 0) roster.SetChampSelectPlayers(people);
                    }
                    lock (revealLock)
                    {
                        token.ThrowIfCancellationRequested();
                        known = revealedPlayers.Count;
                    }

                    // The chat room fills one by one: a partial team gets one more round.
                    if (!multiOpened && known > 0 && liveSettings.AutoOpen)
                    {
                        if (known >= 5 || openNow)
                        {
                            multiOpened = true;
                            OpenMulti();
                        }
                        openNow = true;
                    }
                    if (known >= 5) break;

                    // Stop showing "loading" when the chat doesn't answer or someone never comes.
                    quiet = changed ? 0 : quiet + 1;
                    if (quiet >= 4) roster.SettleNames();
                    await Task.Delay(2000, token);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }

        private static List<LiveRoster.Person> ExtractChampSelectPlayers(JsonObject chat)
        {
            if (chat == null || !chat.TryGetValue("participants", out var pv) || !(pv is JsonArray participants))
                return null;

            var people = new List<LiveRoster.Person>();
            foreach (var item in participants)
            {
                if (!(item is JsonObject p)) continue;

                // The champ-select chat room isolates the current lobby's players.
                if (StringOf(p, "cid").IndexOf("champ-select", StringComparison.OrdinalIgnoreCase) < 0) continue;

                string name = FirstString(p, "game_name", "gameName");
                if (name.Length == 0) continue;
                people.Add(new LiveRoster.Person { GameName = name, TagLine = FirstString(p, "game_tag", "gameTag"), Puuid = StringOf(p, "puuid") });
            }
            return people;
        }

        private static string FirstString(JsonObject obj, params string[] keys)
        {
            foreach (var key in keys)
                if (obj.TryGetValue(key, out var v) && v is string s && s.Length > 0)
                    return s;
            return "";
        }

        private void OpenMulti()
        {
            List<string> names;
            lock (revealLock) names = new List<string>(revealedPlayers);
            // Outside champ select: your lobby or your team in the game.
            if (names.Count == 0)
            {
                var now = roster.Current;
                names = (now.Mates ?? now.Allies).Where(c => c.Slot.TagLine.Length > 0).Select(c => c.Slot.GameName + "#" + c.Slot.TagLine).ToList();
            }

            if (names.Count == 0)
            {
                SetStatusSafe("No revealed players to open yet.", StatusKind.Info);
                return;
            }

            _ = OpenLookupAsync(region => MultiSearch.Build(liveSettings.Provider, region, names),
                                "Opened multi-search for " + names.Count + (names.Count == 1 ? " player." : " players."));
        }

        /// <summary>Opens a page of the lookup site; its address depends on the server you play on.</summary>
        private async Task OpenLookupAsync(Func<string, string> urlFor, string done)
        {
            try
            {
                string region = await roster.GetRegionAsync();
                if (region.Length == 0)
                {
                    // Any guess would open strangers of the same names.
                    SetStatusSafe("League didn't say which server you play on, so the lookup page can't be opened. Try again in a moment.", StatusKind.Error);
                    return;
                }
                string url = urlFor(region);
                if (DevMode.Active) Log.Write("live: would open " + url);
                else Process.Start(url);
                SetStatusSafe(done, StatusKind.Success);
            }
            catch (Exception ex)
            {
                SetStatusSafe("Couldn't open the browser: " + ex.Message, StatusKind.Error);
            }
        }

        // ---------- View ----------

        /// <summary>Toolbar on top, the build of your champion on the right (while there is room for it), cards in the rest.</summary>
        private sealed class LiveLayout : Panel
        {
            private const int BarHeight = 32, BuildWidth = 264, MinWidthForBuild = 940;
            public Control Bar, Board, Build;
            /// <summary>Only once there is a champion to show a build for; until then the cards take the whole width.</summary>
            public bool ShowsBuild;

            public LiveLayout()
            {
                Dock = DockStyle.Fill;
                BackColor = Theme.Canvas;
                Theme.SetDoubleBuffered(this);
            }

            protected override void OnLayout(LayoutEventArgs e)
            {
                base.OnLayout(e);
                if (Bar == null || Board == null || Build == null || Width < 10) return;
                int top = BarHeight + Theme.Space2, height = Math.Max(0, Height - top);
                bool build = ShowsBuild && Width >= MinWidthForBuild;
                Bar.SetBounds(0, 0, Width, BarHeight);
                Build.SetBounds(Width - BuildWidth, top, BuildWidth, height);
                Build.Visible = build;
                Board.SetBounds(0, top, build ? Width - BuildWidth - Theme.Space3 : Width, height);
            }
        }

        /// <summary>One row of controls: some on the left, some at the right end. Gives way in steps when it gets narrow.</summary>
        private sealed class LiveToolbar : Panel
        {
            public readonly List<Control> AtStart = new List<Control>(), AtEnd = new List<Control>();
            /// <summary>Goes first when there is no room.</summary>
            public Control Optional;
            /// <summary>Its text changes; with room for the longest one the rest stays in place.</summary>
            public int OptionalWidth;
            /// <summary>Then this one takes its short text.</summary>
            public Control Shortened;
            public string LongText, ShortText;

            private bool endShown = true;
            private double endAway;                 // 0: in place, 1: all the way past the edge
            private Anim.Handle sliding;

            public LiveToolbar()
            {
                BackColor = Theme.Canvas;
                Theme.SetDoubleBuffered(this);
            }

            /// <summary>The controls at the end come in from the edge and leave past it; the others stay where they are.</summary>
            public void ShowEnd(bool show, bool animate)
            {
                if (show == endShown) return;
                endShown = show;
                sliding?.Cancel();
                if (show) foreach (var control in AtEnd) control.Visible = true;

                double from = endAway, to = show ? 0 : 1;
                void Step(double t)
                {
                    endAway = from + (to - from) * t;
                    PerformLayout();
                    // At once, or the place they have just left shows a trail of them.
                    Update();
                    foreach (var control in AtEnd) control.Update();
                }
                void Done()
                {
                    // Out of sight is not enough: the Tab key would still get there.
                    if (!show) foreach (var control in AtEnd) control.Visible = false;
                }
                if (animate) { sliding = Anim.Run(this, Theme.MotionEnter, Step, show ? Anim.EaseOut : Anim.EaseIn, ViewReveal.Wait, Done); return; }
                Step(1);
                Done();
            }

            private int WidthOf(Control control) => control == Optional ? Math.Max(OptionalWidth, control.PreferredSize.Width) : control is CheckBox || control is Label ? control.PreferredSize.Width : control.Width;

            protected override void OnLayout(LayoutEventArgs e)
            {
                base.OnLayout(e);
                if (Width < 10 || AtStart.Count == 0) return;

                int count = AtStart.Count + AtEnd.Count;
                int needed = AtStart.Concat(AtEnd).Sum(WidthOf) - Draw.TextWidth(Shortened.Text, Shortened.Font) + Draw.TextWidth(LongText, Shortened.Font);
                int gap = 16;
                bool optional = needed + gap * count <= Width;
                if (!optional) needed -= WidthOf(Optional);
                if (needed + gap * count > Width) gap = 10;
                string text = needed + gap * (count - 2) <= Width ? LongText : ShortText;
                if (Shortened.Text != text) Shortened.Text = text;
                Optional.Visible = optional;

                int x = 0;
                foreach (var control in AtStart)
                {
                    if (control == Optional && !optional) continue;
                    Place(control, x);
                    x += WidthOf(control) + gap;
                }
                x = Width + (int)Math.Round(endAway * (AtEnd.Sum(WidthOf) + gap * AtEnd.Count));
                foreach (var control in Enumerable.Reverse(AtEnd))
                {
                    x -= WidthOf(control);
                    Place(control, x);
                    x -= gap;
                }
            }

            private void Place(Control control, int x)
            {
                int height = control is Button || control is ComboBox ? control.Height : control.PreferredSize.Height;
                control.SetBounds(x, (Height - height) / 2, WidthOf(control), height);
            }
        }

        private void BuildLiveView(Panel panel)
        {
            // The view goes away with everything on it; the tooltip isn't a control and needs telling.
            var tips = new DarkToolTip();
            var layout = new LiveLayout();
            layout.Disposed += (s, e) => { tips.Dispose(); HideLive(); };

            var toolbar = new LiveToolbar { LongText = "Dodge at last second", ShortText = "Last second" };

            revealPhaseLabel = new Label
            {
                AutoSize = true, UseMnemonic = false, Font = Theme.RowHeaderFont, ForeColor = Theme.TextPrimary, Margin = Padding.Empty,
                Text = "Not connected"
            };
            int widestPhase = revealPhaseLabel.PreferredSize.Width;
            foreach (string phase in new[] { "ChampSelect", "ReadyCheck", "Matchmaking", "Lobby", "InProgress", "EndOfGame", "None" })
            {
                revealPhaseLabel.Text = FriendlyPhase(phase);
                widestPhase = Math.Max(widestPhase, revealPhaseLabel.PreferredSize.Width);
            }
            revealPhaseLabel.Text = PhaseText;

            var autoAccept = new ToggleSwitch { Text = "Auto-accept", Checked = liveSettings.AutoAccept };
            Theme.StyleCheckBox(autoAccept);
            autoAccept.CheckedChanged += (s, e) => { liveSettings.AutoAccept = autoAccept.Checked; liveSettings.Save(); };
            tips.SetToolTip(autoAccept, "Accepts the ready check for you.");

            var autoOpen = new ToggleSwitch { Text = "Auto-open", Checked = liveSettings.AutoOpen };
            Theme.StyleCheckBox(autoOpen);
            autoOpen.CheckedChanged += (s, e) => { liveSettings.AutoOpen = autoOpen.Checked; liveSettings.Save(); };
            tips.SetToolTip(autoOpen, "Opens the multi-search in your browser as soon as your teammates in champ select are known.");

            var providerBox = new PoroComboBox { Width = 100, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Lookup site" };
            Theme.StyleComboBox(providerBox);
            foreach (var provider in MultiSearch.Providers) providerBox.Items.Add(new Choice(provider.Label, provider.Value));
            providerBox.SelectedIndex = Math.Max(0, Array.FindIndex(MultiSearch.Providers, p => p.Value == liveSettings.Provider));
            providerBox.SelectedIndexChanged += (s, e) =>
            {
                if (providerBox.SelectedItem is Choice c) { liveSettings.Provider = c.Value; liveSettings.Save(); }
            };
            tips.SetToolTip(providerBox, "The site players are opened on.");

            var openButton = new PoroButton { Text = "Multi-search", Size = new Size(104, 28) };
            Theme.StylePrimaryButton(openButton);
            openButton.Click += (s, e) =>
            {
                if (!EnsureConnected()) return;
                OpenMulti();
            };
            tips.SetToolTip(openButton, "Opens your whole team on the lookup site.");

            const string dodgeHelp = "Leaves champ select (normal dodge penalty). Where the client allows quitting it just leaves; " +
                                     "in ranked and normal games Riot no longer allows that, so Poro Tool closes League and starts it again (about 15-30 s).";
            var dodgeNowButton = new PoroButton { Text = "Dodge now", Size = new Size(92, 28) };
            Theme.StyleDangerButton(dodgeNowButton);
            dodgeNowButton.Click += (s, e) => DodgeNow();
            tips.SetToolTip(dodgeNowButton, dodgeHelp);

            dodgeArmCheckBox = new ToggleSwitch { Text = toolbar.LongText, AccessibleName = toolbar.LongText, Checked = dodgeArmed };
            Theme.StyleCheckBox(dodgeArmCheckBox);
            dodgeArmCheckBox.CheckedChanged += (s, e) =>
            {
                if (suppressDodgeEvent) return;
                bool armed = dodgeArmCheckBox.Checked;
                // Clicked while it slides away: it would wait, out of sight, for the next champ select.
                if (armed && currentPhase != "ChampSelect") { UpdateDodgeUi(); return; }
                SetLastSecondDodge(armed);
                if (armed) SetStatusSafe(dodgeNotice = "Armed: Poro Tool will dodge just before the game starts. Turn it off to cancel.", StatusKind.Success);
                else SetStatusSafe("Last-second dodge cancelled.");
            };
            tips.SetToolTip(dodgeArmCheckBox, dodgeHelp + "\n\nLast second fires right before the game starts and covers one champ select - turn it off any time to cancel.");

            toolbar.Optional = revealPhaseLabel;
            toolbar.OptionalWidth = widestPhase;
            toolbar.Shortened = dodgeArmCheckBox;
            toolbar.AtStart.AddRange(new Control[] { revealPhaseLabel, autoAccept, autoOpen, providerBox, openButton });
            toolbar.AtEnd.AddRange(new Control[] { dodgeArmCheckBox, dodgeNowButton });
            toolbar.Controls.AddRange(toolbar.AtStart.Concat(toolbar.AtEnd).ToArray());
            toolbar.ShowEnd(currentPhase == "ChampSelect", animate: false);

            liveBoard = new LiveBoard
            {
                SiteName = () => MultiSearch.Providers.FirstOrDefault(p => p.Value == liveSettings.Provider).Label ?? "OP.GG"
            };
            liveBoard.PlayerClicked += slot =>
                _ = OpenLookupAsync(region => MultiSearch.Profile(liveSettings.Provider, region, slot.GameName, slot.TagLine),
                                    "Opened " + slot.GameName + " on " + liveBoard.SiteName() + ".");
            liveBuildPanel = new BuildPanel(ExportBuildAsync);
            liveLayout = layout;

            layout.Bar = toolbar;
            layout.Board = liveBoard;
            layout.Build = liveBuildPanel;
            layout.Controls.AddRange(new Control[] { toolbar, liveBoard, liveBuildPanel });
            panel.Controls.Add(layout);

            ShowLive();
        }

        private bool liveShown;

        private void ShowLive()
        {
            liveShown = roster.Watched = true;
            ShowRoster();
        }

        private void HideLive() => liveShown = roster.Watched = false;

        /// <summary>
        /// The roster has news, on any thread. Only the newest state counts,
        /// so however fast they come at most one update waits for the UI.
        /// </summary>
        private void OnRosterChanged()
        {
            if (Interlocked.Exchange(ref rosterUpdatePending, 1) != 0) return;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    Interlocked.Exchange(ref rosterUpdatePending, 0);
                    ShowRoster();
                }));
            }
            catch { Interlocked.Exchange(ref rosterUpdatePending, 0); }
        }

        private void ShowRoster()
        {
            if (liveBoard == null || liveBoard.IsDisposed || !liveShown) return;   // drawn when the tab comes back
            var snapshot = roster.Current;

            // The build of your champion, from the moment it is locked in. The
            // room for it comes first, so the cards are drawn in their final width.
            var me = snapshot.Allies.Find(c => c.Slot.IsLocalPlayer && c.HasPick)?.Slot;
            bool picked = me != null && me.ChampionLocked;
            if (me != null && !picked) FetchBuildAhead(me.ChampionId, me.Position);
            if (liveLayout.ShowsBuild != picked)
            {
                liveLayout.ShowsBuild = picked;
                liveLayout.PerformLayout();
            }
            liveBuildPanel.ShowChampion(picked ? me.ChampionId : 0, picked ? me.Position : "");
            liveBoard.ShowSnapshot(snapshot);
        }

        private (long ChampionId, string Position) fetchedAhead;

        /// <summary>Gets the build of the champion you hover, so it is there the moment you lock in.</summary>
        private async void FetchBuildAhead(long championId, string position)
        {
            if (fetchedAhead == (championId, position)) return;
            fetchedAhead = (championId, position);
            await Task.Delay(400);                                       // clicking through champions fetches none of them
            if (fetchedAhead != (championId, position)) return;
            try { await Task.Run(() => UggBuilds.GetAsync(championId, position)); }
            catch (Exception ex) { Log.Write("live: build not fetched ahead: " + ex.Message); }   // the panel tries again and says so
        }

        private void UpdateLiveUi()
        {
            // Marshal via the form: its handle always exists once shown.
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)UpdateLiveUi); } catch { }
                return;
            }

            // There is something to dodge only in champ select.
            (dodgeArmCheckBox?.Parent as LiveToolbar)?.ShowEnd(currentPhase == "ChampSelect", animate: liveShown);

            var label = revealPhaseLabel;
            string text = PhaseText;
            if (label == null || label.IsDisposed || label.Text == text) return;
            label.Text = text;
            label.Parent?.PerformLayout();
        }

        private string PhaseText => league.IsConnected ? FriendlyPhase(currentPhase) : "Not connected";

        private static string FriendlyPhase(string phase)
        {
            switch (phase)
            {
                case "ChampSelect": return "In champ select";
                case "ReadyCheck": return "Ready check";
                case "Matchmaking": return "In queue";
                case "Lobby": return "In lobby";
                case "GameStart":
                case "InProgress": return "In game";
                case "WaitingForStats":
                case "PreEndOfGame":
                case "EndOfGame": return "Game over";
                case "":
                case "None": return "Idle";
                default: return phase;
            }
        }
    }
}
