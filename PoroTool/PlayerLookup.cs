using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>
    /// Finds a player's rank, recent games and champion record: from the
    /// League client where it knows (always current), the rest from u.gg.
    /// </summary>
    sealed class PlayerLookup
    {
        /// <summary>Shorter games were remade and count for nothing.</summary>
        public const int RemakeSeconds = 270;
        private const int MaxGames = 20;
        private const int SoloQueueId = 420;

        private static readonly TimeSpan KeepWhole = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(8);
        // What the client couldn't answer is asked again after these waits, u.gg only once.
        private static readonly int[] ClientRetriesMs = { 5000, 20000, 25000 };
        private const int UggRetryMs = 19000;

        // Shared by all instances, so every view profits from what one loaded.
        private static readonly Dictionary<string, Lookup> lookups = new Dictionary<string, Lookup>(StringComparer.Ordinal);
        // Match histories are big and the client fetches them from Riot's servers.
        private static readonly SemaphoreSlim historyGate = new SemaphoreSlim(4);

        private readonly LeagueConnection league;

        public PlayerLookup(LeagueConnection league)
        {
            this.league = league;
        }

        /// <summary>
        /// Loads a player, calling update with a fresh copy each time more is
        /// known (on any thread). Complete is set once every source had its
        /// turn; what failed is tried again after that, so better copies can
        /// follow until the task ends. Never throws except for cancellation.
        /// Results are cached for a few minutes.
        /// region is the client's web region ("EUNE", "euw", ...); allowUgg
        /// false keeps the lookup on this computer.
        /// </summary>
        public async Task LoadAsync(PlayerSlot player, string region, bool allowUgg, Action<PlayerProfile> update, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            var lookup = FindOrStart(player, region, allowUgg);
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            PlayerProfile told = null;
            try
            {
                using (token.Register(() => cancelled.TrySetResult(true)))
                {
                    // Each caller follows the shared lookup at its own pace: calls
                    // to update never overlap and never come after a cancellation.
                    while (true)
                    {
                        var (profile, next, finished) = lookup.Current();
                        token.ThrowIfCancellationRequested();
                        if (profile != told)
                        {
                            told = profile;
                            // A caller whose window is closing must not break the lookup.
                            try { update(profile.Copy()); }
                            catch (Exception ex) { Log.Write("Player lookup: showing the result failed: " + ex.GetType().Name); }
                        }
                        if (finished) return;
                        await Task.WhenAny(next, cancelled.Task).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                lock (lookups) lookup.Followers--;
            }
        }

        /// <summary>The caller is counted as a follower of the lookup it gets.</summary>
        private Lookup FindOrStart(PlayerSlot player, string region, bool allowUgg)
        {
            string uggRegion = allowUgg ? MultiSearch.UggRegion(region) : null;

            // The client reports losses only for the local player, so that one is kept apart.
            string scope = (uggRegion ?? "-") + (player.IsLocalPlayer ? "|me|" : "|") + (allowUgg ? "u|" : "c|");
            string byPuuid = string.IsNullOrEmpty(player.Puuid) ? null : scope + "p:" + player.Puuid;
            string byName = string.IsNullOrEmpty(player.GameName) || string.IsNullOrEmpty(player.TagLine) ? null
                : scope + "n:" + (player.GameName + "#" + player.TagLine).ToUpperInvariant();

            lock (lookups)
            {
                var now = DateTime.UtcNow;
                foreach (var old in lookups.Where(l => l.Value.Expires <= now).Select(l => l.Key).ToList()) lookups.Remove(old);

                if ((byPuuid != null && lookups.TryGetValue(byPuuid, out var lookup)) ||
                    (byName != null && lookups.TryGetValue(byName, out lookup)))
                {
                    lookup.Followers++;
                    return lookup;
                }

                lookup = new Lookup(league, player, uggRegion) { Followers = 1 };
                if (byPuuid != null) lookups[byPuuid] = lookup;
                if (byName != null) lookups[byName] = lookup;
                Task.Run(lookup.RunAsync);
                return lookup;
            }
        }

        /// <summary>Master and up have no divisions; the client says "NA" there, u.gg "I".</summary>
        internal static string DivisionOf(string tier, string division)
        {
            if (tier == "MASTER" || tier == "GRANDMASTER" || tier == "CHALLENGER") return "";
            division = (division ?? "").ToUpperInvariant();
            return division == "I" || division == "II" || division == "III" || division == "IV" ? division : "";
        }

        internal static List<ChampionRecord> MostPlayedFirst(IEnumerable<ChampionRecord> records) =>
            records.OrderByDescending(r => r.Games).ThenByDescending(r => r.Wins).ToList();

        /// <summary>
        /// One player being looked up, shared by everyone who asks for them. It
        /// asks everyone once even when nobody waits any more (every step has a
        /// timeout), so coming back to a view finds the result ready. Only what
        /// failed is asked again, and only while somebody still follows.
        /// </summary>
        private sealed class Lookup
        {
            private sealed class ClientRank
            {
                public string Tier = "", Division = "";
                public int LeaguePoints, Wins = -1, Losses = -1;
            }

            private readonly LeagueConnection league;
            private readonly string uggRegion;      // null: leave u.gg alone
            private readonly bool isLocalPlayer;

            private readonly object sync = new object();
            private string gameName, tagLine, puuid;
            private ClientRank rank;
            private bool rankSettled, uggSettled, complete, finished;
            private List<GameSummary> clientGames;
            private UggPlayers.Result ugg;

            private PlayerProfile current;
            private TaskCompletionSource<bool> changed = NewSignal();
            private long expiresTicks = DateTime.MaxValue.Ticks;   // while it runs

            /// <summary>Who still wants to hear more. Guarded by the lock on lookups.</summary>
            public int Followers;

            public DateTime Expires => new DateTime(Interlocked.Read(ref expiresTicks), DateTimeKind.Utc);

            public Lookup(LeagueConnection league, PlayerSlot player, string uggRegion)
            {
                this.league = league;
                this.uggRegion = uggRegion;
                isLocalPlayer = player.IsLocalPlayer;
                gameName = player.GameName ?? "";
                tagLine = player.TagLine ?? "";
                puuid = player.Puuid ?? "";
                uggSettled = uggRegion == null;
            }

            private static TaskCompletionSource<bool> NewSignal() =>
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>What is known so far (null: nothing yet), a task that ends when there is more, and whether nothing more will come.</summary>
            public (PlayerProfile Profile, Task Next, bool Finished) Current()
            {
                lock (sync) return (current, changed.Task, finished);
            }

            // Call these two under the lock.
            private bool ClientMissing => rank == null || clientGames == null;
            private bool UggMissing => gameName.Length == 0 || tagLine.Length == 0 || uggRegion != null && (ugg == null || !ugg.Whole);

            public async Task RunAsync()
            {
                await Task.WhenAll(FromClientAsync(), FromUggAsync()).ConfigureAwait(false);

                Interlocked.Exchange(ref expiresTicks, (DateTime.UtcNow + KeepWhole).Ticks);
                bool whole;
                lock (sync)
                {
                    complete = true;
                    finished = whole = !ClientMissing && !UggMissing;
                    Publish();   // still under the lock: nobody may see "finished" without the result
                }
                if (whole) return;

                await Task.WhenAll(RetryClientAsync(), RetryUggAsync()).ConfigureAwait(false);
                TaskCompletionSource<bool> signal;
                lock (sync)
                {
                    finished = true;
                    // Whoever asks next (a new champ select or game) starts over.
                    if (ClientMissing || UggMissing) Interlocked.Exchange(ref expiresTicks, 0);
                    signal = changed;
                }
                signal.TrySetResult(true);
            }

            private async Task RetryClientAsync()
            {
                foreach (int wait in ClientRetriesMs)
                {
                    lock (sync) if (!ClientMissing) return;
                    await Task.Delay(wait).ConfigureAwait(false);
                    if (!StillFollowed()) return;
                    await FromClientAsync().ConfigureAwait(false);
                }
            }

            private async Task RetryUggAsync()
            {
                lock (sync) if (!UggMissing) return;
                var wait = TimeSpan.FromMilliseconds(UggRetryMs);
                while (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait + TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                    if (!StillFollowed()) return;
                    wait = uggRegion == null ? TimeSpan.Zero : UggPlayers.PauseLeft;
                }
                await FromUggAsync().ConfigureAwait(false);
            }

            /// <summary>When nobody does, the lookup is dropped as well: the next caller must not get one that has given up.</summary>
            private bool StillFollowed()
            {
                lock (lookups)
                {
                    if (Followers > 0) return true;
                    Interlocked.Exchange(ref expiresTicks, 0);
                    return false;
                }
            }

            // ---------- League client ----------

            private async Task FromClientAsync()
            {
                if (puuid.Length == 0 && gameName.Length > 0 && tagLine.Length > 0)
                {
                    string found = await Quietly(FindPuuidAsync).ConfigureAwait(false);
                    lock (sync) puuid = found ?? "";
                }
                if (puuid.Length == 0)
                {
                    lock (sync) { if (rankSettled) return; rankSettled = true; }
                    Publish();   // u.gg may have answered already and waited for this
                    return;
                }
                bool needRank, needGames;
                lock (sync) { needRank = rank == null; needGames = clientGames == null; }
                await Task.WhenAll(needRank ? LoadRankAsync() : Task.CompletedTask, needGames ? LoadGamesAsync() : Task.CompletedTask).ConfigureAwait(false);
            }

            private async Task LoadRankAsync()
            {
                var loaded = await Quietly(async () =>
                    ReadRank(await Within(league.Get("/lol-ranked/v1/ranked-stats/" + Uri.EscapeDataString(puuid))).ConfigureAwait(false) as JsonObject)).ConfigureAwait(false);
                lock (sync)
                {
                    if (complete && loaded == null) return;   // a retry without news
                    rank = loaded;
                    rankSettled = true;
                }
                Publish();
            }

            private async Task LoadGamesAsync()
            {
                List<GameSummary> loaded;
                await historyGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    loaded = await Quietly(async () => ReadGames(await Within(league.Get(
                        "/lol-match-history/v1/products/lol/" + Uri.EscapeDataString(puuid) + "/matches?begIndex=0&endIndex=" + (MaxGames - 1))).ConfigureAwait(false) as JsonObject)).ConfigureAwait(false);
                }
                finally
                {
                    historyGate.Release();
                }
                lock (sync)
                {
                    if (complete && loaded == null) return;
                    clientGames = loaded;
                }
                Publish();
            }

            private async Task<string> FindPuuidAsync()
            {
                string name = Uri.EscapeDataString(gameName), tag = Uri.EscapeDataString(tagLine);
                var answer = await Within(league.Get("/lol-summoner/v1/alias/lookup?gameName=" + name + "&tagLine=" + tag)).ConfigureAwait(false) as JsonObject;
                string found = answer.Text("puuid");
                if (found.Length > 0) return found;

                // Older clients only know the list form.
                string body = SimpleJson.SerializeObject(new JsonArray { new JsonObject { ["gameName"] = gameName, ["tagLine"] = tagLine } });
                var (status, content) = await Within(league.Request("POST", "/lol-summoner/v1/summoners/aliases", body)).ConfigureAwait(false);
                return status == 200 && SimpleJson.DeserializeObject(content) is JsonArray list && list.Count > 0 ? (list[0] as JsonObject).Text("puuid") : "";
            }

            private async Task<JsonObject> FindRiotIdAsync() =>
                await Within(league.Get("/lol-summoner/v2/summoners/puuid/" + Uri.EscapeDataString(puuid))).ConfigureAwait(false) as JsonObject;

            private ClientRank ReadRank(JsonObject stats)
            {
                var solo = stats.Object("queueMap").Object("RANKED_SOLO_5x5")
                    ?? stats.Array("queues")?.OfType<JsonObject>().FirstOrDefault(q => q.Text("queueType") == "RANKED_SOLO_5x5");
                if (solo == null) return null;

                string tier = solo.Text("tier").ToUpperInvariant();
                bool unranked = tier.Length == 0 || tier == "NONE" || tier == "UNRANKED";
                var result = new ClientRank { Tier = unranked ? "UNRANKED" : tier };
                if (!unranked)
                {
                    result.Division = DivisionOf(tier, solo.Text("division"));
                    result.LeaguePoints = solo.Int("leaguePoints");
                }

                // Other players' losses come as 0, so a record without losses
                // is only believed for the local player.
                int wins = solo.Int("wins"), losses = solo.Int("losses");
                if (isLocalPlayer || losses > 0)
                {
                    result.Wins = wins;
                    result.Losses = losses;
                }
                else if (wins > 0)
                {
                    result.Wins = wins;
                }
                return result;
            }

            private List<GameSummary> ReadGames(JsonObject history)
            {
                var list = history.Object("games").Array("games");
                if (list == null) return null;

                var games = new List<GameSummary>();
                foreach (var g in list.OfType<JsonObject>())
                {
                    var me = FindParticipant(g);
                    var stats = me.Object("stats");
                    if (stats == null) continue;

                    int seconds = g.Int("gameDuration");
                    if (stats.Flag("gameEndedInEarlySurrender") || seconds < RemakeSeconds) continue;
                    if (g.Text("gameMode") == "TFT" || g.Int("mapId") == 22) continue;

                    var game = new GameSummary
                    {
                        MatchId = g.Number("gameId"),
                        ChampionId = me.Number("championId"),
                        Win = stats.Flag("win"),
                        Kills = stats.Int("kills"),
                        Deaths = stats.Int("deaths"),
                        Assists = stats.Int("assists"),
                        CreatedMs = g.Number("gameCreation"),
                        DurationSec = seconds,
                        QueueId = g.Int("queueId"),
                        Position = g.Int("mapId") == 12 ? "" : PositionOf(me.Object("timeline")),
                    };
                    if (game.ChampionId > 0) games.Add(game);
                }
                return games;
            }

            private JsonObject FindParticipant(JsonObject game)
            {
                var participants = game.Array("participants");
                if (participants == null) return null;
                if (participants.Count == 1) return participants[0] as JsonObject;

                var identity = game.Array("participantIdentities")?.OfType<JsonObject>()
                    .FirstOrDefault(i => string.Equals(i.Object("player").Text("puuid"), puuid, StringComparison.OrdinalIgnoreCase));
                if (identity == null) return null;
                long id = identity.Number("participantId");
                return participants.OfType<JsonObject>().FirstOrDefault(p => p.Number("participantId") == id);
            }

            private static string PositionOf(JsonObject timeline)
            {
                string role = timeline.Text("role").ToUpperInvariant();
                switch (timeline.Text("lane").ToUpperInvariant())
                {
                    case "TOP": return "TOP";
                    case "JUNGLE": return "JUNGLE";
                    case "MID": case "MIDDLE": return "MIDDLE";
                    case "BOT":
                    case "BOTTOM":
                        // "DUO" doesn't say which of the two it was.
                        return role.Contains("SUPPORT") ? "UTILITY" : role == "DUO" ? "" : "BOTTOM";
                    default: return "";
                }
            }

            // ---------- u.gg ----------

            private async Task FromUggAsync()
            {
                if ((gameName.Length == 0 || tagLine.Length == 0) && puuid.Length > 0)
                {
                    var found = await Quietly(FindRiotIdAsync).ConfigureAwait(false);
                    if (found.Text("gameName").Length > 0)
                        lock (sync)
                        {
                            gameName = found.Text("gameName");
                            tagLine = found.Text("tagLine");
                            if (complete) Publish();   // a retry: the card is waiting for the name
                        }
                }
                if (uggRegion == null) return;

                var loaded = gameName.Length > 0 && tagLine.Length > 0
                    ? await Quietly(() => UggPlayers.GetAsync(gameName, tagLine, uggRegion)).ConfigureAwait(false)
                    : null;
                lock (sync)
                {
                    // A retry only counts when it is better than what is there.
                    if (complete && (loaded == null || !loaded.Whole && ugg != null)) return;
                    ugg = loaded;
                    uggSettled = true;
                }
                Publish();
            }

            // ---------- Putting it together ----------

            private void Publish()
            {
                TaskCompletionSource<bool> signal;
                lock (sync)
                {
                    current = Merge();
                    current.Complete = complete;
                    signal = changed;
                    changed = NewSignal();
                }
                signal.TrySetResult(true);
            }

            private PlayerProfile Merge()
            {
                var profile = new PlayerProfile { GameName = gameName, TagLine = tagLine, Puuid = puuid };

                if (rank != null)
                {
                    profile.Tier = rank.Tier;
                    profile.Division = rank.Division;
                    profile.LeaguePoints = rank.LeaguePoints;
                    profile.Wins = rank.Wins;
                    profile.Losses = rank.Losses;
                }
                else if (rankSettled && ugg != null)
                {
                    // Only once the client has had its say: an old rank must
                    // not flash up and then change.
                    profile.Tier = ugg.Tier;
                    profile.Division = ugg.Division;
                    profile.LeaguePoints = ugg.LeaguePoints;
                }
                // Wins and losses always come as a pair from one source. After a
                // season reset u.gg can still have the old ones: not when the
                // client knows of no rank, or of fewer wins, this season.
                bool outdated = rank != null && ugg != null && (rank.Tier == "UNRANKED" || ugg.FromPreviousSeason && rank.Wins < ugg.Wins);
                if (rankSettled && profile.Losses < 0 && ugg != null && ugg.Losses >= 0 && !outdated)
                {
                    profile.Wins = ugg.Wins;
                    profile.Losses = ugg.Losses;
                }

                profile.Recent = MergeGames();
                profile.GamesFailed = clientGames == null && profile.Recent.Count == 0;
                if (ugg?.Champions?.Count > 0) profile.Champions = ugg.Champions;
                else if (uggSettled) profile.Champions = CountChampions(profile.Recent);
                return profile;
            }

            /// <summary>The client's games, filled up with those only u.gg knows; newest first.</summary>
            private List<GameSummary> MergeGames()
            {
                var games = new Dictionary<long, GameSummary>();
                foreach (var game in clientGames ?? new List<GameSummary>()) games[game.MatchId] = game;
                foreach (var game in ugg?.Games ?? new List<GameSummary>())
                {
                    // u.gg knows the role better than the client's lane guess.
                    if (!games.TryGetValue(game.MatchId, out var known)) games[game.MatchId] = game;
                    else if (game.Position.Length > 0 && game.Position != known.Position) games[game.MatchId] = WithPosition(known, game.Position);
                }
                return games.Values.OrderByDescending(g => g.CreatedMs).Take(MaxGames).ToList();
            }

            // A copy: the original may be on screen already.
            private static GameSummary WithPosition(GameSummary game, string position) => new GameSummary
            {
                MatchId = game.MatchId,
                ChampionId = game.ChampionId,
                Win = game.Win,
                Kills = game.Kills,
                Deaths = game.Deaths,
                Assists = game.Assists,
                CreatedMs = game.CreatedMs,
                DurationSec = game.DurationSec,
                QueueId = game.QueueId,
                Position = position,
            };

            /// <summary>Without u.gg's season totals: the ranked games at hand.</summary>
            private static List<ChampionRecord> CountChampions(List<GameSummary> games) =>
                MostPlayedFirst(games.Where(g => g.QueueId == SoloQueueId).GroupBy(g => g.ChampionId).Select(g => new ChampionRecord
                {
                    ChampionId = g.Key,
                    Games = g.Count(),
                    Wins = g.Count(x => x.Win),
                    Kills = g.Sum(x => x.Kills),
                    Deaths = g.Sum(x => x.Deaths),
                    Assists = g.Sum(x => x.Assists),
                }));

            // ---------- Helpers ----------

            /// <summary>The result, or null when anything at all went wrong: the rest of the card still gets filled.</summary>
            private static async Task<T> Quietly<T>(Func<Task<T>> load) where T : class
            {
                try { return await load().ConfigureAwait(false); }
                catch { return null; }
            }

            /// <summary>Gives up on a client that doesn't answer; its late answer is dropped.</summary>
            private static async Task<T> Within<T>(Task<T> request)
            {
                using (var stop = new CancellationTokenSource())
                {
                    if (await Task.WhenAny(request, Task.Delay(ClientTimeout, stop.Token)).ConfigureAwait(false) != request)
                    {
                        _ = request.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        throw new TimeoutException();
                    }
                    stop.Cancel();
                    return await request.ConfigureAwait(false);
                }
            }
        }
    }
}
