using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace PoroTool
{
    public partial class MainForm : Form
    {
        private enum StatusKind { Info, Success, Error }

        private LeagueConnection league;

        public MainForm()
        {
            InitializeComponent();
            Icon = new Icon(typeof(MainForm), "logo.ico");
            InitShell();
            if (DevMode.Background)
            {
                StartPosition = FormStartPosition.Manual;
                var screen = Array.Find(Screen.AllScreens, other => !other.Primary) ?? Screen.PrimaryScreen;
                Location = new Point(screen.WorkingArea.X + 20, screen.WorkingArea.Y + 20);
                ShowInTaskbar = false;
                Shown += (s, e) => SendToBack();
            }
        }

        protected override bool ShowWithoutActivation => DevMode.Background;

        private static Image LoadEmbeddedIcon(string name)
        {
            using (var full = new Bitmap(typeof(MainForm), name))
                return new Bitmap(full, new Size(18, 18));
        }

        private void MainForm_Load(object sender, EventArgs e)
        {
            InitializeApp();
        }

        /// <summary>
        /// Sets everything up once - from Load when the window opens, or right
        /// away when it starts hidden in the tray (Load doesn't fire then).
        /// </summary>
        private void InitializeApp()
        {
            if (appInitialized) return;
            appInitialized = true;
            Anim.Attach(this);

            league = new LeagueConnection();
            league.OnConnected += () =>
                SetStatusSafe(RestartDodgeWindowOpen ? "League is back after the dodge." : "Connected to the League client.", StatusKind.Success);
            league.OnConnected += OnShellConnected;
            league.OnDisconnected += () =>
            {
                if (RestartDodgeWindowOpen) SetStatusSafe("Dodged - League is restarting...", StatusKind.Info);
                else SetStatusSafe("League client closed. Waiting for it to come back...", StatusKind.Error);
            };
            InitLive();
            InitTray();
            InitDiscord();
            InitUpdates();
            SetStatus("Waiting for the League client...");
            ShowTab(DevMode.StartTab.Length > 0 ? DevMode.StartTab : "Live");
        }

        private void SetStatus(string message, StatusKind kind = StatusKind.Info)
        {
            messageLabel.Text = message;
            messageLabel.ForeColor = kind == StatusKind.Success ? Theme.Success
                                   : kind == StatusKind.Error ? Theme.Error
                                   : Theme.TextMuted;
        }

        private void SetStatusSafe(string message, StatusKind kind = StatusKind.Info)
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)(() => SetStatus(message, kind)));
                return;
            }
            SetStatus(message, kind);
        }

        private bool EnsureConnected()
        {
            if (league.IsConnected) return true;

            SetStatus("Not connected to the League client. Log in first and give it a few seconds; running Poro Tool as admin can help too.", StatusKind.Error);
            return false;
        }

        private void OpenDiscordProfile()
        {
            System.Diagnostics.Process.Start("https://discord.com/users/599000053956476937");
        }

        private void OpenGitHubPage()
        {
            System.Diagnostics.Process.Start("https://github.com/xKazio/PoroTool");
        }

        private void ShowLegalNote()
        {
            MessageBox.Show("Poro Tool isn't endorsed by Riot Games and doesn't reflect the views or opinions of Riot Games " +
                            "or anyone officially involved in producing or managing League of Legends. League of Legends and " +
                            "Riot Games are trademarks or registered trademarks of Riot Games, Inc. League of Legends © Riot Games, Inc.");
        }
    }
}
