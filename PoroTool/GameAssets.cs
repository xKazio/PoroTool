using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>
    /// Names and icon urls for champions, items, runes, spells, ranks and
    /// roles, from CommunityDragon. Url methods never wait: before
    /// EnsureLoadedAsync has finished they return null for ids they can't
    /// resolve yet. The names and paths are kept in a small file, so only the
    /// very first start has to wait for the network.
    /// </summary>
    static class GameAssets
    {
        public sealed class RuneSlot
        {
            /// <summary>"kKeyStone", "kMixedRegularSplashable" or "kStatMod".</summary>
            public string Type = "";
            public List<long> Perks = new List<long>();
        }

        public sealed class RuneStyle
        {
            public long Id;
            public string Name = "";
            public string IconUrl;
            public List<RuneSlot> Slots = new List<RuneSlot>();
        }

        private struct Asset
        {
            public string Name, IconUrl;
        }

        /// <summary>Everything known about one game version. Never changed once published.</summary>
        private sealed class Snapshot
        {
            public string Version = "";
            public DateTime LoadedUtc;
            public readonly Dictionary<long, Asset> Items = new Dictionary<long, Asset>();
            public readonly Dictionary<long, Asset> Spells = new Dictionary<long, Asset>();
            public readonly Dictionary<long, Asset> Perks = new Dictionary<long, Asset>();
            public readonly Dictionary<long, string> Champions = new Dictionary<long, string>();
            public readonly List<RuneStyle> Styles = new List<RuneStyle>();
        }

        private const string RankCrestUrl = "https://raw.communitydragon.org/latest/plugins/rcp-fe-lol-shared-components/global/default/{0}.png";
        private const string RoleIconUrl = "https://raw.communitydragon.org/latest/plugins/rcp-fe-lol-clash/global/default/assets/images/position-selector/positions/icon-position-{0}.png";

        // CommunityDragon follows a patch some hours after Data Dragon announces
        // it, so the version alone doesn't tell whether a copy is current.
        private static readonly TimeSpan MaxAge = TimeSpan.FromDays(1);
        private static readonly TimeSpan RefreshPause = TimeSpan.FromMinutes(10);

        private static readonly HttpClient http = CreateClient();
        private static readonly object sync = new object();
        private static volatile Snapshot current;
        private static Task loading;                     // guarded by sync
        private static Task refreshing;                  // guarded by sync
        private static DateTime nextRefreshUtc;          // guarded by sync

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        }

        public static bool Loaded => current != null;

        /// <summary>
        /// Loads the names and icon paths once; later calls return at once.
        /// Throws when there is no saved copy and the download fails, and
        /// tries again on the next call then.
        /// </summary>
        public static Task EnsureLoadedAsync()
        {
            lock (sync)
            {
                if (current != null)
                {
                    RefreshInBackground();
                    return Task.CompletedTask;
                }
                if (loading == null || loading.IsCompleted) loading = Task.Run(LoadAsync);
                return loading;
            }
        }

        private static async Task LoadAsync()
        {
            var saved = ReadSaved();
            if (saved == null)
            {
                current = await DownloadAsync().ConfigureAwait(false);
                return;
            }
            current = saved;
            lock (sync) RefreshInBackground();
        }

        /// <summary>Replaces an outdated copy without anyone waiting for it. Call under the lock.</summary>
        private static void RefreshInBackground()
        {
            if (refreshing != null && !refreshing.IsCompleted || DateTime.UtcNow < nextRefreshUtc) return;
            nextRefreshUtc = DateTime.UtcNow + RefreshPause;
            refreshing = Task.Run(async () =>
            {
                try
                {
                    var known = current;
                    bool old = DateTime.UtcNow - known.LoadedUtc > MaxAge;
                    // Data Dragon remembers its version too: the app can run for weeks in the tray.
                    if (old) await DataDragon.RefreshAsync().ConfigureAwait(false);
                    string version = await DataDragon.GetVersionAsync().ConfigureAwait(false);
                    if (old || version != known.Version)
                        current = await DownloadAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Write("game assets: still using " + current.Version + ", " + ex.Message);
                }
            });
        }

        // ---- download ---------------------------------------------------------------

        private static async Task<Snapshot> DownloadAsync()
        {
            // Each part parses its own file on a worker thread and keeps only
            // the names and paths, so the big json trees are gone right after.
            var perks = ReadListAsync("perks.json");
            var items = ReadListAsync("items.json");
            var spells = ReadListAsync("summoner-spells.json");
            var styles = ReadStylesAsync();
            var champions = DataDragon.GetChampionsAsync();
            await Task.WhenAll(perks, items, spells, styles, champions).ConfigureAwait(false);

            var snapshot = new Snapshot
            {
                Version = await DataDragon.GetVersionAsync().ConfigureAwait(false),   // known since the champion list
                LoadedUtc = DateTime.UtcNow,
            };
            foreach (var (id, asset) in perks.Result) snapshot.Perks[id] = asset;
            foreach (var (id, asset) in items.Result) snapshot.Items[id] = asset;
            foreach (var (id, asset) in spells.Result) snapshot.Spells[id] = asset;
            foreach (var champion in champions.Result) snapshot.Champions[champion.Key] = champion.Name;
            snapshot.Styles.AddRange(styles.Result);
            Save(snapshot);
            return snapshot;
        }

        private static async Task<object> ReadJsonAsync(string file)
        {
            string json = await http.GetStringAsync(DataDragon.AssetUrl("v1/" + file)).ConfigureAwait(false);
            return SimpleJson.DeserializeObject(json);
        }

        private static async Task<List<(long, Asset)>> ReadListAsync(string file)
        {
            var list = new List<(long, Asset)>();
            foreach (var entry in ((JsonArray)await ReadJsonAsync(file).ConfigureAwait(false)).OfType<JsonObject>())
                list.Add((Convert.ToInt64(entry["id"]), new Asset { Name = PlainName(TextOf(entry, "name")), IconUrl = IconOf(entry) }));
            return list;
        }

        private static async Task<List<RuneStyle>> ReadStylesAsync()
        {
            var list = new List<RuneStyle>();
            var root = (JsonObject)await ReadJsonAsync("perkstyles.json").ConfigureAwait(false);
            foreach (var entry in ((JsonArray)root["styles"]).OfType<JsonObject>())
            {
                var style = new RuneStyle { Id = Convert.ToInt64(entry["id"]), Name = PlainName(TextOf(entry, "name")), IconUrl = IconOf(entry) };
                foreach (var slot in ((JsonArray)entry["slots"]).OfType<JsonObject>())
                    style.Slots.Add(new RuneSlot { Type = TextOf(slot, "type"), Perks = ((JsonArray)slot["perks"]).Select(Convert.ToInt64).ToList() });
                list.Add(style);
            }
            return list;
        }

        private static string TextOf(JsonObject entry, string key)
        {
            return entry.TryGetValue(key, out var value) ? value as string ?? "" : "";
        }

        private static string IconOf(JsonObject entry)
        {
            string path = TextOf(entry, "iconPath");
            return path.Length > 0 ? DataDragon.AssetUrl(path) : null;
        }

        /// <summary>A few item names carry markup and a second line with their price.</summary>
        private static string PlainName(string name)
        {
            int lineBreak = name.IndexOf("<br>", StringComparison.OrdinalIgnoreCase);
            if (lineBreak > 0) name = name.Substring(0, lineBreak);
            return Regex.Replace(Regex.Replace(name, "<[^>]*>", ""), @"\s+", " ").Trim();
        }

        // ---- saved copy ---------------------------------------------------------------
        // One tab separated line per entry; the first names the format and the
        // game version, the last one proves that the file is complete.

        private const string FileFormat = "assets1";
        private const string FileEnd = "end";

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DevMode.DataFolder, "assets.txt");

        private static void Save(Snapshot snapshot)
        {
            try
            {
                var text = new StringBuilder(160 * 1024);
                void Line(params string[] fields) => text.Append(string.Join("\t", fields)).Append('\n');
                void Assets(string kind, Dictionary<long, Asset> assets)
                {
                    foreach (var pair in assets) Line(kind, pair.Key.ToString(), pair.Value.Name, pair.Value.IconUrl ?? "");
                }

                Line(FileFormat, snapshot.Version);
                Assets("item", snapshot.Items);
                Assets("spell", snapshot.Spells);
                Assets("perk", snapshot.Perks);
                foreach (var champion in snapshot.Champions) Line("champion", champion.Key.ToString(), champion.Value);
                foreach (var style in snapshot.Styles)
                {
                    Line("style", style.Id.ToString(), style.Name, style.IconUrl ?? "");
                    foreach (var slot in style.Slots) Line("slot", slot.Type, string.Join(",", slot.Perks));
                }
                Line(FileEnd);

                // Written next to it and swapped in, so a crash can't leave half a file.
                string tmp = FilePath + ".tmp";
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(tmp, text.ToString());
                File.Copy(tmp, FilePath, true);
                File.Delete(tmp);
            }
            catch (Exception ex)
            {
                // Without the copy the next start downloads again, nothing worse.
                Log.Write("game assets: not saved, " + ex.Message);
            }
        }

        private static Snapshot ReadSaved()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                var lines = File.ReadAllLines(FilePath);
                var first = lines[0].Split('\t');
                if (first[0] != FileFormat || lines[lines.Length - 1] != FileEnd) return null;

                var snapshot = new Snapshot { Version = first[1], LoadedUtc = File.GetLastWriteTimeUtc(FilePath) };
                for (int i = 1; i < lines.Length - 1; i++)
                {
                    var fields = lines[i].Split('\t');
                    if (fields[0] == "slot")
                    {
                        var perks = fields[2].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToList();
                        snapshot.Styles[snapshot.Styles.Count - 1].Slots.Add(new RuneSlot { Type = fields[1], Perks = perks });
                        continue;
                    }

                    long id = long.Parse(fields[1]);
                    string icon = fields.Length > 3 && fields[3].Length > 0 ? fields[3] : null;
                    switch (fields[0])
                    {
                        case "item": snapshot.Items[id] = new Asset { Name = fields[2], IconUrl = icon }; break;
                        case "spell": snapshot.Spells[id] = new Asset { Name = fields[2], IconUrl = icon }; break;
                        case "perk": snapshot.Perks[id] = new Asset { Name = fields[2], IconUrl = icon }; break;
                        case "champion": snapshot.Champions[id] = fields[2]; break;
                        case "style": snapshot.Styles.Add(new RuneStyle { Id = id, Name = fields[2], IconUrl = icon }); break;
                    }
                }
                return snapshot;
            }
            catch
            {
                return null;   // damaged or from another version: download again
            }
        }

        // ---- lookups --------------------------------------------------------------------

        public static string ChampionIcon(long championId) => DataDragon.CommunityChampionIconUrl(championId);

        /// <summary>
        /// Crest for a tier name in any case; "NONE" and "UNRANKED" have one
        /// too. Null while the tier is unknown. The pictures have wide
        /// transparent borders, so load them with trim.
        /// </summary>
        public static string RankCrest(string tier)
        {
            switch ((tier ?? "").ToUpperInvariant())
            {
                case "IRON": case "BRONZE": case "SILVER": case "GOLD": case "PLATINUM": case "EMERALD":
                case "DIAMOND": case "MASTER": case "GRANDMASTER": case "CHALLENGER": case "UNRANKED":
                    return string.Format(RankCrestUrl, tier.ToLowerInvariant());
                case "NONE": case "NA":
                    return string.Format(RankCrestUrl, "unranked");
                default:
                    return null;
            }
        }

        /// <summary>Icon for an LCU position name, null for anything else.</summary>
        public static string RoleIcon(string position)
        {
            string name = UggRunes.PositionOf(UggRunes.UggRoleOf(position));
            return name == null ? null : string.Format(RoleIconUrl, name.ToLowerInvariant());
        }

        public static string ItemIcon(long itemId) => Find(current?.Items, itemId).IconUrl;
        public static string SpellIcon(long spellId) => Find(current?.Spells, spellId).IconUrl;
        /// <summary>Runes and stat shards; for a rune tree see Style.</summary>
        public static string PerkIcon(long perkId) => Find(current?.Perks, perkId).IconUrl;

        public static string ChampionName(long championId)
        {
            var known = current;
            return known != null && known.Champions.TryGetValue(championId, out string name) ? name : "";
        }

        public static string ItemName(long itemId) => Find(current?.Items, itemId).Name ?? "";
        public static string SpellName(long spellId) => Find(current?.Spells, spellId).Name ?? "";
        public static string PerkName(long perkId) => Find(current?.Perks, perkId).Name ?? "";

        /// <summary>The rune tree, or null for an unknown id / before loading.</summary>
        public static RuneStyle Style(long styleId) => current?.Styles.Find(style => style.Id == styleId);

        public static IReadOnlyList<RuneStyle> Styles => current?.Styles ?? NoStyles;
        private static readonly List<RuneStyle> NoStyles = new List<RuneStyle>();

        private static Asset Find(Dictionary<long, Asset> assets, long id)
        {
            return assets != null && assets.TryGetValue(id, out var asset) ? asset : default;
        }
    }
}
