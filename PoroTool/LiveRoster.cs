using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PoroTool
{
    enum LiveStage { Offline, Idle, Lobby, ChampSelect, Game }

    /// <summary>One card of the Live tab: who it is and what is known so far.</summary>
    sealed class LiveCard
    {
        public PlayerSlot Slot;
        /// <summary>Null while nothing has arrived yet.</summary>
        public PlayerProfile Profile;
        /// <summary>For opponents without a name: how their champion does.</summary>
        public ChampionMeta Meta;
        /// <summary>The champion's data couldn't be loaded (as opposed to: is still loading).</summary>
        public bool MetaFailed;
        /// <summary>This player has a champion in the current stage; false in a lobby or while the client hides whose pick is whose.</summary>
        public bool HasPick;
        /// <summary>There is no name to look up and none is coming.</summary>
        public bool Anonymous;

        public bool HasName => Slot.GameName.Length > 0;

        public bool SameAs(LiveCard other)
        {
            var a = Slot;
            var b = other.Slot;
            return Profile == other.Profile && Meta == other.Meta && MetaFailed == other.MetaFailed && HasPick == other.HasPick &&
                   Anonymous == other.Anonymous && a.ChampionId == b.ChampionId && a.ChampionLocked == b.ChampionLocked &&
                   a.Position == b.Position && a.GameName == b.GameName && a.TagLine == b.TagLine && a.Puuid == b.Puuid &&
                   a.IsLocalPlayer == b.IsLocalPlayer && a.Enemy == b.Enemy;
        }
    }

    /// <summary>Everything the Live tab shows at one moment. Never changed after it is published.</summary>
    sealed class LiveSnapshot
    {
        public LiveStage Stage = LiveStage.Offline;
        /// <summary>Different for every lobby, champ select and game.</summary>
        public string Id = "";
        public List<LiveCard> Allies = new List<LiveCard>();
        public List<LiveCard> Enemies = new List<LiveCard>();
        /// <summary>Picks of teammates the client hides, so it can't be said whose they are.</summary>
        public List<PlayerSlot> HiddenPicks = new List<PlayerSlot>();
        /// <summary>Arena only, null elsewhere: those who play with you for sure. The client's two lists aren't teams there.</summary>
        public List<LiveCard> Mates;
    }

    /// <summary>
    /// Turns what the client reports - gameflow phase, champ-select session,
    /// chat room, lobby and game - into the cards of the Live tab, and looks
    /// the players up in the background, also while another tab is open.
    /// Used from any thread; Changed comes on whichever one had the news.
    /// </summary>
    sealed class LiveRoster
    {
        internal struct Person
        {
            public string GameName, TagLine, Puuid;
            public string Id => !string.IsNullOrEmpty(Puuid) ? Puuid : IdOf(GameName, TagLine);
        }

        private sealed class Cell
        {
            public long Id;
            public Person Person;           // empty while the client hides the player
            public long ChampionId;
            public bool Locked, Enemy;
            public string Position = "";
        }

        private sealed class ChampSelect
        {
            public string Id = "";
            public long GameId;             // 0 when the client doesn't say
            public long LocalCell;
            public List<Cell> Allies = new List<Cell>(), Enemies = new List<Cell>();
            public DateTime SeenUtc;
        }

        private sealed class Tracked
        {
            public PlayerProfile Profile;
            public bool Stale;              // ask again on next use (a game may have ended since)
            public bool Used;
        }

        private sealed class MetaEntry
        {
            public Dictionary<string, ChampionMeta> Roles;      // null until loaded
            public DateTime RetryUtc;
        }

        private static readonly string[] RoleOrder = { "TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY" };
        private const int LobbyPollMs = 3000;

        private readonly LeagueConnection league;
        private readonly PlayerLookup lookup;
        private readonly LiveSettings settings;

        private readonly object sync = new object();
        private string phase = "";
        private LiveStage stage = LiveStage.Offline;
        private int stageNumber;
        private CancellationTokenSource stageCts = new CancellationTokenSource();
        private CancellationTokenSource connectionCts = new CancellationTokenSource();

        private Task<string> regionTask = Task.FromResult("");
        private string region = "";
        private Person self;
        private readonly Dictionary<string, Person> riotIds = new Dictionary<string, Person>();     // by puuid
        private readonly Dictionary<string, Tracked> players = new Dictionary<string, Tracked>();
        private readonly Dictionary<long, MetaEntry> metas = new Dictionary<long, MetaEntry>();

        private ChampSelect session;
        private List<Person> chat;
        private readonly List<long> columns = new List<long>();                                     // ally cells, left to right
        private readonly Dictionary<long, string> seats = new Dictionary<long, string>();           // hidden cell -> who is shown there
        private bool namesSettled;                                                                  // no more names are expected
        private List<PlayerSlot> lobby;
        private HashSet<string> lobbyIds = new HashSet<string>();                                   // puuids, also after the lobby is over
        private List<PlayerSlot> teamOne, teamTwo;
        private List<PlayerSlot> hiddenInGame = new List<PlayerSlot>();                             // in the game, but left out of its teams
        private bool arena;

        private bool watched;
        private TaskCompletionSource<bool> watchChanged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private LiveSnapshot current = new LiveSnapshot();

        /// <summary>There is a new Current.</summary>
        public event Action Changed;

        /// <summary>Someone is logged in: the client can answer questions about the account now. Raised on a worker thread.</summary>
        public event Action LoggedIn;

        public bool KnowsSelf { get { lock (sync) return !string.IsNullOrEmpty(self.Puuid) && league.IsConnected; } }

        public LiveRoster(LeagueConnection league, LiveSettings settings)
        {
            this.league = league;
            this.settings = settings;
            lookup = new PlayerLookup(league);
        }

        public LiveSnapshot Current { get { lock (sync) return current; } }

        /// <summary>The client's web region ("EUW"), "" when the client doesn't tell. Asks again if it didn't before.</summary>
        public Task<string> GetRegionAsync()
        {
            lock (sync)
            {
                RetryRegion();
                return regionTask;
            }
        }

        // Call under the lock.
        private void RetryRegion()
        {
            if (region.Length > 0 || !regionTask.IsCompleted || !league.IsConnected) return;
            var token = connectionCts.Token;
            regionTask = Task.Run(() => LoadRegionAsync(token));
        }

        /// <summary>The cards are on screen: only then the lobby is re-read now and then (the client sends no event for it here).</summary>
        public bool Watched
        {
            set
            {
                TaskCompletionSource<bool> signal;
                lock (sync)
                {
                    if (watched == value) return;
                    watched = value;
                    signal = watchChanged;
                    watchChanged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                signal.TrySetResult(true);
            }
        }

        private static string IdOf(string gameName, string tagLine) =>
            string.IsNullOrEmpty(gameName) ? "" : (gameName + "#" + tagLine).ToUpperInvariant();

        /// <summary>Your own lookup is kept apart: the client tells more about you, and may say late who you are.</summary>
        private static string IdOf(PlayerSlot slot)
        {
            string id = slot.Puuid.Length > 0 ? slot.Puuid : IdOf(slot.GameName, slot.TagLine);
            return id.Length > 0 && slot.IsLocalPlayer ? "me:" + id : id;
        }

        // ---------- What the client reports ----------

        public void Connected()
        {
            CancellationToken token;
            lock (sync)
            {
                connectionCts.Cancel();
                connectionCts = new CancellationTokenSource();
                token = connectionCts.Token;
                region = "";
                self = default;
                riotIds.Clear();
                players.Clear();
                lobbyIds.Clear();
                regionTask = Task.Run(() => LoadRegionAsync(token));
            }
            Task.Run(() => LoadSelfAsync(token));
            SetPhase("");
        }

        public void SetPhase(string newPhase)
        {
            LiveStage before, next;
            CancellationToken token;
            int number;
            lock (sync)
            {
                phase = newPhase ?? "";
                next = StageOf(phase);
                if (next == stage) return;

                before = stage;
                stage = next;
                number = ++stageNumber;
                stageCts.Cancel();
                stageCts = new CancellationTokenSource();
                token = stageCts.Token;

                if (next == LiveStage.Offline)
                {
                    connectionCts.Cancel();
                    players.Clear();
                }
                foreach (string id in players.Where(p => !p.Value.Used).Select(p => p.Key).ToList()) players.Remove(id);
                foreach (var player in players.Values) player.Stale = true;

                lobby = null;
                teamOne = teamTwo = null;
                hiddenInGame = new List<PlayerSlot>();
                if (next != LiveStage.Offline && next != LiveStage.Idle) RetryRegion();
                // The app can run for days: a new patch brings new numbers. (UggBuilds keeps them for a few hours.)
                if (next == LiveStage.ChampSelect) metas.Clear();
                // The champ select stays up until the game's teams are known; one
                // that was reported just before its phase is the new one.
                bool keepSession = next == LiveStage.Game && before == LiveStage.ChampSelect ||
                                   next == LiveStage.ChampSelect && session != null && DateTime.UtcNow - session.SeenUtc < TimeSpan.FromSeconds(4);
                if (!keepSession) ForgetSession();
            }

            if (next == LiveStage.ChampSelect) Task.Run(() => LoadSessionAsync(number));
            if (next == LiveStage.Lobby) Task.Run(() => LobbyLoopAsync(number, token));
            if (next == LiveStage.Game) Task.Run(() => LoadGameAsync(number, token));
            Publish();
        }

        private LiveStage StageOf(string phase)
        {
            if (!league.IsConnected) return LiveStage.Offline;
            switch (phase)
            {
                case "Lobby": case "Matchmaking": case "ReadyCheck": case "CheckedIntoTournament": return LiveStage.Lobby;
                case "ChampSelect": return LiveStage.ChampSelect;
                case "GameStart": case "InProgress": case "Reconnect":
                case "WaitingForStats": case "PreEndOfGame": case "EndOfGame": return LiveStage.Game;
                default: return LiveStage.Idle;
            }
        }

        // Call under the lock.
        private void ForgetSession()
        {
            session = null;
            chat = null;
            namesSettled = false;
            columns.Clear();
            seats.Clear();
        }

        /// <summary>The champ-select session, each time it changes.</summary>
        public void SetSession(JsonObject json)
        {
            var parsed = ReadSession(json);
            if (parsed == null) return;
            lock (sync)
            {
                if (session != null && session.Id != parsed.Id) ForgetSession();
                session = parsed;
                KeepColumns(parsed);
                if (stage != LiveStage.ChampSelect) return;   // shown once the phase says so
            }
            Publish();
        }

        /// <summary>Who is in the champ-select chat room; its order says nothing about the pick order.</summary>
        public void SetChampSelectPlayers(List<Person> people)
        {
            lock (sync)
            {
                // Nobody leaves a champ select without ending it, but the room
                // empties when the game starts, where these names are still needed.
                if (stage == LiveStage.Game) return;
                chat = chat == null ? people : chat.Concat(people.Where(p => !chat.Any(c => c.Id == p.Id))).ToList();
            }
            Publish();
        }

        /// <summary>The chat room had enough time: whoever isn't in it stays a hidden player (a bot, for one).</summary>
        public void SettleNames()
        {
            lock (sync)
            {
                if (namesSettled) return;
                namesSettled = true;
            }
            Publish();
        }

        // Call under the lock.
        private void KeepColumns(ChampSelect select)
        {
            // By role as in the game, but only once: a later role swap must
            // not send cards across the board.
            var allies = select.Allies;
            bool byRole = columns.Count == 0 && allies.Select(c => c.Position).Where(p => p.Length > 0).Distinct().Count() == allies.Count;
            foreach (var cell in byRole ? allies.OrderBy(c => Array.IndexOf(RoleOrder, c.Position)) : allies.OrderBy(c => c.Id))
                if (!columns.Contains(cell.Id)) columns.Add(cell.Id);
        }

        private static ChampSelect ReadSession(JsonObject json)
        {
            var team = json.Array("myTeam");
            if (team == null) return null;

            var picks = new Dictionary<long, bool>();      // cell -> its pick is locked in
            foreach (var round in json.Array("actions")?.OfType<JsonArray>() ?? Enumerable.Empty<JsonArray>())
                foreach (var action in round.OfType<JsonObject>())
                    if (action.Text("type") == "pick") picks[action.Number("actorCellId")] = action.Flag("completed");

            var select = new ChampSelect
            {
                Id = json.Text("id") + ":" + json.Number("gameId"),
                GameId = json.Number("gameId"),
                LocalCell = json.Number("localPlayerCellId"),
                SeenUtc = DateTime.UtcNow
            };
            void Read(JsonArray members, List<Cell> cells, bool enemy)
            {
                foreach (var member in members?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
                {
                    long id = member.Number("cellId"), champion = member.Number("championId");
                    // Without pick actions (ARAM) the champion is simply there.
                    bool locked = champion > 0 && (!picks.TryGetValue(id, out bool completed) || completed);
                    if (champion <= 0) champion = Math.Max(0, member.Number("championPickIntent"));
                    cells.Add(new Cell
                    {
                        Id = id, Enemy = enemy, ChampionId = champion, Locked = locked,
                        Position = PositionName(member.Text("assignedPosition")),
                        Person = new Person { GameName = member.Text("gameName"), TagLine = member.Text("tagLine"), Puuid = member.Text("puuid") }
                    });
                }
            }
            Read(team, select.Allies, false);
            Read(json.Array("theirTeam"), select.Enemies, true);
            return select;
        }

        private static string PositionName(string position) => UggRunes.PositionOf(UggRunes.UggRoleOf(position)) ?? "";

        // ---------- Reading from the client ----------

        private async Task<string> LoadRegionAsync(CancellationToken token)
        {
            string found = "";
            // The League client answers the same question when the Riot Client can't be asked.
            async Task Ask(Func<string, Task<dynamic>> get)
            {
                if (found.Length > 0) return;
                try { found = (await get("/riotclient/region-locale").ConfigureAwait(false) as JsonObject).Text("webRegion"); }
                catch { }
            }
            for (int attempt = 0; attempt < 3 && found.Length == 0 && !token.IsCancellationRequested; attempt++)
            {
                await Ask(league.GetRiotClient).ConfigureAwait(false);
                await Ask(url => league.Get(url)).ConfigureAwait(false);
                if (found.Length == 0) await Task.Delay(1000).ConfigureAwait(false);
            }
            if (found.Equals("SG2", StringComparison.OrdinalIgnoreCase)) found = "SG";   // op.gg/etc. use SG
            lock (sync) if (!token.IsCancellationRequested) region = found;
            return found;
        }

        private async Task LoadSelfAsync(CancellationToken token)
        {
            // Right after the client starts nobody is logged in yet.
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var me = await league.Get("/lol-summoner/v1/current-summoner").ConfigureAwait(false) as JsonObject;
                    if (me.Text("puuid").Length > 0)
                    {
                        lock (sync)
                        {
                            if (token.IsCancellationRequested) return;
                            self = new Person { Puuid = me.Text("puuid"), GameName = me.Text("gameName"), TagLine = me.Text("tagLine") };
                            riotIds[self.Puuid] = self;
                        }
                        Publish();
                        LoggedIn?.Invoke();
                        return;
                    }
                }
                catch { }
                try { await Task.Delay(1000, token).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        }

        /// <summary>The session as it is now: events only come when something changes.</summary>
        private async Task LoadSessionAsync(int number)
        {
            try
            {
                var asked = DateTime.UtcNow;
                var json = await league.Get("/lol-champ-select/v1/session").ConfigureAwait(false) as JsonObject;
                lock (sync) if (number != stageNumber || session != null && session.SeenUtc > asked) return;   // an event was newer
                SetSession(json);
            }
            catch { }
        }

        private async Task LobbyLoopAsync(int number, CancellationToken token)
        {
            string shown = null;
            try
            {
                while (true)
                {
                    try
                    {
                        var json = await league.Get("/lol-lobby/v2/lobby").ConfigureAwait(false) as JsonObject;
                        var members = json.Array("members")?.OfType<JsonObject>().Where(m => !m.Flag("isSpectator")).ToList();
                        string now = members == null ? null
                            : string.Join(",", members.Select(m => m.Text("puuid") + m.Text("botId") + m.Text("firstPositionPreference")));
                        if (now != null && now != shown)
                        {
                            var slots = members.Select(m => new PlayerSlot
                            {
                                GameName = m.Flag("isBot") ? BotName(m.Text("summonerName")) : "",
                                Puuid = m.Text("puuid"),
                                Position = PositionName(m.Text("firstPositionPreference")),
                            }).ToList();
                            await NameAsync(slots).ConfigureAwait(false);
                            lock (sync)
                            {
                                if (number != stageNumber) return;
                                // You first: the card doesn't move when friends join.
                                lobby = slots.OrderBy(s => s.Puuid == self.Puuid ? 0 : 1).ToList();
                                lobbyIds = new HashSet<string>(slots.Select(s => s.Puuid).Where(p => p.Length > 0));
                                shown = now;
                            }
                            Publish();
                        }
                    }
                    catch { }

                    // Nobody to look: wait until the tab opens. In the queue the members are fixed.
                    while (true)
                    {
                        Task changed;
                        bool look;
                        lock (sync) { changed = watchChanged.Task; look = watched && (phase == "Lobby" || shown == null); }
                        var pause = Task.Delay(LobbyPollMs, token);
                        if (await Task.WhenAny(changed, pause).ConfigureAwait(false) == pause) await pause.ConfigureAwait(false);
                        else look = true;
                        lock (sync) look &= watched || shown == null;
                        if (look) break;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task LoadGameAsync(int number, CancellationToken token)
        {
            string shown = null;
            try
            {
                // The teams are filled in while the game is being created, so
                // they are read until both are there and nothing changes any more.
                for (int attempt = 0; attempt < 40; attempt++)
                {
                    try
                    {
                        var game = await league.Get("/lol-gameflow/v1/session").ConfigureAwait(false) as JsonObject;
                        var data = game.Object("gameData");
                        var one = ReadTeam(data.Array("teamOne"));
                        var two = ReadTeam(data.Array("teamTwo"));
                        var hidden = ReadHidden(data.Array("playerChampionSelections"), one.Concat(two).ToList());

                        // The client keeps the last game around until it has the new one.
                        long expected, id = data.Number("gameId");
                        lock (sync) expected = session?.GameId ?? 0;
                        bool lastGame = attempt < 10 && expected > 0 && id > 0 && id != expected;

                        if (one.Count + two.Count > 0 && !lastGame)
                        {
                            string now = string.Join(",", one.Select(s => s.Puuid + s.ChampionId)) + "|" + string.Join(",", two.Select(s => s.Puuid + s.ChampionId)) + "|" + hidden.Count;
                            if (now == shown)
                            {
                                if (one.Count > 0 && two.Count > 0) return;
                            }
                            else
                            {
                                await NameAsync(one.Concat(two).ToList()).ConfigureAwait(false);
                                lock (sync)
                                {
                                    if (number != stageNumber) return;
                                    teamOne = one;
                                    teamTwo = two;
                                    hiddenInGame = hidden;
                                    arena = (data.Object("queue").Text("gameMode") + game.Object("map").Text("gameMode")).Contains("CHERRY");
                                }
                                shown = now;
                                if (arena) LogArena(data, one.Count, two.Count);
                                if (hidden.Count > 0) Log.Write("live: " + hidden.Count + " in streamer mode, left out of teams of " + one.Count + " and " + two.Count);
                                Publish();
                            }
                        }
                    }
                    catch { }
                    await Task.Delay(1500, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        /// <summary>How the client describes an Arena game isn't known yet; the names of the fields would tell.</summary>
        private static void LogArena(JsonObject data, int one, int two)
        {
            var player = data.Array("teamOne")?.OfType<JsonObject>().FirstOrDefault();
            Log.Write("live: Arena teams of " + one + " and " + two + ", game: " + string.Join(" ", data.Keys) +
                      ", player: " + (player == null ? "" : string.Join(" ", player.Keys)));
        }

        private static List<PlayerSlot> ReadTeam(JsonArray team)
        {
            var slots = (team?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>()).Select(p => new PlayerSlot
            {
                // Bots have a name but no account.
                GameName = p.Text("puuid").Length == 0 ? BotName(p.Text("summonerName")) : "",
                Puuid = p.Text("puuid"),
                ChampionId = Math.Max(0, p.Number("championId")),
                ChampionLocked = true,
                Position = PositionName(p.Text("selectedPosition")),
            }).ToList();
            return ByRole(slots);
        }

        private static List<PlayerSlot> ByRole(List<PlayerSlot> slots)
        {
            bool known = slots.Select(s => s.Position).Where(p => p.Length > 0).Distinct().Count() == slots.Count;
            return known ? slots.OrderBy(s => Array.IndexOf(RoleOrder, s.Position)).ToList() : slots;
        }

        /// <summary>
        /// Players in streamer mode are missing from the teams; only their pick
        /// is listed. They are never looked up by it: PlaceHidden compares the
        /// puuid with the people who are known already, and drops it.
        /// </summary>
        private static List<PlayerSlot> ReadHidden(JsonArray selections, List<PlayerSlot> teams)
        {
            return (selections?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
                .Select(s => new PlayerSlot { Puuid = AccountOf(s.Text("puuid")), ChampionId = s.Number("championId"), ChampionLocked = true })
                // Only a bot goes by its champion: a player may have the same one.
                .Where(s => s.ChampionId > 0 && !teams.Any(t => s.Puuid.Length > 0 ? t.Puuid == s.Puuid : t.ChampionId == s.ChampionId))
                .ToList();
        }

        /// <summary>"" for a bot, also when the client fills in zeros or a word.</summary>
        private static string AccountOf(string puuid) => puuid.Length >= 30 && puuid.Any(c => c != '0' && c != '-') ? puuid : "";

        private static string BotName(string name) => name.Length > 0 ? name : "Bot";

        /// <summary>Fills in the Riot IDs behind the puuids; asks once per player and connection.</summary>
        private Task NameAsync(List<PlayerSlot> slots)
        {
            return Task.WhenAll(slots.Where(s => s.Puuid.Length > 0).Select(async slot =>
            {
                Person person;
                bool known;
                lock (sync) known = riotIds.TryGetValue(slot.Puuid, out person);
                if (!known)
                {
                    try
                    {
                        var found = await league.Get("/lol-summoner/v2/summoners/puuid/" + Uri.EscapeDataString(slot.Puuid)).ConfigureAwait(false) as JsonObject;
                        person = new Person { Puuid = slot.Puuid, GameName = found.Text("gameName"), TagLine = found.Text("tagLine") };
                        if (person.GameName.Length > 0) lock (sync) riotIds[slot.Puuid] = person;
                    }
                    catch { return; }   // the lookup itself finds the name later, too
                }
                slot.GameName = person.GameName ?? "";
                slot.TagLine = person.TagLine ?? "";
            }));
        }

        // ---------- Putting it together ----------

        private void Publish()
        {
            var lookUp = new List<PlayerSlot>();
            var champions = new List<long>();
            CancellationToken token;
            lock (sync)
            {
                foreach (var player in players.Values) player.Used = false;
                var next = Compose();
                foreach (var card in next.Allies.Concat(next.Enemies))
                {
                    string id = IdOf(card.Slot);
                    // A bot has a name but neither tag nor account.
                    if (id.Length == 0 || card.Slot.Puuid.Length == 0 && card.Slot.TagLine.Length == 0) continue;

                    if (!players.TryGetValue(id, out var player)) players[id] = player = new Tracked { Stale = true };
                    player.Used = true;
                    card.Profile = player.Profile;
                    if (card.Slot.GameName.Length == 0 && player.Profile != null)
                    {
                        card.Slot.GameName = player.Profile.GameName;
                        card.Slot.TagLine = player.Profile.TagLine;
                    }
                    if (!player.Stale) continue;
                    player.Stale = false;
                    lookUp.Add(card.Slot);
                }
                AddMetas(next, champions);
                current = next;
                token = stageCts.Token;
            }

            foreach (var slot in lookUp) Task.Run(() => LookUpAsync(slot, token));
            foreach (long champion in champions) Task.Run(() => LoadMetaAsync(champion));
            Changed?.Invoke();
        }

        // Call under the lock, like everything below that returns cards.
        private LiveSnapshot Compose()
        {
            var next = new LiveSnapshot { Stage = stage, Id = stage + ":" + stageNumber };
            if (stage == LiveStage.Offline) return next;

            if (stage == LiveStage.Game && teamOne != null)
            {
                next.Id += ":teams";
                // Decided each time: who you are can become known after the teams.
                bool second = IsMyTeam(teamTwo, teamOne);
                var mine = new List<PlayerSlot>(second ? teamTwo : teamOne);
                var theirs = new List<PlayerSlot>(second ? teamOne : teamTwo);
                if (hiddenInGame.Count > 0) PlaceHidden(ref mine, ref theirs);
                AddGameTeam(next.Allies, mine, false);
                AddGameTeam(next.Enemies, theirs, true);
                if (arena) next.Mates = next.Allies.Concat(next.Enemies).Where(c => c.Slot.IsLocalPlayer || lobbyIds.Contains(c.Slot.Puuid)).ToList();
            }
            else if (session != null && (stage == LiveStage.ChampSelect || stage == LiveStage.Game))
            {
                next.Id = "champ select:" + session.Id;
                AddChampSelect(next);
            }
            else if (stage == LiveStage.Lobby && lobby != null)
            {
                for (int i = 0; i < lobby.Count; i++) next.Allies.Add(new LiveCard { Slot = CopyOf(lobby[i], "ally:" + (lobby[i].Puuid.Length > 0 ? lobby[i].Puuid : i.ToString())), Anonymous = lobby[i].Puuid.Length == 0 });
            }
            else if (stage != LiveStage.ChampSelect && self.Puuid?.Length > 0)
            {
                next.Allies.Add(new LiveCard { Slot = SlotOf(self, "ally:" + self.Puuid) });
            }
            return next;
        }

        private bool IsMyTeam(List<PlayerSlot> team, List<PlayerSlot> other)
        {
            if (string.IsNullOrEmpty(self.Puuid) || other.Any(s => s.Puuid == self.Puuid)) return false;
            if (team.Any(s => s.Puuid == self.Puuid)) return true;
            // You are in streamer mode yourself: your team is the one from the champ select.
            int Known(List<PlayerSlot> slots) => slots.Count(s => session != null && session.Allies.Any(c => c.Id != session.LocalCell && c.ChampionId == s.ChampionId) ||
                                                                 chat != null && s.Puuid.Length > 0 && chat.Any(p => p.Puuid == s.Puuid));
            int here = Known(team), there = Known(other);
            if (here != there) return here > there;
            // Nothing to compare with: it is the team someone is missing from.
            return team.Count < other.Count && hiddenInGame.Any(s => s.Puuid == self.Puuid);
        }

        /// <summary>
        /// Puts the players in streamer mode back into their teams. A teammate
        /// gets the name the champ select showed; everyone else stays nameless.
        /// </summary>
        private void PlaceHidden(ref List<PlayerSlot> mine, ref List<PlayerSlot> theirs)
        {
            var allies = mine;
            // More of this pick in the champ select than on the board: it is one of ours.
            bool IsAlly(PlayerSlot slot) => session.Allies.Count(c => c.ChampionId == slot.ChampionId) > allies.Count(s => s.ChampionId == slot.ChampionId);

            var nameless = new List<PlayerSlot>();
            var others = new List<PlayerSlot>();
            foreach (var hidden in hiddenInGame)
            {
                var person = hidden.Puuid.Length == 0 ? default
                    : hidden.Puuid == self.Puuid ? self
                    : chat?.Find(p => p.Puuid == hidden.Puuid) ?? default;
                // The lobby of a custom game has the opponents in it, too.
                if (string.IsNullOrEmpty(person.GameName) && lobbyIds.Contains(hidden.Puuid) && (session == null || IsAlly(hidden)))
                    riotIds.TryGetValue(hidden.Puuid, out person);
                if (!string.IsNullOrEmpty(person.GameName)) mine.Add(InGame(person, hidden.ChampionId));
                else others.Add(hidden);
            }

            // Without a champ select only the sizes tell, and only when one team is short of all of them.
            if (session == null && Math.Abs(mine.Count - theirs.Count) < others.Count) others.Clear();
            bool shorter = mine.Count < theirs.Count;
            foreach (var hidden in others)
            {
                var slot = InGame(default, hidden.ChampionId);
                bool ally = session != null ? IsAlly(slot) : shorter;
                if (!ally) slot.Position = "";      // the role is that of a teammate with the same pick
                (ally ? mine : theirs).Add(slot);
                if (ally) nameless.Add(slot);
            }

            if (nameless.Count == 1 && chat != null)
            {
                var left = chat.Where(p => p.Id != self.Id && !allies.Any(s => s.Puuid.Length > 0 && s.Puuid == p.Puuid ||
                                                                              IdOf(s.GameName, s.TagLine) == IdOf(p.GameName, p.TagLine))).ToList();
                if (left.Count == 1)    // nobody else is left
                {
                    nameless[0].GameName = left[0].GameName;
                    nameless[0].TagLine = left[0].TagLine ?? "";
                    nameless[0].Puuid = left[0].Puuid ?? "";
                }
            }

            mine = WithRole(mine);
            theirs = WithRole(theirs);
        }

        private PlayerSlot InGame(Person person, long champion) => new PlayerSlot
        {
            GameName = person.GameName ?? "", TagLine = person.TagLine ?? "", Puuid = person.Puuid ?? "",
            ChampionId = champion, ChampionLocked = true,
            Position = session?.Allies.Find(c => c.ChampionId == champion)?.Position ?? ""
        };

        /// <summary>The one player without a role has the one that is left.</summary>
        private static List<PlayerSlot> WithRole(List<PlayerSlot> team)
        {
            var open = RoleOrder.Except(team.Select(s => s.Position)).ToList();
            var without = team.Where(s => s.Position.Length == 0).ToList();
            if (team.Count == RoleOrder.Length && open.Count == 1 && without.Count == 1) without[0].Position = open[0];
            return ByRole(team);
        }

        private void AddGameTeam(List<LiveCard> cards, List<PlayerSlot> team, bool enemy)
        {
            for (int i = 0; i < team.Count; i++)
            {
                var slot = CopyOf(team[i], (enemy ? "enemy:" : "ally:") + i);
                slot.Enemy = enemy;
                cards.Add(new LiveCard { Slot = slot, HasPick = true, Anonymous = slot.Puuid.Length == 0 && slot.TagLine.Length == 0 });
            }
        }

        private void AddChampSelect(LiveSnapshot next)
        {
            // The chat room and the session tell who sits where only for the
            // players the client doesn't hide.
            var people = new List<Person>(chat ?? new List<Person>());
            var owners = new Dictionary<long, Person>();
            foreach (var cell in session.Allies)
            {
                var person = cell.Id == session.LocalCell && self.Puuid?.Length > 0 ? self : cell.Person;
                int known = people.FindIndex(p => !string.IsNullOrEmpty(person.Puuid) && p.Puuid == person.Puuid);
                if (known < 0 && !string.IsNullOrEmpty(person.GameName))
                    known = people.FindIndex(p => IdOf(p.GameName, p.TagLine) == IdOf(person.GameName, person.TagLine));
                if (known >= 0) { person = people[known]; people.RemoveAt(known); }
                if (!string.IsNullOrEmpty(person.Id)) owners[cell.Id] = person;
            }
            var hidden = session.Allies.Where(c => !owners.ContainsKey(c.Id)).ToList();
            if (hidden.Count == 1 && people.Count == 1)
            {
                owners[hidden[0].Id] = people[0];     // nobody else is left
                hidden.Clear();
            }

            // The other names each get one of the free columns and keep it.
            var seated = new Dictionary<long, Person>();
            foreach (var cell in hidden)
            {
                if (!seats.TryGetValue(cell.Id, out string id)) continue;
                int i = people.FindIndex(p => p.Id == id);
                if (i < 0) { seats.Remove(cell.Id); continue; }
                seated[cell.Id] = people[i];
                people.RemoveAt(i);
            }
            foreach (long column in columns)
            {
                if (people.Count == 0) break;
                if (seated.ContainsKey(column) || !hidden.Any(c => c.Id == column)) continue;
                seated[column] = people[0];
                seats[column] = people[0].Id;
                people.RemoveAt(0);
            }

            // Without the chat no names will come, so the picks can stay where they are.
            bool namesComing = seated.Count > 0 || league.HasRiotClient && chat?.Count != 0 && !namesSettled;
            foreach (long column in columns)
            {
                var cell = session.Allies.Find(c => c.Id == column);
                if (cell == null) continue;
                bool attributed = owners.TryGetValue(column, out var person);
                if (!attributed) seated.TryGetValue(column, out person);
                bool hasPick = attributed || !namesComing;

                var slot = SlotOf(person, "ally:" + column);
                slot.IsLocalPlayer = column == session.LocalCell;
                if (hasPick)
                {
                    slot.ChampionId = cell.ChampionId;
                    slot.ChampionLocked = cell.Locked;
                    slot.Position = cell.Position;
                }
                else if (cell.ChampionId > 0)
                {
                    next.HiddenPicks.Add(new PlayerSlot { ChampionId = cell.ChampionId, ChampionLocked = cell.Locked, Position = cell.Position });
                }
                bool nameless = !attributed && !seated.ContainsKey(column) && (namesSettled || !namesComing);
                next.Allies.Add(new LiveCard { Slot = slot, HasPick = hasPick, Anonymous = nameless });
            }

            foreach (var cell in session.Enemies.OrderBy(c => c.Id))
            {
                var slot = SlotOf(cell.Person, "enemy:" + cell.Id);
                slot.Enemy = true;
                slot.ChampionId = cell.ChampionId;
                slot.ChampionLocked = cell.Locked;
                slot.Position = cell.Position;
                next.Enemies.Add(new LiveCard { Slot = slot, HasPick = true, Anonymous = string.IsNullOrEmpty(cell.Person.Id) });
            }
        }

        private PlayerSlot SlotOf(Person person, string key) => new PlayerSlot
        {
            GameName = person.GameName ?? "", TagLine = person.TagLine ?? "", Puuid = person.Puuid ?? "", Key = key,
            IsLocalPlayer = !string.IsNullOrEmpty(person.Puuid) && person.Puuid == self.Puuid
        };

        private PlayerSlot CopyOf(PlayerSlot slot, string key) => new PlayerSlot
        {
            GameName = slot.GameName, TagLine = slot.TagLine, Puuid = slot.Puuid, Key = key, Position = slot.Position,
            ChampionId = slot.ChampionId, ChampionLocked = slot.ChampionLocked,
            IsLocalPlayer = slot.Puuid.Length > 0 && slot.Puuid == self.Puuid
        };

        // ---------- Lookups ----------

        private async Task LookUpAsync(PlayerSlot slot, CancellationToken token)
        {
            string id = IdOf(slot);
            Task<string> regionKnown;
            lock (sync) regionKnown = regionTask;
            try
            {
                string where = await regionKnown.ConfigureAwait(false);
                await lookup.LoadAsync(slot, where, settings.UggPlayerStats, profile =>
                {
                    lock (sync)
                    {
                        if (token.IsCancellationRequested || !players.TryGetValue(id, out var player)) return;
                        // A refresh replaces the old result only when it is whole: no card goes back to "loading".
                        if (player.Profile != null && player.Profile.Complete && (!profile.Complete || profile.Tier.Length == 0 && player.Profile.Tier.Length > 0)) return;
                        player.Profile = profile;
                    }
                    Publish();
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Write("live: player lookup failed: " + ex.GetType().Name); }
        }

        /// <summary>Puts champion statistics on the opponents without a name, in their likely roles.</summary>
        private void AddMetas(LiveSnapshot next, List<long> toLoad)
        {
            var cards = next.Enemies.Where(c => c.Anonymous && c.Slot.ChampionId > 0).ToList();
            if (next.Stage != LiveStage.ChampSelect && !next.Id.StartsWith("champ select")) return;

            var ready = new List<(LiveCard Card, Dictionary<string, ChampionMeta> Roles)>();
            foreach (var card in cards)
            {
                long champion = card.Slot.ChampionId;
                if (!metas.TryGetValue(champion, out var entry) || entry.Roles == null && DateTime.UtcNow > entry.RetryUtc)
                {
                    metas[champion] = entry = new MetaEntry { RetryUtc = DateTime.MaxValue };
                    toLoad.Add(champion);
                }
                if (entry.Roles == null) { card.MetaFailed = entry.RetryUtc != DateTime.MaxValue; continue; }
                if (entry.Roles.Count == 0) card.MetaFailed = true;
                else ready.Add((card, entry.Roles));
            }

            var roles = LikelyRoles(ready.ConvertAll(r => r.Roles));
            for (int i = 0; i < ready.Count; i++)
            {
                ready[i].Card.Meta = ready[i].Roles[roles[i]];
                if (ready[i].Card.Slot.Position.Length == 0) ready[i].Card.Slot.Position = roles[i];
            }
        }

        /// <summary>One role each, so that together they are the ones these champions are played in most.</summary>
        private static string[] LikelyRoles(List<Dictionary<string, ChampionMeta>> champions)
        {
            var best = new string[champions.Count];
            var trial = new string[champions.Count];
            double bestScore = double.NegativeInfinity;
            void Try(int index, double score)
            {
                if (score <= bestScore) return;     // it only goes down from here
                if (index == champions.Count)
                {
                    bestScore = score;
                    trial.CopyTo(best, 0);
                    return;
                }
                double games = champions[index].Values.Sum(m => m.Games);
                foreach (var role in champions[index])
                {
                    // Two in the same role is possible (nothing else known), but the last guess.
                    double cost = Array.IndexOf(trial, role.Key, 0, index) >= 0 ? -12 : 0;
                    trial[index] = role.Key;
                    Try(index + 1, score + cost + Math.Log(Math.Max(1, role.Value.Games) / Math.Max(1, games)));
                }
            }
            if (champions.Count <= 5) Try(0, 0);
            else for (int i = 0; i < champions.Count; i++) best[i] = champions[i].OrderByDescending(r => r.Value.Games).First().Key;
            return best;
        }

        private async Task LoadMetaAsync(long champion)
        {
            Dictionary<string, ChampionMeta> roles = null;
            try
            {
                roles = new Dictionary<string, ChampionMeta>();
                foreach (string role in RoleOrder)     // one download, the others come from memory
                {
                    var meta = await UggBuilds.GetMetaAsync(champion, role).ConfigureAwait(false);
                    if (meta != null) roles[role] = meta;
                }
            }
            catch (Exception ex)
            {
                roles = null;
                Log.Write("live: champion statistics failed: " + ex.GetType().Name);
            }
            lock (sync) metas[champion] = new MetaEntry { Roles = roles, RetryUtc = DateTime.UtcNow.AddSeconds(20) };
            Publish();
            if (roles != null) return;
            await Task.Delay(21000).ConfigureAwait(false);
            Publish();     // asks again if it is still needed
        }
    }
}
