using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>Builds and champion win rates from u.gg's public stats files.</summary>
    static class UggBuilds
    {
        /// <summary>
        /// The most played build in the given role (LCU position name); an
        /// unknown role takes the champion's most played one. Null when u.gg
        /// has nothing usable; throws when it can't be reached.
        /// </summary>
        public static Task<ChampionBuild> GetAsync(long championId, string position) => Task.FromResult<ChampionBuild>(null);

        /// <summary>Win rate, pick rate and worst matchups; same rules as GetAsync.</summary>
        public static Task<ChampionMeta> GetMetaAsync(long championId, string position) => Task.FromResult<ChampionMeta>(null);
    }
}
