using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// The app's dark palette, type scale and the styling applied to controls.
    /// Graphite like the ink the poro is drawn with, warm white like its fur,
    /// and the pink of its tongue as the one accent. Every colour a view uses comes from here - no raw
    /// hex values in the views - so text keeps at least 4.5:1 contrast on the
    /// surface it sits on.
    /// </summary>
    static class Theme
    {
        // Surfaces, darkest to lightest.
        public static readonly Color Sidebar = ColorTranslator.FromHtml("#0F1116");        // header and status bar
        public static readonly Color Canvas = ColorTranslator.FromHtml("#15171E");         // behind the cards
        public static readonly Color Surface = ColorTranslator.FromHtml("#1E212A");        // cards, inputs
        public static readonly Color SurfaceAlt = ColorTranslator.FromHtml("#191B23");     // a block inside a card
        public static readonly Color SurfaceHover = ColorTranslator.FromHtml("#2A2E3A");
        public static readonly Color SurfacePressed = ColorTranslator.FromHtml("#363B4A");
        public static readonly Color Hairline = ColorTranslator.FromHtml("#343947");

        public static readonly Color TextPrimary = ColorTranslator.FromHtml("#EFEDE8");
        public static readonly Color TextMuted = ColorTranslator.FromHtml("#A0A5B4");

        public static readonly Color Pink = ColorTranslator.FromHtml("#F26D9E");           // accent: active tab, primary action, focus
        public static readonly Color OnPink = ColorTranslator.FromHtml("#230813");         // text on a pink fill
        public static readonly Color Success = ColorTranslator.FromHtml("#6CD49A");        // wins, good
        public static readonly Color Error = ColorTranslator.FromHtml("#FF7F78");          // losses, bad
        public static readonly Color Warning = ColorTranslator.FromHtml("#EBC06A");        // tags, LP
        public static readonly Color Info = ColorTranslator.FromHtml("#86B0FF");
        // Row tints behind a won / lost game (dark enough for TextPrimary on top).
        public static readonly Color WinTint = ColorTranslator.FromHtml("#1B3A33");
        public static readonly Color LossTint = ColorTranslator.FromHtml("#43242E");

        // Official brand colors for the social link buttons.
        public static readonly Color DiscordBrand = ColorTranslator.FromHtml("#5865F2");
        public static readonly Color DiscordBrandHover = ColorTranslator.FromHtml("#6D78F4");
        public static readonly Color GitHubBrand = ColorTranslator.FromHtml("#3A4046");
        public static readonly Color GitHubBrandHover = ColorTranslator.FromHtml("#4B525A");

        // Spacing scale (dense, 4 px based).
        public const int Space1 = 4;
        public const int Space2 = 8;
        public const int Space3 = 12;
        public const int Space4 = 16;
        /// <summary>How much is cut off the top left and bottom right corner of boxes.</summary>
        public const int Cut = 7;

        // Motion: durations in ms. Leaving is quicker than arriving.
        public const int MotionFast = 120;     // hover, press
        public const int MotionBase = 200;     // toggle, tab indicator
        public const int MotionEnter = 280;    // cards arriving
        public const int MotionStagger = 45;   // delay between neighbouring cards

        // Bahnschrift, the road-sign face every Windows 10 and 11 brings along: technical, narrow, easy to read small.
        private const string Regular = "Bahnschrift", Strong = "Bahnschrift SemiBold";
        private const string Narrow = "Bahnschrift SemiCondensed", NarrowStrong = "Bahnschrift SemiBold SemiConden";

        public static readonly Font ButtonFont = Type(Regular, 10f);
        public static readonly Font PrimaryButtonFont = Type(Strong, 10.25f);
        public static readonly Font TabFont = Type(NarrowStrong, 10f);
        public static readonly Font TitleFont = Type(Strong, 13f);
        public static readonly Font SectionFont = Type(NarrowStrong, 9f);
        public static readonly Font StatusFont = Type(Regular, 9.25f);
        public static readonly Font RowFont = Type(Regular, 10f);
        public static readonly Font RowHeaderFont = Type(Strong, 10.25f);
        public static readonly Font CardNameFont = Type(Strong, 10.5f);
        public static readonly Font CardFont = Type(Narrow, 9.5f);
        public static readonly Font CardStrongFont = Type(NarrowStrong, 9.5f);
        public static readonly Font MonoFont = new Font("Consolas", 9.75f);

        /// <summary>The font, or its nearest Segoe UI relative where Windows doesn't have it.</summary>
        private static Font Type(string family, float size)
        {
            var font = new Font(family, size);
            if (font.Name == family) return font;   // GDI+ quietly hands out another font for a missing one
            font.Dispose();
            return new Font(family.Contains("SemiBold") ? "Segoe UI Semibold" : "Segoe UI", size - 0.5f);
        }

        /// <summary>The colour a rank tier ("GOLD", "Emerald", ...) is written in.</summary>
        public static Color TierColor(string tier)
        {
            switch ((tier ?? "").ToUpperInvariant())
            {
                case "IRON": return ColorTranslator.FromHtml("#A79C99");
                case "BRONZE": return ColorTranslator.FromHtml("#D39A73");
                case "SILVER": return ColorTranslator.FromHtml("#BCC8D4");
                case "GOLD": return ColorTranslator.FromHtml("#EBC46B");
                case "PLATINUM": return ColorTranslator.FromHtml("#6FD3C7");
                case "EMERALD": return ColorTranslator.FromHtml("#5FD78F");
                case "DIAMOND": return ColorTranslator.FromHtml("#94B1FF");
                case "MASTER": return ColorTranslator.FromHtml("#D79BF5");
                case "GRANDMASTER": return ColorTranslator.FromHtml("#FF9288");
                case "CHALLENGER": return ColorTranslator.FromHtml("#F6D98A");
                default: return TextMuted;
            }
        }

        /// <summary>Linear blend from a to b (t clamped to 0..1).</summary>
        public static Color Mix(Color a, Color b, double t)
        {
            if (t <= 0) return a;
            if (t >= 1) return b;
            return Color.FromArgb((int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
                                  (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        public static void StyleButton(Button button)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.BackColor = Surface;
            button.ForeColor = TextPrimary;
            button.Font = ButtonFont;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = Hairline;
            button.FlatAppearance.MouseOverBackColor = SurfaceHover;
            button.FlatAppearance.MouseDownBackColor = SurfacePressed;
            button.TextAlign = ContentAlignment.MiddleCenter;
            button.Padding = Padding.Empty;
            button.Cursor = Cursors.Hand;
            button.UseVisualStyleBackColor = false;
        }

        public static void StylePrimaryButton(Button button)
        {
            StyleButton(button);
            button.Font = PrimaryButtonFont;
            button.BackColor = Pink;
            button.ForeColor = OnPink;
            button.FlatAppearance.BorderColor = Pink;
            button.FlatAppearance.MouseOverBackColor = Mix(Pink, Color.White, 0.18);
            button.FlatAppearance.MouseDownBackColor = Mix(Pink, Color.Black, 0.12);
        }

        /// <summary>For actions that can't be taken back (unfriend, block, dodge).</summary>
        public static void StyleDangerButton(Button button)
        {
            StyleButton(button);
            button.Font = PrimaryButtonFont;
            button.ForeColor = Error;
            button.FlatAppearance.BorderColor = Error;
            button.FlatAppearance.MouseOverBackColor = LossTint;
            button.FlatAppearance.MouseDownBackColor = Mix(LossTint, Color.Black, 0.15);
        }

        public static void StyleTextButton(Button button)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.BackColor = Canvas;
            button.ForeColor = TextMuted;
            button.Font = SectionFont;
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = SurfaceHover;
            button.FlatAppearance.MouseDownBackColor = SurfacePressed;
            button.Cursor = Cursors.Hand;
            button.UseVisualStyleBackColor = false;
        }

        public static void StyleComboBox(ComboBox combo)
        {
            combo.FlatStyle = FlatStyle.Flat;
            combo.Font = RowFont;
            combo.BackColor = Surface;
            combo.ForeColor = TextPrimary;

            // Draw the dropdown items ourselves so they match the theme.
            combo.DrawMode = DrawMode.OwnerDrawFixed;
            combo.DrawItem += DrawComboBoxItem;
            DarkScrollBars(combo, "DarkMode_CFD");
            if (!(combo is PoroComboBox)) new ComboFrame(combo);
            // The open list is a window of its own, with its own scroll bar.
            void DarkList()
            {
                try
                {
                    var info = new NativeMethods.ComboBoxInfo { Size = Marshal.SizeOf(typeof(NativeMethods.ComboBoxInfo)) };
                    if (NativeMethods.GetComboBoxInfo(combo.Handle, ref info)) NativeMethods.SetWindowTheme(info.List, "DarkMode_Explorer", null);
                }
                catch { }
            }
            if (combo.IsHandleCreated) DarkList();
            combo.HandleCreated += (s, e) => DarkList();
        }

        private static void DrawComboBoxItem(object sender, DrawItemEventArgs e)
        {
            var combo = (ComboBox)sender;
            bool selected = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;

            using (var background = new SolidBrush(selected ? SurfacePressed : Surface))
                e.Graphics.FillRectangle(background, e.Bounds);

            if (e.Index >= 0)
            {
                string text = combo.GetItemText(combo.Items[e.Index]);
                TextRenderer.DrawText(e.Graphics, text, combo.Font, e.Bounds, combo.Enabled ? TextPrimary : TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        public static void StyleNumeric(NumericUpDown numeric)
        {
            numeric.Font = RowFont;
            numeric.BackColor = Surface;
            numeric.ForeColor = TextPrimary;
            numeric.BorderStyle = BorderStyle.FixedSingle;
            // The arrows and the frame are drawn by Windows in light colours; paint over both.
            var buttons = numeric.Controls[0];
            buttons.Paint += (s, e) => PaintSpinButtons(e.Graphics, buttons.ClientRectangle);
            new NumericFrame(numeric);
        }

        private static void PaintSpinButtons(Graphics g, Rectangle bounds)
        {
            using (var fill = new SolidBrush(SurfaceHover)) g.FillRectangle(fill, bounds);
            using (var line = new Pen(Hairline)) g.DrawLine(line, bounds.X, bounds.Height / 2, bounds.Right, bounds.Height / 2);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float x = bounds.Width / 2f, up = bounds.Height * 0.27f, down = bounds.Height * 0.77f;
            using (var pen = new Pen(TextPrimary, 1.4f))
            {
                g.DrawLines(pen, new[] { new PointF(x - 3, up + 1.5f), new PointF(x, up - 1.5f), new PointF(x + 3, up + 1.5f) });
                g.DrawLines(pen, new[] { new PointF(x - 3, down - 1.5f), new PointF(x, down + 1.5f), new PointF(x + 3, down - 1.5f) });
            }
        }

        /// <summary>Gives a plain ComboBox the look of a PoroComboBox.</summary>
        private sealed class ComboFrame : NativeWindow
        {
            private readonly ComboBox combo;

            public ComboFrame(ComboBox combo)
            {
                this.combo = combo;
                if (combo.IsHandleCreated) AssignHandle(combo.Handle);
                combo.HandleCreated += (s, e) => AssignHandle(combo.Handle);
                combo.HandleDestroyed += (s, e) => ReleaseHandle();
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                PoroComboBox.PaintOver(combo, false, ref m);
            }
        }

        /// <summary>Redraws a number box's frame in the app's colour after Windows painted it.</summary>
        private sealed class NumericFrame : NativeWindow
        {
            private readonly NumericUpDown numeric;

            public NumericFrame(NumericUpDown numeric)
            {
                this.numeric = numeric;
                if (numeric.IsHandleCreated) AssignHandle(numeric.Handle);
                numeric.HandleCreated += (s, e) => AssignHandle(numeric.Handle);
                numeric.HandleDestroyed += (s, e) => ReleaseHandle();
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (m.Msg != 0x000F && m.Msg != 0x0318) return;   // WM_PAINT, WM_PRINTCLIENT
                using (var g = m.Msg == 0x0318 ? Graphics.FromHdc(m.WParam) : Graphics.FromHwnd(m.HWnd))
                using (var pen = new Pen(numeric.ContainsFocus ? Pink : Hairline))
                    g.DrawRectangle(pen, 0, 0, numeric.Width - 1, numeric.Height - 1);
            }
        }

        public static void StyleSocialButton(Button button, Color brand, Color brandHover, Image icon)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.BackColor = brand;
            button.ForeColor = Color.White;
            button.Font = ButtonFont;
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.BorderColor = brand;
            button.FlatAppearance.MouseOverBackColor = brandHover;
            button.FlatAppearance.MouseDownBackColor = brand;
            button.Image = icon;
            button.TextImageRelation = TextImageRelation.ImageBeforeText;
            button.TextAlign = ContentAlignment.MiddleCenter;
            button.Cursor = Cursors.Hand;
            button.UseVisualStyleBackColor = false;
        }

        public static void StyleTextBox(TextBox textBox)
        {
            textBox.Font = RowFont;
            textBox.BackColor = Surface;
            textBox.ForeColor = TextPrimary;
            textBox.BorderStyle = BorderStyle.FixedSingle;
            DarkScrollBars(textBox, "DarkMode_Explorer");
        }

        public static void StyleCheckBox(CheckBox checkBox)
        {
            checkBox.Font = RowFont;
            checkBox.ForeColor = TextPrimary;
            checkBox.BackColor = Color.Transparent;
            checkBox.FlatStyle = FlatStyle.Flat;
            checkBox.FlatAppearance.BorderColor = Hairline;
            checkBox.AutoSize = true;
            checkBox.Cursor = Cursors.Hand;
            if (!(checkBox is ToggleSwitch)) checkBox.Paint += PaintCheckMark;
        }

        /// <summary>A plain CheckBox draws its box white; this goes over it.</summary>
        private static void PaintCheckMark(object sender, PaintEventArgs e)
        {
            var checkBox = (CheckBox)sender;
            var box = new Rectangle(0, (checkBox.Height - 13) / 2, 13, 13);
            using (var fill = new SolidBrush(checkBox.Checked ? Pink : SurfacePressed)) e.Graphics.FillRectangle(fill, box);
            using (var border = new Pen(checkBox.Focused ? TextPrimary : checkBox.Checked ? Pink : TextMuted)) e.Graphics.DrawRectangle(border, box.X, box.Y, box.Width - 1, box.Height - 1);
            if (!checkBox.Checked) return;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var pen = new Pen(OnPink, 2f))
                e.Graphics.DrawLines(pen, new[] { new PointF(box.X + 3, box.Y + 6.5f), new PointF(box.X + 5.5f, box.Y + 9), new PointF(box.X + 10, box.Y + 3.5f) });
        }

        public static void StyleListBox(ListBox listBox)
        {
            listBox.Font = RowFont;
            listBox.BackColor = SurfaceAlt;
            listBox.ForeColor = TextPrimary;
            listBox.BorderStyle = BorderStyle.FixedSingle;
            DarkScrollBars(listBox, "DarkMode_Explorer");
        }

        /// <summary>
        /// Dark list with dark column headers. The headers are drawn here (the
        /// system ones stay white); the rows keep their normal drawing.
        /// </summary>
        public static void StyleListView(ListView listView)
        {
            listView.Font = RowFont;
            listView.BackColor = SurfaceAlt;
            listView.ForeColor = TextPrimary;
            listView.BorderStyle = BorderStyle.None;
            DarkScrollBars(listView, "DarkMode_Explorer");
            SetDoubleBuffered(listView);

            listView.OwnerDraw = true;
            listView.DrawItem += (s, e) => e.DrawDefault = true;
            listView.DrawSubItem += (s, e) => e.DrawDefault = true;
            listView.DrawColumnHeader += (s, e) =>
            {
                using (var background = new SolidBrush(Surface)) e.Graphics.FillRectangle(background, e.Bounds);
                using (var line = new Pen(Hairline))
                {
                    e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                    e.Graphics.DrawLine(line, e.Bounds.Right - 1, e.Bounds.Top + 5, e.Bounds.Right - 1, e.Bounds.Bottom - 6);
                }
                var text = new Rectangle(e.Bounds.X + 6, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 8), e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, e.Header.Text, SectionFont, text, TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            };
            // The last column takes the rest of the width, so no white strip is
            // left where the header has no column.
            listView.Resize += (s, e) => StretchLastColumn(listView);
            listView.HandleCreated += (s, e) => StretchLastColumn(listView);
        }

        private static void StretchLastColumn(ListView listView)
        {
            int count = listView.Columns.Count;
            if (count == 0 || !listView.IsHandleCreated) return;
            int used = 0;
            for (int i = 0; i < count - 1; i++) used += listView.Columns[i].Width;
            int rest = listView.ClientSize.Width - used;
            if (rest > 60 && listView.Columns[count - 1].Width != rest) listView.Columns[count - 1].Width = rest;
        }

        // ---------- Dark system parts ----------

        /// <summary>
        /// Lets Windows draw this process's scroll bars and menus dark. Call
        /// before the first window; a no-op where the system can't (before 1903).
        /// </summary>
        public static void AllowDarkSystemParts()
        {
            try { NativeMethods.SetPreferredAppMode(1); } catch { }
        }

        /// <summary>Dark scroll bars and drop-down arrows where Windows has them (1809+); a no-op elsewhere.</summary>
        public static void DarkScrollBars(Control control, string themeName = "DarkMode_Explorer")
        {
            void Apply()
            {
                try { NativeMethods.SetWindowTheme(control.Handle, themeName, null); } catch { }
            }
            if (control.IsHandleCreated) Apply();
            control.HandleCreated += (s, e) => Apply();
        }

        /// <summary>Dark window title bar (Windows 10 20H1+); a no-op elsewhere.</summary>
        public static void DarkTitleBar(Form form)
        {
            void Apply()
            {
                try
                {
                    int on = 1;
                    // 20 is the documented attribute; 19 is what builds before 20H1 used.
                    if (NativeMethods.DwmSetWindowAttribute(form.Handle, 20, ref on, sizeof(int)) != 0)
                        NativeMethods.DwmSetWindowAttribute(form.Handle, 19, ref on, sizeof(int));
                }
                catch { }
            }
            if (form.IsHandleCreated) Apply();
            form.HandleCreated += (s, e) => Apply();
        }

        /// <summary>Turns on double buffering for controls that keep it protected (lists, panels).</summary>
        public static void SetDoubleBuffered(Control control)
        {
            typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                           ?.SetValue(control, true, null);
        }

        private static class NativeMethods
        {
            [StructLayout(LayoutKind.Sequential)]
            public struct ComboBoxInfo
            {
                public int Size;
                public int ItemLeft, ItemTop, ItemRight, ItemBottom;
                public int ButtonLeft, ButtonTop, ButtonRight, ButtonBottom;
                public int ButtonState;
                public IntPtr Combo, Item, List;
            }

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetComboBoxInfo(IntPtr combo, ref ComboBoxInfo info);

            [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
            public static extern int SetWindowTheme(IntPtr hWnd, string subAppName, string subIdList);

            // Exported by number only; the same call Explorer and other dark-themed desktop apps make.
            [DllImport("uxtheme.dll", EntryPoint = "#135")]
            public static extern int SetPreferredAppMode(int mode);

            [DllImport("dwmapi.dll")]
            public static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);
        }
    }
}
