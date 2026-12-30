using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>Drawing helpers shared by the custom-painted controls.</summary>
    static class Draw
    {
        /// <summary>
        /// The app's one shape: a rectangle with the top left and the bottom
        /// right corner cut off. A cut of half its size or more makes a circle.
        /// </summary>
        public static GraphicsPath CutPath(RectangleF r, float cut)
        {
            var path = new GraphicsPath();
            if (cut * 2 >= r.Width && cut * 2 >= r.Height) { path.AddEllipse(r); return path; }
            cut = Math.Min(cut, Math.Min(r.Width, r.Height) / 2.5f);
            if (cut <= 0) { path.AddRectangle(r); return path; }
            path.AddPolygon(new[]
            {
                new PointF(r.X + cut, r.Y), new PointF(r.Right, r.Y), new PointF(r.Right, r.Bottom - cut),
                new PointF(r.Right - cut, r.Bottom), new PointF(r.X, r.Bottom), new PointF(r.X, r.Y + cut)
            });
            return path;
        }

        /// <summary>Filled box with cut corners and an optional 1 px border (Color.Empty for none).</summary>
        public static void Box(Graphics g, Rectangle bounds, int cut, Color fill, Color border)
        {
            if (bounds.Width <= 1 || bounds.Height <= 1) return;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = CutPath(new RectangleF(bounds.X + 0.5f, bounds.Y + 0.5f, bounds.Width - 1, bounds.Height - 1), cut))
            {
                // Half a pixel wider on every side, so an unbordered box fills its bounds to the edge.
                if (fill.A > 0)
                    using (var brush = new SolidBrush(fill))
                    {
                        g.FillPath(brush, path);
                        if (fill.A == 255) using (var rim = new Pen(fill)) g.DrawPath(rim, path);
                    }
                if (!border.IsEmpty) using (var pen = new Pen(border)) g.DrawPath(pen, path);
            }
            g.SmoothingMode = old;
        }

        public const TextFormatFlags TextFlags = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding |
                                                 TextFormatFlags.SingleLine | TextFormatFlags.PreserveGraphicsClipping;

        /// <summary>One line of crisp text, ellipsized; vertically centred unless flags say otherwise.</summary>
        public static void Text(Graphics g, string text, Font font, Rectangle bounds, Color color,
                                TextFormatFlags align = TextFormatFlags.Left | TextFormatFlags.VerticalCenter)
        {
            if (string.IsNullOrEmpty(text) || bounds.Width <= 0) return;
            TextRenderer.DrawText(g, text, font, bounds, color, TextFlags | align);
        }

        public static int TextWidth(string text, Font font)
        {
            return string.IsNullOrEmpty(text) ? 0
                : TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        }

        /// <summary>A card's heading: capitals behind a short slanted stroke in the accent colour.</summary>
        public static void Title(Graphics g, string text, Rectangle bounds)
        {
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float y = bounds.Y + bounds.Height / 2f - 6;
            using (var brush = new SolidBrush(Theme.Pink))
                g.FillPolygon(brush, new[] { new PointF(bounds.X + 4, y), new PointF(bounds.X + 7, y), new PointF(bounds.X + 3, y + 12), new PointF(bounds.X, y + 12) });
            g.SmoothingMode = old;
            Text(g, text.ToUpperInvariant(), Theme.TabFont, new Rectangle(bounds.X + 13, bounds.Y, bounds.Width - 13, bounds.Height), Theme.TextPrimary);
        }

        /// <summary>Left or right chevron for the overflow arrows.</summary>
        public static void Chevron(Graphics g, Rectangle bounds, bool left, Color color)
        {
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float cx = bounds.X + bounds.Width / 2f, cy = bounds.Y + bounds.Height / 2f, s = left ? 1 : -1;
            using (var pen = new Pen(color, 1.8f) { LineJoin = LineJoin.Miter })
                g.DrawLines(pen, new[] { new PointF(cx + 3 * s, cy - 5), new PointF(cx - 3 * s, cy), new PointF(cx + 3 * s, cy + 5) });
            g.SmoothingMode = old;
        }
    }

    /// <summary>
    /// Stops a control and everything on it from painting while many of its
    /// children move, then paints once. Without it Windows copies pixels for
    /// every single move and combo boxes redraw themselves on every step.
    /// </summary>
    static class Repaint
    {
        public static void Once(Control control, Action change)
        {
            // Off means "not visible" to Windows, and on means visible again - so only for windows that are.
            bool hold = control.IsHandleCreated && control.Visible;
            if (hold) SendMessage(control.Handle, 0x000B, IntPtr.Zero, IntPtr.Zero);   // WM_SETREDRAW
            try { change(); }
            finally
            {
                if (hold)
                {
                    SendMessage(control.Handle, 0x000B, (IntPtr)1, IntPtr.Zero);
                    RedrawWindow(control.Handle, IntPtr.Zero, IntPtr.Zero, 0x0485);   // everything on it, with scroll bars
                }
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr window, IntPtr area, IntPtr region, uint flags);
    }

    /// <summary>
    /// Pictures for a custom-painted control: Get returns the icon if it is in
    /// memory and otherwise null while it loads in the background, calling
    /// loaded (on the UI thread, once per burst) when there is something new
    /// to draw. The images belong to ImageCache - never dispose them.
    /// </summary>
    sealed class LazyImages
    {
        private readonly Control owner;
        private readonly Action loaded;
        private readonly HashSet<string> requested = new HashSet<string>();
        private int notifyPending;

        public LazyImages(Control owner, Action loaded)
        {
            this.owner = owner;
            this.loaded = loaded;
        }

        public Image Get(string url, int width, int height, bool trim = false)
        {
            if (string.IsNullOrEmpty(url)) return null;
            var image = ImageCache.PeekIcon(url, width, height, trim);
            if (image != null) return image;
            // Asked for once per control; a picture that can't be loaded stays a placeholder.
            if (requested.Add(url + width + "x" + height + trim)) _ = LoadAsync(url, width, height, trim);
            return null;
        }

        private async System.Threading.Tasks.Task LoadAsync(string url, int width, int height, bool trim)
        {
            try
            {
                if (await ImageCache.GetIconAsync(url, width, height, CancellationToken.None, trim).ConfigureAwait(false) == null) return;
                if (Interlocked.Exchange(ref notifyPending, 1) != 0) return;
                await System.Threading.Tasks.Task.Delay(30).ConfigureAwait(false);   // icons arrive in bursts: one repaint for all
                if (owner.IsDisposed || !owner.IsHandleCreated) { Interlocked.Exchange(ref notifyPending, 0); return; }
                owner.BeginInvoke((Action)(() =>
                {
                    Interlocked.Exchange(ref notifyPending, 0);
                    if (!owner.IsDisposed) loaded();
                }));
            }
            catch { Interlocked.Exchange(ref notifyPending, 0); }
        }
    }

    /// <summary>
    /// Rounded button with a hover that fades instead of snapping. Takes its
    /// colours from the usual Button/FlatAppearance properties, so the
    /// Theme.Style* methods work on it unchanged.
    /// </summary>
    class PoroButton : Button
    {
        private readonly AnimatedValue hover;
        private bool pressed;

        public PoroButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            hover = new AnimatedValue(this, 0, Theme.MotionFast, Invalidate);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover.To(1); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover.To(0); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = true; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressed = false; Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var behind = Parent?.BackColor ?? Theme.Canvas;
            g.Clear(behind.A == 255 ? behind : Theme.Canvas);

            var fill = Theme.Mix(BackColor, FlatAppearance.MouseOverBackColor, hover.Value);
            if (pressed && Enabled) fill = FlatAppearance.MouseDownBackColor;
            var border = FlatAppearance.BorderSize > 0 ? FlatAppearance.BorderColor : Color.Empty;
            var text = ForeColor;
            if (!Enabled)
            {
                fill = Theme.Mix(BackColor, behind, 0.6);
                text = Theme.Mix(ForeColor, fill, 0.5);
                if (!border.IsEmpty) border = Theme.Mix(border, behind, 0.6);
            }

            Draw.Box(g, ClientRectangle, Theme.Cut, fill, border);
            if (Focused && ShowFocusCues)
            {
                var ring = ClientRectangle;
                ring.Inflate(-2, -2);
                Draw.Box(g, ring, Theme.Cut - 2, Color.Transparent, BackColor == Theme.Pink ? Theme.OnPink : Theme.Pink);
            }

            var content = new Rectangle(Padding.Left + 6, Padding.Top, Width - Padding.Horizontal - 12, Height - Padding.Vertical);
            if (Image != null)
            {
                int width = Image.Width + (Text.Length > 0 ? 7 + Draw.TextWidth(Text, Font) : 0);
                int x = content.X + Math.Max(0, (content.Width - width) / 2);
                g.DrawImage(Image, x, (Height - Image.Height) / 2, Image.Width, Image.Height);
                content = Rectangle.FromLTRB(x + Image.Width + 7, content.Top, content.Right, content.Bottom);
                Draw.Text(g, Text, Font, content, text);
                return;
            }

            bool left = TextAlign == ContentAlignment.MiddleLeft;
            Draw.Text(g, Text, Font, content, text,
                      (left ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter) | TextFormatFlags.VerticalCenter);
        }
    }

    /// <summary>A CheckBox drawn as a sliding switch. Drop-in: same events, same Checked, same keyboard.</summary>
    class ToggleSwitch : CheckBox
    {
        private const int TrackWidth = 34, TrackHeight = 18, TextGap = 9;
        private readonly AnimatedValue position;
        private readonly AnimatedValue hover;
        private Size textSize;      // measured once: a layout asks for the preferred size many times over

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.SupportsTransparentBackColor, true);
            position = new AnimatedValue(this, 0, Theme.MotionBase, Invalidate);
            hover = new AnimatedValue(this, 0, Theme.MotionFast, Invalidate);
        }

        protected override void OnCheckedChanged(EventArgs e)
        {
            // Before it is on screen (built with Checked = true) it starts in place.
            if (IsHandleCreated && Visible) position.To(Checked ? 1 : 0);
            else position.Set(Checked ? 1 : 0);
            base.OnCheckedChanged(e);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover.To(1); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover.To(0); }

        protected override void OnTextChanged(EventArgs e) { textSize = Size.Empty; base.OnTextChanged(e); }
        protected override void OnFontChanged(EventArgs e) { textSize = Size.Empty; base.OnFontChanged(e); }

        public override Size GetPreferredSize(Size proposed)
        {
            if (textSize.IsEmpty) textSize = new Size(Draw.TextWidth(DisplayText, Font), Font.Height);
            return new Size(TrackWidth + (Text.Length > 0 ? TextGap + textSize.Width + 4 : 2) + Padding.Horizontal,
                            Math.Max(TrackHeight + 4, textSize.Height + 4) + Padding.Vertical);
        }

        // The existing labels escape "&" for the mnemonic the stock control draws.
        private string DisplayText => Text.Replace("&&", "&");

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Control surface = Parent;
            while (surface != null && surface.BackColor.A < 255) surface = surface.Parent;
            g.Clear(BackColor.A == 255 ? BackColor : surface?.BackColor ?? Theme.Canvas);

            double on = position.Value;
            var track = new Rectangle(0, (Height - TrackHeight) / 2, TrackWidth, TrackHeight);
            var fill = Theme.Mix(Theme.Mix(Theme.SurfacePressed, Theme.Hairline, 0.3), Theme.Pink, on);
            fill = Theme.Mix(fill, Color.White, hover.Value * 0.08);
            if (!Enabled) fill = Theme.Mix(fill, Theme.Canvas, 0.5);
            Draw.Box(g, track, 5, fill, Focused && ShowFocusCues ? Theme.TextPrimary : Color.Empty);

            int knob = TrackHeight - 6, x = 3 + (int)Math.Round(on * (TrackWidth - knob - 6));
            Draw.Box(g, new Rectangle(x, track.Y + 3, knob, knob), 3, Theme.Mix(Theme.TextMuted, Theme.OnPink, on), Color.Empty);

            var text = new Rectangle(TrackWidth + TextGap, 0, Width - TrackWidth - TextGap, Height);
            Draw.Text(g, DisplayText, Font, text, Enabled ? ForeColor : Theme.TextMuted);
        }
    }

    /// <summary>
    /// ComboBox without the white frame and button Windows gives it: the border
    /// and arrow are drawn over the finished control. Style it with
    /// Theme.StyleComboBox like any other.
    /// </summary>
    class PoroComboBox : ComboBox
    {
        private bool hot;

        protected override void OnHandleCreated(EventArgs e)
        {
            // The items reach Windows one by one, over a millisecond each while its list may redraw.
            BeginUpdate();
            base.OnHandleCreated(e);
            EndUpdate();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }
        protected override void OnEnter(EventArgs e) { base.OnEnter(e); Invalidate(); }
        protected override void OnLeave(EventArgs e) { base.OnLeave(e); Invalidate(); }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            PaintOver(this, hot, ref m);
        }

        /// <summary>Call after a combo box handled a message: draws the dark frame and arrow over what Windows painted.</summary>
        internal static void PaintOver(ComboBox box, bool hot, ref Message m)
        {
            const int wmPaint = 0x000F, wmPrintClient = 0x0318;
            if (m.Msg != wmPaint && m.Msg != wmPrintClient) return;

            using (var g = m.Msg == wmPrintClient ? Graphics.FromHdc(m.WParam) : Graphics.FromHwnd(box.Handle))
            {
                var fill = !box.Enabled ? Theme.SurfaceAlt : hot ? Theme.SurfaceHover : Theme.Surface;
                int width = box.Width, height = box.Height, arrow = SystemInformation.VerticalScrollBarWidth + 2;
                var button = new Rectangle(width - arrow, 0, arrow, height);
                using (var brush = new SolidBrush(fill)) g.FillRectangle(brush, button);
                if (!box.Enabled)
                {
                    // The system paints a disabled box light grey; redo the text part too.
                    using (var brush = new SolidBrush(fill)) g.FillRectangle(brush, 0, 0, width, height);
                    Draw.Text(g, box.Text, box.Font, new Rectangle(5, 0, width - arrow - 6, height), Theme.Mix(Theme.TextMuted, fill, 0.35));
                }
                using (var pen = new Pen(box.Focused || box.DroppedDown ? Theme.Pink : Theme.Hairline))
                    g.DrawRectangle(pen, 0, 0, width - 1, height - 1);
                if (box.Enabled)
                    using (var edge = new Pen(Theme.Surface)) g.DrawRectangle(edge, 1, 1, width - arrow - 2, height - 3);

                g.SmoothingMode = SmoothingMode.AntiAlias;
                float cx = button.X + button.Width / 2f - 1, cy = height / 2f;
                using (var pen = new Pen(box.Enabled ? Theme.TextMuted : Theme.Hairline, 1.6f))
                    g.DrawLines(pen, new[] { new PointF(cx - 4, cy - 2), new PointF(cx, cy + 2), new PointF(cx + 4, cy - 2) });
            }
        }
    }

    /// <summary>
    /// A rounded card for ordinary controls: put a title on it and add children
    /// to Body, which stacks them top to bottom and scrolls if it has to.
    /// </summary>
    class Card : Panel
    {
        private readonly string title;
        public FlowLayoutPanel Body { get; }

        public Card(string title)
        {
            this.title = title ?? "";
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Canvas;
            Padding = new Padding(14, this.title.Length > 0 ? 38 : 12, 8, 10);
            Margin = new Padding(0, 0, Theme.Space3, Theme.Space3);
            Body = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoScroll = true, BackColor = Theme.Surface
            };
            Theme.DarkScrollBars(Body);
            Theme.SetDoubleBuffered(Body);
            Controls.Add(Body);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent?.BackColor ?? Theme.Canvas);
            Draw.Box(e.Graphics, ClientRectangle, Theme.Cut + 5, Theme.Surface, Color.Empty);
            if (title.Length > 0) Draw.Title(e.Graphics, title, new Rectangle(14, 10, Width - 28, 20));
        }
    }

    /// <summary>
    /// Lays cards out side by side in equal columns and drops to fewer columns
    /// when the window gets narrow; scrolls vertically only then.
    /// </summary>
    class CardRow : Panel
    {
        public int MinColumnWidth = 280;
        /// <summary>Card height; 0 fills the available height while the cards fit in one row.</summary>
        public int RowHeight;

        public CardRow()
        {
            Dock = DockStyle.Fill;
            BackColor = Theme.Canvas;
            Theme.SetDoubleBuffered(this);
            Theme.DarkScrollBars(this);
            AutoScroll = true;
        }

        // While the window's edge is dragged, placing the cards for every pixel
        // would hold the edge back. They follow in steps instead: at most a
        // fifth of the time goes into them, and the end of the drag gets the last word.
        private Form dragged;
        private bool dragging;
        private System.Windows.Forms.Timer catchUp;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private double nextPlace;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (dragged != null || (dragged = FindForm()) == null) return;
            dragged.ResizeBegin += DragBegin;
            dragged.ResizeEnd += DragEnd;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                catchUp?.Dispose();
                if (dragged != null) { dragged.ResizeBegin -= DragBegin; dragged.ResizeEnd -= DragEnd; }
            }
            base.Dispose(disposing);
        }

        private void DragBegin(object sender, EventArgs e) => dragging = true;

        private void DragEnd(object sender, EventArgs e)
        {
            dragging = false;
            if (catchUp?.Enabled == true) CatchUp();
        }

        private void CatchUp()
        {
            catchUp.Stop();
            nextPlace = 0;
            PerformLayout();
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            double start = clock.Elapsed.TotalMilliseconds;
            if (dragging && start < nextPlace)
            {
                if (catchUp == null)
                {
                    catchUp = new System.Windows.Forms.Timer { Interval = 60 };
                    catchUp.Tick += (s, args) => CatchUp();
                }
                catchUp.Start();
                return;
            }
            catchUp?.Stop();
            Repaint.Once(this, () => Place(e));
            double end = clock.Elapsed.TotalMilliseconds;
            nextPlace = end + (end - start) * 4;
        }

        protected virtual void Place(LayoutEventArgs e)
        {
            int count = Controls.Count;
            if (count > 0 && ClientSize.Width > 0)
            {
                const int gap = Theme.Space3;
                int width = ClientSize.Width - Padding.Horizontal;
                int columns = Math.Max(1, Math.Min(count, (width + gap) / (MinColumnWidth + gap)));
                int rows = (count + columns - 1) / columns;
                int each = (width - gap * (columns - 1)) / columns;
                int height = rows == 1 && RowHeight == 0 ? ClientSize.Height - Padding.Vertical : RowHeight > 0 ? RowHeight : 340;
                for (int i = 0; i < count; i++)
                    Controls[i].SetBounds(Padding.Left + i % columns * (each + gap) + AutoScrollPosition.X,
                                          Padding.Top + i / columns * (height + gap) + AutoScrollPosition.Y, each, Math.Max(80, height));
            }
            base.OnLayout(e);
        }
    }

    /// <summary>ToolTip in the app's colours (the system one is white); long text wraps.</summary>
    sealed class DarkToolTip : ToolTip
    {
        private const TextFormatFlags Flags = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak;
        private const int MaxTextWidth = 380;

        public DarkToolTip()
        {
            OwnerDraw = true;
            ShowAlways = true;      // also while the League client is the active window
            InitialDelay = 350;
            ReshowDelay = 80;
            AutoPopDelay = 20000;
            Popup += (s, e) =>
            {
                var size = TextRenderer.MeasureText(GetToolTip(e.AssociatedControl), Theme.StatusFont, new Size(MaxTextWidth, int.MaxValue), Flags);
                e.ToolTipSize = new Size(size.Width + 16, size.Height + 12);
            };
            Draw += (s, e) =>
            {
                using (var fill = new SolidBrush(Theme.Sidebar)) e.Graphics.FillRectangle(fill, e.Bounds);
                using (var pen = new Pen(Theme.Hairline)) e.Graphics.DrawRectangle(pen, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
                TextRenderer.DrawText(e.Graphics, e.ToolTipText, Theme.StatusFont, Rectangle.Inflate(e.Bounds, -8, -6), Theme.TextPrimary, Flags);
            };
        }
    }

    /// <summary>
    /// The horizontal tab bar. When the tabs don't fit, arrows appear at the
    /// ends and the strip glides to bring more in; the wheel scrolls it too,
    /// and Left/Right/Home/End work from the keyboard.
    /// </summary>
    sealed class TabStrip : Control
    {
        private const int ArrowWidth = 30, TabPadding = 8, IconSize = 16, IconGap = 6;

        private readonly List<string> titles = new List<string>();
        private readonly List<Glyph> icons = new List<Glyph>();
        private readonly List<int> lefts = new List<int>();     // in content coordinates, with a final right edge
        private readonly AnimatedValue scroll, indicatorLeft, indicatorRight, leftArrow, rightArrow;
        private int selected = -1, hoverTab = -1, focusTab = -1;
        private int hoverArrow;                                 // -1 left, 1 right
        private bool fromKeyboard;                              // only then is the focused tab outlined

        /// <summary>Raised when the user picks a tab (also the one already selected, to reload it).</summary>
        public event Action<int> TabClicked;

        public TabStrip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            AccessibleRole = AccessibleRole.PageTabList;
            Font = Theme.TabFont;
            scroll = new AnimatedValue(this, 0, 260, Invalidate);
            indicatorLeft = new AnimatedValue(this, 0, Theme.MotionBase, Invalidate);
            indicatorRight = new AnimatedValue(this, 0, Theme.MotionBase, Invalidate);
            leftArrow = new AnimatedValue(this, 0, Theme.MotionFast, Invalidate);
            rightArrow = new AnimatedValue(this, 0, Theme.MotionFast, Invalidate);
        }

        public void SetTabs(IEnumerable<(string Title, Glyph Icon)> names)
        {
            titles.Clear();
            icons.Clear();
            foreach (var (title, icon) in names)
            {
                titles.Add(title.ToUpperInvariant());
                icons.Add(icon);
            }
            lefts.Clear();
            int x = 0;
            foreach (string title in titles)
            {
                lefts.Add(x);
                x += IconSize + IconGap + Draw.TextWidth(title, Font) + TabPadding * 2;
            }
            lefts.Add(x);
            Invalidate();
        }

        public int Selected
        {
            get => selected;
            set
            {
                if (value >= titles.Count) return;
                if (value < 0) { selected = -1; Invalidate(); return; }   // something outside the strip is on screen
                bool first = selected < 0;
                selected = focusTab = value;
                AccessibleName = titles[value] + " tab";
                if (first) { indicatorLeft.Set(lefts[value]); indicatorRight.Set(lefts[value + 1]); }
                else { indicatorLeft.To(lefts[value]); indicatorRight.To(lefts[value + 1]); }
                Reveal(value, animate: !first);
                Invalidate();
            }
        }

        private int ContentWidth => lefts.Count > 0 ? lefts[lefts.Count - 1] : 0;
        private bool Overflows => ContentWidth > Width;
        private int MaxScroll => Overflows ? ContentWidth - (Width - ArrowWidth * 2) : 0;
        /// <summary>Where the tabs may draw: between the arrows when there are any.</summary>
        private Rectangle Viewport => Overflows ? new Rectangle(ArrowWidth, 0, Math.Max(1, Width - ArrowWidth * 2), Height) : ClientRectangle;

        private void ScrollTo(double target, bool animate = true)
        {
            target = Math.Max(0, Math.Min(MaxScroll, target));
            if (animate) scroll.To(target); else scroll.Set(target);
            leftArrow.To(target > 0 ? 1 : 0);
            rightArrow.To(target < MaxScroll ? 1 : 0);
        }

        private void Reveal(int index, bool animate = true)
        {
            if (!Overflows) { ScrollTo(0, animate); return; }
            const int peek = 36;   // leave a bit of the neighbour visible: there is more that way
            int view = Viewport.Width;
            double target = scroll.Target;
            if (lefts[index] - peek < target) target = lefts[index] - peek;
            else if (lefts[index + 1] + peek > target + view) target = lefts[index + 1] + peek - view;
            ScrollTo(target, animate);
        }

        private void Page(int direction) => ScrollTo(scroll.Target + direction * Viewport.Width * 0.7);

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (selected >= 0) Reveal(selected, animate: false); else ScrollTo(0, false);
        }

        private int TabAt(Point p)
        {
            var view = Viewport;
            if (!view.Contains(p)) return -1;
            double x = p.X - view.X + scroll.Value;
            for (int i = 0; i < titles.Count; i++) if (x >= lefts[i] && x < lefts[i + 1]) return i;
            return -1;
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != 0x0084) return;   // WM_NCHITTEST
            // Beside the tabs, and along the very top, this is the window's title bar.
            var point = PointToClient(new Point(unchecked((int)m.LParam.ToInt64())));
            if (point.Y < 5 || TabAt(point) < 0 && ArrowAt(point) == 0) m.Result = (IntPtr)(-1);
        }

        private int ArrowAt(Point p)
        {
            if (!Overflows) return 0;
            return p.X < ArrowWidth ? -1 : p.X >= Width - ArrowWidth ? 1 : 0;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            var view = Viewport;
            g.SetClip(view);
            int offset = view.X - (int)Math.Round(scroll.Value);

            for (int i = 0; i < titles.Count; i++)
            {
                var tab = new Rectangle(offset + lefts[i], 0, lefts[i + 1] - lefts[i], Height);
                if (tab.Right < view.X || tab.X > view.Right) continue;
                bool on = i == selected, hot = i == hoverTab;
                if (hot && !on) Draw.Box(g, new Rectangle(tab.X + 2, 7, tab.Width - 4, Height - 14), Theme.Cut, Theme.Surface, Color.Empty);
                if (i == focusTab && Focused && fromKeyboard)
                    Draw.Box(g, new Rectangle(tab.X + 2, 7, tab.Width - 4, Height - 14), Theme.Cut, Color.Transparent, Theme.Pink);
                var color = on || hot ? Theme.TextPrimary : Theme.TextMuted;
                Glyphs.Paint(g, icons[i], new RectangleF(tab.X + TabPadding, (Height - IconSize) / 2, IconSize, IconSize), color, on ? Theme.Pink : color);
                Draw.Text(g, titles[i], Font, new Rectangle(tab.X + TabPadding + IconSize + IconGap, 1, tab.Width, Height), color);
            }

            if (selected >= 0)
            {
                // A slanted bar, like the strokes in front of the card titles.
                float left = offset + (float)indicatorLeft.Value + 6, right = offset + (float)indicatorRight.Value - 6;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var brush = new SolidBrush(Theme.Pink))
                    g.FillPolygon(brush, new[] { new PointF(left + 4, Height - 3), new PointF(right, Height - 3), new PointF(right - 4, Height), new PointF(left, Height) });
                g.SmoothingMode = SmoothingMode.Default;
            }
            g.ResetClip();

            if (!Overflows) return;
            DrawArrow(g, new Rectangle(0, 0, ArrowWidth, Height), true, leftArrow.Value, hoverArrow == -1);
            DrawArrow(g, new Rectangle(Width - ArrowWidth, 0, ArrowWidth, Height), false, rightArrow.Value, hoverArrow == 1);
        }

        private void DrawArrow(Graphics g, Rectangle bounds, bool left, double strength, bool hot)
        {
            // Stays in place but dims when there is nothing more that way, so the tabs never jump.
            if (hot && strength > 0.5)
                Draw.Box(g, new Rectangle(bounds.X + 2, 6, bounds.Width - 4, bounds.Height - 12), Theme.Cut, Theme.SurfaceHover, Color.Empty);
            Draw.Chevron(g, bounds, left, Theme.Mix(Theme.Hairline, Theme.TextPrimary, strength));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (DragsWindow(e)) return;
            int tab = TabAt(e.Location), arrow = ArrowAt(e.Location);
            if (tab == hoverTab && arrow == hoverArrow) return;
            hoverTab = tab;
            hoverArrow = arrow;
            Cursor = tab >= 0 || arrow != 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverTab = -1;
            hoverArrow = 0;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int arrow = ArrowAt(e.Location);
            if (arrow != 0) { Page(arrow); return; }
            int tab = TabAt(e.Location);
            if (tab >= 0) TabClicked?.Invoke(tab);
            pressedAt = PointToScreen(e.Location);
        }

        private Point? pressedAt;

        /// <summary>The tabs cover most of the title bar, so the window can be dragged by them too.</summary>
        private bool DragsWindow(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) pressedAt = null;
            if (pressedAt == null) return false;
            var moved = PointToScreen(e.Location);
            if (Math.Abs(moved.X - pressedAt.Value.X) < 6 && Math.Abs(moved.Y - pressedAt.Value.Y) < 6) return false;

            pressedAt = null;
            Capture = false;
            SendMessage(FindForm().Handle, 0x00A1, (IntPtr)2, IntPtr.Zero);   // as if the title bar had been pressed
            return true;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (Overflows) ScrollTo(scroll.Target - e.Delta);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            return keyData == Keys.Left || keyData == Keys.Right || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (titles.Count == 0) return;
            int from = Math.Max(0, focusTab);
            switch (e.KeyCode)
            {
                case Keys.Left: focusTab = Math.Max(0, from - 1); break;
                case Keys.Right: focusTab = Math.Min(titles.Count - 1, from + 1); break;
                case Keys.Home: focusTab = 0; break;
                case Keys.End: focusTab = titles.Count - 1; break;
                case Keys.Enter: case Keys.Space: TabClicked?.Invoke(from); return;
                default: return;
            }
            fromKeyboard = true;
            Reveal(focusTab);
            Invalidate();
            e.Handled = true;
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            // The window gives the first control the focus by itself; that is no reason for a frame.
            fromKeyboard = MouseButtons == MouseButtons.None && (GetKeyState((int)Keys.Tab) & 0x8000) != 0;
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); focusTab = selected; Invalidate(); }

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int key);
    }

    /// <summary>
    /// Covers a freshly built view for a moment and lets it rise into place:
    /// one snapshot is moved and faded, so however many controls the view has,
    /// a frame costs the same. Removes itself when done.
    /// </summary>
    sealed class ViewReveal : Control
    {
        private const int Rise = 8;
        private const double Veil = 0.55;   // it never starts from an empty window, that would blink
        private const double Duration = 140;
        private static int playing;
        private readonly Bitmap picture;
        private double progress;

        private ViewReveal(Bitmap picture)
        {
            this.picture = picture;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Opaque, true);
        }

        /// <summary>How long something that is to be seen moving should wait: nothing under the cover is visible.</summary>
        public static double Wait => playing > 0 ? Duration : 0;

        public static void Play(Panel view)
        {
            if (!Anim.Enabled || !view.IsHandleCreated || !view.Visible || view.Width < 2 || view.Height < 2 || view.Parent == null) return;
            var picture = new Bitmap(view.Width, view.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try { view.DrawToBitmap(picture, new Rectangle(Point.Empty, view.Size)); }
            catch { picture.Dispose(); return; }

            var cover = new ViewReveal(picture) { Bounds = view.Bounds };
            view.Parent.Controls.Add(cover);
            cover.BringToFront();
            playing++;
            Anim.Run(cover, Duration, t => { cover.progress = t; cover.Invalidate(); }, Anim.EaseOut, done: cover.Dispose);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            int y = (int)Math.Round((1 - progress) * Rise);
            if (y > 0) using (var back = new SolidBrush(Theme.Canvas)) g.FillRectangle(back, 0, 0, Width, y);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.DrawImageUnscaled(picture, 0, y);
            g.CompositingMode = CompositingMode.SourceOver;
            int veil = (int)((1 - progress) * Veil * 255);
            if (veil > 0) using (var fade = new SolidBrush(Color.FromArgb(veil, Theme.Canvas))) g.FillRectangle(fade, ClientRectangle);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed) { picture.Dispose(); playing--; }
            base.Dispose(disposing);
        }
    }
}
