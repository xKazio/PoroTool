using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>Writes a u.gg build from the Live tab into the League client: rune page, item set, summoner spells.</summary>
    public partial class MainForm
    {
        /// <summary>
        /// Writes the chosen parts of a build into the League client and
        /// reports in the status bar. True when nothing went wrong.
        /// </summary>
        private async Task<bool> ExportBuildAsync(ChampionBuild build, ExportParts parts)
        {
            if (!EnsureConnected()) return false;

            string champion = GameAssets.ChampionName(build.ChampionId);
            if (champion.Length == 0) champion = await ChampionNameById(build.ChampionId);
            string title = champion + " " + UggRunes.RoleLabel(UggRunes.UggRoleOf(build.Position));
            SetStatusSafe("Exporting " + title + "...");

            // Three separate corners of the client, so they can be written side by side.
            var work = new List<(string Name, Task<string> Result)>();
            if ((parts & ExportParts.Runes) != 0) work.Add(("runes", ExportPartAsync(token => ExportRunesAsync(build, champion, token))));
            if ((parts & ExportParts.Items) != 0) work.Add(("items", ExportPartAsync(token => ExportItemSetAsync(build, RunePagePrefix + ": " + title, token))));
            if ((parts & ExportParts.Spells) != 0) work.Add(("spells", ExportPartAsync(token => ExportSpellsAsync(build, token))));
            await Task.WhenAll(work.Select(part => part.Result));

            var done = work.Where(part => part.Result.Result == "").Select(part => part.Name).ToList();
            var failed = work.Where(part => part.Result.Result != "" && part.Result.Result != NotInChampSelect).ToList();
            bool noSpells = work.Any(part => part.Result.Result == NotInChampSelect);

            var text = new StringBuilder();
            if (done.Count > 0) text.Append("Exported ").Append(title).Append(": ").Append(string.Join(", ", done)).Append(". ");
            foreach (var part in failed)
                text.Append(char.ToUpperInvariant(part.Name[0])).Append(part.Name, 1, part.Name.Length - 1).Append(" failed (").Append(part.Result.Result).Append("). ");
            if (noSpells) text.Append("Spells can only be set in champ select.");

            bool ok = failed.Count == 0 && done.Count > 0;
            SetStatusSafe(text.ToString().TrimEnd(), ok ? StatusKind.Success : StatusKind.Error);
            return ok;
        }

        private const string NotInChampSelect = "not in champ select";
        private const int ExportTimeoutMs = 10000;

        /// <summary>
        /// Runs one part on a worker thread. The result is what went wrong, ""
        /// when it worked. The token ends every request of a part that takes too
        /// long, so nothing is written after it was reported as failed.
        /// </summary>
        private static async Task<string> ExportPartAsync(Func<CancellationToken, Task<string>> part)
        {
            using (var timeout = new CancellationTokenSource(ExportTimeoutMs))
            {
                try { return await Task.Run(() => part(timeout.Token)); }
                catch (Exception ex)
                {
                    Log.Write("export: " + ex);
                    return ex is System.Net.Http.HttpRequestException || ex is OperationCanceledException ? "the client didn't answer" : ex.Message;
                }
            }
        }

        private async Task<string> ExportRunesAsync(ChampionBuild build, string champion, CancellationToken token)
        {
            return build.Runes == null ? "u.gg has none for this role" : await WriteRunePageAsync(build.Runes, champion, token);
        }

        private async Task<string> ExportSpellsAsync(ChampionBuild build, CancellationToken token)
        {
            var ids = build.Spells?.Ids;
            if (ids == null || ids.Count != 2) return "u.gg has none for this role";

            const string url = "/lol-champ-select/v1/session/my-selection";
            if (!(await league.Get(url, token) is JsonObject mine) || !mine.ContainsKey("spell1Id")) return NotInChampSelect;

            // Flash stays on the key it is on now (F when it isn't taken);
            // without Flash, a spell that is taken already keeps its key.
            const long flash = 4;
            long first = ids[0], second = ids[1], nowFirst = LongOf(mine, "spell1Id"), nowSecond = LongOf(mine, "spell2Id");
            bool swap = first == flash || second == flash
                ? (nowFirst == flash) != (first == flash)
                : nowFirst == second || nowSecond == first;
            if (swap) (first, second) = (second, first);

            var body = new JsonObject { ["spell1Id"] = first, ["spell2Id"] = second };
            var (status, content) = await league.Request("PATCH", url, SimpleJson.SerializeObject(body), token);
            Log.Write("export: spells " + first + "," + second + " -> HTTP " + status + " " + Log.Snippet(content));
            return status >= 200 && status < 300 ? "" : "HTTP " + status + ErrorDetail(content);
        }

        /// <summary>
        /// The client only takes all item sets at once and forgets the ones
        /// that are missing, so nothing is sent unless the current ones could
        /// be read, and the user's own sets go back exactly as they came.
        /// </summary>
        private async Task<string> ExportItemSetAsync(ChampionBuild build, string title, CancellationToken token)
        {
            var set = MakeItemSet(build, title);
            if (set == null) return "u.gg has none for this role";

            long summonerId = await league.Get("/lol-summoner/v1/current-summoner", token) is JsonObject me ? LongOf(me, "summonerId") : 0;
            if (summonerId <= 0) return "could not read your account from the client";

            string url = "/lol-item-sets/v1/item-sets/" + summonerId + "/sets";
            var (status, sets) = await league.Request("GET", url, null, token);
            string changed = status == 200 ? ItemSetText.With(sets, build.ChampionId, RunePagePrefix + ":", SimpleJson.SerializeObject(set)) : null;
            if (changed == null)
            {
                Log.Write("export: item sets not readable, HTTP " + status + " " + Log.Snippet(sets));
                return "could not read your item sets, so none were changed";
            }

            string content;
            (status, content) = await league.Request("PUT", url, changed, token);
            Log.Write("export: item set '" + title + "' -> HTTP " + status + " " + Log.Snippet(content));
            return status >= 200 && status < 300 ? "" : "HTTP " + status + ErrorDetail(content);
        }

        private static JsonObject MakeItemSet(ChampionBuild build, string title)
        {
            var blocks = new JsonArray();
            void Block(string name, IEnumerable<long> ids)
            {
                var items = new JsonArray();
                foreach (var (id, count) in BuildPainter.Counted(ids ?? Enumerable.Empty<long>()))
                    items.Add(new JsonObject { ["count"] = (long)count, ["id"] = id.ToString() });
                if (items.Count > 0)
                    blocks.Add(new JsonObject { ["hideIfSummonerSpell"] = "", ["items"] = items, ["showIfSummonerSpell"] = "", ["type"] = name });
            }

            Block("Starting items", build.Starting?.Ids);
            Block("Core items", build.Core?.Ids);
            Block("4th item options", build.Fourth.SelectMany(option => option.Ids));
            Block("5th item options", build.Fifth.SelectMany(option => option.Ids));
            Block("6th item options", build.Sixth.SelectMany(option => option.Ids));
            if (blocks.Count == 0) return null;

            return new JsonObject
            {
                ["associatedChampions"] = ToJsonArray(new[] { build.ChampionId }),
                ["associatedMaps"] = ToJsonArray(new[] { 11L, 12L }),
                ["blocks"] = blocks,
                ["map"] = "any",
                ["mode"] = "any",
                ["preferredItemSlots"] = new JsonArray(),
                ["sortrank"] = 0L,
                ["startedFrom"] = "blank",
                ["title"] = title,
                ["type"] = "custom",
                ["uid"] = Guid.NewGuid().ToString(),
            };
        }
    }

    /// <summary>
    /// Puts one item set into the client's list by cutting the json text
    /// instead of rebuilding it: whatever else is in there, known or not,
    /// stays the same to the last character.
    /// </summary>
    static class ItemSetText
    {
        /// <summary>
        /// The list with the new set in place of our earlier one for the same
        /// champion, or added at the end. Null when the text isn't a proper list.
        /// </summary>
        public static string With(string json, long championId, string ourTitle, string newSet)
        {
            if (!(Parse(json) is JsonObject root) || !(root.TryGetValue("itemSets", out var value) && value is JsonArray before)) return null;

            // The text is well-formed from here on.
            int list = ValueOf(json, "itemSets");
            if (list < 0 || json[list] != '[') return null;
            int at = SkipSpace(json, list + 1), start = -1, end = -1, last = list + 1;
            for (int i = 0; i < before.Count; i++)
            {
                int stop = SkipValue(json, at);
                if (start < 0 && IsOurs(before[i] as JsonObject, championId, ourTitle)) (start, end) = (at, stop);
                last = stop;
                at = SkipSpace(json, stop);
                if (json[at] == ',') at = SkipSpace(json, at + 1);
            }

            string result = start >= 0
                ? json.Substring(0, start) + newSet + json.Substring(end)
                : json.Substring(0, last) + (before.Count > 0 ? "," : "") + newSet + json.Substring(last);

            // Everything the user has depends on this text, so look at it once more.
            int expected = before.Count + (start >= 0 ? 0 : 1);
            return Parse(result) is JsonObject check && check.TryGetValue("itemSets", out value) && value is JsonArray after &&
                   after.Count == expected && check.Count == root.Count ? result : null;
        }

        private static bool IsOurs(JsonObject set, long championId, string ourTitle)
        {
            return set != null && set.TryGetValue("title", out var title) && title is string text && text.StartsWith(ourTitle, StringComparison.Ordinal) &&
                   set.TryGetValue("associatedChampions", out var value) && value is JsonArray champions &&
                   champions.Count == 1 && champions[0] is long id && id == championId;
        }

        private static object Parse(string json) => SimpleJson.TryDeserializeObject(json ?? "", out object value) ? value : null;

        /// <summary>Where the value under a key of the outermost object starts, -1 without one.</summary>
        private static int ValueOf(string json, string key)
        {
            int i = SkipSpace(json, SkipSpace(json, 0) + 1);
            while (i < json.Length && json[i] == '"')
            {
                int nameEnd = SkipValue(json, i);
                bool match = string.CompareOrdinal(json, i + 1, key, 0, key.Length) == 0 && nameEnd == i + key.Length + 2;
                i = SkipSpace(json, SkipSpace(json, nameEnd) + 1);   // behind the colon
                if (match) return i;
                i = SkipSpace(json, SkipValue(json, i));
                if (i < json.Length && json[i] == ',') i = SkipSpace(json, i + 1);
            }
            return -1;
        }

        /// <summary>Index just behind the value starting at i.</summary>
        private static int SkipValue(string json, int i)
        {
            int depth = 0;
            for (; i < json.Length; i++)
            {
                switch (json[i])
                {
                    case '"':
                        for (i++; json[i] != '"'; i++) if (json[i] == '\\') i++;
                        if (depth == 0) return i + 1;
                        break;
                    case '{': case '[':
                        depth++;
                        break;
                    case '}': case ']':
                        if (depth == 0) return i;          // a number or word, ended by its parent
                        if (--depth == 0) return i + 1;
                        break;
                    case ',': case ' ': case '\r': case '\n': case '\t':
                        if (depth == 0) return i;
                        break;
                }
            }
            return i;
        }

        private static int SkipSpace(string json, int i)
        {
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            return i;
        }
    }
}
