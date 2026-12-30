using System;
using System.Collections.Generic;
using System.Linq;

namespace PoroTool
{
    /// <summary>
    /// Builds the URLs of the supported lookup sites: a multi-search from a
    /// list of "Name#Tag" Riot IDs, or the profile of one player. Region is the
    /// client's web region. The multi-search shapes mirror the original reveal
    /// tool so they resolve exactly the same way.
    /// </summary>
    static class MultiSearch
    {
        public static readonly (string Value, string Label)[] Providers =
        {
            ("opgg", "OP.GG"),
            ("deeplol", "DeepLoL"),
            ("ugg", "U.GG"),
            ("tracker", "Tracker.gg"),
        };

        public static string Build(string provider, string region, IReadOnlyList<string> namesWithTag)
        {
            string joinedHash = Encode(string.Join(",", namesWithTag));

            switch (provider)
            {
                case "deeplol":
                    return "https://deeplol.gg/multi/" + region + "/" + joinedHash;
                case "ugg":
                    // U.GG joins Name-Tag and has region names of its own (e.g. na1).
                    string dashNames = Encode(string.Join(",", namesWithTag.Select(n => n.Replace('#', '-'))));
                    return "https://u.gg/multisearch?region=" + (UggRegion(region) ?? "na1") + "&summoners=" + dashNames;
                case "tracker":
                    return "https://tracker.gg/lol/multisearch/" + region + "/" + joinedHash;
                default: // opgg
                    return "https://www.op.gg/multisearch/" + region + "?summoners=" + joinedHash;
            }
        }

        /// <summary>The page of a single player.</summary>
        public static string Profile(string provider, string region, string gameName, string tagLine)
        {
            string id = Encode(gameName + "-" + tagLine), place = region.ToLowerInvariant();

            switch (provider)
            {
                case "deeplol":
                    return "https://www.deeplol.gg/summoner/" + (place == "eune" ? "eun" : place) + "/" + id;
                case "ugg":
                    return "https://u.gg/lol/profile/" + (UggRegion(region) ?? "na1") + "/" + Encode((gameName + "-" + tagLine).ToLowerInvariant()) + "/overview";
                case "tracker":
                    return "https://tracker.gg/lol/profile/riot/" + region.ToUpperInvariant() + "/" + Encode(gameName + "#" + tagLine) + "/overview";
                default: // opgg
                    return "https://op.gg/lol/summoners/" + place + "/" + id;
            }
        }

        /// <summary>
        /// u.gg's id for the client's web region (or platform id, any case),
        /// null for one it doesn't know.
        /// </summary>
        public static string UggRegion(string region)
        {
            switch ((region ?? "").Trim().ToUpperInvariant())
            {
                case "NA": case "NA1": return "na1";
                case "EUW": case "EUW1": return "euw1";
                case "EUNE": case "EUN1": return "eun1";
                case "KR": return "kr";
                case "BR": case "BR1": return "br1";
                case "JP": case "JP1": return "jp1";
                case "LAN": case "LA1": return "la1";
                case "LAS": case "LA2": return "la2";
                case "OCE": case "OC1": return "oc1";
                case "TR": case "TR1": return "tr1";
                case "RU": return "ru";
                case "SG": case "SG2":
                case "PH": case "PH2": case "TH": case "TH2": return "sg2";   // the Philippines and Thailand moved there
                case "TW": case "TW2": return "tw2";
                case "VN": case "VN2": return "vn2";
                case "ME": case "ME1": return "me1";
                default: return null;
            }
        }

        private static string Encode(string value)
        {
            return Uri.EscapeDataString(value);
        }
    }
}
