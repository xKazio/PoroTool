using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>
    /// Most-played rune page per champion and role: the rune part of the build
    /// UggBuilds reads from u.gg, and the names u.gg has for the roles.
    /// </summary>
    static class UggRunes
    {
        /// <summary>Shared by everyone who asks for the same page, so don't change one.</summary>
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

        /// <summary>LCU position name for a u.gg role id, null for anything else.</summary>
        public static string PositionOf(string uggRole)
        {
            switch (uggRole)
            {
                case "1": return "JUNGLE";
                case "2": return "UTILITY";
                case "3": return "BOTTOM";
                case "4": return "TOP";
                case "5": return "MIDDLE";
                default: return null;
            }
        }

        /// <summary>
        /// Rune page for the champion in the given role (LCU position name).
        /// An unknown role (blind pick, fill) takes the champion's most played
        /// role. Returns null when u.gg has nothing usable.
        /// </summary>
        public static async Task<RunePage> GetAsync(long championId, string position)
        {
            // Without the patch list u.gg is out of reach, which callers may
            // retry; a single champion that won't load counts as no data.
            await UggBuilds.GetPatchesAsync().ConfigureAwait(false);
            try
            {
                return (await UggBuilds.GetAsync(championId, position).ConfigureAwait(false))?.Runes;
            }
            catch (HttpRequestException)
            {
                return null;
            }
        }
    }
}
