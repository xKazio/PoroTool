using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// The window frame: the tab strip on top and switching between views.
    /// A view is a method that fills featurePanel; it is built when its tab is
    /// opened and disposed when another one is.
    /// </summary>
    public partial class MainForm
    {
        private sealed class ViewTab
        {
            public string Title;
            public Action<Panel> Build;
            /// <summary>The view reads from the League client as soon as it opens.</summary>
            public bool NeedsLeague;
            /// <summary>The view animates its own arrival, so the shared one is skipped.</summary>
            public bool OwnEntrance;
        }

        private List<ViewTab> tabs;
        private int currentTab = -1;
        private bool waitingForLeague;       // the current tab shows the "start League" card instead of its view
        private CancellationTokenSource viewCts;

        private void InitShell()
        {
            Theme.DarkTitleBar(this);
            BackColor = Theme.Canvas;
            header.BackColor = Theme.Sidebar;
            tabStrip.BackColor = Theme.Sidebar;
            featurePanel.BackColor = Theme.Canvas;
            Theme.SetDoubleBuffered(featurePanel);
            statusStrip.BackColor = Theme.Sidebar;
            statusDivider.BackColor = Theme.Hairline;
            messageLabel.Font = Theme.StatusFont;
            messageLabel.ForeColor = Theme.TextMuted;

            tabs = new List<ViewTab>
            {
                new ViewTab { Title = "Live", Build = BuildLiveView, OwnEntrance = true },
                new ViewTab { Title = "Builds", Build = BuildBuildsView, OwnEntrance = true },
                new ViewTab { Title = "Ragequeue", Build = BuildRagequeueView },
                new ViewTab { Title = "Loot", Build = BuildLootView, NeedsLeague = true },
                new ViewTab { Title = "Profile", Build = BuildProfileView, NeedsLeague = true },
                new ViewTab { Title = "Background", Build = BuildBackgroundView, NeedsLeague = true },
                new ViewTab { Title = "Friends", Build = BuildFriendsView, NeedsLeague = true },
                new ViewTab { Title = "Buy champions", Build = BuildBuyChampionsView, NeedsLeague = true },
                new ViewTab { Title = "Purchase dates", Build = BuildPurchaseDatesView, NeedsLeague = true },
                new ViewTab { Title = "Discord", Build = BuildDiscordView },
                new ViewTab { Title = "API console", Build = BuildApiConsoleView },
                new ViewTab { Title = "Settings", Build = BuildSettingsView },
            };
            tabStrip.SetTabs(tabs.ConvertAll(t => t.Title));
            tabStrip.TabClicked += ShowTab;
        }

        private void ShowTab(string title) => ShowTab(tabs.FindIndex(t => t.Title == title));

        private void ShowTab(int index)
        {
            if (index < 0 || index >= tabs.Count) return;
            var tab = tabs[index];
            bool switching = index != currentTab;
            currentTab = index;

            // What the last view said is about that view; messages from the automations stay.
            if (switching && statusFromView) ShowConnectionStatus();

            ResetViewFields();
            viewCts?.Cancel();
            viewCts = new CancellationTokenSource();

            Repaint.Once(featurePanel, () =>
            {
                featurePanel.SuspendLayout();
                DisposeFeatureControls();
                ImageCache.ClearSplashCache();
                waitingForLeague = tab.NeedsLeague && !roster.KnowsSelf;
                if (waitingForLeague) BuildWaitingView(featurePanel, tab.Title);
                else tab.Build(featurePanel);
                featurePanel.ResumeLayout(true);
            });

            // Only now: the underline would glide while the thread is still busy building, and arrive in one jump.
            tabStrip.Selected = index;
            tabStrip.Update();

            if (switching && (waitingForLeague || !tab.OwnEntrance)) ViewReveal.Play(featurePanel);
        }

        /// <summary>Opens the tab the user is waiting on once an account is logged in; before that the client has no answers.</summary>
        private void OnLoggedIn()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)OnLoggedIn); } catch { }
                return;
            }
            if (waitingForLeague) ShowTab(currentTab);
        }

        /// <summary>Drops the references views keep to their own controls.</summary>
        private void ResetViewFields()
        {
            liveBoard = null;
            liveBuildPanel = null;
            revealPhaseLabel = null;
            dodgeArmCheckBox = null;
            discordStateLabel = null;
            autoDodgeCheckBox = null;
            outputPanel = null;
            processOptions = null;
        }

        private void DisposeFeatureControls()
        {
            // Controls.Clear() alone leaks window handles. The controls are
            // disposed, but never the images they show: those belong to ImageCache.
            while (featurePanel.Controls.Count > 0)
            {
                var control = featurePanel.Controls[0];
                featurePanel.Controls.RemoveAt(0);
                control.Dispose();
            }
        }

        private void BuildWaitingView(Panel panel, string title)
        {
            var label = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = Theme.RowFont,
                ForeColor = Theme.TextMuted,
                UseMnemonic = false,
                Text = title + " needs the League client.\nStart League and log in - this opens by itself."
            };
            panel.Controls.Add(label);
        }
    }
}
