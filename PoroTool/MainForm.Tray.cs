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
                Visible = true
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
            if (IsAutostartEnabled() && !AutostartPointsHere()) SetAutostart(true);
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

        private void settingsButton_Click(object sender, EventArgs e)
        {
            ShowFeatureView(BuildSettingsView, requireConnection: false);
        }

        private void BuildSettingsView(Panel panel)
        {
            var layout = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true
            };

            layout.Controls.Add(MakeHeading("Settings"));

            var autostart = new CheckBox { Text = "Start Poro Tool with Windows", Checked = IsAutostartEnabled(), Margin = new Padding(0, 4, 0, 4) };
            Theme.StyleCheckBox(autostart);
            autostart.CheckedChanged += (s, e) =>
            {
                if (SetAutostart(autostart.Checked))
                    SetStatus(autostart.Checked ? "Poro Tool will start with Windows, in the tray." : "Poro Tool won't start with Windows.", StatusKind.Success);
                else
                    SetStatus("Couldn't change the Windows startup entry.", StatusKind.Error);
            };

            var closeToTray = new CheckBox { Text = "Closing the window keeps Poro Tool running in the tray", Checked = liveSettings.CloseToTray, Margin = new Padding(0, 8, 0, 4) };
            Theme.StyleCheckBox(closeToTray);
            closeToTray.CheckedChanged += (s, e) => { liveSettings.CloseToTray = closeToTray.Checked; liveSettings.Save(); };

            layout.Controls.Add(autostart);
            layout.Controls.Add(MakeMutedLabel(
                "It starts hidden in the notification area (next to the clock), so auto-accept, Ragequeue automations " +
                "and the Discord status work as soon as you open League.", 460));
            layout.Controls.Add(closeToTray);
            layout.Controls.Add(MakeMutedLabel(
                "Click the tray icon to open the window again; right-click it and choose Exit to quit.", 460));
            panel.Controls.Add(layout);
        }

        /// <summary>Adds a "Settings" button next to "Legal note" at the bottom of the sidebar.</summary>
        private void AddSettingsButton()
        {
            var settingsButton = new Button { Text = "Settings", Size = new Size(95, 26), Margin = new Padding(0, 0, 6, 0) };
            Theme.StyleTextButton(settingsButton);
            settingsButton.Click += settingsButton_Click;

            int index = sidebarBottom.Controls.GetChildIndex(legalNoteButton);
            var row = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0),
                Size = new Size(196, 26),
                BackColor = Theme.Sidebar
            };
            sidebarBottom.Controls.Remove(legalNoteButton);
            legalNoteButton.Size = new Size(95, 26);
            row.Controls.Add(settingsButton);
            row.Controls.Add(legalNoteButton);
            sidebarBottom.Controls.Add(row);
            sidebarBottom.Controls.SetChildIndex(row, index);
        }
    }
}
