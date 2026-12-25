using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace PoroTool
{
    enum Glyph { None, Live, Bolt, Chest, Badge, Picture, Friends, Coin, Calendar, Chat, Console, Sliders, Search, Leave, Export, Refresh }

    /// <summary>
    /// The app's own icons, drawn on a 16 x 16 grid with straight lines and
    /// mitred corners: the shape in the text colour, one detail in the accent.
    /// </summary>
    static class Glyphs
    {
        private sealed class Drawing
        {
            public readonly List<(PointF[] Points, bool Closed)> Lines = new List<(PointF[], bool)>();
            public readonly List<(PointF[] Points, bool Closed)> Accents = new List<(PointF[], bool)>();
            public readonly List<PointF[]> Fills = new List<PointF[]>();     // accent colour

            public Drawing Line(params float[] xy) { Lines.Add((Points(xy), false)); return this; }
            public Drawing Shape(params float[] xy) { Lines.Add((Points(xy), true)); return this; }
            public Drawing Accent(params float[] xy) { Accents.Add((Points(xy), false)); return this; }
            public Drawing Fill(params float[] xy) { Fills.Add(Points(xy)); return this; }

            private static PointF[] Points(float[] xy)
            {
                var points = new PointF[xy.Length / 2];
                for (int i = 0; i < points.Length; i++) points[i] = new PointF(xy[i * 2], xy[i * 2 + 1]);
                return points;
            }
        }

        private static readonly Dictionary<Glyph, Drawing> drawings = new Dictionary<Glyph, Drawing>
        {
            [Glyph.Live] = new Drawing().Line(1, 5, 1, 1, 5, 1).Line(11, 1, 15, 1, 15, 5).Line(15, 11, 15, 15, 11, 15).Line(5, 15, 1, 15, 1, 11)
                                        .Fill(8, 4, 12, 8, 8, 12, 4, 8),
            [Glyph.Bolt] = new Drawing().Fill(9.5f, 0.5f, 2.5f, 9.2f, 7.4f, 9.2f, 6, 15.5f, 13.5f, 6.4f, 8.6f, 6.4f),
            [Glyph.Chest] = new Drawing().Shape(1.5f, 6.5f, 4, 2, 12, 2, 14.5f, 6.5f, 14.5f, 14, 1.5f, 14).Line(1.5f, 7.5f, 14.5f, 7.5f)
                                         .Fill(6.3f, 6, 9.7f, 6, 9.7f, 10.5f, 6.3f, 10.5f),
            [Glyph.Badge] = new Drawing().Shape(8, 1, 14.3f, 3.6f, 14.3f, 9, 8, 15, 1.7f, 9, 1.7f, 3.6f).Fill(8, 4.2f, 10, 6.2f, 8, 8.2f, 6, 6.2f)
                                         .Fill(5, 10.2f, 8, 8.8f, 11, 10.2f, 8, 12.6f),
            [Glyph.Picture] = new Drawing().Shape(1.5f, 2.5f, 11.5f, 2.5f, 14.5f, 5.5f, 14.5f, 13.5f, 1.5f, 13.5f)
                                           .Fill(3.4f, 12, 6.8f, 6.6f, 9, 9.6f, 10.4f, 8.2f, 12.8f, 12),
            [Glyph.Friends] = new Drawing().Shape(5.5f, 2, 8, 4.5f, 5.5f, 7, 3, 4.5f).Line(1, 14, 1, 11.4f, 3, 9.4f, 8, 9.4f, 10, 11.4f, 10, 14)
                                           .Fill(11.6f, 3.4f, 13.8f, 5.6f, 11.6f, 7.8f, 9.4f, 5.6f).Accent(12, 9.8f, 13.4f, 9.8f, 15, 11.4f, 15, 14),
            [Glyph.Coin] = new Drawing().Shape(8, 1, 14.3f, 4.6f, 14.3f, 11.4f, 8, 15, 1.7f, 11.4f, 1.7f, 4.6f).Accent(8, 4.8f, 8, 11.2f).Accent(4.8f, 8, 11.2f, 8),
            [Glyph.Calendar] = new Drawing().Shape(1.5f, 3, 14.5f, 3, 14.5f, 14.5f, 1.5f, 14.5f).Line(1.5f, 6.5f, 14.5f, 6.5f).Line(5, 0.8f, 5, 4.6f).Line(11, 0.8f, 11, 4.6f)
                                            .Fill(8.6f, 9, 12, 9, 12, 12.2f, 8.6f, 12.2f),
            [Glyph.Chat] = new Drawing().Shape(1.5f, 2, 14.5f, 2, 14.5f, 11, 8.4f, 11, 4.6f, 14.8f, 4.6f, 11, 1.5f, 11)
                                        .Fill(4.6f, 5.2f, 6.8f, 5.2f, 6.8f, 7.8f, 4.6f, 7.8f).Fill(9.2f, 5.2f, 11.4f, 5.2f, 11.4f, 7.8f, 9.2f, 7.8f),
            [Glyph.Console] = new Drawing().Shape(1.5f, 2.5f, 14.5f, 2.5f, 14.5f, 13.5f, 1.5f, 13.5f).Accent(4.2f, 5.4f, 7, 8, 4.2f, 10.6f).Accent(8.6f, 10.6f, 12, 10.6f),
            [Glyph.Sliders] = new Drawing().Line(1, 3.5f, 15, 3.5f).Line(1, 8, 15, 8).Line(1, 12.5f, 15, 12.5f)
                                           .Fill(3.2f, 1.4f, 6.4f, 1.4f, 6.4f, 5.6f, 3.2f, 5.6f).Fill(9.6f, 5.9f, 12.8f, 5.9f, 12.8f, 10.1f, 9.6f, 10.1f)
                                           .Fill(5.2f, 10.4f, 8.4f, 10.4f, 8.4f, 14.6f, 5.2f, 14.6f),
            [Glyph.Search] = new Drawing().Shape(4.6f, 1.5f, 8.6f, 1.5f, 11.4f, 4.4f, 11.4f, 8.6f, 8.6f, 11.4f, 4.6f, 11.4f, 1.7f, 8.6f, 1.7f, 4.4f).Accent(10, 10, 14.6f, 14.6f),
            [Glyph.Leave] = new Drawing().Line(9, 1.5f, 2, 1.5f, 2, 14.5f, 9, 14.5f).Accent(6, 8, 14, 8).Accent(10.6f, 4.4f, 14.2f, 8, 10.6f, 11.6f),
            [Glyph.Export] = new Drawing().Line(1.5f, 10, 1.5f, 14.5f, 14.5f, 14.5f, 14.5f, 10).Accent(8, 1, 8, 10).Accent(4.4f, 6.8f, 8, 10.4f, 11.6f, 6.8f),
            [Glyph.Refresh] = new Drawing().Line(13.6f, 5, 8, 1.8f, 2.4f, 5, 2.4f, 11, 8, 14.2f, 13.6f, 11).Accent(13.6f, 0.8f, 13.6f, 5, 9.4f, 5),
        };

        /// <summary>Draws an icon into a square; at 16 px every point sits where the grid says.</summary>
        public static void Paint(Graphics g, Glyph glyph, RectangleF bounds, Color line, Color accent)
        {
            if (!drawings.TryGetValue(glyph, out var drawing)) return;
            var state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            float scale = Math.Min(bounds.Width, bounds.Height) / 16f;
            g.TranslateTransform(bounds.X, bounds.Y);
            g.ScaleTransform(scale, scale);
            using (var pen = new Pen(line, 1.5f) { LineJoin = LineJoin.Miter })
            using (var accentPen = new Pen(accent, 1.7f) { LineJoin = LineJoin.Miter })
            using (var brush = new SolidBrush(accent))
            {
                foreach (var points in drawing.Fills) g.FillPolygon(brush, points);
                foreach (var (points, closed) in drawing.Lines) if (closed) g.DrawPolygon(pen, points); else g.DrawLines(pen, points);
                foreach (var (points, _) in drawing.Accents) g.DrawLines(accentPen, points);
            }
            g.Restore(state);
        }
    }
}
