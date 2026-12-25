using System.Threading.Tasks;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>Builds tab: look up any champion's u.gg build and export it into the client.</summary>
    public partial class MainForm
    {
        private void BuildBuildsView(Panel panel)
        {
        }

        /// <summary>Writes the chosen parts of a build into the League client and reports in the status bar.</summary>
        private Task ExportBuildAsync(ChampionBuild build, ExportParts parts) => Task.CompletedTask;
    }
}
