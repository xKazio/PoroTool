using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// A short list of champions with their icons, edited in place: click or
    /// arrow keys select, Delete removes, and in a numbered list Ctrl+Up/Down
    /// changes the order. Rows glide to their new place instead of jumping.
    /// The list owns the order; Changed is raised after every edit so the
    /// owner can save Ids.
    /// </summary>
    sealed class ChampionList : Control
    {
        public const int RowHeight = 32;
        private const int Inset = 3, IconSize = 24, NumberWidth = 20, ThumbWidth = 4, ThumbZone = 12;

        private sealed class Row
        {
            public long Id;
            public string Name;                 // null until the champion data is there
            public AnimatedValue Top;           // in content coordinates
            public AnimatedValue Arrived;       // 0..1, slides a new row in
            public AnimatedValue Hover;
        }

        private readonly List<Row> rows = new List<Row>();
        private readonly LazyImages images;
        private readonly AnimatedValue scroll;
        private int selected = -1;
        private Row hoverRow;
        private int thumbGrab = -1;             // pointer offset inside the thumb while it is dragged

        /// <summary>Numbers the rows, for lists where the order matters.</summary>
        public bool Numbered;
        /// <summary>Shown in the middle while the list is empty.</summary>
        public string EmptyText = "";

        /// <summary>The user added, removed or moved a champion.</summary>
        public event Action Changed;
        public event Action SelectionChanged;

        public ChampionList()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            AccessibleRole = AccessibleRole.List;
            Font = Theme.RowFont;
            images = new LazyImages(this, Invalidate);
            scroll = new AnimatedValue(this, 0, Theme.MotionBase, Invalidate);
        }

        // ---------- Content ----------

        public List<long> Ids => rows.Select(r => r.Id).ToList();
        public int Count => rows.Count;

        /// <summary>Fills the list without raising Changed. Rows without a name yet show a placeholder.</summary>
        public void SetItems(IEnumerable<long> ids)
        {
            rows.Clear();
            hoverRow = null;
            foreach (long id in ids) rows.Add(MakeRow(id, null, rows.Count, arrived: true));
            scroll.Set(0);
            Select(-1);
            Invalidate();
        }

        /// <summary>Supplies the names once they are known.</summary>
        public void SetNames(Func<long, string> nameOf)
        {
            foreach (var row in rows) row.Name = nameOf(row.Id);
            Invalidate();
        }

        /// <summary>Adds a champion at the end; one that is already listed is only selected.</summary>
        public void Add(long id, string name)
        {
            int index = rows.FindIndex(r => r.Id == id);
            if (index >= 0) { Select(index); return; }

            var row = MakeRow(id, name, rows.Count, arrived: false);
            rows.Add(row);
            row.Arrived.To(1);
            Select(rows.Count - 1);
            Changed?.Invoke();
        }

        public void RemoveSelected()
        {
            if (selected < 0) return;
            if (hoverRow == rows[selected]) hoverRow = null;
            rows.RemoveAt(selected);
            Rearrange();
            // The neighbour takes over, so Delete can be pressed again.
            Select(Math.Min(selected, rows.Count - 1));
            Changed?.Invoke();
        }

        /// <summary>Moves the selected champion up (-1) or down (1).</summary>
        public void MoveSelected(int direction)
        {
            int target = selected + direction;
            if (selected < 0 || target < 0 || target >= rows.Count) return;
            var row = rows[selected];
            rows.RemoveAt(selected);
            rows.Insert(target, row);
            Rearrange();
            Select(target);
            Changed?.Invoke();
        }

        public bool HasSelection => selected >= 0;

        private Row MakeRow(long id, string name, int index, bool arrived)
        {
            return new Row
            {
                Id = id, Name = name,
                Top = new AnimatedValue(this, index * RowHeight, Theme.MotionBase, Invalidate),
                Arrived = new AnimatedValue(this, arrived ? 1 : 0, Theme.MotionBase, Invalidate),
                Hover = new AnimatedValue(this, 0, Theme.MotionFast, Invalidate)
            };
        }

        private void Rearrange()
        {
            for (int i = 0; i < rows.Count; i++) rows[i].Top.To(i * RowHeight);
            Invalidate();
        }

        private void Select(int index)
        {
            selected = Math.Max(-1, Math.Min(rows.Count - 1, index));
            AccessibleDescription = selected >= 0 ? rows[selected].Name : EmptyText;
            Reveal();
            Invalidate();
            SelectionChanged?.Invoke();
        }

        // ---------- Scrolling ----------

        private int ViewHeight => Math.Max(1, Height - Inset * 2);
        private int ContentHeight => rows.Count * RowHeight;
        private bool Overflows => ContentHeight > ViewHeight;
        private int MaxScroll => Math.Max(0, ContentHeight - ViewHeight);

        private void ScrollTo(double target, bool animate = true)
        {
            target = Math.Max(0, Math.Min(MaxScroll, target));
            if (animate) scroll.To(target); else scroll.Set(target);
        }

        /// <summary>Brings the selected row into view, and the end of the list back when it got shorter.</summary>
        private void Reveal()
        {
            double target = scroll.Target;
            if (selected >= 0)
            {
                int top = selected * RowHeight;
                if (top < target) target = top;
                else if (top + RowHeight > target + ViewHeight) target = top + RowHeight - ViewHeight;
            }
            ScrollTo(target);
        }

        private Rectangle Thumb
        {
            get
            {
                if (!Overflows) return Rectangle.Empty;
                int height = Math.Max(24, ViewHeight * ViewHeight / ContentHeight);
                int top = Inset + (int)Math.Round(scroll.Value / MaxScroll * (ViewHeight - height));
                return new Rectangle(Width - Inset - ThumbWidth - 1, top, ThumbWidth, height);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ScrollTo(scroll.Target, animate: false);
        }

        // ---------- Painting ----------

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? Theme.Surface);
            Draw.RoundedBox(g, ClientRectangle, Theme.Radius, Theme.SurfaceAlt, Focused ? Theme.Pink : Theme.Hairline);

            if (rows.Count == 0)
            {
                var middle = ClientRectangle;
                middle.Inflate(-Theme.Space4, -Theme.Space2);
                var size = TextRenderer.MeasureText(g, EmptyText, Theme.CardFont, middle.Size, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                middle = new Rectangle(middle.X, middle.Y + Math.Max(0, (middle.Height - size.Height) / 2), middle.Width, Math.Min(size.Height, middle.Height));
                TextRenderer.DrawText(g, EmptyText, Theme.CardFont, middle, Theme.TextMuted,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                return;
            }

            g.SetClip(new Rectangle(Inset, Inset, Width - Inset * 2, ViewHeight));
            for (int i = 0; i < rows.Count; i++) if (i != selected) DrawRow(g, i);
            if (selected >= 0) DrawRow(g, selected);   // on top while it passes a neighbour
            if (Overflows) Draw.RoundedBox(g, Thumb, ThumbWidth / 2, thumbGrab >= 0 ? Theme.TextMuted : Theme.Hairline, Color.Empty);
            g.ResetClip();
        }

        private void DrawRow(Graphics g, int index)
        {
            var row = rows[index];
            var bounds = RowBounds(row);
            if (bounds.Bottom <= Inset || bounds.Y >= Height - Inset) return;

            var fill = index == selected ? Theme.SurfacePressed : Theme.Mix(Theme.SurfaceAlt, Theme.SurfaceHover, row.Hover.Value);
            var box = bounds;
            box.Inflate(0, -1);
            if (index == selected || row.Hover.Value > 0) Draw.RoundedBox(g, box, Theme.Radius - 2, fill, Color.Empty);
            else fill = Theme.SurfaceAlt;

            double arrived = row.Arrived.Value;
            int x = bounds.X + Theme.Space2 + (int)Math.Round((1 - arrived) * 12);
            if (Numbered)
            {
                Draw.Text(g, (index + 1).ToString(), Theme.CardStrongFont, new Rectangle(x, bounds.Y, NumberWidth, bounds.Height),
                          Theme.Mix(fill, Theme.TextMuted, arrived));
                x += NumberWidth;
            }

            var icon = new Rectangle(x, bounds.Y + (bounds.Height - IconSize) / 2, IconSize, IconSize);
            var image = images.Get(DataDragon.CommunityChampionIconUrl(row.Id), IconSize, IconSize);
            if (image != null) g.DrawImage(image, icon);
            else Draw.RoundedBox(g, icon, 4, Theme.SurfaceHover, Color.Empty);

            x = icon.Right + 9;
            if (row.Name == null) Draw.RoundedBox(g, new Rectangle(x, bounds.Y + bounds.Height / 2 - 5, 84, 10), 5, Theme.SurfaceHover, Color.Empty);
            else Draw.Text(g, row.Name, Font, Rectangle.FromLTRB(x, bounds.Y, bounds.Right - 6, bounds.Bottom),
                           Theme.Mix(fill, Theme.TextPrimary, arrived));
        }

        private Rectangle RowBounds(Row row)
        {
            return new Rectangle(Inset + 1, Inset + (int)Math.Round(row.Top.Value - scroll.Value),
                                 Width - Inset * 2 - 2 - (Overflows ? ThumbWidth + 4 : 0), RowHeight);
        }

        // ---------- Mouse ----------

        private int RowAt(Point p)
        {
            if (p.Y < Inset || p.Y >= Height - Inset || p.X < Inset || p.X >= Width - Inset) return -1;
            int index = (int)((p.Y - Inset + scroll.Value) / RowHeight);
            return index < rows.Count ? index : -1;
        }

        private void SetHover(Row row)
        {
            if (row == hoverRow) return;
            hoverRow?.Hover.To(0);
            hoverRow = row;
            hoverRow?.Hover.To(1);
        }

        private bool OnThumbSide(Point p) => Overflows && p.X >= Width - ThumbZone;

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (thumbGrab >= 0)
            {
                int track = ViewHeight - Thumb.Height;
                if (track > 0) ScrollTo((double)(e.Y - Inset - thumbGrab) / track * MaxScroll, animate: false);
                return;
            }
            int index = OnThumbSide(e.Location) ? -1 : RowAt(e.Location);
            SetHover(index >= 0 ? rows[index] : null);
            Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            SetHover(null);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button != MouseButtons.Left) return;
            if (OnThumbSide(e.Location))
            {
                var thumb = Thumb;
                // Beside the thumb: bring its middle to the pointer.
                thumbGrab = e.Y >= thumb.Y && e.Y < thumb.Bottom ? e.Y - thumb.Y : thumb.Height / 2;
                OnMouseMove(e);
                Invalidate();
                return;
            }
            int index = RowAt(e.Location);
            if (index >= 0) Select(index);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (thumbGrab < 0) return;
            thumbGrab = -1;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!Overflows) return;   // let the page around it scroll
            ScrollTo(scroll.Target - e.Delta / 120.0 * RowHeight * 2);
            if (e is HandledMouseEventArgs handled) handled.Handled = true;
        }

        // ---------- Keyboard ----------

        protected override bool IsInputKey(Keys keyData)
        {
            var key = keyData & Keys.KeyCode;
            return key == Keys.Up || key == Keys.Down || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            switch (e.KeyCode)
            {
                case Keys.Up: case Keys.Down:
                    int step = e.KeyCode == Keys.Up ? -1 : 1;
                    if (e.Control && Numbered) MoveSelected(step);
                    else Select(selected < 0 ? 0 : Math.Max(0, selected + step));
                    break;
                case Keys.Home: Select(0); break;
                case Keys.End: Select(rows.Count - 1); break;
                case Keys.Delete: RemoveSelected(); break;
                default: return;
            }
            e.Handled = true;
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    }

    /// <summary>One champion's icon next to a champion box; an empty frame while there is none.</summary>
    sealed class ChampionIcon : Control
    {
        private readonly LazyImages images;
        private long championId;

        public ChampionIcon()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            images = new LazyImages(this, Invalidate);
        }

        /// <summary>0 for none.</summary>
        public long ChampionId
        {
            get => championId;
            set { if (championId != value) { championId = value; Invalidate(); } }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent?.BackColor ?? Theme.Surface);
            var image = championId > 0 ? images.Get(DataDragon.CommunityChampionIconUrl(championId), Width, Height) : null;
            if (image != null) e.Graphics.DrawImage(image, ClientRectangle);
            else Draw.RoundedBox(e.Graphics, ClientRectangle, 4, Theme.SurfaceAlt, Theme.Hairline);
        }
    }
}
