using System.Collections.Generic;
using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>
    /// Names and icon urls for champions, items, runes, spells, ranks and
    /// roles, from CommunityDragon. Url methods never wait: before
    /// EnsureLoadedAsync has finished they return null for ids they can't
    /// resolve yet.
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

        public static bool Loaded { get; private set; }
        public static Task EnsureLoadedAsync() => Task.CompletedTask;

        public static string ChampionIcon(long championId) => DataDragon.CommunityChampionIconUrl(championId);
        public static string RankCrest(string tier) => null;
        public static string RoleIcon(string position) => null;
        public static string ItemIcon(long itemId) => null;
        public static string SpellIcon(long spellId) => null;
        public static string PerkIcon(long perkId) => null;

        public static string ChampionName(long championId) => "";
        public static string ItemName(long itemId) => "";
        public static string SpellName(long spellId) => "";
        public static string PerkName(long perkId) => "";
        /// <summary>The rune tree, or null for an unknown id / before loading.</summary>
        public static RuneStyle Style(long styleId) => null;
        public static IReadOnlyList<RuneStyle> Styles => new RuneStyle[0];
    }
}
