using System;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// Compact u.gg build for one champion - runes, spells, items - with
    /// arrows to step through its roles and an export button. Sits on the
    /// right of the Live tab.
    /// </summary>
    sealed class BuildPanel : Control
    {
        /// <param name="export">Writes the build into the League client.</param>
        public BuildPanel(Func<ChampionBuild, ExportParts, Task> export)
        {
        }

        /// <summary>Shows the build for a champion (0 clears it) in a role ("" = its most played one).</summary>
        public void ShowChampion(long championId, string position)
        {
        }
    }
}
