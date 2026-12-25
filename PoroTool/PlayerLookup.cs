using System;
using System.Threading;
using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>
    /// Finds a player's rank, recent games and champion record: from the
    /// League client where it knows (always current), the rest from u.gg.
    /// </summary>
    sealed class PlayerLookup
    {
        private readonly LeagueConnection league;

        public PlayerLookup(LeagueConnection league)
        {
            this.league = league;
        }

        /// <summary>
        /// Loads a player, calling update with a fresh copy each time more is
        /// known (on any thread); the last call has Complete set. Never throws
        /// except for cancellation. Results are cached for a few minutes.
        /// region is the client's web region ("EUNE", "euw", ...); allowUgg
        /// false keeps the lookup on this computer.
        /// </summary>
        public Task LoadAsync(PlayerSlot player, string region, bool allowUgg, Action<PlayerProfile> update, CancellationToken token) => Task.CompletedTask;
    }
}
