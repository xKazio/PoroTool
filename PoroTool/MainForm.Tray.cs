using System;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PoroTool
{
    /// <summary>
    /// Running in the background, the way Discord does: an icon in the
    /// notification area, closing the window hides it there (optional), and
    /// an opt-in "start with Windows" entry that starts it hidden.
    /// </summary>
    public partial class MainForm
    {
        /// <summary>Command-line switch the autostart entry uses: start hidden in the tray.</summary>
        public const string TrayArgument = "--tray";

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "PoroTool";

        private NotifyIcon trayIcon;
        private bool startHidden;
        private bool exiting;
        private bool trayHintShown;
        private bool appInitialized;
        private Action trayBalloonClick;

        /// <summary>Starts the window hidden in the tray (used by the autostart entry).</summary>
        public MainForm(bool startHidden) : this()
        {
            this.startHidden = startHidden;
        }

        private void InitTray()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open Poro Tool", null, (s, e) => ShowFromTray());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (s, e) => ExitFromTray());

            trayIcon = new NotifyIcon
            {
                Icon = Icon,
                Text = "Poro Tool",
                ContextMenuStrip = menu,
                Visible = !DevMode.Active   // test runs get killed, and Windows would keep each one's icon
            };
            trayIcon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowFromTray(); };
            trayIcon.BalloonTipClicked += (s, e) =>
            {
                var action = trayBalloonClick;
                trayBalloonClick = null;
                if (action != null) action(); else ShowFromTray();
            };
            trayIcon.BalloonTipClosed += (s, e) => trayBalloonClick = null;

            FormClosing += MainForm_FormClosing;
            FormClosed += (s, e) => { trayIcon.Visible = false; trayIcon.Dispose(); };

            // An autostart entry left over from where the exe used to be is
            // pointed at the current location.
            if (!DevMode.Active && IsAutostartEnabled() && !AutostartPointsHere()) SetAutostart(true);
        }

        /// <summary>
        /// Keeps the window from showing when it starts hidden in the tray.
        /// The handle is still created and the app set up, so everything runs
        /// in the background exactly as with the window open.
        /// </summary>
        protected override void SetVisibleCore(bool value)
        {
            if (startHidden && value)
            {
                value = false;
                if (!IsHandleCreated)
                {
                    CreateHandle();
                    InitializeApp();
                }
            }
            base.SetVisibleCore(value);
        }

        private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (exiting || e.CloseReason != CloseReason.UserClosing || !liveSettings.CloseToTray) return;

            e.Cancel = true;
            Hide();
            if (!trayHintShown)
            {
                trayHintShown = true;
                ShowTrayBalloon("Poro Tool is still running", "It keeps working in the background. Right-click the icon here to exit.", null);
            }
        }

        /// <summary>Brings the window back from the tray (or to the front).</summary>
        public void ShowFromTray()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)ShowFromTray); } catch { }
                return;
            }

            startHidden = false;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        private void ExitFromTray()
        {
            exiting = true;
            Close();
        }

        private void ShowTrayBalloon(string title, string text, Action onClick)
        {
            if (trayIcon == null) return;
            trayBalloonClick = onClick;
            trayIcon.ShowBalloonTip(5000, title, text, ToolTipIcon.Info);
        }

        // ---------- Autostart ----------

        private static string AutostartCommand => "\"" + Application.ExecutablePath + "\" " + TrayArgument;

        private static bool IsAutostartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath))
                    return key?.GetValue(RunValueName) is string value && value.Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool AutostartPointsHere()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath))
                    return string.Equals(key?.GetValue(RunValueName) as string, AutostartCommand, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return true;
            }
        }

        /// <summary>Adds or removes the current user's "start with Windows" entry.</summary>
        private static bool SetAutostart(bool enabled)
        {
            if (DevMode.Active) return true;
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (enabled) key.SetValue(RunValueName, AutostartCommand);
                    else key.DeleteValue(RunValueName, false);
                }
                Log.Write("autostart " + (enabled ? "on" : "off"));
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("autostart change failed: " + ex.Message);
                return false;
            }
        }

        // ---------- View ----------

        private void BuildSettingsView(Panel panel)
        {
            ShowCards(panel, BuildStartupCard(), BuildPlayerDataCard(), BuildAboutCard());
        }

        private Card BuildStartupCard()
        {
            var card = new Card("Startup");
            FitToCard(card);

            var autostart = new RowSwitch { Checked = IsAutostartEnabled() };
            autostart.CheckedChanged += (s, e) =>
            {
                if (SetAutostart(autostart.Checked))
                    SetStatus(autostart.Checked ? "Poro Tool will start with Windows, in the tray." : "Poro Tool won't start with Windows.", StatusKind.Success);
                else
                    SetStatus("Couldn't change the Windows startup entry.", StatusKind.Error);
            };

            var closeToTray = new RowSwitch { Checked = liveSettings.CloseToTray };
            closeToTray.CheckedChanged += (s, e) => { liveSettings.CloseToTray = closeToTray.Checked; liveSettings.Save(); };

            card.Body.Controls.Add(MakeSwitchRow(autostart, "Start Poro Tool with Windows"));
            card.Body.Controls.Add(MakeCardText(
                "It starts hidden in the notification area (next to the clock), so auto-accept, Ragequeue automations " +
                "and the Discord status work as soon as you open League."));
            card.Body.Controls.Add(MakeSwitchRow(closeToTray, "Closing the window keeps Poro Tool running in the tray"));
            card.Body.Controls.Add(MakeCardText(
                "Click the tray icon to open the window again; right-click it and choose Exit to quit."));
            return card;
        }

        private Card BuildPlayerDataCard()
        {
            var card = new Card("Player data");
            FitToCard(card);

            var uggStats = new RowSwitch { Checked = liveSettings.UggPlayerStats };
            uggStats.CheckedChanged += (s, e) => { liveSettings.UggPlayerStats = uggStats.Checked; liveSettings.Save(); };

            card.Body.Controls.Add(MakeSwitchRow(uggStats, "Look up win rates and champion records on u.gg"));
            card.Body.Controls.Add(MakeCardText(
                "Ranks and recent games come from your League client. For the rest, the players' Riot IDs are sent to u.gg. " +
                "Off: only what the client knows is shown."));
            return card;
        }

        private Card BuildAboutCard()
        {
            var card = new Card("About");
            FitToCard(card);

            const int logoSize = 48;
            Bitmap picture;
            using (var icon = new Icon(typeof(MainForm), "logo.ico"))
            using (var large = new Icon(icon, logoSize, logoSize))
                picture = large.ToBitmap();
            var logo = new PictureBox { Image = picture, SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(0, 0, logoSize, logoSize) };
            logo.Disposed += (s, e) => picture.Dispose();
            var name = MakeHeading("Poro Tool " + UpdateChecker.CurrentVersion);
            name.Location = new Point(logoSize + 10, 5);
            name.Font = Theme.TitleFont;
            var tagline = new Label { Text = "Companion app for League of Legends", AutoSize = true, Font = Theme.StatusFont, ForeColor = Theme.TextMuted, Location = new Point(logoSize + 11, 27) };
            var title = new FitPanel { Margin = new Padding(0, 0, 0, Theme.Space3) };
            title.Controls.AddRange(new Control[] { logo, name, tagline });
            title.Fit = width => title.Size = new Size(width, logoSize);

            var discordButton = new PoroButton { Text = "Discord" };
            Theme.StyleSocialButton(discordButton, Theme.DiscordBrand, Theme.DiscordBrandHover, LoadEmbeddedIcon("discord.png"));
            discordButton.Click += (s, e) => OpenDiscordProfile();
            discordButton.Disposed += (s, e) => discordButton.Image?.Dispose();

            var gitHubButton = new PoroButton { Text = "GitHub" };
            Theme.StyleSocialButton(gitHubButton, Theme.GitHubBrand, Theme.GitHubBrandHover, LoadEmbeddedIcon("github.png"));
            gitHubButton.Click += (s, e) => OpenGitHubPage();
            gitHubButton.Disposed += (s, e) => gitHubButton.Image?.Dispose();

            var updateButton = new PoroButton { Text = "Check for updates" };
            Theme.StyleButton(updateButton);
            updateButton.Click += async (s, e) =>
            {
                SetStatus("Checking for updates...");
                bool answered = await CheckForUpdatesAsync();
                if (IsDisposed) return;
                if (!answered) SetStatus("Couldn't check for updates. Try again later.", StatusKind.Error);
                else if (updateLink.Visible) SetStatus(updateLink.Text + ".", StatusKind.Success);
                else SetStatus("You have the latest version.", StatusKind.Success);
            };

            var legalButton = new PoroButton { Text = "Legal note" };
            Theme.StyleButton(legalButton);
            legalButton.Click += (s, e) => ShowLegalNote();

            card.Body.Controls.Add(title);
            card.Body.Controls.Add(MakeButtonRow(discordButton, gitHubButton));
            card.Body.Controls.Add(MakeButtonRow(updateButton, legalButton));
            return card;
        }
    }
}
