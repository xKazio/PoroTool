using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// The window without the Windows title bar: the header with the tabs takes
    /// its place. The frame around it stays the real one, so resizing, snapping
    /// to the screen edges, the shadow, double click to maximise and the system
    /// menu (right click on the header) all keep working.
    /// </summary>
    public partial class MainForm
    {
        private const int WmNcCalcSize = 0x0083, WmNcHitTest = 0x0084;
        private const int HitClient = 1, HitCaption = 2, HitTop = 12;
        private const int ResizeBand = 5;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmNcCalcSize && m.WParam != IntPtr.Zero)
            {
                // Windows takes the title bar and the borders off; the part above is given back.
                int top = Marshal.ReadInt32(m.LParam, 4);
                base.WndProc(ref m);
                // Maximised, the frame hangs over the edge of the screen; the content must not.
                if (IsZoomed(Handle)) top += SystemInformation.FrameBorderSize.Height + SystemInformation.Border3DSize.Height * 2;
                Marshal.WriteInt32(m.LParam, 4, top);
                return;
            }

            // Other messages arrive in the middle of this one, so what it was before is kept.
            const int wmWindowPosChanged = 0x0047;
            bool before = windowMoving;
            windowMoving |= m.Msg == wmWindowPosChanged;
            try { base.WndProc(ref m); }
            finally { windowMoving = before; }
            if (m.Msg != WmNcHitTest || m.Result != (IntPtr)HitClient) return;

            var point = PointToClient(new Point(unchecked((int)m.LParam.ToInt64())));
            if (point.Y < ResizeBand && !IsZoomed(Handle)) m.Result = (IntPtr)HitTop;
            else if (point.Y < header.Height) m.Result = (IntPtr)HitCaption;
        }

        private bool windowMoving;

        /// <summary>
        /// When the window comes back from minimised, WinForms sets its size
        /// once more, worked out for a window with a title bar - it would grow
        /// every time. Windows has already put it where it was.
        /// </summary>
        protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
        {
            if (!windowMoving) base.SetBoundsCore(x, y, width, height, specified);
        }

        /// <summary>Logo left, settings and the window buttons right, the tabs in between.</summary>
        private void InitFrame()
        {
            // The size of the window, not of its content: from the content WinForms
            // would work it out with a title bar, again at every restore.
            Size = new Size(1296, 698);

            // In the middle of the main screen, wherever the mouse happens to be.
            var screen = Screen.PrimaryScreen.WorkingArea;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(screen.X + Math.Max(0, (screen.Width - Width) / 2), screen.Y + Math.Max(0, (screen.Height - Height) / 2));

            header.Controls.Add(new HeaderLogo { Dock = DockStyle.Left, Width = 46 });

            settingsButton = new HeaderButton(HeaderAction.Settings) { Dock = DockStyle.Right, AccessibleName = "Settings" };
            settingsButton.Click += (s, e) => ShowTab("Settings");
            var minimise = new HeaderButton(HeaderAction.Minimise) { Dock = DockStyle.Right, AccessibleName = "Minimise" };
            minimise.Click += (s, e) => SystemCommand(0xF020);
            var maximise = new HeaderButton(HeaderAction.Maximise) { Dock = DockStyle.Right, AccessibleName = "Maximise" };
            maximise.Click += (s, e) => SystemCommand(IsZoomed(Handle) ? 0xF120 : 0xF030);
            var close = new HeaderButton(HeaderAction.Close) { Dock = DockStyle.Right, AccessibleName = "Close" };
            close.Click += (s, e) => SystemCommand(0xF060);

            // Docking goes from the last control to the first, so the outermost one comes last.
            header.Controls.AddRange(new Control[] { settingsButton, minimise, maximise, close });
            header.Padding = Padding.Empty;

            Activated += (s, e) => ShowActive(true);
            Deactivate += (s, e) => ShowActive(false);
            void ShowActive(bool active)
            {
                foreach (Control control in header.Controls) if (control is HeaderButton button) button.WindowActive = active;
            }
        }

        private HeaderButton settingsButton;

        // Through the system, so Windows plays its own minimise and maximise animations.
        // Posted, not sent: Windows ignores these while a click still holds the mouse.
        private void SystemCommand(int command) => PostMessage(Handle, 0x0112, (IntPtr)command, IntPtr.Zero);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        private enum HeaderAction { Settings, Minimise, Maximise, Close }

        /// <summary>Holds the header together; for the mouse it is the window's title bar.</summary>
        private sealed class HeaderBar : Panel
        {
            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (m.Msg == WmNcHitTest) m.Result = (IntPtr)(-1);   // let the window underneath answer
            }
        }

        /// <summary>The poro in the corner; dragging it moves the window like the rest of the header.</summary>
        private sealed class HeaderLogo : Control
        {
            private readonly Bitmap mark;

            public HeaderLogo()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
                BackColor = Theme.Sidebar;
                using (var full = new Bitmap(typeof(MainForm), "mark.png"))
                {
                    mark = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(mark))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        g.DrawImage(full, new Rectangle(0, 0, 32, 32));
                    }
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(BackColor);
                e.Graphics.DrawImage(mark, 10, (Height - 32) / 2, 32, 32);
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (m.Msg == WmNcHitTest) m.Result = (IntPtr)(-1);   // let the window underneath answer
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) mark.Dispose();
                base.Dispose(disposing);
            }
        }

        private sealed class HeaderButton : Control
        {
            private readonly HeaderAction action;
            private readonly AnimatedValue hover;
            private bool pressed, active = true, selected;

            public HeaderButton(HeaderAction action)
            {
                this.action = action;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
                SetStyle(ControlStyles.Selectable, action == HeaderAction.Settings);
                TabStop = action == HeaderAction.Settings;
                AccessibleRole = AccessibleRole.PushButton;
                BackColor = Theme.Sidebar;
                Width = 44;
                hover = new AnimatedValue(this, 0, Theme.MotionFast, Invalidate);
            }

            public bool WindowActive { set { active = value; Invalidate(); } }
            /// <summary>The settings are what is on screen.</summary>
            public bool Selected { set { if (selected == value) return; selected = value; Invalidate(); } }

            protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover.To(1); }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); pressed = false; hover.To(0); }
            protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = e.Button == MouseButtons.Left; Invalidate(); }
            protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressed = false; Invalidate(); }
            protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
            protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) OnClick(EventArgs.Empty);
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                // The window's upper edge stays there to be dragged.
                if (m.Msg == WmNcHitTest && PointToClient(new Point(unchecked((int)m.LParam.ToInt64()))).Y < ResizeBand) m.Result = (IntPtr)(-1);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                bool close = action == HeaderAction.Close;
                var hot = close ? Color.FromArgb(0xD9, 0x3A, 0x4A) : Theme.SurfaceHover;
                g.Clear(Theme.Mix(BackColor, pressed ? Theme.Mix(hot, Color.Black, 0.15) : hot, hover.Value));

                var color = Theme.Mix(active ? Theme.TextMuted : Theme.Mix(Theme.TextMuted, BackColor, 0.4), close ? Color.White : Theme.TextPrimary, hover.Value);
                float x = (Width - 10) / 2, y = (Height - 10) / 2;
                using (var pen = new Pen(color, 1f))
                {
                    switch (action)
                    {
                        case HeaderAction.Settings:
                            if (selected) using (var bar = new SolidBrush(Theme.Pink)) g.FillRectangle(bar, 10, Height - 3, Width - 20, 3);
                            Glyphs.Paint(g, Glyph.Sliders, new RectangleF((Width - 16) / 2, (Height - 16) / 2, 16, 16), selected ? Theme.TextPrimary : color,
                                         selected ? Theme.Pink : color);
                            if (Focused && ShowFocusCues) Draw.Box(g, new Rectangle(4, 7, Width - 8, Height - 14), Theme.Cut, Color.Transparent, Theme.Pink);
                            break;
                        case HeaderAction.Minimise:
                            g.DrawLine(pen, x, y + 5, x + 10, y + 5);
                            break;
                        case HeaderAction.Maximise:
                            // Two windows, one behind the other.
                            g.DrawLines(pen, new[] { new PointF(x + 3, y + 2), new PointF(x + 3, y), new PointF(x + 11, y), new PointF(x + 11, y + 8), new PointF(x + 9, y + 8) });
                            g.DrawRectangle(pen, x, y + 3, 8, 8);
                            break;
                        case HeaderAction.Close:
                            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                            using (var cross = new Pen(color, 1.3f))
                            {
                                g.DrawLine(cross, x, y, x + 10, y + 10);
                                g.DrawLine(cross, x + 10, y, x, y + 10);
                            }
                            break;
                    }
                }
            }
        }
    }
}
