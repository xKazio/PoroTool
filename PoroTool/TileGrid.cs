using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>What happens to the view when a list gets new content.</summary>
    enum Refill
    {
        /// <summary>From the top, fading in: something else is shown now.</summary>
        Arrive,
        /// <summary>From the top, at once: the same things filtered or sorted.</summary>
        Swap,
        /// <summary>Stays where it was scrolled to.</summary>
        KeepPlace
    }

    /// <summary>
    /// Base of the app's long lists: any number of equal cells painted by one
    /// control. Each cell is rendered once into a bitmap and only blitted
    /// afterwards, so a frame of scrolling costs a few copies however rich the
    /// cells are. Scrolling glides, hovering fades, and the arrow keys, Page
    /// Up/Down, Home, End, Enter and Space work.
    /// </summary>
    abstract class PaintedGrid : Control
    {
        private const int BarWidth = 8, BarSpace = 14;

        private readonly AnimatedValue offset, arrival, barGlow;
        private readonly Dictionary<int, AnimatedValue> glows = new Dictionary<int, AnimatedValue>();
        private readonly Dictionary<int, Bitmap> faces = new Dictionary<int, Bitmap>();
        private readonly BufferedGraphicsContext easels = new BufferedGraphicsContext();
        private BufferedGraphics easel;
        private Size faceSize;
        private int hover = -1, pressed = -1, focus = -1;
        private bool showFocus;              // only once the keyboard is used, like Windows does
        private int dragGrip = -1;           // where the scroll thumb was grabbed
        private Point mouse = new Point(-1, -1);
        private string message = "";

        protected PaintedGrid()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.UserMouse, true);
            TabStop = true;
            BackColor = Theme.Canvas;
            AccessibleRole = AccessibleRole.List;
            offset = new AnimatedValue(this, 0, 240, OnScrolled);
            arrival = new AnimatedValue(this, 1, Theme.MotionBase, () => Invalidate(ContentArea));
            barGlow = new AnimatedValue(this, 0, Theme.MotionFast, () => Invalidate(BarBounds));
        }

        // ---------- What a list defines ----------

        /// <summary>Smallest width a cell may get; as many columns as fit are used. 0 for a single column.</summary>
        protected int MinCellWidth;
        protected int Gap = Theme.Space2;
        /// <summary>Height kept free above the cells (column headers).</summary>
        protected int HeaderHeight;

        protected abstract int CellHeightFor(int width);
        /// <summary>Draws a cell; glow is how far the hover has faded in (0..1).</summary>
        protected abstract void PaintCell(Graphics g, int index, Rectangle bounds, double glow);
        /// <summary>Extra drawing over the cell's cached picture, for things that move.</summary>
        protected virtual void PaintOver(Graphics g, int index, Rectangle bounds) { }
        protected virtual void PaintHeader(Graphics g, Rectangle bounds) { }
        protected virtual string TextOf(int index) => "";
        protected virtual bool Clickable => true;
        /// <summary>Clicked with the mouse (at = position inside the cell) or chosen with Enter/Space (at = null).</summary>
        protected virtual void CellChosen(int index, Point? at) { }
        protected virtual void CellMouseMove(int index, Point at) { }
        /// <summary>The mouse is somewhere over the control (or clicked its header); true over something clickable up there.</summary>
        protected virtual bool HeaderMouse(Point at, bool click) => false;
        protected virtual bool CellKey(int index, KeyEventArgs e) => false;

        // ---------- Cells ----------

        public int Count { get; private set; }
        protected int Hovered => hover;

        /// <summary>Shown in the middle while there are no cells.</summary>
        public string Message
        {
            get => message;
            set
            {
                if (message == value) return;
                message = value ?? "";
                messageNumber++;
                if (Count == 0) Invalidate();
            }
        }

        private int messageNumber;

        /// <summary>A message for while something loads; answers that come at once never let it flash up.</summary>
        public string BusyMessage
        {
            set
            {
                Message = "";
                int mine = ++messageNumber;
                _ = Later();
                async System.Threading.Tasks.Task Later()
                {
                    await System.Threading.Tasks.Task.Delay(400);
                    if (mine == messageNumber && !IsDisposed && Count == 0) Message = value;
                }
            }
        }

        /// <summary>Starts over with this many cells.</summary>
        protected void ResetCells(int count, Refill how)
        {
            DropFaces();
            glows.Clear();   // fades still running notice they are no longer in here
            hover = pressed = -1;
            Count = count;
            if (focus >= count) focus = -1;
            if (how == Refill.KeepPlace) ScrollTo(offset.Target, glide: false);
            else
            {
                focus = -1;
                offset.Set(0);
                if (how == Refill.Arrive) { arrival.Set(0); arrival.To(1); }
            }
            Invalidate();
        }

        protected void DropFaces()
        {
            foreach (var face in faces.Values) face.Dispose();
            faces.Clear();
        }

        /// <summary>The cell looks different now: redraw its picture.</summary>
        protected void RefreshCell(int index)
        {
            if (faces.TryGetValue(index, out var face))
            {
                face.Dispose();
                faces.Remove(index);
            }
            InvalidateCell(index);
        }

        protected void InvalidateCell(int index)
        {
            if (index < 0 || index >= Count) return;
            var bounds = CellBounds(index);
            if (bounds.IntersectsWith(ContentArea)) Invalidate(Rectangle.Intersect(bounds, ContentArea));
        }

        /// <summary>The cell is on screen right now.</summary>
        protected bool IsCellVisible(int index) => Visible && CellBounds(index).IntersectsWith(ContentArea);

        // ---------- Layout ----------

        protected Rectangle ContentArea => new Rectangle(0, HeaderHeight, Width, Math.Max(0, Height - HeaderHeight));

        private (int Columns, int Width, int Height, int Total) Measure()
        {
            var cells = MeasureFor(ClientSize.Width);
            return cells.Total > ContentArea.Height ? MeasureFor(ClientSize.Width - BarSpace) : cells;
        }

        private (int Columns, int Width, int Height, int Total) MeasureFor(int width)
        {
            int columns = MinCellWidth > 0 ? Math.Max(1, (width + Gap) / (MinCellWidth + Gap)) : 1;
            int each = Math.Max(1, (width - Gap * (columns - 1)) / columns);
            int height = CellHeightFor(each), rows = (Count + columns - 1) / columns;
            return (columns, each, height, rows * (height + Gap) - Gap);
        }

        /// <summary>Width the cells take together, without the scroll bar.</summary>
        protected int CellsWidth
        {
            get { var cells = Measure(); return cells.Columns * (cells.Width + Gap) - Gap; }
        }

        private int ScrollY => (int)Math.Round(offset.Value);
        private int MaxScroll => Math.Max(0, Measure().Total - ContentArea.Height);
        private bool Gliding => Math.Abs(offset.Value - offset.Target) > 0.01;

        protected Rectangle CellBounds(int index)
        {
            var cells = Measure();
            return new Rectangle(index % cells.Columns * (cells.Width + Gap), HeaderHeight + index / cells.Columns * (cells.Height + Gap) - ScrollY,
                                 cells.Width, cells.Height);
        }

        private int IndexAt(Point p)
        {
            if (!ContentArea.Contains(p)) return -1;
            var cells = Measure();
            int y = p.Y - HeaderHeight + ScrollY, column = p.X / (cells.Width + Gap);
            if (p.X < 0 || column >= cells.Columns || p.X % (cells.Width + Gap) >= cells.Width || y % (cells.Height + Gap) >= cells.Height) return -1;
            int index = y / (cells.Height + Gap) * cells.Columns + column;
            return index < Count ? index : -1;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ClampOffset();
        }

        // ---------- Scrolling ----------

        private void ScrollTo(double target, bool glide = true)
        {
            target = Math.Max(0, Math.Min(MaxScroll, target));
            if (glide) offset.To(target); else offset.Set(target);
        }

        private void ClampOffset()
        {
            if (offset.Target > MaxScroll || Gliding) ScrollTo(offset.Target, glide: false);
        }

        private void OnScrolled()
        {
            Invalidate(ContentArea);
            // Cells racing past a still cursor don't light up; the one it ends on does.
            SetHover(Gliding || dragGrip >= 0 ? -1 : IndexAt(mouse));
        }

        protected void EnsureVisible(int index)
        {
            if (index < 0 || index >= Count) return;
            var cells = Measure();
            double top = index / cells.Columns * (cells.Height + Gap), view = ContentArea.Height;
            if (top < offset.Target) ScrollTo(top);
            else if (top + cells.Height > offset.Target + view) ScrollTo(top + cells.Height - view);
        }

        private Rectangle BarBounds => new Rectangle(Width - BarWidth, HeaderHeight, BarWidth, ContentArea.Height);

        private Rectangle ThumbBounds
        {
            get
            {
                var bar = BarBounds;
                int max = MaxScroll;
                if (max == 0) return Rectangle.Empty;
                int height = Math.Max(36, (int)((long)bar.Height * bar.Height / (max + bar.Height)));
                return new Rectangle(bar.X, bar.Y + (int)((bar.Height - height) * Math.Min(1, offset.Value / max)), bar.Width, height);
            }
        }

        // ---------- Painting ----------

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            var area = ContentArea;
            if (area.Height == 0) return;

            if (Count == 0)
                TextRenderer.DrawText(g, message, Theme.RowFont, area, Theme.TextMuted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                                      TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak);
            else PaintCells(g, Rectangle.Intersect(e.ClipRectangle, area));

            if (arrival.Value < 1)
                using (var veil = new SolidBrush(Color.FromArgb((int)((1 - arrival.Value) * 255), BackColor))) g.FillRectangle(veil, area);
            if (HeaderHeight > 0 && e.ClipRectangle.Y < HeaderHeight) PaintHeader(g, new Rectangle(0, 0, Width, HeaderHeight));

            var thumb = ThumbBounds;
            if (thumb.IsEmpty || !e.ClipRectangle.IntersectsWith(thumb)) return;
            Draw.Box(g, thumb, BarWidth / 2, Theme.Mix(Theme.Hairline, Theme.TextMuted, dragGrip >= 0 ? 1 : barGlow.Value * 0.7), Color.Empty);
        }

        private void PaintCells(Graphics g, Rectangle clip)
        {
            if (clip.IsEmpty) return;
            var cells = Measure();
            if (faceSize.Width != cells.Width || faceSize.Height != cells.Height)
            {
                DropFaces();
                easel?.Dispose();
                easel = null;
                faceSize = new Size(cells.Width, cells.Height);
            }

            int pitch = cells.Height + Gap, scroll = ScrollY;
            int rise = (int)Math.Round((1 - arrival.Value) * 10);
            int first = Math.Max(0, (clip.Top - rise - HeaderHeight + scroll) / pitch) * cells.Columns;
            int last = Math.Min(Count, ((clip.Bottom - HeaderHeight + scroll) / pitch + 1) * cells.Columns);
            if (HeaderHeight > 0) g.SetClip(clip, CombineMode.Intersect);

            for (int i = first; i < last; i++)
            {
                var bounds = new Rectangle(i % cells.Columns * (cells.Width + Gap), HeaderHeight + i / cells.Columns * pitch - scroll + rise, cells.Width, cells.Height);
                if (!bounds.IntersectsWith(clip)) continue;
                double glow = glows.TryGetValue(i, out var value) ? value.Value : 0;
                if (glow > 0) PaintCell(g, i, bounds, glow);
                else
                {
                    var mode = g.CompositingMode;
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImageUnscaled(Face(i), bounds.Location);
                    g.CompositingMode = mode;
                }
                PaintOver(g, i, bounds);
                if (i == focus && showFocus && Focused) Draw.Box(g, bounds, Theme.Cut, Color.Transparent, Theme.Pink);
            }
            if (HeaderHeight > 0) g.ResetClip();
            if (faces.Count > (last - first) * 4 + 40) DropFarFaces(first, last);
        }

        private Bitmap Face(int index)
        {
            if (faces.TryGetValue(index, out var face)) return face;
            // Drawn on a screen surface first: text written straight into a bitmap
            // gets its edges blended with black instead of the cell's colour.
            if (easel == null) using (var screen = CreateGraphics()) easel = easels.Allocate(screen, new Rectangle(Point.Empty, faceSize));
            easel.Graphics.Clear(BackColor);
            PaintCell(easel.Graphics, index, new Rectangle(Point.Empty, faceSize), 0);
            face = new Bitmap(faceSize.Width, faceSize.Height, PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(face)) easel.Render(g);
            faces[index] = face;
            return face;
        }

        // Long lists keep the pictures of about a screen either way, not of everything ever shown.
        private void DropFarFaces(int first, int last)
        {
            int keep = last - first;
            foreach (int index in faces.Keys.Where(i => i < first - keep || i >= last + keep).ToList())
            {
                faces[index].Dispose();
                faces.Remove(index);
            }
        }

        // ---------- Mouse ----------

        private void SetHover(int index)
        {
            if (index == hover) return;
            if (hover >= 0) Glow(hover, 0);
            hover = index;
            if (index >= 0) Glow(index, 1);
        }

        private void Glow(int index, double target)
        {
            if (!glows.TryGetValue(index, out var glow))
            {
                if (target == 0) return;
                AnimatedValue created = null;
                created = new AnimatedValue(this, 0, Theme.MotionFast, () =>
                {
                    if (!glows.TryGetValue(index, out var current) || current != created) return;
                    if (created.Target == 0 && created.Value <= 0.001) glows.Remove(index);
                    InvalidateCell(index);
                });
                glows[index] = glow = created;
            }
            glow.To(target);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            mouse = e.Location;
            if (dragGrip >= 0)
            {
                int room = BarBounds.Height - ThumbBounds.Height;
                if (room > 0) ScrollTo((double)(e.Y - HeaderHeight - dragGrip) / room * MaxScroll, glide: false);
                return;
            }
            bool overBar = MaxScroll > 0 && e.X >= Width - BarSpace && e.Y >= HeaderHeight;
            barGlow.To(overBar ? 1 : 0);
            if (Gliding) return;
            int index = overBar ? -1 : IndexAt(e.Location);
            SetHover(index);
            bool overHeader = HeaderHeight > 0 && HeaderMouse(e.Location, false);
            Cursor = overHeader || (index >= 0 && Clickable) ? Cursors.Hand : Cursors.Default;
            if (index >= 0) CellMouseMove(index, new Point(e.X - CellBounds(index).X, e.Y - CellBounds(index).Y));
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            mouse = new Point(-1, -1);
            barGlow.To(0);
            SetHover(-1);
            if (HeaderHeight > 0) HeaderMouse(mouse, false);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            bool hadRing = showFocus;
            showFocus = false;
            Focus();
            showFocus = false;
            if (hadRing) InvalidateCell(focus);

            if (MaxScroll > 0 && e.X >= Width - BarSpace && e.Y >= HeaderHeight)
            {
                var thumb = ThumbBounds;
                if (e.Y >= thumb.Top && e.Y < thumb.Bottom) { dragGrip = e.Y - thumb.Top; Invalidate(BarBounds); }
                else ScrollTo(offset.Target + (e.Y < thumb.Top ? -1 : 1) * ContentArea.Height * 0.9);
                return;
            }
            if (e.Y < HeaderHeight) { HeaderMouse(e.Location, true); return; }
            pressed = IndexAt(e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (dragGrip >= 0)
            {
                dragGrip = -1;
                Invalidate(BarBounds);
                return;
            }
            int index = pressed;
            pressed = -1;
            if (index < 0 || index != IndexAt(e.Location)) return;
            focus = index;
            var bounds = CellBounds(index);
            CellChosen(index, new Point(e.X - bounds.X, e.Y - bounds.Y));
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (e is HandledMouseEventArgs handled) handled.Handled = true;
            if (MaxScroll == 0) return;
            // A notch moves about a row and a half of small cells, never most of the view.
            double notch = Math.Min(ContentArea.Height * 0.6, Math.Max(110, Measure().Height + Gap));
            ScrollTo(offset.Target - e.Delta / 120.0 * notch);
        }

        // ---------- Keyboard ----------

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Left: case Keys.Right: case Keys.Up: case Keys.Down: case Keys.Enter: return true;
                default: return base.IsInputKey(keyData);
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (Count == 0 || e.Alt) return;
            if (focus >= 0 && CellKey(focus, e)) { ShowFocusOn(focus); e.Handled = true; return; }

            var cells = Measure();
            int page = Math.Max(1, ContentArea.Height / (cells.Height + Gap)) * cells.Columns;
            int from = Math.Max(0, focus), to;
            switch (e.KeyCode)
            {
                case Keys.Left: to = from - 1; break;
                case Keys.Right: to = from + 1; break;
                case Keys.Up: to = from - cells.Columns; if (to < 0) to = from; break;
                case Keys.Down: to = focus < 0 ? 0 : from + cells.Columns; if (to >= Count) to = from; break;
                case Keys.PageUp: to = from - page; break;
                case Keys.PageDown: to = from + page; break;
                case Keys.Home: to = 0; break;
                case Keys.End: to = Count - 1; break;
                case Keys.Enter: case Keys.Space:
                    if (focus < 0) return;
                    ShowFocusOn(focus);
                    CellChosen(focus, null);
                    e.Handled = true;
                    return;
                default: return;
            }
            ShowFocusOn(Math.Max(0, Math.Min(Count - 1, to)));
            EnsureVisible(focus);
            e.Handled = true;
        }

        private void ShowFocusOn(int index)
        {
            int old = focus;
            focus = index;
            showFocus = true;
            AccessibleName = TextOf(index);
            InvalidateCell(old);
            InvalidateCell(index);
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            // Reached with Tab rather than a click: show where the arrows start from.
            if (Count > 0 && MouseButtons == MouseButtons.None && ShowFocusCues) ShowFocusOn(Math.Max(0, focus));
            else InvalidateCell(focus);
        }

        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); InvalidateCell(focus); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DropFaces();
                easel?.Dispose();
                easels.Dispose();
            }
            base.Dispose(disposing);
        }

        // ---------- Shared bits ----------

        protected const double IconCrop = 0.05;

        protected static void PaintCheck(Graphics g, Rectangle box, double on, double glow)
        {
            Draw.Box(g, box, 4, Theme.Mix(Theme.Canvas, Theme.Pink, on), Theme.Mix(Theme.Mix(Theme.TextMuted, Theme.TextPrimary, glow), Theme.Pink, on));
            if (on <= 0.05) return;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float x = box.X, y = box.Y, s = box.Width / 16f;
            using (var pen = new Pen(Color.FromArgb((int)(255 * Math.Min(1, on)), Theme.OnPink), 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(pen, new[] { new PointF(x + 4 * s, y + 8.2f * s), new PointF(x + 7 * s, y + 11.2f * s), new PointF(x + 12 * s, y + 5 * s) });
            g.SmoothingMode = old;
        }

        /// <summary>A picture with rounded corners, scaled to fill the box; crop cuts that share off every edge (icons come with a dark frame).</summary>
        protected static void PaintPicture(Graphics g, Image image, Rectangle box, int radius, double crop = 0)
        {
            try
            {
                var oldSmoothing = g.SmoothingMode;
                var oldInterpolation = g.InterpolationMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                using (var brush = new TextureBrush(image, WrapMode.TileFlipXY))
                using (var path = Draw.CutPath(new RectangleF(box.X, box.Y, box.Width, box.Height), radius))
                {
                    float scale = (float)(1 / (1 - crop * 2)), cut = (float)crop * scale;
                    brush.TranslateTransform(box.X - box.Width * cut, box.Y - box.Height * cut);
                    brush.ScaleTransform(box.Width * scale / image.Width, box.Height * scale / image.Height);
                    g.FillPath(brush, path);
                }
                g.SmoothingMode = oldSmoothing;
                g.InterpolationMode = oldInterpolation;
            }
            catch (ArgumentException) { }   // freed by the cache mid-swap; the next paint is clean
        }
    }

    /// <summary>
    /// Grid of picture tiles with a caption (champions, skins). Tiles stretch
    /// to use the full width; pictures fade in over their placeholder.
    /// </summary>
    sealed class TileGrid : PaintedGrid
    {
        public sealed class Tile
        {
            public string Caption;
            public object Tag;
            public Image Image { get; internal set; }
            internal int Index;
            internal double Cover = 1;       // how much of the placeholder is still over the picture
        }

        private const int Inset = 6, CaptionHeight = 26;
        private List<Tile> tiles = new List<Tile>();
        private double pictureRatio = 1;     // height / width
        private readonly Queue<Action> arrived = new Queue<Action>();
        private Anim.Handle letIn;

        public event Action<Tile> TileClicked;

        public TileGrid() { MinCellWidth = 104; }

        /// <summary>Replaces every tile. Pictures get this shape, scaled to the tile.</summary>
        public void SetTiles(List<Tile> items, int minTileWidth, Size picture, Refill how)
        {
            tiles = items;
            arrived.Clear();
            for (int i = 0; i < tiles.Count; i++) tiles[i].Index = i;
            MinCellWidth = minTileWidth;
            pictureRatio = (double)picture.Height / picture.Width;
            ResetCells(tiles.Count, how);
        }

        /// <summary>The picture has loaded. Ignored when the tile is no longer shown.</summary>
        public void SetImage(Tile tile, Image image)
        {
            if (tile.Index >= tiles.Count || tiles[tile.Index] != tile) return;
            if (!IsCellVisible(tile.Index))
            {
                tile.Cover = 0;
                tile.Image = image;
                RefreshCell(tile.Index);
                return;
            }
            arrived.Enqueue(() =>
            {
                if (!Shows(tile)) return;
                tile.Image = image;
                RefreshCell(tile.Index);
                Anim.Run(this, Theme.MotionEnter, t => { tile.Cover = 1 - t; if (Shows(tile)) InvalidateCell(tile.Index); });
            });
            if (letIn == null || !letIn.Running) LetIn();
        }

        // Pictures arrive by the dozen; a few per frame keeps the frames even.
        private void LetIn()
        {
            letIn = Anim.Run(this, 1000, t =>
            {
                for (int i = 0; i < (Anim.Enabled ? 2 : int.MaxValue) && arrived.Count > 0; i++) arrived.Dequeue()();
                if (arrived.Count == 0) letIn?.Cancel();
            }, done: () => { if (arrived.Count > 0) LetIn(); });
        }

        private bool Shows(Tile tile) => tile.Index < tiles.Count && tiles[tile.Index] == tile;

        protected override int CellHeightFor(int width) => Inset + (int)((width - Inset * 2) * pictureRatio) + CaptionHeight;

        private static Rectangle PictureBounds(Rectangle cell) => new Rectangle(cell.X + Inset, cell.Y + Inset, cell.Width - Inset * 2, cell.Height - Inset - CaptionHeight);

        protected override void PaintCell(Graphics g, int index, Rectangle bounds, double glow)
        {
            var tile = tiles[index];
            Draw.Box(g, bounds, Theme.Cut + 2, Theme.Mix(Theme.Surface, Theme.SurfaceHover, glow),
                            glow > 0 ? Theme.Mix(Theme.Surface, Theme.Pink, glow) : Color.Empty);
            var picture = PictureBounds(bounds);
            if (tile.Image != null) PaintPicture(g, tile.Image, picture, Theme.Cut, pictureRatio == 1 ? IconCrop : 0);
            else Draw.Box(g, picture, Theme.Cut, Theme.SurfaceAlt, Color.Empty);
            Draw.Text(g, tile.Caption, Theme.CardFont, new Rectangle(bounds.X + 6, picture.Bottom, bounds.Width - 12, CaptionHeight),
                      Theme.TextPrimary, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void PaintOver(Graphics g, int index, Rectangle bounds)
        {
            var tile = tiles[index];
            if (tile.Image != null && tile.Cover > 0)
                Draw.Box(g, PictureBounds(bounds), Theme.Cut, Color.FromArgb((int)(tile.Cover * 255), Theme.SurfaceAlt), Color.Empty);
        }

        protected override string TextOf(int index) => tiles[index].Caption;
        protected override void CellChosen(int index, Point? at) => TileClicked?.Invoke(tiles[index]);
    }

    /// <summary>
    /// Table with sortable dark column headers, an icon and optionally a check
    /// box per row. Rows are clicked anywhere to tick them.
    /// </summary>
    sealed class RowTable : PaintedGrid
    {
        public sealed class Column
        {
            public string Title;
            /// <summary>Share of the width left over once every column has its minimum.</summary>
            public double Weight;
            public int MinWidth;
        }

        public sealed class Row
        {
            public string[] Cells;
            /// <summary>Colour of a cell's text; null for the usual one.</summary>
            public Color?[] Colors;
            public string IconUrl;
            public bool Checked;
            public object Tag;
            internal int Index;
            internal double Tick;            // the check mark's fade
            internal Anim.Handle Fade;
            internal bool IconMissing;
        }

        private const int IconSize = 24, CheckSize = 16;
        private readonly List<Column> columns = new List<Column>();
        private readonly LazyImages icons;
        private List<Row> rows = new List<Row>();
        private int hotColumn = -1;

        public bool CheckBoxes;
        /// <summary>Clicking a row chooses it instead: one row at a time, see Chosen.</summary>
        public bool SingleChoice;
        public bool Sortable;
        public int SortColumn { get; private set; }
        public bool SortAscending { get; private set; } = true;

        /// <summary>A header was clicked: refill the table in the new order.</summary>
        public event Action SortChanged;
        /// <summary>A row was ticked, unticked, or (SingleChoice) chosen.</summary>
        public event Action<Row> CheckedChanged;

        public RowTable()
        {
            HeaderHeight = 32;
            Gap = 3;
            icons = new LazyImages(this, () =>
            {
                foreach (var row in rows.Where(r => r.IconMissing)) RefreshCell(row.Index);
            });
        }

        public IReadOnlyList<Row> Rows => rows;
        /// <summary>The chosen row of a SingleChoice table, or null.</summary>
        public Row Chosen => rows.Find(r => r.Checked);

        public void AddColumn(string title, int minWidth, double weight) => columns.Add(new Column { Title = title, MinWidth = minWidth, Weight = weight });

        public void SortBy(int column, bool ascending)
        {
            SortColumn = column;
            SortAscending = ascending;
        }

        public void SetRows(List<Row> items, Refill how)
        {
            rows = items;
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].Index = i;
                rows[i].Tick = rows[i].Checked ? 1 : 0;
                // Asked for now, not when they are first painted: a tab prepared ahead opens with them.
                if (i < 40) icons.Get(rows[i].IconUrl, IconSize, IconSize);
            }
            ResetCells(rows.Count, how);
        }

        /// <summary>Changes one cell's text, and its colour when given.</summary>
        public void SetCell(Row row, int column, string text, Color? color = null)
        {
            if (row.Index >= rows.Count || rows[row.Index] != row) return;
            row.Cells[column] = text;
            if (color != null)
            {
                row.Colors = row.Colors ?? new Color?[row.Cells.Length];
                row.Colors[column] = color;
            }
            RefreshCell(row.Index);
        }

        public void EnsureVisible(Row row)
        {
            if (row.Index < rows.Count && rows[row.Index] == row) EnsureVisible(row.Index);
        }

        protected override bool Clickable => CheckBoxes || SingleChoice;
        protected override int CellHeightFor(int width) => 34;
        protected override string TextOf(int index) => string.Join(", ", rows[index].Cells.Where(c => !string.IsNullOrEmpty(c))) + (!rows[index].Checked ? "" : SingleChoice ? ", chosen" : ", ticked");

        private int LeadWidth => 10 + (CheckBoxes ? CheckSize + 10 : 0);

        private Rectangle ColumnBounds(int column, Rectangle row)
        {
            int left = row.X + LeadWidth, spare = row.Width - LeadWidth - columns.Sum(c => c.MinWidth);
            double weights = Math.Max(0.001, columns.Sum(c => c.Weight));
            int x = left, width = 0;
            for (int i = 0; i <= column; i++)
            {
                x += width;
                width = Math.Max(20, columns[i].MinWidth + (int)(spare * columns[i].Weight / weights));
            }
            return new Rectangle(x, row.Y, Math.Min(width, row.Right - x) - 12, row.Height);
        }

        protected override void PaintHeader(Graphics g, Rectangle bounds)
        {
            var strip = new Rectangle(0, 0, CellsWidth, HeaderHeight - 4);
            using (var back = new SolidBrush(BackColor)) g.FillRectangle(back, bounds);
            Draw.Box(g, strip, Theme.Cut, Theme.Surface, Color.Empty);
            for (int i = 0; i < columns.Count; i++)
            {
                var cell = ColumnBounds(i, strip);
                bool sorted = Sortable && i == SortColumn;
                var color = sorted || (Sortable && i == hotColumn) ? Theme.TextPrimary : Theme.TextMuted;
                Draw.Text(g, columns[i].Title, Theme.CardStrongFont, cell, color);
                if (sorted) PaintSortMark(g, cell.X + Draw.TextWidth(columns[i].Title, Theme.CardStrongFont) + 12, strip.Y + strip.Height / 2);
            }
        }

        private void PaintSortMark(Graphics g, int x, int y)
        {
            int s = SortAscending ? 1 : -1;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Theme.Pink, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(pen, new[] { new PointF(x - 4, y + 2 * s), new PointF(x, y - 2 * s), new PointF(x + 4, y + 2 * s) });
            g.SmoothingMode = old;
        }

        protected override void PaintCell(Graphics g, int index, Rectangle bounds, double glow)
        {
            var row = rows[index];
            var fill = Theme.Mix(Theme.Mix(Theme.SurfaceAlt, Theme.Surface, glow), Theme.Pink, row.Tick * 0.12);
            Draw.Box(g, bounds, Theme.Cut, fill, SingleChoice && row.Tick > 0 ? Theme.Mix(fill, Theme.Pink, row.Tick) : Color.Empty);
            if (CheckBoxes) PaintCheck(g, new Rectangle(bounds.X + 10, bounds.Y + (bounds.Height - CheckSize) / 2, CheckSize, CheckSize), row.Tick, glow);

            for (int i = 0; i < columns.Count; i++)
            {
                var cell = ColumnBounds(i, bounds);
                if (i == 0 && row.IconUrl != null)
                {
                    var box = new Rectangle(cell.X, bounds.Y + (bounds.Height - IconSize) / 2, IconSize, IconSize);
                    var icon = icons.Get(row.IconUrl, IconSize, IconSize);
                    row.IconMissing = icon == null;
                    if (icon != null) PaintPicture(g, icon, box, 4, IconCrop);
                    else Draw.Box(g, box, 4, Theme.Surface, Color.Empty);
                    cell = Rectangle.FromLTRB(box.Right + 10, cell.Top, cell.Right, cell.Bottom);
                }
                Draw.Text(g, row.Cells[i], i == 0 ? Theme.RowHeaderFont : Theme.RowFont, cell,
                          (row.Colors != null ? row.Colors[i] : null) ?? (i == 0 ? Theme.TextPrimary : Theme.TextMuted));
            }
        }

        protected override bool HeaderMouse(Point at, bool click)
        {
            int column = -1;
            if (Sortable && at.Y >= 0 && at.Y < HeaderHeight - 4)
                for (int i = 0; i < columns.Count; i++)
                    if (at.X >= ColumnBounds(i, new Rectangle(0, 0, CellsWidth, HeaderHeight)).X - (i == 0 ? LeadWidth : 6)) column = i;
            if (column != hotColumn)
            {
                hotColumn = column;
                Invalidate(new Rectangle(0, 0, Width, HeaderHeight));
            }
            if (!click || column < 0) return column >= 0;
            SortBy(column, column != SortColumn || !SortAscending);
            Invalidate(new Rectangle(0, 0, Width, HeaderHeight));
            SortChanged?.Invoke();
            return true;
        }

        protected override bool CellKey(int index, KeyEventArgs e)
        {
            // The headers have no focus of their own: Ctrl+Left/Right sorts by the neighbouring column, or turns the order around.
            if (!Sortable || !e.Control || (e.KeyCode != Keys.Left && e.KeyCode != Keys.Right)) return false;
            int column = Math.Max(0, Math.Min(columns.Count - 1, SortColumn + (e.KeyCode == Keys.Left ? -1 : 1)));
            SortBy(column, column != SortColumn || !SortAscending);
            Invalidate();
            SortChanged?.Invoke();
            return true;
        }

        protected override void CellChosen(int index, Point? at)
        {
            var row = rows[index];
            if (SingleChoice)
            {
                if (row.Checked) return;
                if (Chosen != null) Tick(Chosen, false);
                Tick(row, true);
            }
            else if (CheckBoxes) Tick(row, !row.Checked);
            else return;
            CheckedChanged?.Invoke(row);
        }

        private void Tick(Row row, bool on)
        {
            row.Checked = on;
            row.Fade?.Cancel();
            double from = row.Tick, to = on ? 1 : 0;
            row.Fade = Anim.Run(this, Theme.MotionFast, t =>
            {
                row.Tick = from + (to - from) * t;
                if (row.Index < rows.Count && rows[row.Index] == row) RefreshCell(row.Index);
            });
        }
    }

    /// <summary>
    /// One row of controls: some from the left, some from the right, and one in
    /// between that takes what is left (and gives way first in a narrow window).
    /// </summary>
    sealed class BarPanel : Panel
    {
        private readonly List<Control> left = new List<Control>(), right = new List<Control>();
        private readonly HashSet<Control> hidden = new HashSet<Control>();
        private Control fill;

        public BarPanel(DockStyle dock)
        {
            Dock = dock;
            Height = 42;
            Padding = dock == DockStyle.Top ? new Padding(0, 0, 0, 12) : new Padding(0, 10, 0, 0);
            BackColor = Theme.Canvas;
            Theme.SetDoubleBuffered(this);
        }

        public BarPanel AddLeft(params Control[] controls) { left.AddRange(controls); Controls.AddRange(controls); return this; }
        public BarPanel AddRight(params Control[] controls) { right.AddRange(controls); Controls.AddRange(controls); return this; }
        public BarPanel SetFill(Control control) { fill = control; Controls.Add(control); return this; }

        /// <summary>Shows or hides one of the controls; its neighbours close the gap.</summary>
        public void SetShown(Control control, bool shown)
        {
            if (shown) hidden.Remove(control); else hidden.Add(control);
            control.Visible = shown;
            PerformLayout();
        }

        /// <summary>A muted, ellipsized line for the space in between.</summary>
        public static Label Note(string text = "")
        {
            return new Label
            {
                Text = text, AutoSize = false, AutoEllipsis = true, Height = 20, Font = Theme.StatusFont, ForeColor = Theme.TextMuted,
                TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false
            };
        }

        public static Label Title(string text)
        {
            return new Label
            {
                Text = text, AutoSize = true, Font = Theme.RowHeaderFont, ForeColor = Theme.TextPrimary, UseMnemonic = false, Margin = new Padding(0, 0, 6, 0)
            };
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int x = 0, end = ClientSize.Width, room = ClientSize.Height - Padding.Vertical;
            void Place(Control c, int at) => c.Location = new Point(at, Padding.Top + (room - c.Height) / 2);
            foreach (var c in left)
            {
                if (hidden.Contains(c)) continue;
                Place(c, x);
                x += c.Width + c.Margin.Right + Theme.Space2 - 3;
            }
            for (int i = right.Count - 1; i >= 0; i--)
            {
                end -= right[i].Width;
                Place(right[i], end);
                end -= Theme.Space2;
            }
            if (fill == null) return;
            int rest = end - x - Theme.Space2;
            fill.Width = rest < 90 ? 0 : rest;   // a few letters and an ellipsis help nobody
            Place(fill, x + 4);
        }
    }

    /// <summary>Search box with a rounded frame that lights up while typing. Escape empties it.</summary>
    sealed class SearchField : Panel
    {
        private readonly AnimatedValue focused;
        public TextBox Box { get; }

        public SearchField(string hint, int width)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Size = new Size(width, 30);
            BackColor = Theme.Surface;
            Cursor = Cursors.IBeam;
            focused = new AnimatedValue(this, 0, Theme.MotionFast, Invalidate);
            Box = new HintTextBox
            {
                Hint = hint, AccessibleName = hint, BorderStyle = BorderStyle.None, Font = Theme.RowFont, BackColor = Theme.Surface, ForeColor = Theme.TextPrimary,
                Width = width - 20, Left = 10
            };
            Box.Top = (Height - Box.Height) / 2;
            Box.GotFocus += (s, e) => focused.To(1);
            Box.LostFocus += (s, e) => focused.To(0);
            Box.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Escape || Box.TextLength == 0) return;
                Box.Clear();
                e.SuppressKeyPress = true;   // no beep
            };
            Controls.Add(Box);
        }

        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Box.Focus(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent?.BackColor ?? Theme.Canvas);
            Draw.Box(e.Graphics, ClientRectangle, Theme.Cut, Theme.Surface, Theme.Mix(Theme.Hairline, Theme.Pink, focused.Value));
        }

        /// <summary>The system's own hint text is too dark for this background, so it is drawn here.</summary>
        private sealed class HintTextBox : TextBox
        {
            public string Hint = "";

            protected override void WndProc(ref Message m)
            {
                // Windows clears a new text box in white first, which flashes up on a dark window.
                if (m.Msg == 0x0014)
                {
                    using (var g = Graphics.FromHdc(m.WParam)) g.Clear(BackColor);
                    m.Result = (IntPtr)1;
                    return;
                }
                base.WndProc(ref m);
                const int wmPaint = 0x000F, wmPrintClient = 0x0318;
                if ((m.Msg != wmPaint && m.Msg != wmPrintClient) || TextLength > 0) return;
                using (var g = m.Msg == wmPrintClient ? Graphics.FromHdc(m.WParam) : Graphics.FromHwnd(Handle))
                    Draw.Text(g, Hint, Font, new Rectangle(1, 0, Width - 2, Height), Theme.TextMuted);
            }
        }
    }
}
