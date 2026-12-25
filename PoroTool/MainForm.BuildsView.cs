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
    /// <summary>Builds tab: look up any champion's u.gg build and export it into the client.</summary>
    public partial class MainForm
    {
        // What the tab showed last, for coming back to it.
        private long buildsChampionId;
        private string buildsPosition = "";

        private void BuildBuildsView(Panel panel)
        {
            var token = viewCts.Token;
            var picker = new ChampionPicker();
            var page = new BuildPage(ExportBuildAsync) { TabIndex = 1 };
            var layout = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Canvas };
            layout.Layout += (s, e) =>
            {
                int width = layout.ClientSize.Width < 900 ? 146 : 188;
                picker.SetBounds(0, 0, width, layout.ClientSize.Height);
                page.SetBounds(width + Theme.Space3, 0, Math.Max(1, layout.ClientSize.Width - width - Theme.Space3), layout.ClientSize.Height);
            };
            layout.Controls.Add(picker);
            layout.Controls.Add(page);
            panel.Controls.Add(layout);

            picker.Picked += id => page.ShowPicked(id, "");
            page.BuildShown += (id, position) => { buildsChampionId = id; buildsPosition = position; };

            _ = OpenBuildsAsync(picker, page, token);
            // The shared entrance plays right after this method, before the
            // cards are laid out; this one waits for them.
            if (IsHandleCreated) BeginInvoke((Action)(() => { if (!token.IsCancellationRequested) ViewReveal.Play(featurePanel); }));
        }

        /// <summary>Fills the list and opens your champion in champ select, else the last one looked at.</summary>
        private async Task OpenBuildsAsync(ChampionPicker picker, BuildPage page, CancellationToken token)
        {
            var champions = LoadChampionListAsync(picker, page, token);

            var (championId, position) = (buildsChampionId, buildsPosition);
            var mine = await WithTimeout(MyPickAsync(), 1500, (ChampionId: 0L, Position: ""));
            if (token.IsCancellationRequested) return;
            if (mine.ChampionId > 0) (championId, position) = mine;

            // Something picked by hand in the meantime wins.
            if (championId <= 0)
            {
                long first = await champions;
                if (token.IsCancellationRequested || first <= 0) return;
                championId = first;
            }
            if (picker.Selected > 0) return;
            picker.Selected = championId;
            page.ShowPicked(championId, position);
        }

        /// <summary>Returns the first champion's id, 0 when the list couldn't be loaded.</summary>
        private static async Task<long> LoadChampionListAsync(ChampionPicker picker, BuildPage page, CancellationToken token)
        {
            while (true)
            {
                try
                {
                    var champions = await DataDragon.GetChampionsAsync();
                    if (token.IsCancellationRequested) return 0;
                    picker.SetChampions(champions);
                    return champions.Count > 0 ? champions[0].Key : 0;
                }
                catch (Exception ex)
                {
                    Log.Write("builds: champion list: " + ex.Message);
                    if (token.IsCancellationRequested) return 0;
                    picker.ShowMessage("No connection.\nTrying again...");
                }
                try { await Task.Delay(5000, token); }
                catch (OperationCanceledException) { return 0; }
            }
        }

        /// <summary>The local player's champion and role in champ select; 0 outside of it.</summary>
        private async Task<(long ChampionId, string Position)> MyPickAsync()
        {
            if (currentPhase != "ChampSelect" || !league.IsConnected) return (0, "");
            return await league.Get("/lol-champ-select/v1/session") is JsonObject session &&
                   session.TryGetValue("myTeam", out var value) && value is JsonArray team
                ? LocalPick(team, LongOf(session, "localPlayerCellId")) : (0, "");
        }

        // ---------- Export ----------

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

    /// <summary>The right side of the Builds tab: header, runes, items, skills and matchups on cards.</summary>
    sealed class BuildPage : BuildSurface
    {
        private const int Pad = 14, HeaderHeight = 88, Gap = Theme.Space3, TitleHeight = 38;
        private static readonly string[] AllRoles = { "TOP", "JUNGLE", "MIDDLE", "BOTTOM", "UTILITY" };

        private readonly PoroButton[] chips;
        private readonly LazyImages chipIcons;

        public BuildPage(Func<ChampionBuild, ExportParts, Task> export) : base(export, BuildPhase.Loading)
        {
            chipIcons = new LazyImages(this, () => PlaceChips(null));
            chips = Array.ConvertAll(AllRoles, position =>
            {
                var chip = new PoroButton { Visible = false, AccessibleName = BuildPainter.RoleName(position), TabIndex = 1 };
                Theme.StyleButton(chip);
                chip.Font = Theme.CardStrongFont;
                chip.Click += (s, e) => ShowRole(position, Array.IndexOf(AllRoles, position) > Array.IndexOf(AllRoles, placed.Position) ? 1 : -1);
                Hint(chip, BuildPainter.RoleName(position));
                Controls.Add(chip);
                return chip;
            });
        }

        private BuildScene placed = new BuildScene();

        public void ShowPicked(long championId, string position) => ShowChampionNow(championId, position);

        protected override bool WantsMeta => true;

        // ---------- Layout ----------

        private bool Wide => Width >= 900;
        private Rectangle Header => new Rectangle(0, 0, Width, HeaderHeight);
        private int ExportWidth => Wide ? 212 : 186;

        private Rectangle[] Columns()
        {
            int top = HeaderHeight + Gap, height = Math.Max(1, Height - top);
            // Three cards side by side; without the room, skills and matchups give way.
            double[] shares = Wide ? new[] { 0.33, 0.30, 0.37 } : new[] { 0.52, 0.48 };
            double total = Width - Gap * (shares.Length - 1), x = 0;
            var columns = new Rectangle[shares.Length];
            for (int i = 0; i < shares.Length; i++)
            {
                int left = (int)Math.Round(x), right = (int)Math.Round(x + shares[i] * total);
                columns[i] = new Rectangle(left, top, right - left, height);
                x += shares[i] * total + Gap;
            }
            return columns;
        }

        protected override Rectangle[] MovingAreas()
        {
            return new[] { Header }.Concat(Columns()).Select(card => Rectangle.Inflate(card, -5, -5)).ToArray();
        }

        protected override Rectangle MessageArea => new Rectangle(0, HeaderHeight, Width, Math.Max(1, Height - HeaderHeight));

        protected override void PlaceControls(BuildScene scene)
        {
            int width = ExportWidth, x = Width - Pad - width, part = (width - 12) / 3;
            ExportAll.SetBounds(x, 12, width, 32);
            ExportRunes.SetBounds(x, 50, part, 26);
            ExportItems.SetBounds(x + part + 6, 50, part, 26);
            ExportSpells.SetBounds(x + (part + 6) * 2, 50, width - (part + 6) * 2, 26);
            PlaceChips(scene);
        }

        /// <summary>One chip per role with real play, in lane order; the shown one carries its name.</summary>
        private void PlaceChips(BuildScene scene)
        {
            placed = scene ?? placed;
            int x = Pad + 68;
            for (int i = 0; i < chips.Length; i++)
            {
                var chip = chips[i];
                bool selected = AllRoles[i] == placed.Position;
                bool visible = placed.ShowsChampion && (placed.Roles.Contains(AllRoles[i]) || selected);
                if (visible)
                {
                    string text = selected ? BuildPainter.RoleName(AllRoles[i]) : "";
                    var icon = chipIcons.Get(GameAssets.RoleIcon(AllRoles[i]), 16, 16);
                    if (chip.Text != text) chip.Text = text;
                    if (chip.Image != icon) chip.Image = icon;
                    var back = selected ? Theme.SurfacePressed : Theme.Surface;
                    if (chip.BackColor != back) chip.BackColor = back;
                    chip.FlatAppearance.BorderColor = selected ? Theme.Pink : Theme.Hairline;
                    chip.SetBounds(x, 48, selected ? 16 + 7 + Draw.TextWidth(text, chip.Font) + 22 : 34, 28);
                    x = chip.Right + 5;
                }
                chip.Visible = visible;
            }
        }

        // ---------- Painting ----------

        protected override void Render(BuildPainter painter, BuildScene scene)
        {
            painter.Card(Header);
            if (!scene.ShowsChampion)
            {
                painter.Card(new Rectangle(0, HeaderHeight + Gap, Width, Math.Max(1, Height - HeaderHeight - Gap)));
                if (scene.ChampionId > 0) RenderChampion(painter, scene);
                return;
            }

            RenderChampion(painter, scene);
            RenderFigures(painter, scene);
            var columns = Columns();
            foreach (var column in columns) painter.Card(column);
            RenderRunes(painter, scene.Build, columns[0]);
            RenderItems(painter, scene.Build, columns[1]);
            if (columns.Length > 2) RenderSkills(painter, scene, columns[2]);
        }

        private int NameRight => Width - Pad - ExportWidth - 16;

        private void RenderChampion(BuildPainter painter, BuildScene scene)
        {
            if (scene.ChampionId <= 0)
            {
                // The tab has just opened and is still finding out which champion to show.
                painter.Placeholder(new Rectangle(Pad, 16, 56, 56), IconShape.Rounded);
                painter.Bar(new Rectangle(Pad + 68, 21, 110, 14));
                return;
            }

            string name = GameAssets.ChampionName(scene.ChampionId);
            painter.Icon(GameAssets.ChampionIcon(scene.ChampionId), new Rectangle(Pad, 16, 56, 56), "", IconShape.Rounded);
            painter.Text(name, Theme.TitleFont, new Rectangle(Pad + 68, 14, NameRight - Pad - 68, 26), Theme.TextPrimary);
            if (Wide || scene.Build == null) return;

            // No room for the row of figures: the most important one goes behind the name.
            int x = Pad + 68 + Draw.TextWidth(name, Theme.TitleFont) + 12;
            var figure = new Rectangle(x, 15, NameRight - x, 26);
            if (figure.Width < 50) return;
            painter.Text(BuildPainter.Percent(scene.Build.WinRate), Theme.CardNameFont, figure, BuildPainter.WinColor(scene.Build.WinRate));
            painter.Tip(figure, "Win rate over " + BuildPainter.Full(scene.Build.Games) + " games, patch " + scene.Build.Patch);
        }

        private void RenderFigures(BuildPainter painter, BuildScene scene)
        {
            if (!Wide) return;
            var build = scene.Build;
            var meta = scene.Meta;
            var figures = new List<(string Name, string Value, Color Color)>
            {
                ("Win rate", build == null ? null : BuildPainter.Percent(build.WinRate), build == null ? Theme.TextPrimary : BuildPainter.WinColor(build.WinRate)),
                ("Pick rate", build == null ? null : meta != null && meta.PickRate > 0 ? BuildPainter.Percent(meta.PickRate) : "-", Theme.TextPrimary),
                ("Rank in role", build == null ? null : meta != null && meta.Rank > 0 ? meta.Rank + " / " + meta.RankOf : "-", Theme.TextPrimary),
                ("Games", build == null ? null : BuildPainter.Full(build.Games), Theme.TextPrimary),
                ("Patch", build == null ? null : build.Patch, Theme.TextPrimary),
            };

            const int width = 82;
            int x = NameRight - figures.Count * width;
            foreach (var (name, value, color) in figures)
            {
                var top = new Rectangle(x, 22, width, 24);
                if (value == null) painter.Bar(new Rectangle(x + 16, 28, width - 32, 12));
                else painter.Text(value, Theme.CardNameFont, top, color, BuildPainter.AlignCenter);
                painter.Text(name, Theme.CardFont, new Rectangle(x, 46, width, 18), Theme.TextMuted, BuildPainter.AlignCenter);
                x += width;
            }
        }

        private static Rectangle Title(BuildPainter painter, Rectangle card, string title, string note)
        {
            painter.Text(title, Theme.RowHeaderFont, new Rectangle(card.X + Pad, card.Y + 9, 90, 20), Theme.TextPrimary);
            painter.Text(note, Theme.CardFont, new Rectangle(card.X + Pad + 60, card.Y + 9, card.Width - Pad * 2 - 60, 20), Theme.TextMuted, BuildPainter.AlignRight);
            return Rectangle.FromLTRB(card.X + Pad, card.Y + TitleHeight, card.Right - Pad, card.Bottom - 12);
        }

        private static string Record(BuildOption option) => BuildPainter.Percent(option.WinRate) + " in " + BuildPainter.Full(option.Games) + " games";

        private void RenderRunes(BuildPainter painter, ChampionBuild build, Rectangle card)
        {
            var runes = build?.Runes;
            string note = runes == null || runes.Matches == 0 ? "" : Record(new BuildOption { Games = runes.Matches, Wins = build.RuneWins });
            var area = Title(painter, card, "Runes", note);

            // Spells (and skills, where they have no card) at the bottom, the trees in what is left.
            const int spells = 54;
            bool showSpells = area.Height >= RuneSizes.Compact.Height + spells;
            int height = showSpells ? area.Height - spells - 14 : area.Height;
            var sizes = (height >= RuneSizes.Large.Height && area.Width >= 260 ? RuneSizes.Large : RuneSizes.Compact).Spread(height);
            painter.RuneTrees(new Rectangle(area.X, area.Y, area.Width, height), runes, sizes, build == null);
            if (!showSpells) return;

            // At the bottom, but not a screen away from the trees in a tall window.
            int y = Math.Min(area.Bottom - spells, area.Y + sizes.Height + 48);
            painter.Line(area.X, y - 4, area.Right - 1, y - 4);
            painter.Caption("Spells", area.X, y + 4, 80);
            painter.Spells(build?.Spells, area.X, y + 22, 32, build == null);
            if (Wide)
            {
                if (build?.Spells == null || build.Spells.Ids.Count < 2) return;
                int x = area.X + 80;
                painter.Text(GameAssets.SpellName(build.Spells.Ids[0]) + " + " + GameAssets.SpellName(build.Spells.Ids[1]), Theme.CardStrongFont,
                             new Rectangle(x, y + 21, area.Right - x, 17), Theme.TextPrimary);
                painter.Text(Record(build.Spells), Theme.CardFont, new Rectangle(x, y + 38, area.Right - x, 17), Theme.TextMuted);
                return;
            }
            painter.Caption("Max first", area.X + 100, y + 4, 100);
            painter.SkillPriority(build?.SkillPriority, area.X + 100, y + 25, 26, build == null);
        }

        private static void RenderItems(BuildPainter painter, ChampionBuild build, Rectangle card)
        {
            var area = Title(painter, card, "Items", "");
            const int setRow = 36, caption = 64;
            // Under each option its win rate, and the number of games where there is room.
            int optionRow = area.Height >= setRow * 2 + 3 * 66 + 4 * 6 ? 66 : 51;
            int gap = Math.Max(4, Math.Min(26, (area.Height - setRow * 2 - optionRow * 3) / 4));

            int y = area.Y;
            foreach (var (name, set, stand) in new[] { ("Starting", build?.Starting, 2), ("Core", build?.Core, 3) })
            {
                painter.Text(name, Theme.CardFont, new Rectangle(area.X, y, caption, 34), Theme.TextMuted);
                painter.Items(set?.Ids, area.X + caption, y, 34, 5, build == null ? stand : 0, area.Right);
                if (set != null)
                {
                    int used = area.X + caption + BuildPainter.Counted(set.Ids).Count * 39 + 6;
                    if (area.Right - used >= 58)
                    {
                        painter.Text(BuildPainter.Percent(set.WinRate), Theme.CardStrongFont, new Rectangle(used, y, area.Right - used, 17), Theme.TextPrimary);
                        painter.Text(BuildPainter.Short(set.Games) + " games", Theme.CardFont, new Rectangle(used, y + 17, area.Right - used, 17), Theme.TextMuted);
                    }
                }
                y += setRow + gap;
            }

            painter.Line(area.X, y - gap / 2 - 1, area.Right - 1, y - gap / 2 - 1);
            int cell = Math.Min(70, (area.Width - caption) / 3);
            foreach (var (name, options) in new[] { ("4th item", build?.Fourth), ("5th item", build?.Fifth), ("6th item", build?.Sixth) })
            {
                painter.Text(name, Theme.CardFont, new Rectangle(area.X, y, caption, 34), Theme.TextMuted);
                if (options != null && options.Count == 0) painter.Text("-", Theme.RowFont, new Rectangle(area.X + caption, y, 34, 34), Theme.TextMuted);
                for (int i = 0; i < 3 && i < (options?.Count ?? 3); i++)
                {
                    // The icon sits left in its cell so that the columns line up with the rows above.
                    int x = area.X + caption + i * cell;
                    if (options == null)
                    {
                        painter.Placeholder(new Rectangle(x, y, 34, 34), IconShape.Rounded);
                        painter.Bar(new Rectangle(x, y + 39, 34, 8));
                        continue;
                    }
                    painter.Option(options[i], new Rectangle(x, y, 34, 34));
                    painter.Text(BuildPainter.Percent(options[i].WinRate), Theme.CardStrongFont, new Rectangle(x, y + 36, cell, 15), Theme.TextPrimary);
                    if (optionRow > 51) painter.Text(BuildPainter.Short(options[i].Games), Theme.CardFont, new Rectangle(x, y + 51, cell, 15), Theme.TextMuted);
                }
                y += optionRow + gap;
            }
        }

        private static void RenderSkills(BuildPainter painter, BuildScene scene, Rectangle card)
        {
            var area = Title(painter, card, "Skills", "");
            painter.SkillPriority(scene.Build?.SkillPriority, area.Right - 104, card.Y + 8, 24, scene.Build == null);
            const int row = 25;
            painter.SkillGrid(new Rectangle(area.X, area.Y + 2, area.Width, row * 4), scene.Build?.SkillOrder ?? new List<string>(), row);

            int y = area.Y + row * 4 + 14;
            painter.Line(area.X, y, area.Right - 1, y);
            y += 9;
            painter.Text("Struggles against", Theme.RowHeaderFont, new Rectangle(area.X, y, area.Width, 20), Theme.TextPrimary);
            y += 28;

            var worst = scene.Meta?.WorstAgainst;
            if (scene.Build != null && (worst == null || worst.Count == 0))
            {
                painter.Text("Too few games to tell.", Theme.CardFont, new Rectangle(area.X, y, area.Width, 20), Theme.TextMuted);
                return;
            }

            int count = scene.Build == null ? 5 : worst.Count;
            int height = Math.Max(36, Math.Min(46, (area.Bottom - y) / Math.Max(1, count)));
            for (int i = 0; i < count && y + 30 <= area.Bottom; i++, y += height)
            {
                var icon = new Rectangle(area.X, y, 30, 30);
                if (scene.Build == null)
                {
                    painter.Placeholder(icon, IconShape.Rounded);
                    painter.Bar(new Rectangle(area.X + 40, y + 9, 90, 12));
                    painter.Bar(new Rectangle(area.Right - 44, y + 9, 44, 12));
                    continue;
                }
                painter.Icon(GameAssets.ChampionIcon(worst[i].ChampionId), icon, "", IconShape.Rounded);
                painter.Text(GameAssets.ChampionName(worst[i].ChampionId), Theme.RowFont, new Rectangle(area.X + 40, y, area.Width - 180, 30), Theme.TextPrimary);
                painter.Text(BuildPainter.Full(worst[i].Games) + " games", Theme.CardFont, new Rectangle(area.Right - 140, y, 84, 30), Theme.TextMuted, BuildPainter.AlignRight);
                painter.Text(BuildPainter.Percent(worst[i].WinRate), Theme.CardNameFont, new Rectangle(area.Right - 52, y, 52, 30), BuildPainter.WinColor(worst[i].WinRate), BuildPainter.AlignRight);
            }
        }
    }

    /// <summary>Card with a search box and the champion list under it.</summary>
    sealed class ChampionPicker : Panel
    {
        private readonly SearchBox search = new SearchBox { TabIndex = 0, AccessibleName = "Search champion" };
        private readonly ChampionBrowser list = new ChampionBrowser { TabIndex = 1 };

        /// <summary>The user chose a champion, by mouse or keyboard.</summary>
        public event Action<long> Picked;

        public ChampionPicker()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Surface;
            search.GotFocus += (s, e) => Invalidate(Field);
            search.LostFocus += (s, e) => Invalidate(Field);
            search.TextChanged += (s, e) => list.Filter(search.Text);
            search.KeyDown += (s, e) => { if (list.HandleKey(e.KeyCode)) e.Handled = e.SuppressKeyPress = true; };
            // Typing works from the list too.
            list.KeyPress += (s, e) =>
            {
                if (char.IsControl(e.KeyChar)) return;
                search.Focus();
                search.AppendText(e.KeyChar.ToString());
                e.Handled = true;
            };
            list.Picked += id => Picked?.Invoke(id);
            Controls.Add(search);
            Controls.Add(list);
        }

        public long Selected
        {
            get => list.Selected;
            set => list.Selected = value;
        }

        public void SetChampions(List<DataDragon.ChampionEntry> champions) => list.SetChampions(champions);
        public void ShowMessage(string text) => list.ShowMessage(text);

        private Rectangle Field => new Rectangle(8, 8, Math.Max(1, Width - 16), 30);

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            var field = Field;
            search.SetBounds(field.X + 28, field.Y + (field.Height - search.PreferredHeight) / 2 + 1, Math.Max(1, field.Width - 36), search.PreferredHeight);
            int top = field.Bottom + 7;
            list.SetBounds(5, top, Math.Max(1, Width - 9), Math.Max(1, Height - top - 6));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Cursor = Field.Contains(e.Location) ? Cursors.IBeam : Cursors.Default;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (Field.Contains(e.Location)) search.Focus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent?.BackColor ?? Theme.Canvas);
            Draw.RoundedBox(e.Graphics, ClientRectangle, Theme.Radius + 2, Theme.Surface, Color.Empty);

            var field = Field;
            Draw.RoundedBox(e.Graphics, field, Theme.Radius, Theme.SurfaceAlt, search.Focused ? Theme.Pink : Theme.Hairline);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var pen = new Pen(Theme.TextMuted, 1.6f))
            {
                e.Graphics.DrawEllipse(pen, field.X + 9, field.Y + 9, 8, 8);
                e.Graphics.DrawLine(pen, field.X + 16, field.Y + 16, field.X + 20, field.Y + 20);
            }
        }

        /// <summary>
        /// Borderless text box (the card draws the field around it) with its
        /// own hint: the system's is close to invisible on a dark field.
        /// </summary>
        private sealed class SearchBox : TextBox
        {
            public SearchBox()
            {
                BorderStyle = BorderStyle.None;
                BackColor = Theme.SurfaceAlt;
                ForeColor = Theme.TextPrimary;
                Font = Theme.RowFont;
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                const int wmPaint = 0x000F;
                if (m.Msg != wmPaint || TextLength > 0) return;
                using (var g = Graphics.FromHwnd(Handle)) Draw.Text(g, "Search", Font, new Rectangle(1, 0, Width, Height), Theme.TextMuted);
            }
        }
    }

    /// <summary>
    /// Champion icons and names, painted: only the rows in sight cost
    /// anything, and scrolling glides instead of jumping by rows.
    /// </summary>
    sealed class ChampionBrowser : Control
    {
        private const int RowHeight = 36, IconSize = 28, BarWidth = 6;

        private sealed class Row
        {
            public long Id;
            public string Name, Key;
        }

        private readonly AnimatedValue scroll;
        private readonly LazyImages icons;
        private List<Row> all = new List<Row>(), rows = new List<Row>();
        private string message = "Loading champions...";
        private string filter = "";
        private long selected;
        private int hover = -1;
        private int barGrab = -1;      // where the scroll thumb is held, -1 when it isn't

        public event Action<long> Picked;

        public ChampionBrowser()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            BackColor = Theme.Surface;
            AccessibleRole = AccessibleRole.List;
            AccessibleName = "Champions";
            scroll = new AnimatedValue(this, 0, 220, Invalidate);
            icons = new LazyImages(this, Invalidate);
        }

        public void SetChampions(List<DataDragon.ChampionEntry> champions)
        {
            all = champions.ConvertAll(c => new Row { Id = c.Key, Name = c.Name, Key = Letters(c.Name) });
            message = "No champion found.";
            Filter(filter);
        }

        public void ShowMessage(string text)
        {
            message = text;
            Invalidate();
        }

        /// <summary>Only the letters count, so "kaisa" finds Kai'Sa and "dr m" Dr. Mundo.</summary>
        private static string Letters(string text) => new string(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        public void Filter(string text)
        {
            filter = text;
            string key = Letters(text);
            // Names that start with it come first.
            rows = all.Where(r => r.Key.StartsWith(key, StringComparison.Ordinal))
                      .Concat(all.Where(r => r.Key.IndexOf(key, StringComparison.Ordinal) > 0)).ToList();
            hover = -1;
            scroll.Set(0);
            if (key.Length == 0) Reveal(animate: false);
            Invalidate();
        }

        public long Selected
        {
            get => selected;
            set
            {
                if (value == selected) return;
                selected = value;
                Reveal(animate: IsHandleCreated);
                Invalidate();
            }
        }

        private void Pick(int index)
        {
            if (index < 0 || index >= rows.Count) return;
            selected = rows[index].Id;
            Reveal(animate: true);
            Invalidate();
            Picked?.Invoke(selected);
        }

        // ---------- Scrolling ----------

        private int MaxScroll => Math.Max(0, rows.Count * RowHeight - Height);

        private void ScrollTo(double y, bool animate = true)
        {
            y = Math.Max(0, Math.Min(MaxScroll, y));
            if (animate) scroll.To(y); else scroll.Set(y);
        }

        private void Reveal(bool animate)
        {
            int index = rows.FindIndex(r => r.Id == selected);
            if (index < 0) return;
            const int margin = RowHeight;   // the neighbour stays in sight
            double top = scroll.Target;
            if (index * RowHeight - margin < top) top = index * RowHeight - margin;
            else if ((index + 1) * RowHeight + margin > top + Height) top = (index + 1) * RowHeight + margin - Height;
            ScrollTo(top, animate);
        }

        private Rectangle Thumb
        {
            get
            {
                if (MaxScroll == 0) return Rectangle.Empty;
                int height = Math.Max(28, Height * Height / (rows.Count * RowHeight));
                return new Rectangle(Width - BarWidth, (int)((Height - height) * scroll.Value / MaxScroll), BarWidth, height);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Reveal(animate: false);
            ScrollTo(scroll.Target, animate: false);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            ScrollTo(scroll.Target - e.Delta * RowHeight * 3 / 120.0);
        }

        // ---------- Mouse and keyboard ----------

        private int RowAt(Point p)
        {
            if (p.X >= Width - BarWidth - 4 && MaxScroll > 0) return -1;
            int index = (int)((p.Y + scroll.Value) / RowHeight);
            return ClientRectangle.Contains(p) && index < rows.Count ? index : -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (barGrab >= 0)
            {
                ScrollTo((e.Y - barGrab) * (double)MaxScroll / Math.Max(1, Height - Thumb.Height), animate: false);
                return;
            }
            int row = RowAt(e.Location);
            if (row == hover) return;
            hover = row;
            Cursor = row >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover < 0) return;
            hover = -1;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            var thumb = Thumb;
            if (!thumb.IsEmpty && e.X >= thumb.X - 4)
            {
                barGrab = e.Y >= thumb.Y && e.Y < thumb.Bottom ? e.Y - thumb.Y : thumb.Height / 2;
                OnMouseMove(e);
                return;
            }
            Pick(RowAt(e.Location));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            barGrab = -1;
        }

        protected override bool IsInputKey(Keys keyData) => keyData == Keys.Up || keyData == Keys.Down || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (HandleKey(e.KeyCode)) e.Handled = true;
        }

        /// <summary>Also gets the arrow keys pressed in the search box.</summary>
        public bool HandleKey(Keys key)
        {
            int now = rows.FindIndex(r => r.Id == selected), page = Math.Max(1, Height / RowHeight - 1);
            int next;
            switch (key)
            {
                case Keys.Down: next = now + 1; break;
                case Keys.Up: next = now - 1; break;
                case Keys.PageDown: next = now + page; break;
                case Keys.PageUp: next = now - page; break;
                case Keys.Enter: next = Math.Max(0, now); break;
                default: return false;
            }
            if (rows.Count > 0) Pick(Math.Max(0, Math.Min(rows.Count - 1, next)));
            return true;
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        // ---------- Painting ----------

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            if (rows.Count == 0)
            {
                TextRenderer.DrawText(g, message, Theme.CardFont, new Rectangle(6, 16, Width - 12, 60), Theme.TextMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                return;
            }

            int offset = (int)Math.Round(scroll.Value);
            int right = Width - (MaxScroll > 0 ? BarWidth + 4 : 0);
            for (int i = offset / RowHeight; i < rows.Count; i++)
            {
                int y = i * RowHeight - offset;
                if (y >= Height) break;
                var row = rows[i];
                bool current = row.Id == selected;
                if (current || i == hover)
                    Draw.RoundedBox(g, new Rectangle(3, y + 1, right - 3, RowHeight - 2), Theme.Radius, current ? Theme.SurfacePressed : Theme.SurfaceHover,
                                    current && Focused ? Theme.Pink : Color.Empty);

                var bounds = new Rectangle(7, y + (RowHeight - IconSize) / 2, IconSize, IconSize);
                var icon = icons.Get(GameAssets.ChampionIcon(row.Id), IconSize, IconSize);
                if (icon != null) g.DrawImage(icon, bounds);
                else Draw.RoundedBox(g, bounds, 4, Theme.SurfaceHover, Color.Empty);
                Draw.Text(g, row.Name, Theme.CardFont, new Rectangle(43, y, right - 47, RowHeight), current ? Theme.TextPrimary : Theme.Mix(Theme.TextMuted, Theme.TextPrimary, 0.5));
            }

            var thumb = Thumb;
            if (!thumb.IsEmpty) Draw.RoundedBox(g, thumb, 3, barGrab >= 0 ? Theme.TextMuted : Theme.Hairline, Color.Empty);
        }
    }
}
