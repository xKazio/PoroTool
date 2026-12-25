using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// The tab strip on top and switching between views. A view is a method that
    /// fills a panel. It is built once - ahead of time, while nothing else is
    /// going on - and then only shown and hidden, so a tab opens with
    /// everything already on it. Views with data from the League client are
    /// built anew for another account, after a game, and when they get old.
    /// </summary>
    public partial class MainForm
    {
        private sealed class ViewTab
        {
            public string Title;
            public Glyph Icon;
            public Action<Panel> Build;
            /// <summary>The view reads from the League client as soon as it opens.</summary>
            public bool NeedsLeague;
            /// <summary>Called when the tab comes into view again, or goes out of it.</summary>
            public Action Shown, Hidden;
            /// <summary>Forgets the references the form keeps to the view's controls.</summary>
            public Action Dropped;

            public Panel Host;                       // null until built
            public CancellationTokenSource Life;     // ends when the view is thrown away
            public DateTime BuiltUtc;
        }

        private List<ViewTab> tabs;
        private int currentTab = -1;
        private bool waitingForLeague;       // the current tab shows the "start League" card instead of its view
        private CancellationTokenSource viewCts;   // of the view being built or on screen
        private static readonly TimeSpan OldView = TimeSpan.FromMinutes(5);

        private void InitShell()
        {
            Theme.DarkTitleBar(this);   // still colours the frame's edge
            InitFrame();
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
                new ViewTab { Title = "Live", Icon = Glyph.Live, Build = BuildLiveView, Shown = ShowLive, Hidden = HideLive, Dropped = () => { liveBoard = null; liveBuildPanel = null; liveLayout = null; revealPhaseLabel = null; dodgeArmCheckBox = null; } },
                new ViewTab { Title = "Ragequeue", Icon = Glyph.Bolt, Build = BuildRagequeueView, Dropped = () => autoDodgeCheckBox = null },
                new ViewTab { Title = "Loot", Icon = Glyph.Chest, Build = BuildLootView, NeedsLeague = true, Dropped = () => { outputPanel = null; processOptions = null; lootCache = null; } },
                new ViewTab { Title = "Profile", Icon = Glyph.Badge, Build = BuildProfileView, NeedsLeague = true },
                new ViewTab { Title = "Background", Icon = Glyph.Picture, Build = BuildBackgroundView, NeedsLeague = true },
                new ViewTab { Title = "Friends", Icon = Glyph.Friends, Build = BuildFriendsView, NeedsLeague = true },
                new ViewTab { Title = "Buy champions", Icon = Glyph.Coin, Build = BuildBuyChampionsView, NeedsLeague = true },
                new ViewTab { Title = "Purchase dates", Icon = Glyph.Calendar, Build = BuildPurchaseDatesView, NeedsLeague = true },
                new ViewTab { Title = "Discord", Icon = Glyph.Chat, Build = BuildDiscordView, Dropped = () => discordStateLabel = null },
                new ViewTab { Title = "API console", Icon = Glyph.Console, Build = BuildApiConsoleView },
                new ViewTab { Title = "Settings", Icon = Glyph.Sliders, Build = BuildSettingsView },
            };
            // The last one, the settings, has its own button next to the window buttons.
            tabStrip.SetTabs(tabs.GetRange(0, tabs.Count - 1).ConvertAll(t => (t.Title, t.Icon)));
            tabStrip.TabClicked += OpenTab;
        }

        private void ShowTab(string title) => ShowTab(tabs.FindIndex(t => t.Title == title));

        /// <summary>A click on a tab: opens it, or loads it again when it is the open one.</summary>
        private void OpenTab(int index)
        {
            var tab = tabs[index];
            if (index == currentTab && tab.NeedsLeague && !Working) Drop(tab);
            ShowTab(index);
        }

        /// <summary>Something is being bought, crafted or removed: its view has to stay.</summary>
        private bool Working => processingLoot || buyingChampions || removingFriends;

        private void ShowTab(int index)
        {
            if (index < 0 || index >= tabs.Count) return;
            var tab = tabs[index];
            var before = currentTab >= 0 ? tabs[currentTab] : null;
            bool switching = index != currentTab;

            // What the last view said is about that view; messages from the automations stay.
            if (switching && statusFromView) ShowConnectionStatus();

            waitingForLeague = tab.NeedsLeague && !roster.KnowsSelf;
            if (tab.Host != null && !Working && tab.NeedsLeague && (waitingForLeague || DateTime.UtcNow - tab.BuiltUtc > OldView)) Drop(tab);
            bool built = tab.Host != null;
            currentTab = index;

            Repaint.Once(featurePanel, () =>
            {
                if (!built) Build(tab, waitingForLeague);
                viewCts = tab.Life;
                tab.Host.Visible = true;
                tab.Host.BringToFront();
                if (switching && before?.Host != null) before.Host.Visible = false;
            });
            if (switching) before?.Hidden?.Invoke();
            if (built && switching) tab.Shown?.Invoke();

            // Only now: the underline would glide while the thread is still busy building, and arrive in one jump.
            tabStrip.Selected = index < tabs.Count - 1 ? index : -1;
            settingsButton.Selected = index == tabs.Count - 1;
            tabStrip.Update();

            if (switching) ViewReveal.Play(featurePanel);
            prepareTimer?.Start();
        }

        private void Build(ViewTab tab, bool waiting)
        {
            tab.Life = new CancellationTokenSource();
            tab.BuiltUtc = DateTime.UtcNow;
            viewCts = tab.Life;
            tab.Host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Canvas };
            Theme.SetDoubleBuffered(tab.Host);
            featurePanel.SuspendLayout();
            tab.Host.SuspendLayout();
            featurePanel.Controls.Add(tab.Host);
            // The final size first, so the view lays itself out once.
            tab.Host.Bounds = featurePanel.DisplayRectangle;
            if (waiting) BuildWaitingView(tab.Host, tab.Title);
            else tab.Build(tab.Host);
            tab.Host.ResumeLayout(true);
            featurePanel.ResumeLayout(true);
        }

        /// <summary>Throws a view away; it is built anew when its tab is opened.</summary>
        private void Drop(ViewTab tab)
        {
            if (tab.Host == null) return;
            tab.Life.Cancel();
            tab.Dropped?.Invoke();
            var host = tab.Host;
            tab.Host = null;
            // Disposes the controls, but never the images they show: those belong to ImageCache.
            host.Dispose();
        }

        /// <summary>Drops what the client told us, except the view on screen unless it is asked for.</summary>
        private void DropLeagueViews(bool current)
        {
            if (Working) return;
            foreach (var tab in tabs)
                if (tab.NeedsLeague && (current || tabs[currentTab] != tab)) Drop(tab);
        }

        // ---------- Ahead of time ----------

        private System.Windows.Forms.Timer prepareTimer;

        /// <summary>
        /// Builds the tabs that haven't been opened yet one at a time, in
        /// moments when nobody is doing anything with the window.
        /// </summary>
        private void InitPreparing()
        {
            prepareTimer = new System.Windows.Forms.Timer { Interval = 700 };
            prepareTimer.Tick += (s, e) =>
            {
                if (!Visible || WindowState == FormWindowState.Minimized || currentPhase == "InProgress") return;
                if (MouseButtons != MouseButtons.None || Anim.Busy || Working || OwnedForms.Length > 0) return;

                var next = tabs.Find(t => t.Host == null && (!t.NeedsLeague || roster.KnowsSelf));
                if (next == null) { prepareTimer.Stop(); return; }

                var onScreen = viewCts;
                Repaint.Once(featurePanel, () =>
                {
                    Build(next, waiting: false);
                    next.Host.SendToBack();      // behind the open one; being visible is what creates its windows
                    next.Host.Visible = false;
                });
                next.Hidden?.Invoke();
                viewCts = onScreen;
            };
            prepareTimer.Start();
        }

        /// <summary>Someone is logged in: everything known about an earlier account goes, and a tab that was waiting opens.</summary>
        private void OnLoggedIn()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)OnLoggedIn); } catch { }
                return;
            }
            DropLeagueViews(current: true);
            if (tabs[currentTab].Host == null) ShowTab(currentTab);
            prepareTimer?.Start();
        }

        private bool inLobby, inChampSelect, inGame;

        /// <summary>
        /// Entering a lobby or champ select brings up the Live tab, once; whoever
        /// goes somewhere else after that stays there.
        /// </summary>
        private void FollowPhase(string phase)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)(() => FollowPhase(phase))); } catch { }
                return;
            }

            bool lobby = phase == "Lobby" || phase == "Matchmaking" || phase == "ReadyCheck", select = phase == "ChampSelect", game = phase == "InProgress";
            bool entered = lobby && !inLobby && !inChampSelect || select && !inChampSelect;
            if (inGame && !game) DropLeagueViews(current: false);   // loot and essence have changed
            (inLobby, inChampSelect, inGame) = (lobby, select, game);
            if (entered && tabs[currentTab].Title != "Live" && !Working && OwnedForms.Length == 0) ShowTab("Live");
            prepareTimer?.Start();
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
