using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>
    /// A player's ranked record, recent games and record per champion as u.gg
    /// knows them. The data can be days old: u.gg refreshes a profile only
    /// when somebody opens it. Everything comes from one request per player,
    /// because u.gg turns fast senders away for a while.
    /// </summary>
    static class UggPlayers
    {
        public sealed class Result
        {
            /// <summary>False when u.gg has never heard of the player.</summary>
            public bool Found;
            /// <summary>Same rules as PlayerProfile: "UNRANKED" when there is no Solo/Duo rank, "" when u.gg can't tell.</summary>
            public string Tier = "", Division = "";
            public int LeaguePoints;
            public int Wins = -1, Losses = -1;
            /// <summary>The rank and the record are last season's: this one has none yet.</summary>
            public bool FromPreviousSeason;
            /// <summary>Null when that part of the answer was missing.</summary>
            public List<GameSummary> Games;
            public List<ChampionRecord> Champions;

            /// <summary>Every part of the question got an answer (even if it was "never heard of them").</summary>
            public bool Whole;
        }

        private const string ApiUrl = "https://u.gg/api";
        private const string SoloQueue = "ranked_solo_5x5";
        private const int AllRoles = 7;
        private const int MaxAtOnce = 4;
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

        // The previous season is asked for as well: at the start of a year
        // u.gg still counts the old one.
        private const string Query = @"query player($regionId:String!,$riotUserName:String!,$riotTagLine:String!,$season:Int!,$previous:Int!){
rank:fetchProfileRanks(regionId:$regionId,riotUserName:$riotUserName,riotTagLine:$riotTagLine,seasonId:$season){rankScores{lastUpdatedAt losses lp queueType rank tier wins}}
previousRank:fetchProfileRanks(regionId:$regionId,riotUserName:$riotUserName,riotTagLine:$riotTagLine,seasonId:$previous){rankScores{lastUpdatedAt losses lp queueType rank tier wins}}
champions:fetchPlayerStatistics(queueType:[420],regionId:$regionId,riotUserName:$riotUserName,riotTagLine:$riotTagLine,role:7,seasonId:$season){role basicChampionPerformances{assists championId deaths kills totalMatches wins}}
games:fetchPlayerMatchSummaries(championId:[],page:1,queueType:[],duoRiotUserName:"""",duoRiotTagLine:"""",regionId:$regionId,role:[],seasonIds:[$season,$previous],riotUserName:$riotUserName,riotTagLine:$riotTagLine){matchSummaries{assists championId deaths kills matchCreationTime matchDuration matchId queueType role win}}
}";

        private static readonly HttpClient http = CreateClient();
        private static readonly SemaphoreSlim gate = new SemaphoreSlim(MaxAtOnce);
        private static long pausedUntilTicks;   // UTC

        /// <summary>How long u.gg wants to be left alone; zero or less when it can be asked.</summary>
        public static TimeSpan PauseLeft => TimeSpan.FromTicks(Interlocked.Read(ref pausedUntilTicks) - DateTime.UtcNow.Ticks);

        private static HttpClient CreateClient()
        {
            var client = new HttpClient(new HttpClientHandler
            {
                MaxConnectionsPerServer = MaxAtOnce,   // .NET Framework allows two otherwise
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                UseCookies = false,
            })
            { Timeout = System.Threading.Timeout.InfiniteTimeSpan };   // counted per request, waiting for a turn left out
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) PoroTool");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://u.gg");
            client.DefaultRequestHeaders.ExpectContinue = false;       // saves a round trip per POST
            return client;
        }

        /// <summary>
        /// Looks a player up. regionId is u.gg's own (MultiSearch.UggRegion).
        /// Throws when u.gg can't be reached, is too slow or asked for a break.
        /// </summary>
        public static async Task<Result> GetAsync(string gameName, string tagLine, string regionId)
        {
            int season = DateTime.UtcNow.Year - 2000;
            string body = SimpleJson.SerializeObject(new JsonObject
            {
                ["query"] = Query,
                ["variables"] = new JsonObject
                {
                    ["regionId"] = regionId,
                    ["riotUserName"] = gameName,
                    ["riotTagLine"] = tagLine,
                    ["season"] = season,
                    ["previous"] = season - 1,
                }
            });

            await gate.WaitAsync().ConfigureAwait(false);
            string json;
            try
            {
                if (PauseLeft > TimeSpan.Zero) throw new HttpRequestException("u.gg asked for a break.");

                using (var timeout = new CancellationTokenSource(Timeout))
                using (var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl) { Content = new StringContent(body, Encoding.UTF8, "application/json") })
                using (var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        if (response.StatusCode == (HttpStatusCode)429 || response.StatusCode == HttpStatusCode.Forbidden) Pause(response);
                        throw new HttpRequestException("u.gg answered " + (int)response.StatusCode + ".");
                    }
                    json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Release();
            }
            return Parse(json);
        }

        /// <summary>Too many requests: leave u.gg alone for a while instead of making it worse.</summary>
        private static void Pause(HttpResponseMessage response)
        {
            var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1);
            if (wait < TimeSpan.FromSeconds(30)) wait = TimeSpan.FromSeconds(30);
            if (wait > TimeSpan.FromMinutes(10)) wait = TimeSpan.FromMinutes(10);

            long now = DateTime.UtcNow.Ticks;
            // Requests already on their way fail together; one line is enough.
            if (Interlocked.Exchange(ref pausedUntilTicks, now + wait.Ticks) < now)
                Log.Write("u.gg player lookup: answered " + (int)response.StatusCode + ", pausing for " + (int)wait.TotalSeconds + " s");
        }

        private static Result Parse(string json)
        {
            var root = SimpleJson.DeserializeObject(json) as JsonObject;
            var data = root.Object("data");
            if (data == null || data.Values.All(part => part == null))
            {
                var errors = root.Array("errors");
                if (errors != null && errors.OfType<JsonObject>().Any(e => e.Text("message") == "player_info_not_found")) return new Result { Whole = true };
                throw new HttpRequestException("u.gg gave no player data.");
            }

            var result = new Result
            {
                Found = true,
                Champions = ReadChampions(data.Array("champions")),
                Games = ReadGames(data.Object("games").Array("matchSummaries")),
            };
            var scores = data.Object("rank").Array("rankScores");
            if (scores != null) ReadRank(scores, data.Object("previousRank").Array("rankScores"), result);
            result.Whole = scores != null && result.Champions != null && result.Games != null;
            return result;
        }

        private static void ReadRank(JsonArray current, JsonArray previous, Result result)
        {
            // The old season counts only while its numbers are still being
            // updated; otherwise it is last year's rank, not today's.
            var score = SoloScore(current);
            if (score == null)
            {
                score = SoloScore(previous);
                if (score != null && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - score.Number("lastUpdatedAt") > 45 * 24 * 3600) score = null;
                result.FromPreviousSeason = score != null;
            }
            if (score == null)
            {
                // A profile u.gg knows by name only says nothing about the rank.
                if (result.Games?.Count > 0 || result.Champions?.Count > 0) result.Tier = "UNRANKED";
                return;
            }

            result.Tier = score.Text("tier").ToUpperInvariant();
            result.Division = PlayerLookup.DivisionOf(result.Tier, score.Text("rank"));
            result.LeaguePoints = score.Int("lp");
            result.Wins = score.Int("wins");
            result.Losses = score.Int("losses");
        }

        private static JsonObject SoloScore(JsonArray scores) =>
            scores?.OfType<JsonObject>().FirstOrDefault(s => s.Text("queueType") == SoloQueue && s.Text("tier").Length > 0);

        private static List<ChampionRecord> ReadChampions(JsonArray roles)
        {
            if (roles == null) return null;
            var all = roles.OfType<JsonObject>().FirstOrDefault(r => r.Int("role") == AllRoles);
            var records = new List<ChampionRecord>();
            foreach (var c in (all.Array("basicChampionPerformances") ?? new JsonArray()).OfType<JsonObject>())
            {
                var record = new ChampionRecord
                {
                    ChampionId = c.Number("championId"),
                    Games = c.Int("totalMatches"),
                    Wins = c.Int("wins"),
                    Kills = c.Int("kills"),
                    Deaths = c.Int("deaths"),
                    Assists = c.Int("assists"),
                };
                if (record.ChampionId > 0 && record.Games > 0) records.Add(record);
            }
            return PlayerLookup.MostPlayedFirst(records);
        }

        private static List<GameSummary> ReadGames(JsonArray matches)
        {
            if (matches == null) return null;
            var games = new List<GameSummary>();
            foreach (var m in matches.OfType<JsonObject>())
            {
                var game = new GameSummary
                {
                    MatchId = m.Number("matchId"),
                    ChampionId = m.Number("championId"),
                    Win = m.Flag("win"),
                    Kills = m.Int("kills"),
                    Deaths = m.Int("deaths"),
                    Assists = m.Int("assists"),
                    CreatedMs = m.Number("matchCreationTime"),
                    DurationSec = m.Int("matchDuration"),
                    QueueId = QueueIdOf(m.Text("queueType")),
                    Position = PositionOf(m.Int("role")),
                };
                if (game.ChampionId > 0 && game.DurationSec >= PlayerLookup.RemakeSeconds) games.Add(game);
            }
            return games;
        }

        private static string PositionOf(int role)
        {
            switch (role)
            {
                case 1: return "JUNGLE";
                case 2: return "UTILITY";
                case 3: return "BOTTOM";
                case 4: return "TOP";
                case 5: return "MIDDLE";
                default: return "";
            }
        }

        private static int QueueIdOf(string queue)
        {
            if (int.TryParse(queue, out int id)) return id;
            switch (queue)
            {
                case SoloQueue: return 420;
                case "ranked_flex_sr": return 440;
                case "normal_draft_5x5": return 400;
                case "normal_blind_5x5": return 430;
                case "quickplay": return 490;
                case "swiftplay": return 480;
                case "aram": case "normal_aram": case "howling_abyss_aram": return 450;
                case "arena": return 1700;
                case "nexus_blitz": return 1300;
                default: return 0;
            }
        }
    }

    /// <summary>Reads JSON that may lack any field: a missing or odd one gives 0, "" or null.</summary>
    static class PlayerJson
    {
        private static object Value(JsonObject obj, string key) => obj != null && obj.TryGetValue(key, out var value) ? value : null;

        public static JsonObject Object(this JsonObject obj, string key) => Value(obj, key) as JsonObject;
        public static JsonArray Array(this JsonObject obj, string key) => Value(obj, key) as JsonArray;
        public static string Text(this JsonObject obj, string key) => Value(obj, key) as string ?? "";
        public static bool Flag(this JsonObject obj, string key) => Value(obj, key) is bool b && b;

        public static long Number(this JsonObject obj, string key)
        {
            var value = Value(obj, key);
            if (value is long n) return n;
            if (value is double d && Math.Abs(d) < 9e18) return (long)d;
            return value is string s && long.TryParse(s, out n) ? n : 0;
        }

        public static int Int(this JsonObject obj, string key)
        {
            long n = Number(obj, key);
            return n > int.MaxValue ? int.MaxValue : n < int.MinValue ? int.MinValue : (int)n;
        }
    }
}
