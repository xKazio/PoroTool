using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// The player cards of the Live tab: your team on top, the opponents
    /// below. Every card is drawn once into a picture when its data changes;
    /// animations only move, fade and copy those pictures, so a frame costs
    /// the same however much a card says. When the columns don't fit, arrows
    /// at the sides bring in the rest, as in the tab strip.
    /// </summary>
    sealed class LiveBoard : Control
    {
        private const int Gap = Theme.Space2, HeaderHeight = 24, ArrowWidth = 30;
        private const int Columns = 5, MinColumn = 150, MaxColumn = 330, MaxRowHeight = 600;
        private const int Rise = 14, RenderBudgetMs = 4;

        /// <summary>A card on the board with its picture and whatever about it is moving.</summary>
        private sealed class CardView
        {
            public LiveCard Data;
            public Rectangle Bounds;                       // before scrolling
            public int Column;
            public CardPicture Picture, Previous;
            public bool Dirty = true, IconsMissing;
            public string Ages = "";                       // the "2h" texts in the picture

            public bool Entering = true;                   // hasn't started to arrive yet
            public double EnterAt, Shown;                  // Shown: 0 (away) .. 1 (in place)
            public double Fade = 1;                        // Previous -> Picture
            public Anim.Handle Fading, Sliding;
            public Point SlideFrom;
            public double Slide = 1;
            public AnimatedValue Hover, Bar;
            public Rectangle BarBounds;                    // inside the card; empty without a bar
            public double WinRate = -1;

            public void Dispose()
            {
                Fading?.Cancel();
                Sliding?.Cancel();
                Picture?.Dispose();
                Previous?.Dispose();
                Picture = Previous = null;
            }
        }

        /// <summary>What fits into a player card of a certain height, the same for a whole row.</summary>
        private struct Plan
        {
            public int Rank, Gap, Tags, Lines, LineHeight, ChampionLines;
            public bool Bar, Champion, Form, Extra, Compact;
            public bool TagAsHeading;                      // the first tag stands where "Last games" would
        }

        private readonly List<CardView> cards = new List<CardView>();
        private readonly LazyImages images;
        private readonly AnimatedValue scroll, leftArrow, rightArrow;
        private readonly DarkToolTip toolTip = new DarkToolTip();
        private readonly Timer ageTimer = new Timer { Interval = 60000 };
        private static readonly Stopwatch clock = Stopwatch.StartNew();

        private LiveSnapshot shown = new LiveSnapshot();
        private CardPicture back;                          // own back buffer: the stock one is allocated anew for every frame
        private Anim.Handle renderer;
        private int columnWidth, columnCount, allyHeight, enemyTop, enemyHeight;
        private Plan allyPlan, enemyPlan;
        private int hoverArrow;
        private CardView hoverCard, focusCard;
        private bool hoverPicks;

        /// <summary>A card with a name was clicked.</summary>
        public event Action<PlayerSlot> PlayerClicked;
        /// <summary>Where a click leads ("OP.GG"), for the tooltip.</summary>
        public Func<string> SiteName = () => "";

        public LiveBoard()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque | ControlStyles.Selectable, true);
            TabStop = true;
            BackColor = Theme.Canvas;
            AccessibleRole = AccessibleRole.List;
            AccessibleName = "Players";
            images = new LazyImages(this, OnIconsLoaded);
            scroll = new AnimatedValue(this, 0, 260, Invalidate);
            leftArrow = new AnimatedValue(this, 0, Theme.MotionFast, Invalidate);
            rightArrow = new AnimatedValue(this, 0, Theme.MotionFast, Invalidate);
            ageTimer.Tick += (s, e) => RefreshAges();
            ageTimer.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var card in cards) card.Dispose();
                cards.Clear();
                renderer?.Cancel();
                back?.Dispose();
                toolTip.Dispose();
                ageTimer.Dispose();
            }
            base.Dispose(disposing);
        }

        // ---------- Data ----------

        /// <summary>
        /// Shows a new state. Cards that stay keep their place and picture;
        /// only what changed is drawn again, and only new cards arrive.
        /// </summary>
        public void ShowSnapshot(LiveSnapshot next)
        {
            if (ReferenceEquals(next, shown)) return;
            bool sameBoard = next.Id == shown.Id;
            var old = new List<CardView>(cards);
            cards.Clear();

            void Add(List<LiveCard> team, int delay)
            {
                for (int i = 0; i < team.Count; i++)
                {
                    var data = team[i];
                    // From one stage to the next a card follows its player.
                    var card = old.Find(c => sameBoard ? c.Data.Slot.Key == data.Slot.Key
                                                       : c.Data.Slot.Puuid.Length > 0 && c.Data.Slot.Puuid == data.Slot.Puuid);
                    if (card != null)
                    {
                        old.Remove(card);
                        if (!card.Data.SameAs(data)) card.Dirty = true;
                    }
                    else
                    {
                        card = new CardView { EnterAt = clock.Elapsed.TotalMilliseconds + i * Theme.MotionStagger + delay };
                        var view = card;
                        card.Hover = new AnimatedValue(this, 0, Theme.MotionFast, () => InvalidateCard(view));
                        card.Bar = new AnimatedValue(this, 0, 520, () => InvalidateBar(view));
                    }
                    card.Data = data;
                    card.Column = i;
                    cards.Add(card);
                }
            }
            Add(next.Allies, 0);
            Add(next.Enemies, Theme.MotionStagger * 2);

            foreach (var gone in old)
            {
                InvalidateCard(gone);
                if (gone == hoverCard) SetHover(null);
                if (gone == focusCard) focusCard = null;
                gone.Dispose();
            }

            bool sameFrame = sameBoard && next.Stage == shown.Stage && next.Allies.Count == shown.Allies.Count &&
                             next.Enemies.Count == shown.Enemies.Count && next.Allies.All(c => c.HasPick) == shown.Allies.All(c => c.HasPick);
            shown = next;
            if (sameFrame) Invalidate(new Rectangle(0, 0, Width, HeaderHeight));   // the hidden picks
            else { Arrange(slide: true); Invalidate(); }
            RenderSoon();

            // What arrives while the mouse rests on a card belongs in its tooltip, too.
            // Only a different text: setting it anew would hide an open one.
            string tip = hoverCard == null ? null : Describe(hoverCard);
            if (tip != null && tip != toolTip.GetToolTip(this)) toolTip.SetToolTip(this, tip);
        }

        /// <summary>Champion names have become available (or changed).</summary>
        public void RedrawAll()
        {
            foreach (var card in cards) card.Dirty = true;
            Invalidate();
            RenderSoon();
        }

        private void OnIconsLoaded()
        {
            foreach (var card in cards) if (card.IconsMissing) card.Dirty = true;
            if (shown.HiddenPicks.Count > 0) Invalidate(new Rectangle(0, 0, Width, HeaderHeight));
            RenderSoon();
        }

        private void RefreshAges()
        {
            foreach (var card in cards)
                if (card.Picture != null && AgesOf(card) != card.Ages) card.Dirty = true;
            RenderSoon();
        }

        private static string AgesOf(CardView card) =>
            card.Data.Profile == null ? "" : string.Join(",", card.Data.Profile.Recent.Take(10).Select(g => Age(g.CreatedMs)));

        // ---------- Layout ----------

        private bool Overflows => columnCount * (columnWidth + Gap) - Gap > Width;
        private Rectangle Viewport => Overflows ? new Rectangle(ArrowWidth, 0, Math.Max(1, Width - ArrowWidth * 2), Height) : ClientRectangle;
        private int MaxScroll => Overflows ? columnCount * (columnWidth + Gap) - Gap - Viewport.Width : 0;

        private void Arrange(bool slide)
        {
            if (Width < 10 || Height < 10) return;

            int count = Math.Max(shown.Allies.Count, shown.Enemies.Count);
            int fit = Math.Max(1, (Width + Gap) / (MinColumn + Gap));
            columnCount = Math.Max(count, Math.Min(Columns, fit));
            if (columnCount <= fit)
            {
                columnWidth = Math.Min(MaxColumn, (Width - Gap * (columnCount - 1)) / columnCount);
            }
            else
            {
                int visible = Math.Max(1, (Width - ArrowWidth * 2 + Gap) / (MinColumn + Gap));
                columnWidth = (Width - ArrowWidth * 2 + Gap) / visible - Gap;
            }

            bool enemies = shown.Enemies.Count > 0;
            // The compact cards are for champion statistics, which only a champ select has.
            bool named = shown.Stage == LiveStage.Game && !shown.Id.StartsWith("champ select") || shown.Enemies.Any(c => !c.Anonymous);
            int rows = Height - HeaderHeight;
            if (!enemies)
            {
                allyHeight = Math.Min(MaxRowHeight, rows);
                enemyHeight = 0;
            }
            else
            {
                rows -= HeaderHeight + Gap;
                enemyHeight = named ? Math.Min(MaxRowHeight, rows / 2) : rows >= 600 ? 192 : rows >= 380 ? 98 : 72;
                allyHeight = Math.Min(MaxRowHeight, rows - enemyHeight);
            }
            enemyTop = HeaderHeight + allyHeight + Gap + HeaderHeight;
            allyPlan = PlanFor(allyHeight, shown.Allies.All(c => c.HasPick));
            enemyPlan = named ? PlanFor(enemyHeight, true) : new Plan { Compact = true };

            foreach (var card in cards)
            {
                bool enemy = card.Data.Slot.Enemy;
                var bounds = new Rectangle(card.Column * (columnWidth + Gap), enemy ? enemyTop : HeaderHeight, columnWidth, enemy ? enemyHeight : allyHeight);
                if (bounds == card.Bounds) { card.Dirty |= slide; continue; }   // the plan may differ all the same
                if (bounds.Size != card.Bounds.Size) card.Dirty = true;
                else if (slide) card.Dirty = true;
                if (slide && !card.Entering && card.Bounds.Location != bounds.Location) SlideFrom(card, bounds);
                card.Bounds = bounds;
            }
            ScrollTo(scroll.Target, animate: false);
        }

        private void SlideFrom(CardView card, Rectangle to)
        {
            card.Sliding?.Cancel();
            card.SlideFrom = new Point(card.Bounds.X - to.X, card.Bounds.Y - to.Y);
            card.Slide = 0;
            card.Sliding = Anim.Run(this, Theme.MotionEnter, t => { card.Slide = t; Invalidate(); });
        }

        private static Plan PlanFor(int height, bool picks)
        {
            var plan = RoomyPlan(height, picks);
            if (plan.Lines >= 5) return plan;
            var tight = TightPlan(height);
            return tight.Lines > plan.Lines ? tight : plan;
        }

        /// <summary>For two teams in a window of the usual size: a small crest leaves room for the games.</summary>
        private static Plan TightPlan(int height)
        {
            var plan = new Plan { Rank = 34, Gap = 3, Champion = true, Form = true, TagAsHeading = true };
            int rest = height - 8 - 32 - plan.Rank - plan.Gap - 39 - 26;
            plan.Lines = Math.Min(5, rest / 17);
            if (plan.Lines < 3) return new Plan();
            if (rest - 10 >= plan.Lines * 17) { plan.Bar = true; rest -= 10; }
            plan.LineHeight = Math.Min(20, rest / plan.Lines);
            return plan;
        }

        private static Plan RoomyPlan(int height, bool picks)
        {
            // Sections join in order of importance as long as there is room.
            bool small = height < 190;
            var plan = new Plan { Rank = small ? 34 : 48, Gap = small ? 3 : 7, LineHeight = 20 };
            int rest = height - 16 - 24 - plan.Rank;
            if (rest >= plan.Gap + 39) { plan.Champion = true; rest -= plan.Gap + 39; }
            if (rest >= plan.Gap + 19) { plan.Form = true; rest -= plan.Gap + 19; }
            if (rest >= 26) { plan.Tags = 1; rest -= 26; }
            if (rest >= 10) { plan.Bar = true; rest -= 10; }

            // The games as lines instead of just won/lost.
            if (plan.Form && rest >= 3 * plan.LineHeight)
            {
                plan.Lines = Math.Min(5, rest / plan.LineHeight);
                rest -= plan.Lines * plan.LineHeight;
            }
            if (plan.Lines >= 5)
            {
                if (picks && rest >= 50) { plan.Extra = true; rest -= 50; }
                if (!picks && rest + 46 - 26 >= 3 * plan.LineHeight)
                {
                    // Without a pick the most played champions get lines of their own;
                    // a teammate's pick beside them takes the same room.
                    plan.ChampionLines = Math.Min(5, (rest + 46 - 26) / plan.LineHeight);
                    rest -= plan.ChampionLines * plan.LineHeight + 26 - 46;
                }
            }
            if (plan.Tags == 1 && rest >= 22) { plan.Tags = 2; rest -= 22; }
            if (plan.Lines >= 5)
            {
                int more = Math.Min(5, rest / plan.LineHeight);
                plan.Lines += more;
                rest -= more * plan.LineHeight;
                plan.LineHeight += Math.Min(4, rest / (plan.Lines + plan.ChampionLines));
            }
            return plan;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width < 10 || Height < 10) return;
            Arrange(slide: false);
            Invalidate();
            RenderSoon();
        }

        private void ScrollTo(double target, bool animate = true)
        {
            target = Math.Max(0, Math.Min(MaxScroll, target));
            if (animate) scroll.To(target); else scroll.Set(target);
            leftArrow.To(target > 0 ? 1 : 0);
            rightArrow.To(target < MaxScroll ? 1 : 0);
        }

        private void ScrollColumns(int by)
        {
            int step = columnWidth + Gap;
            ScrollTo(Math.Round(scroll.Target / step + by) * step);
        }

        /// <summary>Where the card is right now, in the control.</summary>
        private Rectangle OnScreen(CardView card)
        {
            var at = card.Bounds;
            at.Offset((Overflows ? ArrowWidth : 0) - (int)Math.Round(scroll.Value) + (int)Math.Round(card.SlideFrom.X * (1 - card.Slide)),
                      (int)Math.Round(card.SlideFrom.Y * (1 - card.Slide)) + (int)Math.Round((1 - card.Shown) * Rise));
            return at;
        }

        private void InvalidateCard(CardView card)
        {
            var at = OnScreen(card);
            at.Inflate(1, Rise);
            Invalidate(at);
        }

        private void InvalidateBar(CardView card)
        {
            var at = OnScreen(card);
            Invalidate(new Rectangle(at.X + card.BarBounds.X, at.Y + card.BarBounds.Y, card.BarBounds.Width, card.BarBounds.Height));
        }

        // ---------- Drawing the pictures ----------

        /// <summary>
        /// Redraws outdated cards a few per frame, so ten players arriving at
        /// once never hold up an animation.
        /// </summary>
        private void RenderSoon()
        {
            if (!IsHandleCreated || !cards.Any(c => c.Dirty)) return;
            if (!Anim.Enabled) { RenderSome(double.MaxValue); return; }
            if (renderer != null && renderer.Running) return;
            renderer = Anim.Run(this, 1e9, _ => { if (RenderSome(RenderBudgetMs)) renderer.Cancel(); }, Anim.Linear);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RenderSoon();
        }

        private bool RenderSome(double budgetMs)
        {
            if (columnWidth <= 0) return true;
            double start = clock.Elapsed.TotalMilliseconds;
            while (true)
            {
                var card = cards.Find(c => c.Dirty && ClientRectangle.IntersectsWith(OnScreen(c))) ?? cards.Find(c => c.Dirty);
                if (card == null) return true;
                Render(card);
                if (clock.Elapsed.TotalMilliseconds - start >= budgetMs) return false;
            }
        }

        private void Render(CardView card)
        {
            card.Dirty = false;
            card.IconsMissing = false;
            card.Ages = AgesOf(card);
            card.BarBounds = Rectangle.Empty;
            card.WinRate = -1;

            var size = card.Bounds.Size;
            var picture = new CardPicture(size.Width, size.Height);
            using (var g = picture.Open())
            {
                g.Clear(Theme.Canvas);
                bool me = card.Data.Slot.IsLocalPlayer && shown.Allies.Count > 1;
                Draw.Box(g, new Rectangle(Point.Empty, size), Theme.Cut, Theme.Surface, me ? Theme.Mix(Theme.Surface, Theme.Pink, 0.6) : Color.Empty);
                var plan = card.Data.Slot.Enemy ? enemyPlan : allyPlan;
                if (plan.Compact) RenderChampion(g, card, size);
                else RenderPlayer(g, card, size, plan);
            }

            if (card.Entering)
            {
                card.Picture?.Dispose();
                card.Picture = picture;
                Arrive(card);
                return;
            }

            // What is visible now becomes the start of the crossfade, also
            // when the last one hasn't finished.
            card.Fading?.Cancel();
            if (card.Previous != null)
            {
                card.Picture.CopyTo(card.Previous.Dc, new Rectangle(0, 0, card.Previous.Width, card.Previous.Height), card.Fade);
                card.Picture.Dispose();
            }
            else card.Previous = card.Picture;
            card.Picture = picture;

            if (card.Previous == null || card.Previous.Width != picture.Width || card.Previous.Height != picture.Height || card.Shown < 1)
            {
                card.Previous?.Dispose();
                card.Previous = null;
                card.Fade = 1;
            }
            else
            {
                card.Fade = 0;
                card.Fading = Anim.Run(this, Theme.MotionBase, t =>
                {
                    card.Fade = t;
                    if (t >= 1) { card.Previous?.Dispose(); card.Previous = null; }
                    InvalidateCard(card);
                }, Anim.Linear);
            }
            if (card.Shown >= 1) FillBar(card);
            InvalidateCard(card);
        }

        private void Arrive(CardView card)
        {
            card.Entering = false;
            Anim.Run(this, Theme.MotionEnter, t =>
            {
                card.Shown = t;
                InvalidateCard(card);
            }, Anim.EaseOut, Math.Max(0, card.EnterAt - clock.Elapsed.TotalMilliseconds), () => FillBar(card));
        }

        private void FillBar(CardView card)
        {
            if (card.WinRate >= 0) card.Bar.To(card.WinRate / 100);
        }

        private Image Icon(CardView card, string url, int size, bool trim = false)
        {
            var image = images.Get(url, size, size, trim);
            if (image == null && url != null) card.IconsMissing = true;
            return image;
        }

        private static void Say(Graphics g, string text, Font font, int x, int y, int width, int height, Color color, bool right = false) =>
            Draw.Text(g, text, font, new Rectangle(x, y, width, height), color, (right ? TextFormatFlags.Right : TextFormatFlags.Left) | TextFormatFlags.VerticalCenter);

        /// <summary>Holds the place of something that is still loading.</summary>
        private static void Skeleton(Graphics g, int x, int y, int width, int height) =>
            Draw.Box(g, new Rectangle(x, y, width, height), 4, Theme.SurfaceHover, Color.Empty);

        /// <summary>A square picture with rounded corners, or its empty place.</summary>
        private static void Tile(Graphics g, Image image, int x, int y, int size, Color behind, bool faint = false)
        {
            if (image == null) { Draw.Box(g, new Rectangle(x, y, size, size), 4, Theme.SurfaceHover, Color.Empty); return; }
            g.DrawImage(image, x, y, size, size);
            if (faint) using (var veil = new SolidBrush(Color.FromArgb(120, behind))) g.FillRectangle(veil, x, y, size, size);

            // The corners are painted over: clipping to a round shape would leave jagged edges.
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Draw.CutPath(new RectangleF(x, y, size - 0.5f, size - 0.5f), size >= 30 ? 5 : 3))
            using (var brush = new SolidBrush(behind))
            {
                path.AddRectangle(new RectangleF(x - 1, y - 1, size + 2, size + 2));
                g.FillPath(brush, path);
            }
            g.SmoothingMode = old;
        }

        private static Color WinRateColor(double winRate) =>
            winRate >= 52.5 ? Theme.Success : winRate < 47.5 ? Theme.Error : Theme.TextPrimary;

        private static string Percent(double value) => Math.Round(value).ToString("0") + "%";

        private static string Kda(int kills, int deaths, int assists) =>
            ((kills + assists) / (double)Math.Max(1, deaths)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

        private static string Age(long createdMs)
        {
            double minutes = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - createdMs) / 60000.0;
            if (createdMs <= 0) return "";
            if (minutes < 60) return Math.Max(1, (int)minutes) + "m";
            if (minutes < 60 * 24) return (int)(minutes / 60) + "h";
            if (minutes < 60 * 24 * 14) return (int)(minutes / 60 / 24) + "d";
            if (minutes < 60 * 24 * 60) return (int)(minutes / 60 / 24 / 7) + "w";
            return minutes < 60 * 24 * 365 ? (int)(minutes / 60 / 24 / 30) + "mo" : (int)(minutes / 60 / 24 / 365) + "y";
        }

        private static string TierText(PlayerProfile profile)
        {
            if (profile.Tier == "UNRANKED") return "Unranked";
            return profile.Tier.Substring(0, 1) + profile.Tier.Substring(1).ToLowerInvariant() +
                   (profile.Division.Length > 0 ? " " + profile.Division : "");
        }

        private const int Pad = 10;

        private void RenderPlayer(Graphics g, CardView card, Size size, Plan plan)
        {
            var slot = card.Data.Slot;
            var profile = card.Data.Profile;
            bool loading = !card.Data.Anonymous && (profile == null || !profile.Complete);
            int width = size.Width - Pad * 2, y = 8;

            // Name and role
            var role = GameAssets.RoleIcon(slot.Position);
            int nameWidth = width;
            if (role != null)
            {
                nameWidth -= 21;
                var icon = Icon(card, role, 16);
                if (icon != null) g.DrawImage(icon, size.Width - Pad - 16, y + 2, 16, 16);
            }
            if (card.Data.HasName)
            {
                int used = Math.Min(nameWidth, Draw.TextWidth(slot.GameName, Theme.CardNameFont) + 1);
                Say(g, slot.GameName, Theme.CardNameFont, Pad, y, used, 20, slot.IsLocalPlayer ? Theme.Pink : Theme.TextPrimary);
                if (slot.TagLine.Length > 0 && nameWidth - used > 30)
                    Say(g, "#" + slot.TagLine, Theme.CardFont, Pad + used + 3, y + 1, nameWidth - used - 3, 20, Theme.TextMuted);
            }
            else if (card.Data.Anonymous) Say(g, "Hidden player", Theme.CardNameFont, Pad, y, nameWidth, 20, Theme.TextMuted);
            else Skeleton(g, Pad, y + 4, nameWidth * 2 / 3, 12);
            y += 24;

            RenderRank(g, card, y, width, plan.Rank, loading);
            y += plan.Rank;

            if (card.Data.Anonymous)
            {
                // There is a champion at most; empty headings would only look broken.
                if (card.Data.HasPick && plan.Champion) RenderPick(g, card, y + (plan.Bar ? 10 : 0) + plan.Gap, width, false);
                return;
            }

            if (plan.Bar)
            {
                var bar = new Rectangle(Pad, y + 5, width, 4);
                bool known = profile != null && profile.Games > 0;
                if (known || loading) Draw.Box(g, bar, 2, Theme.SurfacePressed, Color.Empty);
                if (known)
                {
                    card.BarBounds = bar;
                    card.WinRate = 100.0 * profile.Wins / profile.Games;
                }
                y += 10;
            }

            if (plan.ChampionLines > 0)
            {
                y += 8;
                if (card.Data.HasPick)
                {
                    RenderPick(g, card, y - 1, width, loading);
                    RenderMostPlayed(g, card, y + 45, width, loading);
                }
                else RenderChampionLines(g, card, y, width, plan, loading);
                y += 18 + plan.ChampionLines * plan.LineHeight;
            }
            else if (plan.Champion)
            {
                y += plan.Gap;
                if (card.Data.HasPick) RenderPick(g, card, y, width, loading);
                else RenderMostPlayed(g, card, y, width, loading);
                y += 39;
            }

            if (plan.Lines > 0)
            {
                y += 7;
                RenderForm(g, card, y, width, plan.Lines, false, loading, plan.TagAsHeading);
                y += 19;
                RenderGames(g, card, y, width, plan, loading);
                y += plan.Lines * plan.LineHeight;
            }
            else if (plan.Form)
            {
                y += plan.Gap + 1;
                RenderForm(g, card, y, width, 5, true, loading);
                y += 18;
            }

            if (plan.Extra)
            {
                y += 8;
                RenderMostPlayed(g, card, y, width, loading);
                y += 42;
            }
            if (plan.Tags > 0) RenderTags(g, card, y + 7, width, plan.Tags);
        }

        private void RenderRank(Graphics g, CardView card, int y, int width, int height, bool loading)
        {
            var profile = card.Data.Profile;
            string tier = profile?.Tier ?? "";
            int crest = height >= 48 ? 46 : 32, x = Pad + crest + 8, room = Pad + width - x;
            int line = height >= 48 ? 16 : 17;

            if (tier.Length == 0)
            {
                if (loading)
                {
                    Draw.Box(g, new Rectangle(Pad + 4, y + 4, crest - 8, crest - 8), crest / 2, Theme.SurfaceHover, Color.Empty);
                    Skeleton(g, x, y + 3, room * 4 / 5, 10);
                    Skeleton(g, x, y + 3 + line, room / 2, 10);
                    return;
                }
                Draw.Box(g, new Rectangle(Pad + 4, y + 4, crest - 8, crest - 8), crest / 2, Color.Transparent, Theme.Hairline);
                Draw.Text(g, "-", Theme.CardStrongFont, new Rectangle(Pad, y, crest, crest), Theme.TextMuted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                Say(g, card.Data.Anonymous ? "No name, no rank" : "Rank unknown", Theme.CardFont, x, y + height / 2 - 8, room, 16, Theme.TextMuted);
                return;
            }

            var image = Icon(card, GameAssets.RankCrest(tier), crest, trim: true);
            if (image != null) g.DrawImage(image, Pad, y + (height - crest) / 2, crest, crest);
            else Draw.Box(g, new Rectangle(Pad + 4, y + 4, crest - 8, crest - 8), crest / 2, Theme.SurfaceHover, Color.Empty);

            bool ranked = tier != "UNRANKED";
            string lp = profile.LeaguePoints + " LP";
            int last = height >= 48 ? y + 32 : y + 17;
            Say(g, TierText(profile), Theme.CardStrongFont, x, y, room, line, Theme.TierColor(tier));
            if (height >= 48)
            {
                if (ranked) Say(g, lp, Theme.CardStrongFont, x, y + 16, room, 16, Theme.Warning);
                else Say(g, "Solo/Duo", Theme.CardFont, x, y + 16, room, 16, Theme.TextMuted);
            }
            else if (ranked)
            {
                // Two lines only: the points and the win rate share the second.
                int used = Draw.TextWidth(lp, Theme.CardStrongFont) + 5;
                Say(g, lp, Theme.CardStrongFont, x, last, used, 16, Theme.Warning);
                x += used;
                room -= used;
            }

            if (profile.Games > 0)
            {
                double winRate = 100.0 * profile.Wins / profile.Games;
                string percent = Percent(winRate), games = "(" + profile.Games + ")";
                int used = Draw.TextWidth(percent, Theme.CardStrongFont) + 1;
                if (room >= used) Say(g, percent, Theme.CardStrongFont, x, last, used, 16, WinRateColor(winRate));
                if (room - used >= Draw.TextWidth(games, Theme.CardFont)) Say(g, games, Theme.CardFont, x + used, last, room - used, 16, Theme.TextMuted);
            }
            else if (loading) Skeleton(g, x, last + 3, room / 2, 10);
            else if (profile.Wins > 0)
            {
                string wins = profile.Wins + (profile.Wins == 1 ? " win" : " wins");
                if (room >= Draw.TextWidth(wins, Theme.CardFont)) Say(g, wins, Theme.CardFont, x, last, room, 16, Theme.TextMuted);
            }
        }

        private void RenderPick(Graphics g, CardView card, int y, int width, bool loading)
        {
            var slot = card.Data.Slot;
            var profile = card.Data.Profile;
            int x = Pad + 46, room = width - 46;
            if (slot.ChampionId <= 0)
            {
                Draw.Box(g, new Rectangle(Pad, y, 38, 38), 5, Theme.SurfaceAlt, Theme.Hairline);
                Say(g, "No pick yet", Theme.CardFont, x, y, room, 38, Theme.TextMuted);
                return;
            }

            // Not locked in yet: paler, and it says so.
            Tile(g, Icon(card, GameAssets.ChampionIcon(slot.ChampionId), 38), Pad, y, 38, Theme.Surface, faint: !slot.ChampionLocked);
            string name = GameAssets.ChampionName(slot.ChampionId);
            int used = Math.Min(room, Draw.TextWidth(name, Theme.CardStrongFont) + 1);
            Say(g, name, Theme.CardStrongFont, x, y + 2, used, 17, slot.ChampionLocked ? Theme.TextPrimary : Theme.TextMuted);
            if (!slot.ChampionLocked && room - used - 5 >= 32) Say(g, "hover", Theme.CardFont, x + used + 5, y + 2, room - used - 5, 17, Theme.TextMuted);

            var record = profile?.Champions.Find(c => c.ChampionId == slot.ChampionId);
            if (record != null && record.Games > 0)
            {
                string percent = Percent(record.WinRate), games = "(" + record.Games + ")", kda = Kda(record.Kills, record.Deaths, record.Assists) + " KDA";
                int percentWidth = Draw.TextWidth(percent, Theme.CardStrongFont) + 1, gamesWidth = Draw.TextWidth(games, Theme.CardFont) + 1;
                int left = room - percentWidth - 4, kdaWidth = record.Kills + record.Deaths + record.Assists > 0 ? Draw.TextWidth(kda, Theme.CardFont) : 0;
                Say(g, percent, Theme.CardStrongFont, x, y + 19, percentWidth, 17, WinRateColor(record.WinRate));
                // One line for all of it. When it gets narrow the number of games goes first, then the KDA.
                // The measured widths have some air at both ends; 10 of it may overlap.
                if (kdaWidth > left) kdaWidth = 0;
                if (gamesWidth + kdaWidth <= left + 10) Say(g, games, Theme.CardFont, x + percentWidth, y + 19, gamesWidth, 17, Theme.TextMuted);
                if (kdaWidth > 0) Say(g, kda, Theme.CardFont, x + room - kdaWidth - 1, y + 19, kdaWidth + 1, 17, Theme.TextMuted, right: true);
            }
            else if (loading) Skeleton(g, x, y + 23, room * 2 / 3, 10);
            else if (!card.Data.Anonymous) Say(g, LiveTags.CoversSeason(profile) ? "No ranked games" : LiveTags.GamesMissing(profile) ? "No data" : "No record", Theme.CardFont, x, y + 19, room, 17, Theme.TextMuted);
        }

        private void RenderMostPlayed(Graphics g, CardView card, int y, int width, bool loading)
        {
            Say(g, "Most played", Theme.CardFont, Pad, y - 1, width, 16, Theme.TextMuted);
            var champions = card.Data.Profile?.Champions;
            const int icon = 18;
            if (champions == null || champions.Count == 0)
            {
                if (loading) for (int i = 0; i < 3; i++) Skeleton(g, Pad + i * Math.Min(width / 3, 70), y + 19, icon, icon);
                else Say(g, NoChampions(card), Theme.CardFont, Pad, y + 18, width, 18, Theme.TextMuted);
                return;
            }

            var top = champions.Take(3).ToList();
            int taken = top.Sum(c => icon + 2 + Draw.TextWidth(Percent(c.WinRate), Theme.CardFont) + 1);
            if (taken > width) { taken = 0; top.RemoveAt(top.Count - 1); }
            int gap = Math.Min(18, (width - taken) / 2), x = Pad;
            foreach (var champion in top)
            {
                int textWidth = Draw.TextWidth(Percent(champion.WinRate), Theme.CardFont) + 1;
                Tile(g, Icon(card, GameAssets.ChampionIcon(champion.ChampionId), icon), x, y + 19, icon, Theme.Surface);
                Say(g, Percent(champion.WinRate), Theme.CardFont, x + icon + 2, y + 19, textWidth, icon, WinRateColor(champion.WinRate));
                x += icon + 2 + textWidth + gap;
            }
        }

        private void RenderChampionLines(Graphics g, CardView card, int y, int width, Plan plan, bool loading)
        {
            Say(g, "Most played", Theme.CardFont, Pad, y, width, 16, Theme.TextMuted);
            y += 18;
            var champions = card.Data.Profile?.Champions;
            if ((champions == null || champions.Count == 0) && !loading)
            {
                Say(g, NoChampions(card), Theme.CardFont, Pad, y, width, 18, Theme.TextMuted);
                return;
            }
            for (int i = 0; i < plan.ChampionLines; i++, y += plan.LineHeight)
            {
                if (champions == null || champions.Count == 0) { Skeleton(g, Pad, y + 1, width, plan.LineHeight - 4); continue; }
                if (i >= champions.Count) return;
                var champion = champions[i];
                int middle = y + (plan.LineHeight - 18) / 2;
                Tile(g, Icon(card, GameAssets.ChampionIcon(champion.ChampionId), 18), Pad, middle, 18, Theme.Surface);
                string games = "(" + champion.Games + ")", percent = Percent(champion.WinRate);
                int gamesWidth = Math.Max(30, Draw.TextWidth(games, Theme.CardFont) + 1);
                Say(g, games, Theme.CardFont, Pad + width - gamesWidth, middle, gamesWidth, 18, Theme.TextMuted, right: true);
                Say(g, percent, Theme.CardStrongFont, Pad + width - gamesWidth - 36, middle, 34, 18, WinRateColor(champion.WinRate), right: true);
                Say(g, GameAssets.ChampionName(champion.ChampionId), Theme.CardFont, Pad + 24, middle, width - 24 - gamesWidth - 38, 18, Theme.TextPrimary);
            }
        }

        private static void RenderForm(Graphics g, CardView card, int y, int width, int count, bool boxes, bool loading, bool tagAsHeading = false)
        {
            var games = card.Data.Profile?.Recent.Take(count).ToList() ?? new List<GameSummary>();
            if (games.Count == 0)
            {
                if (boxes && loading) for (int i = 0; i < 5; i++) Skeleton(g, Pad + i * 20, y, 18, 18);
                else if (boxes) Say(g, NoGames(card), Theme.CardFont, Pad, y, width, 18, Theme.TextMuted);
                else Say(g, "Last games", Theme.CardFont, Pad, y, width, 16, Theme.TextMuted);
                return;
            }

            int wins = games.Count(game => game.Win);
            string won = wins + "W", lost = games.Count - wins + "L";
            int wonWidth = Draw.TextWidth(won, Theme.CardStrongFont) + 1, lostWidth = Draw.TextWidth(lost, Theme.CardStrongFont) + 1;
            int height = boxes ? 18 : 16, right = Pad + width;
            Say(g, lost, Theme.CardStrongFont, right - lostWidth, y, lostWidth, height, Theme.Error);
            Say(g, won, Theme.CardStrongFont, right - lostWidth - 4 - wonWidth, y, wonWidth, height, Theme.Success);
            if (!boxes)
            {
                int room = width - wonWidth - lostWidth - 8;
                var tags = tagAsHeading ? LiveTags.For(card.Data) : new List<LiveTags.Tag>();
                int first = tags.FindIndex(t => Draw.TextWidth(t.Text, Theme.CardStrongFont) + 13 <= room);
                if (first >= 0) RenderTag(g, tags[first], Pad, y - 1, room);
                else Say(g, "Last games", Theme.CardFont, Pad, y, room, 16, Theme.TextMuted);
                return;
            }

            int step = Math.Min(20, (width - wonWidth - lostWidth - 8) / 5);
            for (int i = 0; i < games.Count; i++)
            {
                var box = new Rectangle(Pad + i * step, y, step - 2, 18);
                Draw.Box(g, box, 4, games[i].Win ? Theme.WinTint : Theme.LossTint, Color.Empty);
                Draw.Text(g, games[i].Win ? "W" : "L", Theme.CardStrongFont, box, games[i].Win ? Theme.Success : Theme.Error,
                          TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        private static string NoChampions(CardView card) => LiveTags.GamesMissing(card.Data.Profile) ? "No data" : "No ranked games";

        private static string NoGames(CardView card) =>
            card.Data.Profile == null || card.Data.Profile.GamesFailed ? "Couldn't load the games" : "No recent games";

        private void RenderGames(Graphics g, CardView card, int y, int width, Plan plan, bool loading)
        {
            var games = card.Data.Profile?.Recent;
            int height = plan.LineHeight - 2;
            if (games == null || games.Count == 0)
            {
                if (loading) for (int i = 0; i < plan.Lines; i++) Skeleton(g, Pad, y + i * plan.LineHeight, width, height);
                else Say(g, NoGames(card), Theme.CardFont, Pad, y, width, height, Theme.TextMuted);
                return;
            }
            for (int i = 0; i < Math.Min(plan.Lines, games.Count); i++, y += plan.LineHeight)
            {
                var game = games[i];
                var tint = game.Win ? Theme.WinTint : Theme.LossTint;
                Draw.Box(g, new Rectangle(Pad, y, width, height), 4, tint, Color.Empty);
                Tile(g, Icon(card, GameAssets.ChampionIcon(game.ChampionId), height), Pad, y, height, tint);
                int x = Pad + height + 5, right = Pad + width - 5;
                Say(g, game.Win ? "W" : "L", Theme.CardStrongFont, x, y, 13, height, game.Win ? Theme.Success : Theme.Error);
                string age = Age(game.CreatedMs);
                int ageWidth = Draw.TextWidth(age, Theme.CardFont) + 1;
                Say(g, age, Theme.CardFont, right - ageWidth, y, ageWidth, height, Theme.TextMuted, right: true);
                x += 16;
                string score = game.Kills + " / " + game.Deaths + " / " + game.Assists;
                int scoreWidth = Draw.TextWidth(score, Theme.CardFont) + 1;
                Say(g, score, Theme.CardFont, x, y, Math.Min(scoreWidth, right - ageWidth - 4 - x), height, Theme.TextPrimary);
                x += scoreWidth + 10;
                string queue = QueueName(game.QueueId);
                if (right - ageWidth - 8 - x >= Draw.TextWidth(queue, Theme.CardFont))
                    Say(g, queue, Theme.CardFont, x, y, right - ageWidth - 8 - x, height, Theme.TextMuted, right: true);
            }
        }

        private static string QueueName(int queue)
        {
            switch (queue)
            {
                case 420: return "Solo";
                case 440: return "Flex";
                case 450: return "ARAM";
                case 400: case 430: case 490: return "Normal";
                case 480: return "Swiftplay";
                case 1700: case 1710: return "Arena";
                default: return "";
            }
        }

        private static void RenderTags(Graphics g, CardView card, int y, int width, int rows)
        {
            int x = Pad;
            foreach (var tag in LiveTags.For(card.Data))
            {
                int chip = Math.Min(width, Draw.TextWidth(tag.Text, Theme.CardStrongFont) + 13);
                if (x > Pad && x + chip > Pad + width)
                {
                    if (--rows == 0) return;
                    x = Pad;
                    y += 22;
                }
                RenderTag(g, tag, x, y, chip);
                x += chip + 4;
            }
        }

        private static void RenderTag(Graphics g, LiveTags.Tag tag, int x, int y, int room)
        {
            int chip = Math.Min(room, Draw.TextWidth(tag.Text, Theme.CardStrongFont) + 13);
            var color = tag.Kind > 0 ? Theme.Success : tag.Kind < 0 ? Theme.Error : Theme.Warning;
            Draw.Box(g, new Rectangle(x, y, chip, 18), 4, color, Color.Empty);
            Draw.Text(g, tag.Text, Theme.CardStrongFont, new Rectangle(x + 4, y, chip - 8, 18), Theme.Sidebar, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        /// <summary>An opponent the client gives no name for: the champion instead of the player.</summary>
        private void RenderChampion(Graphics g, CardView card, Size size)
        {
            var slot = card.Data.Slot;
            var meta = card.Data.Meta;
            int width = size.Width - Pad * 2, y = 9, x = Pad + 50, room = width - 50;
            if (slot.ChampionId <= 0)
            {
                Draw.Box(g, new Rectangle(Pad, y, 42, 42), 5, Theme.SurfaceAlt, Theme.Hairline);
                Say(g, "No pick yet", Theme.CardFont, x, y, room, 42, Theme.TextMuted);
                return;
            }

            Tile(g, Icon(card, GameAssets.ChampionIcon(slot.ChampionId), 42), Pad, y, 42, Theme.Surface, faint: !slot.ChampionLocked);
            var role = GameAssets.RoleIcon(slot.Position);
            if (role != null)
            {
                var icon = Icon(card, role, 16);
                if (icon != null) g.DrawImage(icon, size.Width - Pad - 16, y - 1, 16, 16);
            }
            Say(g, GameAssets.ChampionName(slot.ChampionId), Theme.CardStrongFont, x, y - 2, room - (role != null ? 20 : 0), 16, Theme.TextPrimary);
            if (meta == null)
            {
                if (card.Data.MetaFailed) Say(g, "No statistics", Theme.CardFont, x, y + 14, room, 16, Theme.TextMuted);
                else { Skeleton(g, x, y + 17, room * 3 / 4, 10); Skeleton(g, x, y + 32, room / 2, 10); }
                return;
            }

            string percent = OneDecimal(meta.WinRate);
            int used = Draw.TextWidth(percent, Theme.CardStrongFont) + 1;
            // Champions sit much closer to 50% than players do.
            var color = meta.WinRate >= 51 ? Theme.Success : meta.WinRate < 49 ? Theme.Error : Theme.TextPrimary;
            Say(g, percent, Theme.CardStrongFont, x, y + 14, used, 16, color);
            Say(g, Draw.TextWidth("win rate", Theme.CardFont) > room - used ? "WR" : "win rate", Theme.CardFont, x + used, y + 14, room - used, 16, Theme.TextMuted);
            Say(g, OneDecimal(meta.PickRate) + " picked", Theme.CardFont, x, y + 29, room, 16, Theme.TextMuted);
            if (meta.WorstAgainst.Count == 0) return;

            y += 50;
            if (size.Height - y < 26) return;
            if (size.Height - y < 90)
            {
                int label = Draw.TextWidth("Weak against", Theme.CardFont) + 2;
                Say(g, "Weak against", Theme.CardFont, Pad, y, label, 22, Theme.TextMuted);
                for (int i = 0; i < meta.WorstAgainst.Count && label + (i + 1) * 22 - 2 <= width; i++)
                    Tile(g, Icon(card, GameAssets.ChampionIcon(meta.WorstAgainst[i].ChampionId), 20), Pad + label + i * 22, y + 1, 20, Theme.Surface);
                return;
            }

            Say(g, "Weak against", Theme.CardFont, Pad, y, width, 16, Theme.TextMuted);
            y += 19;
            foreach (var opponent in meta.WorstAgainst)
            {
                if (y + 20 > size.Height - 6) return;
                Tile(g, Icon(card, GameAssets.ChampionIcon(opponent.ChampionId), 18), Pad, y, 18, Theme.Surface);
                Say(g, GameAssets.ChampionName(opponent.ChampionId), Theme.CardFont, Pad + 24, y, width - 24 - 44, 18, Theme.TextPrimary);
                Say(g, OneDecimal(opponent.WinRate), Theme.CardStrongFont, Pad + width - 42, y, 42, 18, Theme.Error, right: true);
                y += 21;
            }
        }

        private static string OneDecimal(double value) => value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%";

        // ---------- Painting ----------

        protected override void OnPaint(PaintEventArgs e)
        {
            var clip = Rectangle.Intersect(e.ClipRectangle, ClientRectangle);
            if (clip.Width <= 0 || clip.Height <= 0) return;
            if (back == null || back.Width < Width || back.Height < Height)
            {
                back?.Dispose();
                back = new CardPicture(Width, Height);
                clip = ClientRectangle;
            }

            using (var g = back.Open())
            {
                g.SetClip(clip);
                g.Clear(Theme.Canvas);
                PaintEmptyColumns(g);
                PaintHeaders(g, clip);
            }
            foreach (var card in cards)
            {
                if (card.Picture == null || card.Shown <= 0) continue;
                var at = OnScreen(card);
                if (!at.IntersectsWith(clip)) continue;
                // Right after a layout change the picture can still have the old size.
                if (card.Previous != null)
                {
                    card.Previous.CopyTo(back.Dc, at, 1);
                    card.Picture.CopyTo(back.Dc, at, card.Fade);
                }
                else card.Picture.CopyTo(back.Dc, at, card.Shown);
            }
            using (var g = back.Open())
            {
                g.SetClip(clip);
                foreach (var card in cards)
                {
                    if (card.Picture == null || card.Shown <= 0) continue;
                    var at = OnScreen(card);
                    if (at.IntersectsWith(clip)) PaintMoving(g, card, at);
                }
                PaintArrows(g);
            }

            IntPtr target = e.Graphics.GetHdc();
            try { back.CopyPart(target, clip); }
            finally { e.Graphics.ReleaseHdc(target); }
        }

        /// <summary>The parts of a card that change more often than its picture.</summary>
        private void PaintMoving(Graphics g, CardView card, Rectangle at)
        {
            if (!card.BarBounds.IsEmpty && card.Bar.Value > 0)
            {
                int width = (int)Math.Round(card.BarBounds.Width * card.Bar.Value);
                Draw.Box(g, new Rectangle(at.X + card.BarBounds.X, at.Y + card.BarBounds.Y, Math.Max(3, width), card.BarBounds.Height), 2,
                                card.WinRate >= 50 ? Theme.Success : Theme.Error, Color.Empty);
            }
            double hover = card.Hover.Value;
            if (hover > 0)
                Draw.Box(g, at, Theme.Cut, Color.FromArgb((int)(hover * 13), Color.White),
                                Color.FromArgb((int)(hover * 255), Theme.Mix(Theme.Hairline, Theme.TextMuted, 0.35)));
            if (card != focusCard || !Focused || !ShowFocusCues) return;
            // Two lines thick, so it can't be taken for the border of your own card.
            Draw.Box(g, at, Theme.Cut, Color.Transparent, Theme.Pink);
            Draw.Box(g, Rectangle.Inflate(at, -1, -1), Theme.Cut - 1, Color.Transparent, Theme.Pink);
        }

        private void PaintHeaders(Graphics g, Rectangle clip)
        {
            if (shown.Allies.Count > 0 && clip.Y < HeaderHeight)
            {
                string title = shown.Mates != null ? "Players" : shown.Stage == LiveStage.Idle ? "You" : shown.Stage == LiveStage.Lobby ? "Your lobby" : "Your team";
                Say(g, title, Theme.CardStrongFont, 1, 0, Width / 2, HeaderHeight - 4, Theme.Info);
                PaintHiddenPicks(g);
                if (shown.Stage == LiveStage.Lobby && EmptyColumns.Width < 240)
                    Say(g, Hint, Theme.CardFont, Width / 2, 0, Width / 2 - 2, HeaderHeight - 4, Theme.TextMuted, right: true);
            }
            if (shown.Enemies.Count > 0)
                Say(g, shown.Mates != null ? "More players" : "Enemy team", Theme.CardStrongFont, 1, enemyTop - HeaderHeight, Width / 2, HeaderHeight - 4,
                    shown.Mates != null ? Theme.Info : Theme.Error);
        }

        private Rectangle HiddenPicksBounds
        {
            get
            {
                if (shown.HiddenPicks.Count == 0) return Rectangle.Empty;
                int width = shown.HiddenPicks.Count * 44 + Draw.TextWidth("Picked, player hidden", Theme.CardFont) + 8;
                return new Rectangle(Width - width, 0, width, HeaderHeight - 2);
            }
        }

        private void PaintHiddenPicks(Graphics g)
        {
            var bounds = HiddenPicksBounds;
            if (bounds.IsEmpty) return;
            Say(g, "Picked, player hidden", Theme.CardFont, bounds.X, 0, bounds.Width, HeaderHeight - 4, Theme.TextMuted);
            int x = bounds.Right - shown.HiddenPicks.Count * 44 + 6;
            foreach (var pick in shown.HiddenPicks)
            {
                var role = images.Get(GameAssets.RoleIcon(pick.Position), 14, 14);
                if (role != null) g.DrawImage(role, x, 3, 14, 14);
                Tile(g, images.Get(GameAssets.ChampionIcon(pick.ChampionId), 20, 20), x + 17, 0, 20, Theme.Canvas, faint: !pick.ChampionLocked);
                x += 44;
            }
        }

        private string Hint
        {
            get
            {
                switch (shown.Stage)
                {
                    case LiveStage.Offline: return "Start League and log in - your card appears here.";
                    case LiveStage.ChampSelect: return "Loading champ select...";
                    case LiveStage.Game: return "Loading the teams...";
                    default: return "Waiting for champ select...";
                }
            }
        }

        /// <summary>The columns nobody is in yet, before a champ select.</summary>
        private Rectangle EmptyColumns
        {
            get
            {
                if (shown.Enemies.Count > 0 || Overflows) return Rectangle.Empty;
                int taken = shown.Allies.Count;
                if (taken >= columnCount) return Rectangle.Empty;
                int left = taken * (columnWidth + Gap);
                return new Rectangle(left, HeaderHeight, columnCount * (columnWidth + Gap) - Gap - left, allyHeight);
            }
        }

        private void PaintEmptyColumns(Graphics g)
        {
            if (shown.Allies.Count > 0 && shown.Stage != LiveStage.Idle && shown.Stage != LiveStage.Lobby) return;
            var area = EmptyColumns;
            if (area.IsEmpty) return;
            var line = Theme.Mix(Theme.Canvas, Theme.Surface, 0.75);
            for (int x = area.X; x < area.Right; x += columnWidth + Gap)
                Draw.Box(g, new Rectangle(x, area.Y, columnWidth, area.Height), Theme.Cut, Theme.Mix(Theme.Canvas, Theme.Surface, 0.18), line);
            if (area.Width < 240) return;

            int width = Math.Min(area.Width, Draw.TextWidth(Hint, Theme.RowFont) + 32);
            var plate = new Rectangle(area.X + (area.Width - width) / 2, area.Y + area.Height / 2 - 18, width, 36);
            Draw.Box(g, plate, 18, Theme.Canvas, line);
            Draw.Text(g, Hint, Theme.RowFont, Rectangle.Inflate(plate, -12, 0), Theme.TextMuted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        private void PaintArrows(Graphics g)
        {
            if (!Overflows) return;
            for (int row = 0; row < (shown.Enemies.Count > 0 ? 2 : 1); row++)
            {
                int top = row == 0 ? HeaderHeight : enemyTop, height = row == 0 ? allyHeight : enemyHeight;
                PaintArrow(g, new Rectangle(0, top, ArrowWidth, height), true, leftArrow.Value, hoverArrow < 0);
                PaintArrow(g, new Rectangle(Width - ArrowWidth, top, ArrowWidth, height), false, rightArrow.Value, hoverArrow > 0);
            }
        }

        private static void PaintArrow(Graphics g, Rectangle bounds, bool left, double strength, bool hot)
        {
            using (var brush = new SolidBrush(Theme.Canvas)) g.FillRectangle(brush, bounds);
            var box = new Rectangle(left ? bounds.X : bounds.X + 6, bounds.Y, bounds.Width - 6, bounds.Height);
            Draw.Box(g, box, Theme.Cut, hot && strength > 0.5 ? Theme.SurfaceHover : Theme.Mix(Theme.Canvas, Theme.SurfaceAlt, strength), Color.Empty);
            Draw.Chevron(g, box, left, Theme.Mix(Theme.Hairline, Theme.TextPrimary, strength));
        }

        // ---------- Mouse and keyboard ----------

        private int ArrowAt(Point p) => !Overflows || p.Y < HeaderHeight ? 0 : p.X < ArrowWidth ? -1 : p.X >= Width - ArrowWidth ? 1 : 0;

        private CardView CardAt(Point p) => ArrowAt(p) != 0 ? null : cards.Find(c => OnScreen(c).Contains(p));

        private static bool Clickable(CardView card) => card != null && card.Data.HasName && card.Data.Slot.TagLine.Length > 0;

        private void SetHover(CardView card)
        {
            if (card == hoverCard) return;
            hoverCard?.Hover.To(0);
            hoverCard = card;
            card?.Hover.To(1);
            toolTip.SetToolTip(this, card == null ? null : Describe(card));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var card = CardAt(e.Location);
            int arrow = ArrowAt(e.Location);
            SetHover(card);
            Cursor = Clickable(card) || arrow != 0 ? Cursors.Hand : Cursors.Default;
            if (arrow != hoverArrow) { hoverArrow = arrow; Invalidate(); }

            bool picks = HiddenPicksBounds.Contains(e.Location);
            if (picks == hoverPicks) return;
            hoverPicks = picks;
            if (card == null)
                toolTip.SetToolTip(this, picks ? "Your teammates' picks. In ranked the client doesn't tell\nwhich of the hidden players made which one." : null);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            SetHover(null);
            hoverPicks = false;
            if (hoverArrow != 0) { hoverArrow = 0; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int arrow = ArrowAt(e.Location);
            if (arrow != 0) { ScrollColumns(arrow); return; }
            var card = CardAt(e.Location);
            if (card == null) return;
            focusCard = card;
            Focus();
            if (Clickable(card)) PlayerClicked?.Invoke(card.Data.Slot);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (Overflows) ScrollColumns(e.Delta > 0 ? -1 : 1);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            return keyData == Keys.Left || keyData == Keys.Right || keyData == Keys.Up || keyData == Keys.Down || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            var from = focusCard ?? cards.FirstOrDefault();
            if (from == null) return;
            var row = cards.Where(c => c.Data.Slot.Enemy == from.Data.Slot.Enemy).ToList();
            int at = row.IndexOf(from);
            CardView to;
            switch (e.KeyCode)
            {
                case Keys.Left: to = row[Math.Max(0, at - 1)]; break;
                case Keys.Right: to = row[Math.Min(row.Count - 1, at + 1)]; break;
                case Keys.Home: to = row[0]; break;
                case Keys.End: to = row[row.Count - 1]; break;
                case Keys.Up:
                case Keys.Down:
                    var other = cards.Where(c => c.Data.Slot.Enemy == (e.KeyCode == Keys.Down)).ToList();
                    to = other.Count == 0 ? from : other[Math.Min(at, other.Count - 1)];
                    break;
                case Keys.Enter:
                case Keys.Space:
                    if (Clickable(from)) PlayerClicked?.Invoke(from.Data.Slot);
                    e.Handled = true;
                    return;
                default: return;
            }
            e.Handled = true;
            SetFocusCard(to);
        }

        private void SetFocusCard(CardView card)
        {
            focusCard = card;
            AccessibleName = card == null ? "Players" : Describe(card);
            if (card != null)
            {
                double left = card.Bounds.X, right = card.Bounds.Right - Viewport.Width;
                if (left < scroll.Target) ScrollTo(left);
                else if (right > scroll.Target) ScrollTo(right);
            }
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            SetFocusCard(focusCard ?? cards.FirstOrDefault());
        }

        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        private string Describe(CardView card)
        {
            var slot = card.Data.Slot;
            var lines = new List<string>();
            if (card.Data.HasName) lines.Add(slot.TagLine.Length > 0 ? slot.GameName + "#" + slot.TagLine : slot.GameName);
            string champion = card.Data.HasPick ? GameAssets.ChampionName(slot.ChampionId) : "";
            string role = slot.Position.Length > 0 ? UggRunes.RoleLabel(UggRunes.UggRoleOf(slot.Position)) : "";
            if (card.Data.Meta != null)
            {
                lines.Add(champion + ", likely " + role);
                if (card.Data.Meta.WorstAgainst.Count > 0)
                    lines.Add("Weak against " + string.Join(", ", card.Data.Meta.WorstAgainst.Select(m => GameAssets.ChampionName(m.ChampionId) + " (" + OneDecimal(m.WinRate) + ")")));
            }
            else if (champion.Length > 0) lines.Add(champion + (role.Length > 0 ? ", " + role : ""));
            else if (role.Length > 0) lines.Add(role);

            var profile = card.Data.Profile;
            if (profile != null && profile.Tier.Length > 0)
                lines.Add(TierText(profile) + (profile.Tier == "UNRANKED" ? "" : ", " + profile.LeaguePoints + " LP") +
                          (profile.Games > 0 ? ", " + profile.Wins + " wins and " + profile.Losses + " losses this season" : ""));
            foreach (var tag in LiveTags.For(card.Data)) lines.Add(tag.Text + ": " + tag.Reason);
            if (Clickable(card)) lines.Add("Click to open on " + SiteName());
            return string.Join("\n", lines);
        }
    }

    /// <summary>
    /// The short verdicts on a player card. Each needs enough games behind it
    /// to mean something; the most telling come first, three at most.
    /// </summary>
    static class LiveTags
    {
        public struct Tag
        {
            public string Text, Reason;
            public int Kind;        // 1 good, -1 bad, 0 neutral
        }

        private const int SoloQueue = 420;

        public static int RankedGames(PlayerProfile profile) => profile?.Champions.Sum(c => c.Games) ?? 0;

        /// <summary>The record per champion is (nearly) the whole season, not just the last few games.</summary>
        public static bool CoversSeason(PlayerProfile profile)
        {
            int total = RankedGames(profile);
            return total > 0 && total >= Math.Max(profile.Games, profile.Wins) * 0.8;
        }

        /// <summary>There are ranked games, or may be, that nobody told us about.</summary>
        public static bool GamesMissing(PlayerProfile profile) => profile == null || profile.GamesFailed || profile.Wins > 0 || profile.Losses > 0;

        public static List<Tag> For(LiveCard card)
        {
            var tags = new List<Tag>();
            var profile = card.Profile;
            if (profile == null || !profile.Complete) return tags;     // half the data makes for wrong verdicts
            void Add(int kind, string text, string reason) { if (tags.Count < 3) tags.Add(new Tag { Kind = kind, Text = text, Reason = reason }); }

            int total = RankedGames(profile);
            var pick = card.HasPick && card.Slot.ChampionId > 0 ? card.Slot.ChampionId : 0;
            string pickName = pick > 0 ? GameAssets.ChampionName(pick) : "";
            var top = profile.Champions.FirstOrDefault();
            string topName = top == null ? "" : GameAssets.ChampionName(top.ChampionId);

            if (pickName.Length > 0)
            {
                var record = profile.Champions.Find(c => c.ChampionId == pick);
                bool wholeSeason = total >= 20 && profile.Games > 0 && CoversSeason(profile);
                if (record == null && wholeSeason && !profile.Recent.Any(g => g.ChampionId == pick))
                    Add(0, "New this season", "no ranked game with " + pickName + " this season");
                else if (record != null && record.Games >= 10 && record.WinRate >= 60)
                    Add(1, "Good on " + pickName, "won " + record.Wins + " of " + record.Games + " ranked games");
                else if (record != null && record.Games >= 10 && record.WinRate <= 40)
                    Add(-1, "Bad with " + pickName, "won " + record.Wins + " of " + record.Games + " ranked games");
            }

            int streak = 0;
            while (streak < profile.Recent.Count && profile.Recent[streak].Win == profile.Recent[0].Win) streak++;
            if (streak >= 3 && profile.Recent[0].Win) Add(1, "Hot streak", "won the last " + streak + " games");
            else if (streak >= 3) Add(-1, "Losing streak", "lost the last " + streak + " games");

            if (top != null && total >= 20 && top.Games >= total * 0.4 && topName.Length > 0)
            {
                bool only = top.Games >= total * 0.7;
                Add(0, only ? "One-trick" : topName + " main", topName + " in " + top.Games + " of " + total + " ranked games");
            }

            // The role is compared on the ranked games; elsewhere people play anything.
            var roles = profile.Recent.Where(g => g.Position.Length > 0 && g.QueueId == SoloQueue).ToList();
            if (card.Slot.Position.Length > 0 && roles.Count >= 8)
            {
                int here = roles.Count(g => g.Position == card.Slot.Position);
                string role = UggRunes.RoleLabel(UggRunes.UggRoleOf(card.Slot.Position));
                if (here <= roles.Count / 8) Add(0, "Off-role", role + " in only " + here + " of the last " + roles.Count + " ranked games");
            }

            var recent = profile.Recent.Take(10).ToList();
            if (recent.Count >= 5)
            {
                double kda = recent.Sum(g => g.Kills + g.Assists) / (double)Math.Max(1, recent.Sum(g => g.Deaths));
                if (kda >= 4) Add(1, "High KDA", kda.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " over the last " + recent.Count + " games");
            }
            return tags;
        }
    }

    /// <summary>
    /// A picture GDI can copy straight to the screen. Text drawn into it is as
    /// crisp as on a window, and copying or fading it is several times faster
    /// than drawing a Bitmap.
    /// </summary>
    sealed class CardPicture : IDisposable
    {
        private IntPtr bitmap, before;

        public IntPtr Dc { get; private set; }
        public int Width { get; }
        public int Height { get; }

        public CardPicture(int width, int height)
        {
            Width = Math.Max(1, width);
            Height = Math.Max(1, height);
            Dc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
            var info = new NativeMethods.BitmapInfo { Size = 40, Width = Width, Height = -Height, Planes = 1, BitCount = 32 };
            bitmap = NativeMethods.CreateDIBSection(Dc, ref info, 0, out _, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero)
            {
                Dispose();
                throw new OutOfMemoryException("No memory for a picture of " + Width + "x" + Height);
            }
            before = NativeMethods.SelectObject(Dc, bitmap);
        }

        /// <summary>To draw into it; dispose before copying.</summary>
        public Graphics Open() => Graphics.FromHdc(Dc);

        /// <summary>Copies the picture into the area (never past it), blended over what is there when opacity is below 1.</summary>
        public void CopyTo(IntPtr target, Rectangle area, double opacity)
        {
            if (Dc == IntPtr.Zero) return;
            int width = Math.Min(Width, area.Width), height = Math.Min(Height, area.Height);
            if (opacity >= 1) { NativeMethods.BitBlt(target, area.X, area.Y, width, height, Dc, 0, 0, 0x00CC0020); return; }
            byte alpha = (byte)Math.Max(0, Math.Min(255, (int)(opacity * 255)));
            NativeMethods.AlphaBlend(target, area.X, area.Y, width, height, Dc, 0, 0, width, height, new NativeMethods.BlendFunction { Alpha = alpha });
        }

        public void CopyPart(IntPtr target, Rectangle part)
        {
            NativeMethods.BitBlt(target, part.X, part.Y, part.Width, part.Height, Dc, part.X, part.Y, 0x00CC0020);
        }

        public void Dispose()
        {
            if (Dc == IntPtr.Zero) return;
            if (before != IntPtr.Zero) NativeMethods.SelectObject(Dc, before);
            if (bitmap != IntPtr.Zero) NativeMethods.DeleteObject(bitmap);
            NativeMethods.DeleteDC(Dc);
            Dc = bitmap = before = IntPtr.Zero;
            GC.SuppressFinalize(this);
        }

        ~CardPicture() => Dispose();

        private static class NativeMethods
        {
            [StructLayout(LayoutKind.Sequential)]
            public struct BitmapInfo
            {
                public int Size, Width, Height;
                public short Planes, BitCount;
                public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant, Colors;
            }

            [StructLayout(LayoutKind.Sequential, Pack = 1)]
            public struct BlendFunction
            {
                public byte Op, Flags, Alpha, Format;
            }

            [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
            [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
            [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr handle);
            [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr handle);
            [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
            [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr target, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, int operation);
            [DllImport("msimg32.dll")] public static extern bool AlphaBlend(IntPtr target, int x, int y, int width, int height,
                IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, BlendFunction blend);
        }
    }
}
