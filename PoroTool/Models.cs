using System;
using System.Collections.Generic;

namespace PoroTool
{
    /// <summary>
    /// What the player cards show about one player. Filled in steps (rank from
    /// the League client first, then u.gg), so any part can still be missing.
    /// Treated as immutable once handed to the UI: loaders publish a new copy.
    /// </summary>
    sealed class PlayerProfile
    {
        public string GameName = "";
        public string TagLine = "";
        public string Puuid = "";

        /// <summary>Solo/Duo tier in capitals ("EMERALD"), "" while unknown, "UNRANKED" when there is none.</summary>
        public string Tier = "";
        /// <summary>"I".."IV"; empty for Master and up.</summary>
        public string Division = "";
        public int LeaguePoints;
        /// <summary>Ranked Solo/Duo record this season; -1 when unknown (the client hides other players' losses).</summary>
        public int Wins = -1, Losses = -1;

        /// <summary>Most recent first, remakes left out.</summary>
        public List<GameSummary> Recent = new List<GameSummary>();
        /// <summary>Ranked record per champion this season, most played first.</summary>
        public List<ChampionRecord> Champions = new List<ChampionRecord>();

        /// <summary>Everything that is going to arrive has arrived (or failed).</summary>
        public bool Complete;
        /// <summary>No games because nobody could be asked for them, not because there are none.</summary>
        public bool GamesFailed;

        public string RiotId => TagLine.Length > 0 ? GameName + "#" + TagLine : GameName;
        public int Games => Wins >= 0 && Losses >= 0 ? Wins + Losses : 0;

        public PlayerProfile Copy()
        {
            var copy = (PlayerProfile)MemberwiseClone();
            copy.Recent = new List<GameSummary>(Recent);
            copy.Champions = new List<ChampionRecord>(Champions);
            return copy;
        }
    }

    sealed class GameSummary
    {
        public long MatchId;
        public long ChampionId;
        public bool Win;
        public int Kills, Deaths, Assists;
        public long CreatedMs;       // Unix ms
        public int DurationSec;
        public int QueueId;          // 0 when unknown
        /// <summary>LCU position name (TOP, JUNGLE, MIDDLE, BOTTOM, UTILITY) or "".</summary>
        public string Position = "";
    }

    sealed class ChampionRecord
    {
        public long ChampionId;
        public int Games, Wins;
        public int Kills, Deaths, Assists;   // totals over Games
        public double WinRate => Games > 0 ? 100.0 * Wins / Games : 0;
    }

    /// <summary>Someone in the lobby, champ select or game, before anything is known about them.</summary>
    sealed class PlayerSlot
    {
        public string GameName = "";
        public string TagLine = "";
        public string Puuid = "";
        public long ChampionId;              // 0 until hovered or picked
        public bool ChampionLocked;
        /// <summary>LCU position name or "".</summary>
        public string Position = "";
        public bool IsLocalPlayer;
        public bool Enemy;
        /// <summary>Stable across updates of one lobby/champ select/game (e.g. "ally:3").</summary>
        public string Key = "";
    }

    /// <summary>An item (or item set) with how often it was built and how that went.</summary>
    sealed class BuildOption
    {
        public List<long> Ids = new List<long>();
        public long Games, Wins;
        public double WinRate => Games > 0 ? 100.0 * Wins / Games : 0;
    }

    sealed class Matchup
    {
        public long ChampionId;              // the opponent
        public long Games, Wins;             // wins of the champion the data is about
        public double WinRate => Games > 0 ? 100.0 * Wins / Games : 0;
    }

    /// <summary>u.gg's most played build for a champion in one role.</summary>
    sealed class ChampionBuild
    {
        public long ChampionId;
        /// <summary>LCU position name the build is for.</summary>
        public string Position = "";
        /// <summary>Every role with real play, most played first (LCU position names).</summary>
        public List<string> Positions = new List<string>();
        public string Patch = "";
        public long Games, Wins;

        public UggRunes.RunePage Runes;
        public long RuneWins;
        public BuildOption Spells;           // two summoner spell ids
        public BuildOption Starting;
        public BuildOption Core;
        public List<BuildOption> Fourth = new List<BuildOption>();
        public List<BuildOption> Fifth = new List<BuildOption>();
        public List<BuildOption> Sixth = new List<BuildOption>();
        /// <summary>18 letters, e.g. Q E W Q ...</summary>
        public List<string> SkillOrder = new List<string>();
        /// <summary>Which ability to max first, e.g. "QEW".</summary>
        public string SkillPriority = "";

        public double WinRate => Games > 0 ? 100.0 * Wins / Games : 0;
    }

    /// <summary>How a champion does in a role overall, and who beats it.</summary>
    sealed class ChampionMeta
    {
        public long ChampionId;
        public string Position = "";
        public long Games, Wins;
        public double PickRate;              // percent
        public int Rank, RankOf;             // e.g. 5th of 62 in the role; 0 when unknown
        public List<Matchup> WorstAgainst = new List<Matchup>();   // lowest win rate first
        public double WinRate => Games > 0 ? 100.0 * Wins / Games : 0;
    }

    [Flags]
    enum ExportParts { Runes = 1, Items = 2, Spells = 4, All = Runes | Items | Spells }
}
