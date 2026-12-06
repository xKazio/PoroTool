using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>
    /// Most-played rune page per champion and role, read from the same public
    /// stats files u.gg's own champion pages load (Ranked Solo/Duo, all
    /// regions, Emerald+; falls back to all ranks when a role is too rare).
    /// </summary>
    static class UggRunes
    {
        public sealed class RunePage
        {
            public long PrimaryStyleId;
            public long SubStyleId;
            /// <summary>The six rune ids, in no particular order (u.gg sorts them numerically).</summary>
            public List<long> Perks = new List<long>();
            /// <summary>Stat shards: offense, flex, defense.</summary>
            public List<long> Shards = new List<long>();
            public long Matches;
            public string Patch;
            public string Role;
        }

        private const string PatchesUrl = "https://static.bigbrain.gg/assets/lol/riot_patch_update/prod/ugg/patches.json";
        private const string OverviewUrl = "https://stats2.u.gg/lol/1.5/overview/{0}/ranked_solo_5x5/{1}/1.5.0.json";
        private const string WorldRegion = "12";
        private const string EmeraldPlus = "17";
        private const string AllRanks = "8";
        private const long MinMatches = 100;

        private static readonly HttpClient http = CreateClient();
        private static readonly Dictionary<long, JsonObject> overviewByChampion = new Dictionary<long, JsonObject>();
        private static List<string> patches;
        private static string overviewPatch;

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) PoroTool");
            return client;
        }

        /// <summary>u.gg role ids.</summary>
        public static string UggRoleOf(string position)
        {
            switch ((position ?? "").ToUpperInvariant())
            {
                case "JUNGLE": return "1";
                case "UTILITY": case "SUPPORT": return "2";
                case "BOTTOM": case "ADC": return "3";
                case "TOP": return "4";
                case "MIDDLE": case "MID": return "5";
                default: return null;
            }
        }

        public static string RoleLabel(string uggRole)
        {
            switch (uggRole)
            {
                case "1": return "Jungle";
                case "2": return "Support";
                case "3": return "Bot";
                case "4": return "Top";
                case "5": return "Mid";
                default: return "?";
            }
        }

        /// <summary>
        /// Rune page for the champion in the given role (LCU position name).
        /// An unknown role (blind pick, fill) takes the champion's most played
        /// role. Returns null when u.gg has nothing usable.
        /// </summary>
        public static async Task<RunePage> GetAsync(long championId, string position)
        {
            var overview = await GetOverviewAsync(championId).ConfigureAwait(false);
            if (overview == null || !(overview.TryGetValue(WorldRegion, out var rv) && rv is JsonObject region)) return null;

            string role = UggRoleOf(position) ?? MostPlayedRole(region);
            if (role == null) return null;

            var page = PageOf(region, EmeraldPlus, role);
            if (page == null || page.Matches < MinMatches)
            {
                var all = PageOf(region, AllRanks, role);
                if (all != null && (page == null || all.Matches > page.Matches)) page = all;
            }
            if (page == null) return null;

            page.Patch = overviewPatch;
            page.Role = role;
            return page;
        }

        private static string MostPlayedRole(JsonObject region)
        {
            if (!(region.TryGetValue(EmeraldPlus, out var kv) && kv is JsonObject rank)) return null;
            string best = null;
            long bestMatches = -1;
            foreach (var entry in rank)
            {
                long matches = MatchesOf(entry.Value);
                if (matches > bestMatches) { bestMatches = matches; best = entry.Key; }
            }
            return best;
        }

        private static long MatchesOf(object roleValue)
        {
            try
            {
                var stats = (JsonArray)((JsonArray)roleValue)[0];
                return Convert.ToInt64(((JsonArray)stats[0])[0]);
            }
            catch { return 0; }
        }

        /// <summary>
        /// One role's entry: [0] = [matches, wins, primaryStyle, subStyle, [6 perk ids]],
        /// [8] = [matches, wins, ["shard", "shard", "shard"]].
        /// </summary>
        private static RunePage PageOf(JsonObject region, string rankKey, string role)
        {
            try
            {
                if (!(region.TryGetValue(rankKey, out var kv) && kv is JsonObject rank)) return null;
                if (!(rank.TryGetValue(role, out var roleValue))) return null;

                var stats = (JsonArray)((JsonArray)roleValue)[0];
                var perks = (JsonArray)stats[0];
                var shards = (JsonArray)((JsonArray)stats[8])[2];

                var page = new RunePage
                {
                    Matches = Convert.ToInt64(perks[0]),
                    PrimaryStyleId = Convert.ToInt64(perks[2]),
                    SubStyleId = Convert.ToInt64(perks[3]),
                };
                page.Perks = ((JsonArray)perks[4]).Select(Convert.ToInt64).ToList();
                page.Shards = shards.Select(Convert.ToInt64).ToList();
                if (page.PrimaryStyleId <= 0 || page.SubStyleId <= 0 || page.Perks.Count != 6 || page.Shards.Count != 3) return null;
                return page;
            }
            catch
            {
                return null;
            }
        }

        private static async Task<JsonObject> GetOverviewAsync(long championId)
        {
            lock (overviewByChampion)
                if (overviewByChampion.TryGetValue(championId, out var cached)) return cached;

            if (patches == null)
            {
                var json = await http.GetStringAsync(PatchesUrl).ConfigureAwait(false);
                patches = ((JsonArray)SimpleJson.DeserializeObject(json)).Select(p => p as string).Where(p => !string.IsNullOrEmpty(p)).ToList();
            }

            // Newest patch first; right after a patch day the newest file can be
            // missing or nearly empty, so step back until one has data.
            foreach (string patch in patches.Take(3))
            {
                try
                {
                    var response = await http.GetAsync(string.Format(OverviewUrl, patch, championId)).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) continue;
                    var overview = SimpleJson.DeserializeObject(await response.Content.ReadAsStringAsync().ConfigureAwait(false)) as JsonObject;
                    if (overview == null || !(overview.TryGetValue(WorldRegion, out var rv) && rv is JsonObject region) ||
                        MostPlayedRole(region) == null)
                        continue;

                    overviewPatch = patch.Replace('_', '.');
                    lock (overviewByChampion) overviewByChampion[championId] = overview;
                    return overview;
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) { }
            }
            return null;
        }
    }
}
