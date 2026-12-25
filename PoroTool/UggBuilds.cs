using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>
    /// Builds and champion win rates from the public stats files u.gg's own
    /// champion pages load (Ranked Solo/Duo, all regions, Emerald+; all ranks
    /// when a role is too rare there). A file is half a megabyte of numbers
    /// for every region and rank: it is boiled down to the few models below
    /// right after the download, on a worker thread, and only those are kept.
    /// Results are shared between callers, so treat them as read-only.
    /// </summary>
    static class UggBuilds
    {
        private const string PatchesUrl = "https://static.bigbrain.gg/assets/lol/riot_patch_update/prod/ugg/patches.json";
        private const string OverviewUrl = "https://stats2.u.gg/lol/1.5/overview/{0}/ranked_solo_5x5/{1}/1.5.0.json";
        private const string RankingsUrl = "https://stats2.u.gg/lol/1.5/rankings/{0}/ranked_solo_5x5/{1}/1.5.0.json";
        private const string WorldRegion = "12";
        private const string EmeraldPlus = "17";
        private const string AllRanks = "8";
        private const long MinMatches = 100;
        private const int MaxPatchesBack = 3;
        /// <summary>Emerald+ games in the main role from which a patch file counts as filled up.</summary>
        private const long EnoughGames = 500;
        /// <summary>A role counts as played from this share of the champion's games.</summary>
        private const double RealRoleShare = 0.03;
        private const int WorstMatchups = 5;

        private static readonly HttpClient http = CreateClient();
        private static readonly SharedCache<List<string>> patches = new SharedCache<List<string>>();
        private static readonly SharedCache<List<ChampionBuild>> builds = new SharedCache<List<ChampionBuild>>();
        private static readonly SharedCache<List<ChampionMeta>> metas = new SharedCache<List<ChampionMeta>>();

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) PoroTool");
            // An idle connection holds on to its last response (over half a
            // megabyte each), so let go of them soon after a champ select.
            ServicePointManager.FindServicePoint(new Uri(OverviewUrl)).MaxIdleTime = 10000;
            return client;
        }

        /// <summary>
        /// The most played build in the given role (LCU position name); an
        /// unknown role takes the champion's most played one. Null when u.gg
        /// has nothing usable; throws when it can't be reached.
        /// </summary>
        public static async Task<ChampionBuild> GetAsync(long championId, string position)
        {
            var roles = await builds.GetAsync(championId, () => DownloadAsync(OverviewUrl, championId, ReduceOverview, b => b.Position)).ConfigureAwait(false);
            string wanted = UggRunes.PositionOf(UggRunes.UggRoleOf(position));
            return wanted == null ? roles?.FirstOrDefault() : roles?.FirstOrDefault(b => b.Position == wanted);
        }

        /// <summary>Win rate, pick rate and worst matchups; same rules as GetAsync.</summary>
        public static async Task<ChampionMeta> GetMetaAsync(long championId, string position)
        {
            var roles = await metas.GetAsync(championId, () => DownloadAsync(RankingsUrl, championId, ReduceRankings, m => m.Position)).ConfigureAwait(false);
            string wanted = UggRunes.PositionOf(UggRunes.UggRoleOf(position));
            return wanted == null ? roles?.FirstOrDefault() : roles?.FirstOrDefault(m => m.Position == wanted);
        }

        // ---- download ---------------------------------------------------------------

        /// <summary>Patch names as used in the urls ("16_24"), newest first. Throws when they can't be loaded.</summary>
        internal static Task<List<string>> GetPatchesAsync()
        {
            return patches.GetAsync(0, async () =>
            {
                using (var response = await SendAsync(PatchesUrl).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    var json = (JsonArray)SimpleJson.DeserializeObject(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                    return json.OfType<string>().Where(p => p.Length > 0).Take(MaxPatchesBack).ToList();
                }
            });
        }

        private static async Task<HttpResponseMessage> SendAsync(string url)
        {
            try
            {
                return await http.GetAsync(url).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // That is how HttpClient reports its timeout; callers would
                // take it for a view that was closed and stay silent.
                throw new HttpRequestException("u.gg took too long to answer.");
            }
        }

        /// <param name="reduce">Gives one entry per role, most played first, and that role's Emerald+ games.</param>
        private static async Task<List<T>> DownloadAsync<T>(string urlFormat, long championId,
            Func<byte[], long, string, (List<T> Roles, long Games)> reduce, Func<T, string> positionOf)
        {
            // Newest patch first; right after a patch day the newest file can be
            // missing or nearly empty, so step back until one has data. A thin
            // one is compared with the next: rare champions never have more.
            (List<T> Roles, long Games) thin = default;
            HttpStatusCode? failure = null;
            foreach (string patch in await GetPatchesAsync().ConfigureAwait(false))
            {
                using (var response = await SendAsync(string.Format(urlFormat, patch, championId)).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        // 403 is how the file host says "no such file".
                        if (response.StatusCode != HttpStatusCode.Forbidden && response.StatusCode != HttpStatusCode.NotFound)
                            failure = response.StatusCode;
                        continue;
                    }

                    var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    var found = reduce(bytes, championId, patch.Replace('_', '.'));
                    if (found.Roles == null) continue;
                    if (thin.Roles == null)
                    {
                        if (found.Games >= EnoughGames) return found.Roles;
                        thin = found;
                        continue;
                    }
                    if (found.Games > thin.Games) return found.Roles;
                    // Roles nobody has played yet on the new patch come from the old one.
                    var known = new HashSet<string>(thin.Roles.Select(positionOf));
                    return thin.Roles.Concat(found.Roles.Where(role => !known.Contains(positionOf(role)))).ToList();
                }
            }
            if (thin.Roles != null) return thin.Roles;
            if (failure != null) throw new HttpRequestException("u.gg answered HTTP " + (int)failure + ".");
            return null;
        }

        // ---- overview: runes, spells, items, skills -----------------------------------

        /// <summary>One build per role, most played role first; null without any Emerald+ data.</summary>
        private static (List<ChampionBuild> Roles, long Games) ReduceOverview(byte[] json, long championId, string patch)
        {
            var emerald = RankOf(json, EmeraldPlus);
            var all = RankOf(json, AllRanks);

            var gamesOf = new Dictionary<string, long>();
            if (emerald != null)
                foreach (string role in emerald.Keys)
                    if (UggRunes.PositionOf(role) != null && BuildOf(emerald, role) is ChampionBuild build && build.Games > 0)
                        gamesOf[role] = build.Games;
            if (gamesOf.Count == 0) return default;

            var byGames = gamesOf.OrderByDescending(r => r.Value).Select(r => r.Key).ToList();
            double total = gamesOf.Values.Sum();
            var played = byGames.Where(r => gamesOf[r] >= total * RealRoleShare).Select(UggRunes.PositionOf).ToList();

            var result = new List<ChampionBuild>();
            foreach (string role in byGames)
            {
                var build = BuildOf(emerald, role);
                // Too few games on the rune page and the rest is noise as well:
                // take the whole build from all ranks then, so it fits together.
                long matches = build.Runes?.Matches ?? 0;
                if (matches < MinMatches && BuildOf(all, role) is ChampionBuild wider && (wider.Runes?.Matches ?? 0) > matches)
                    build = wider;

                build.ChampionId = championId;
                build.Position = UggRunes.PositionOf(role);
                build.Positions = played;
                build.Patch = patch;
                if (build.Runes != null)
                {
                    build.Runes.Patch = patch;
                    build.Runes.Role = role;
                }
                result.Add(build);
            }
            return (result, gamesOf[byGames[0]]);
        }

        /// <summary>
        /// One role's entry: [stats, updated]. In stats, with [m, w] = matches, wins:
        /// [0] runes [m, w, primaryStyle, subStyle, [6 perk ids]], [1] spells [m, w, [ids]],
        /// [2] starting items and [3] core items, same shape, [4] skills [m, w, [18 letters], "QEW"],
        /// [5] options for the 4th, 5th, 6th item as [id, wins, matches] (wins first here),
        /// [6] totals [wins, matches], [8] shards [m, w, ["id", "id", "id"]].
        /// </summary>
        private static ChampionBuild BuildOf(JsonObject rank, string role)
        {
            var stats = At(rank != null && rank.TryGetValue(role, out var value) ? value : null, 0);
            if (stats == null) return null;

            var skills = At(stats, 4);
            var options = At(stats, 5);
            return new ChampionBuild
            {
                Wins = NumberAt(At(stats, 6), 0),
                Games = NumberAt(At(stats, 6), 1),
                Runes = RunesOf(At(stats, 0), At(stats, 8)),
                RuneWins = NumberAt(At(stats, 0), 1),
                Spells = SetOf(At(stats, 1)),
                Starting = SetOf(At(stats, 2)),
                Core = SetOf(At(stats, 3)),
                Fourth = OptionsOf(At(options, 0)),
                Fifth = OptionsOf(At(options, 1)),
                Sixth = OptionsOf(At(options, 2)),
                SkillOrder = At(skills, 2)?.OfType<string>().ToList() ?? new List<string>(),
                SkillPriority = skills != null && skills.Count > 3 ? skills[3] as string ?? "" : "",
            };
        }

        private static UggRunes.RunePage RunesOf(JsonArray perks, JsonArray shards)
        {
            var page = new UggRunes.RunePage
            {
                Matches = NumberAt(perks, 0),
                PrimaryStyleId = NumberAt(perks, 2),
                SubStyleId = NumberAt(perks, 3),
                Perks = IdsOf(At(perks, 4)),
                Shards = IdsOf(At(shards, 2)),
            };
            return page.PrimaryStyleId > 0 && page.SubStyleId > 0 && page.Perks.Count == 6 && page.Shards.Count == 3 ? page : null;
        }

        private static BuildOption SetOf(JsonArray entry)
        {
            var ids = IdsOf(At(entry, 2));
            return ids.Count == 0 ? null : new BuildOption { Ids = ids, Games = NumberAt(entry, 0), Wins = NumberAt(entry, 1) };
        }

        /// <summary>In u.gg's own order, which is the one its pages show.</summary>
        private static List<BuildOption> OptionsOf(JsonArray entries)
        {
            var list = new List<BuildOption>();
            for (int i = 0; entries != null && i < entries.Count; i++)
            {
                var entry = At(entries, i);
                long id = NumberAt(entry, 0);
                if (id > 0) list.Add(new BuildOption { Ids = { id }, Wins = NumberAt(entry, 1), Games = NumberAt(entry, 2) });
            }
            return list;
        }

        // ---- rankings: win rate, pick rate, matchups ------------------------------------

        /// <summary>
        /// One entry per role, most played first. In the file: [0] wins, [1] matches,
        /// [2] rank in the role of [3], [11] matches of everyone at that rank,
        /// [12] matchups as [opponent, the opponent's wins, matches].
        /// </summary>
        private static (List<ChampionMeta> Roles, long Games) ReduceRankings(byte[] json, long championId, string patch)
        {
            var emerald = RankOf(json, EmeraldPlus);
            var all = RankOf(json, AllRanks);
            if (emerald == null) return default;

            var byGames = emerald.Keys
                .Select(role => (Role: role, Games: NumberAt(At(emerald[role]), 1)))
                .Where(r => r.Games > 0 && UggRunes.PositionOf(r.Role) != null)
                .OrderByDescending(r => r.Games).ToList();

            var result = new List<ChampionMeta>();
            foreach (var (role, games) in byGames)
            {
                var entry = At(emerald[role]);
                if (games < MinMatches && all != null && all.TryGetValue(role, out var value) && NumberAt(At(value), 1) > games)
                    entry = At(value);

                long total = NumberAt(entry, 11);
                var meta = new ChampionMeta
                {
                    ChampionId = championId,
                    Position = UggRunes.PositionOf(role),
                    Wins = NumberAt(entry, 0),
                    Games = NumberAt(entry, 1),
                    Rank = (int)NumberAt(entry, 2),
                    RankOf = (int)NumberAt(entry, 3),
                };
                meta.PickRate = total > 0 ? 100.0 * meta.Games / total : 0;

                var matchups = At(entry, 12);
                for (int i = 0; matchups != null && i < matchups.Count; i++)
                {
                    var matchup = At(matchups, i);
                    long matches = NumberAt(matchup, 2);
                    if (matches >= MinMatches)
                        meta.WorstAgainst.Add(new Matchup { ChampionId = NumberAt(matchup, 0), Games = matches, Wins = matches - NumberAt(matchup, 1) });
                }
                meta.WorstAgainst = meta.WorstAgainst.OrderBy(m => m.WinRate).Take(WorstMatchups).ToList();
                result.Add(meta);
            }
            return result.Count > 0 ? (result, byGames[0].Games) : default;
        }

        // ---- reading the json -------------------------------------------------------

        /// <summary>
        /// The world-wide entry of one rank. Only that piece of the file is
        /// parsed: it holds 16 regions with 16 ranks each, and building objects
        /// for all of them would leave megabytes of garbage per champion.
        /// </summary>
        private static JsonObject RankOf(byte[] json, string rank)
        {
            int start = 0;
            if (!FindValue(json, WorldRegion, ref start) || !FindValue(json, rank, ref start)) return null;
            int end = SkipValue(json, start);
            return SimpleJson.DeserializeObject(Encoding.UTF8.GetString(json, start, end - start)) as JsonObject;
        }

        /// <summary>Moves pos from the start of an object to the start of the value under the key.</summary>
        private static bool FindValue(byte[] json, string key, ref int pos)
        {
            int i = SkipSpace(json, pos);
            if (i >= json.Length || json[i] != '{') return false;
            i = SkipSpace(json, i + 1);
            while (i < json.Length && json[i] == '"')
            {
                int nameStart = i + 1, nameEnd = SkipValue(json, i) - 1;
                i = SkipSpace(json, nameEnd + 1);
                if (i >= json.Length || json[i] != ':') return false;
                i = SkipSpace(json, i + 1);

                bool match = nameEnd - nameStart == key.Length;
                for (int k = 0; match && k < key.Length; k++) match = json[nameStart + k] == key[k];
                if (match) { pos = i; return true; }

                i = SkipSpace(json, SkipValue(json, i));
                if (i < json.Length && json[i] == ',') i = SkipSpace(json, i + 1);
            }
            return false;
        }

        /// <summary>Index just behind the value starting at i.</summary>
        private static int SkipValue(byte[] json, int i)
        {
            int depth = 0;
            for (; i < json.Length; i++)
            {
                switch (json[i])
                {
                    case (byte)'"':
                        for (i++; i < json.Length && json[i] != '"'; i++)
                            if (json[i] == '\\') i++;
                        if (depth == 0) return Math.Min(i + 1, json.Length);
                        break;
                    case (byte)'{': case (byte)'[':
                        depth++;
                        break;
                    case (byte)'}': case (byte)']':
                        if (depth == 0) return i;          // a number, ended by its parent
                        if (--depth == 0) return i + 1;
                        break;
                    case (byte)',':
                        if (depth == 0) return i;
                        break;
                }
            }
            return json.Length;
        }

        private static int SkipSpace(byte[] json, int i)
        {
            while (i < json.Length && json[i] <= ' ') i++;
            return i;
        }

        // The arrays have no field names and shorter ones turn up for rare
        // roles, so everything is read by index with "missing" as an answer.

        private static JsonArray At(object value) => value as JsonArray;

        private static JsonArray At(object array, int index)
        {
            return array is JsonArray a && index < a.Count ? a[index] as JsonArray : null;
        }

        private static long NumberAt(JsonArray array, int index)
        {
            return array != null && index < array.Count ? Number(array[index]) : 0;
        }

        private static List<long> IdsOf(JsonArray array)
        {
            return array == null ? new List<long>() : array.Select(Number).Where(id => id > 0).ToList();
        }

        /// <summary>Numbers come as long, as double ("2625628.0") or, for the shards, as text.</summary>
        private static long Number(object value)
        {
            switch (value)
            {
                case long l: return l;
                case double d: return (long)d;
                case string s: return long.TryParse(s, out long parsed) ? parsed : 0;
                default: return 0;
            }
        }

        // ---- session cache ------------------------------------------------------------

        /// <summary>
        /// Loads each key once on a worker thread and shares the result, also
        /// between callers that ask while it is still loading. Old results are
        /// loaded again, but kept if that fails: yesterday's build beats none.
        /// </summary>
        private sealed class SharedCache<T> where T : class
        {
            private static readonly TimeSpan Lifetime = TimeSpan.FromHours(3);
            /// <summary>For "u.gg has nothing" and for results that could not be renewed.</summary>
            private static readonly TimeSpan ShortLifetime = TimeSpan.FromMinutes(10);

            private sealed class Entry
            {
                public Task<T> Task;
                public DateTime Until;
            }

            private readonly Dictionary<long, Entry> entries = new Dictionary<long, Entry>();

            public Task<T> GetAsync(long key, Func<Task<T>> load)
            {
                lock (entries)
                {
                    T previous = null;
                    if (entries.TryGetValue(key, out var known))
                    {
                        if (!known.Task.IsCompleted) return known.Task;
                        if (known.Task.Status == TaskStatus.RanToCompletion)
                        {
                            if (DateTime.UtcNow < known.Until) return known.Task;
                            previous = known.Task.Result;
                        }
                    }

                    var entry = new Entry();
                    entry.Task = Task.Run(async () =>
                    {
                        T value;
                        var lifetime = Lifetime;
                        try { value = await load().ConfigureAwait(false); }
                        catch when (previous != null)
                        {
                            value = previous;
                            lifetime = ShortLifetime;
                        }
                        entry.Until = DateTime.UtcNow + (value == null ? ShortLifetime : lifetime);
                        return value;
                    });
                    entries[key] = entry;
                    return entry.Task;
                }
            }
        }
    }
}
