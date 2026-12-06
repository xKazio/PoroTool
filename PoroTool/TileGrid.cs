using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// Grid of image tiles with a caption, drawn as one control. A Panel +
    /// PictureBox + Label per tile meant ~500 window handles for the champion
    /// grid, which took a third of a second to build and froze the window;
    /// this paints only the visible rows.
    /// </summary>
    sealed class TileGrid : ScrollableControl
    {
        public sealed class Tile
        {
            public string Caption;
            public Image Image;
            public object Tag;
        }

        private readonly List<Tile> tiles = new List<Tile>();
        private Size tileSize = new Size(104, 132);
        private Size imageSize = new Size(96, 96);
        private const int Gap = 8;
        private int hoverIndex = -1;

        public event Action<Tile> TileClicked;

        public TileGrid()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            AutoScroll = true;
        }

        public Font CaptionFont { get; set; }
        public Color CaptionColor { get; set; } = Color.Black;
        public Color PlaceholderColor { get; set; } = Color.Gainsboro;
        public Color HoverColor { get; set; } = Color.FromArgb(24, 0, 0, 0);

        /// <summary>Replaces every tile (tile and image sizes in pixels).</summary>
        public void SetTiles(IEnumerable<Tile> items, Size tile, Size image)
        {
            tiles.Clear();
            tiles.AddRange(items);
            tileSize = tile;
            imageSize = image;
            hoverIndex = -1;
            AutoScrollPosition = Point.Empty;
            UpdateScrollSize();
            Invalidate();
        }

        /// <summary>Redraws one tile, e.g. once its image has loaded.</summary>
        public void InvalidateTile(Tile tile)
        {
            int index = tiles.IndexOf(tile);
            if (index >= 0) Invalidate(TileBounds(index));
        }

        private int Columns => Math.Max(1, (ClientSize.Width - Gap) / (tileSize.Width + Gap));

        private Rectangle TileBounds(int index)
        {
            int column = index % Columns, row = index / Columns;
            return new Rectangle(Gap + column * (tileSize.Width + Gap) + AutoScrollPosition.X,
                                 Gap + row * (tileSize.Height + Gap) + AutoScrollPosition.Y,
                                 tileSize.Width, tileSize.Height);
        }

        private int IndexAt(Point point)
        {
            int x = point.X - AutoScrollPosition.X - Gap, y = point.Y - AutoScrollPosition.Y - Gap;
            if (x < 0 || y < 0) return -1;
            int column = x / (tileSize.Width + Gap), row = y / (tileSize.Height + Gap);
            if (column >= Columns || x % (tileSize.Width + Gap) >= tileSize.Width ||
                y % (tileSize.Height + Gap) >= tileSize.Height) return -1;
            int index = row * Columns + column;
            return index < tiles.Count ? index : -1;
        }

        private void UpdateScrollSize()
        {
            int rows = (tiles.Count + Columns - 1) / Columns;
            AutoScrollMinSize = new Size(0, Gap + rows * (tileSize.Height + Gap));
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateScrollSize();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            if (tiles.Count == 0) return;

            int rowHeight = tileSize.Height + Gap;
            int firstRow = Math.Max(0, (e.ClipRectangle.Top - AutoScrollPosition.Y - Gap) / rowHeight);
            int lastRow = (e.ClipRectangle.Bottom - AutoScrollPosition.Y - Gap) / rowHeight;
            var font = CaptionFont ?? Font;

            for (int index = firstRow * Columns; index < tiles.Count && index / Columns <= lastRow; index++)
            {
                var bounds = TileBounds(index);
                if (!bounds.IntersectsWith(e.ClipRectangle)) continue;
                var tile = tiles[index];

                if (index == hoverIndex)
                    using (var hover = new SolidBrush(HoverColor)) e.Graphics.FillRectangle(hover, bounds);

                var imageBounds = new Rectangle(bounds.X + (bounds.Width - imageSize.Width) / 2, bounds.Y + 4,
                                                imageSize.Width, imageSize.Height);
                var image = tile.Image;
                if (image != null)
                {
                    try { e.Graphics.DrawImage(image, imageBounds); }
                    catch (ArgumentException) { }   // image freed by the cache mid-swap; the next paint is clean
                }
                else
                {
                    using (var placeholder = new SolidBrush(PlaceholderColor)) e.Graphics.FillRectangle(placeholder, imageBounds);
                }

                var captionBounds = new Rectangle(bounds.X, imageBounds.Bottom + 4, bounds.Width, bounds.Bottom - imageBounds.Bottom - 4);
                TextRenderer.DrawText(e.Graphics, tile.Caption ?? "", font, captionBounds, CaptionColor,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.EndEllipsis |
                                      TextFormatFlags.NoPrefix);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int index = IndexAt(e.Location);
            if (index == hoverIndex) return;
            if (hoverIndex >= 0 && hoverIndex < tiles.Count) Invalidate(TileBounds(hoverIndex));
            hoverIndex = index;
            if (index >= 0) Invalidate(TileBounds(index));
            Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverIndex >= 0 && hoverIndex < tiles.Count) Invalidate(TileBounds(hoverIndex));
            hoverIndex = -1;
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            int index = IndexAt(e.Location);
            if (index >= 0) TileClicked?.Invoke(tiles[index]);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            // Scrolling moves tiles under a still cursor.
            OnMouseMove(new MouseEventArgs(MouseButtons.None, 0, e.X, e.Y, 0));
        }

        protected override void OnScroll(ScrollEventArgs se)
        {
            base.OnScroll(se);
            Invalidate();
        }
    }
}
