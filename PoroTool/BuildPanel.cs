using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// Compact u.gg build for one champion - runes, spells, items - with
    /// arrows to step through its roles and an export button. Sits on the
    /// right of the Live tab.
    /// </summary>
    sealed class BuildPanel : BuildSurface
    {
        private const int Pad = 12, HeaderHeight = 44, BlockHeight = 44, MinGap = 9;
        private const int ExportHeight = 32, PartHeight = 26, ButtonGap = 6;

        private readonly ArrowButton previousRole = new ArrowButton(left: true) { AccessibleName = "Previous role" };
        private readonly ArrowButton nextRole = new ArrowButton(left: false) { AccessibleName = "Next role" };

        /// <param name="export">Writes the build into the League client.</param>
        public BuildPanel(Func<ChampionBuild, ExportParts, Task> export) : base(export, BuildPhase.Empty)
        {
            Size = new Size(264, 544);
            previousRole.Click += (s, e) => StepRole(-1);
            nextRole.Click += (s, e) => StepRole(1);
            // In front of the export buttons in the tab order, like on screen.
            previousRole.TabIndex = 0;
            nextRole.TabIndex = 1;
            Controls.Add(previousRole);
            Controls.Add(nextRole);
        }

        private Rectangle ContentArea => Rectangle.FromLTRB(Pad, Pad, Math.Max(Pad + 1, Width - Pad),
            Math.Max(Pad + 1, Height - Pad - ExportHeight - ButtonGap - PartHeight - MinGap));

        protected override Rectangle[] MovingAreas()
        {
            var area = ContentArea;
            area.Inflate(Pad - 4, 2);
            return new[] { area };
        }

        protected override Rectangle MessageArea => ContentArea;

        protected override void PlaceControls(BuildScene scene)
        {
            int width = Width - Pad * 2, part = (width - ButtonGap * 2) / 3;
            int top = Height - Pad - PartHeight;
            ExportAll.SetBounds(Pad, top - ButtonGap - ExportHeight, width, ExportHeight);
            ExportRunes.SetBounds(Pad, top, part, PartHeight);
            ExportItems.SetBounds(Pad + part + ButtonGap, top, part, PartHeight);
            ExportSpells.SetBounds(Pad + (part + ButtonGap) * 2, top, width - (part + ButtonGap) * 2, PartHeight);

            bool roles = scene.ShowsChampion && scene.Roles.Count > 1;
            previousRole.SetBounds(Pad + 50, Pad + 22, 22, 22);
            nextRole.SetBounds(Pad + 142, Pad + 22, 22, 22);
            previousRole.Visible = nextRole.Visible = roles;
        }

        protected override void Render(BuildPainter painter, BuildScene scene)
        {
            painter.Card(ClientRectangle);
            if (!scene.ShowsChampion) return;

            var area = ContentArea;
            var build = scene.Build;
            RenderHeader(painter, scene, new Rectangle(area.X, area.Y, area.Width, HeaderHeight));

            // Most important first; what doesn't fit the height is left out from the bottom up.
            var blocks = new List<(int Height, Action<Rectangle> Render)>
            {
                (RuneSizes.Compact.Height, r => painter.RuneTrees(r, build?.Runes, RuneSizes.Compact.Spread(r.Height), build == null)),
                (BlockHeight, r => RenderSpellsAndSkills(painter, scene, r)),
                (BlockHeight, r => RenderStartAndCore(painter, build, r)),
                (BlockHeight, r => RenderOptions(painter, build, r)),
            };
            int count = 0, used = HeaderHeight;
            while (count < blocks.Count && used + MinGap + blocks[count].Height <= area.Height) used += MinGap + blocks[count++].Height;
            if (count == 0) return;

            // Height to spare goes to looser rune rows and wider gaps.
            int spare = area.Height - used, looser = Math.Min(48, spare / 2), gap = MinGap + Math.Min(12, (spare - looser) / count);
            int y = area.Y + HeaderHeight;
            for (int i = 0; i < count; i++)
            {
                y += gap;
                int height = blocks[i].Height + (i == 0 ? looser : 0);
                blocks[i].Render(new Rectangle(area.X, y, area.Width, height));
                y += height;
            }
        }

        private static void RenderHeader(BuildPainter painter, BuildScene scene, Rectangle r)
        {
            painter.Icon(GameAssets.ChampionIcon(scene.ChampionId), new Rectangle(r.X, r.Y, 44, 44), "", IconShape.Rounded);
            const int figures = 66;
            painter.Text(GameAssets.ChampionName(scene.ChampionId), Theme.CardNameFont, new Rectangle(r.X + 54, r.Y, r.Width - 54 - figures, 20), Theme.TextPrimary);

            if (scene.Position.Length > 0)
            {
                // Centred between the arrows, which stay where they are whatever the role is called.
                string role = BuildPainter.RoleName(scene.Position);
                int width = 16 + 5 + Draw.TextWidth(role, Theme.CardFont), x = r.X + 54;
                if (scene.Roles.Count > 1) x += 18 + (70 - width) / 2;
                painter.Icon(GameAssets.RoleIcon(scene.Position), new Rectangle(x, r.Y + 25, 16, 16), "", IconShape.Free);
                painter.Text(role, Theme.CardFont, new Rectangle(x + 21, r.Y + 22, width, 22), Theme.TextMuted);
            }

            var right = new Rectangle(r.Right - figures, r.Y, figures, 20);
            var below = new Rectangle(r.Right - figures, r.Y + 22, figures, 22);
            if (scene.Build == null)
            {
                painter.Bar(new Rectangle(right.Right - 44, right.Y + 5, 44, 11));
                painter.Bar(new Rectangle(below.Right - 60, below.Y + 6, 60, 10));
                return;
            }
            painter.Text(BuildPainter.Percent(scene.Build.WinRate), Theme.CardNameFont, right, BuildPainter.WinColor(scene.Build.WinRate), BuildPainter.AlignRight);
            painter.Text(BuildPainter.Short(scene.Build.Games) + " games", Theme.CardFont, below, Theme.TextMuted, BuildPainter.AlignRight);
            painter.Tip(Rectangle.Union(right, below), "Win rate over " + BuildPainter.Full(scene.Build.Games) + " games, patch " + scene.Build.Patch);
        }

        private static void RenderSpellsAndSkills(BuildPainter painter, BuildScene scene, Rectangle r)
        {
            painter.Caption("Spells", r.X, r.Y, 90);
            painter.Spells(scene.Build?.Spells, r.X, r.Y + 16, 28, scene.Build == null);
            painter.Caption("Max first", r.X + 96, r.Y, 120);
            painter.SkillPriority(scene.Build?.SkillPriority, r.X + 96, r.Y + 18, 24, scene.Build == null);
        }

        private static void RenderStartAndCore(BuildPainter painter, ChampionBuild build, Rectangle r)
        {
            painter.Caption("Starting", r.X, r.Y, 90);
            painter.Items(build?.Starting?.Ids, r.X, r.Y + 16, 28, 4, build == null ? 2 : 0, r.X + 92);
            painter.Caption("Core", r.X + 96, r.Y, 120);
            painter.Items(build?.Core?.Ids, r.X + 96, r.Y + 16, 28, 4, build == null ? 3 : 0, r.Right);
        }

        private static void RenderOptions(BuildPainter painter, ChampionBuild build, Rectangle r)
        {
            // Three groups; the icons are a little smaller so that three fit in each.
            int width = (r.Width - 12) / 3;
            var groups = new[] { ("4th item", build?.Fourth), ("5th item", build?.Fifth), ("6th item", build?.Sixth) };
            for (int i = 0; i < groups.Length; i++)
            {
                int x = r.X + i * (width + 6);
                painter.Caption(groups[i].Item1, x, r.Y, width);
                for (int k = 0; k < (groups[i].Item2?.Count ?? 3) && k < 3; k++)
                {
                    var option = groups[i].Item2?[k];
                    var icon = new Rectangle(x + k * 25, r.Y + 17, 23, 23);
                    if (option == null) painter.Placeholder(icon, IconShape.Rounded);
                    else painter.Option(option, icon);
                }
            }
        }

        /// <summary>A small button that only shows a chevron.</summary>
        private sealed class ArrowButton : PoroButton
        {
            private readonly bool left;

            public ArrowButton(bool left)
            {
                this.left = left;
                Theme.StyleTextButton(this);
                BackColor = Theme.Surface;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                Draw.Chevron(e.Graphics, ClientRectangle, left, Theme.TextPrimary);
            }
        }
    }

    enum BuildPhase { Empty, Loading, Ready, NoData, Offline }

    /// <summary>What a build view shows at one moment. Not changed once made.</summary>
    sealed class BuildScene
    {
        public BuildPhase Phase;
        public long ChampionId;
        /// <summary>LCU position name, "" while the most played role isn't known yet.</summary>
        public string Position = "";
        public ChampionBuild Build;
        public ChampionMeta Meta;
        /// <summary>The roles to choose from: those with real play, and the one shown.</summary>
        public List<string> Roles = new List<string>();

        public bool ShowsChampion => Phase == BuildPhase.Loading || Phase == BuildPhase.Ready;
    }

    /// <summary>
    /// The part the build panel and the Builds tab share: loading a champion's
    /// build without ever showing a late answer, drawing it once into a
    /// picture, moving between two of those, tooltips and the export buttons.
    /// </summary>
    abstract class BuildSurface : Control
    {
        // Moving the mouse over the champion grid changes the champion many times a second.
        private const int HoverPauseMs = 150;
        // Answers from memory come at once; only a real wait shows placeholders.
        private const int PlaceholderAfterMs = 130;
        private const int IconWaitMs = 700;

        private const double LeaveMs = 60, ArriveMs = 140, StaggerMs = 25;

        private sealed class Picture : IDisposable
        {
            public CardPicture Image;
            public List<(Rectangle Bounds, string Text)> Tips;
            public List<(string Url, Size Size)> Missing;
            public void Dispose() => Image.Dispose();
        }

        private readonly Func<ChampionBuild, ExportParts, Task> export;
        private readonly Timer hoverPause = new Timer { Interval = HoverPauseMs };
        private readonly DarkToolTip toolTip = new DarkToolTip();
        private BuildPainter painter;

        private (long ChampionId, string Position) asked;   // as passed to ShowChampion last
        private (long ChampionId, string Position) target;  // what is shown or being loaded
        private int request;                                // answers to anything but the newest one are dropped
        private bool settling;                              // a newer champion waits for the hover pause
        private bool exporting;
        private BuildScene scene;

        private Picture shown, leaving;
        private CardPicture back;                           // what is on screen during a move; the stock buffer is allocated anew for every frame
        private Anim.Handle move;
        private double moveMs;
        private int direction;
        private string tip = "";

        protected readonly ExportButton ExportAll, ExportRunes, ExportItems, ExportSpells;
        private readonly PoroButton retry = new PoroButton { Text = "Try again", Visible = false };

        /// <summary>A build is on screen (its champion and role), on the UI thread.</summary>
        public event Action<long, string> BuildShown;

        /// <summary>Also loads win rate, pick rate and matchups.</summary>
        protected virtual bool WantsMeta => false;

        /// <param name="start">What to show until the first champion is asked for.</param>
        protected BuildSurface(Func<ChampionBuild, ExportParts, Task> export, BuildPhase start)
        {
            this.export = export;
            scene = new BuildScene { Phase = start };
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
            SetStyle(ControlStyles.Selectable | ControlStyles.OptimizedDoubleBuffer, false);
            BackColor = Theme.Surface;
            painter = new BuildPainter(this, OnIconsLoaded);
            hoverPause.Tick += (s, e) => { hoverPause.Stop(); Load(asked.ChampionId, asked.Position, 0); };

            ExportAll = MakeExportButton("Export to LoL", ExportParts.All, 10, "Writes the runes, the items and (in champ select) the spells into League");
            ExportRunes = MakeExportButton("Runes", ExportParts.Runes, 11, "Writes the runes into your selected rune page");
            ExportItems = MakeExportButton("Items", ExportParts.Items, 12, "Adds an item set for this champion; your own sets stay");
            ExportSpells = MakeExportButton("Spells", ExportParts.Spells, 13, "Picks these summoner spells, in champ select only");

            Theme.StyleButton(retry);
            retry.TabIndex = 20;
            retry.Click += (s, e) =>
            {
                painter = new BuildPainter(this, OnIconsLoaded);   // asks again for icons that failed
                Load(target.ChampionId, target.Position, 0);
            };
            Controls.Add(retry);
        }

        // ---------- What to show ----------

        /// <summary>Shows the build for a champion (0 clears it) in a role ("" = its most played one).</summary>
        public void ShowChampion(long championId, string position)
        {
            if (!Ask(championId, position)) return;
            if (championId <= 0)
            {
                target = default;
                Present(new BuildScene(), 0);
                return;
            }
            settling = true;
            hoverPause.Start();
        }

        /// <summary>The same without waiting for the champion to settle, for a deliberate choice.</summary>
        protected void ShowChampionNow(long championId, string position)
        {
            if (Ask(championId, position)) Load(championId, asked.Position, 0);
        }

        private bool Ask(long championId, string position)
        {
            var wanted = (championId, UggRunes.PositionOf(UggRunes.UggRoleOf(position)) ?? "");
            // Champ select repeats itself every second; a role picked with the arrows survives that.
            if (wanted == asked) return false;
            asked = wanted;
            request++;
            hoverPause.Stop();
            settling = false;
            return true;
        }

        protected void StepRole(int step)
        {
            var roles = scene.Roles;
            if (roles.Count < 2) return;
            int now = Math.Max(0, roles.IndexOf(target.Position.Length > 0 ? target.Position : scene.Position));
            ShowRole(roles[(now + step + roles.Count) % roles.Count], step);
        }

        protected void ShowRole(string position, int step)
        {
            if (settling || target.ChampionId <= 0 || position == target.Position) return;
            Load(target.ChampionId, position, step);
        }

        private async void Load(long championId, string position, int step)
        {
            int mine = ++request;
            settling = false;
            hoverPause.Stop();
            bool sameChampion = championId == scene.ChampionId && scene.Phase == BuildPhase.Ready;
            target = (championId, position);

            var waited = Stopwatch.StartNew();
            bool placeholders = false;
            void ShowPlaceholders()
            {
                placeholders = true;
                Present(new BuildScene { Phase = BuildPhase.Loading, ChampionId = championId, Position = position, Roles = sameChampion ? scene.Roles : new List<string>() }, step);
            }

            var fetch = FetchAsync(championId, position, WantsMeta);
            if (!fetch.IsCompleted && await Task.WhenAny(fetch, Task.Delay(PlaceholderAfterMs)) != fetch && Current(mine)) ShowPlaceholders();
            var next = await fetch;
            if (!Current(mine)) return;

            // Icons that are missing get a moment too, so the build arrives in one piece.
            if (next.Phase == BuildPhase.Ready && Width > 0 && Height > 0)
            {
                painter.Begin(null);   // only looks the icons up
                Render(painter, next);
                var missing = painter.End().Missing;
                long until = waited.ElapsedMilliseconds + IconWaitMs;
                while (missing.Any(icon => ImageCache.PeekIcon(icon.Url, icon.Size.Width, icon.Size.Height) == null) && waited.ElapsedMilliseconds < until)
                {
                    await Task.Delay(25);
                    if (!Current(mine)) return;
                    if (!placeholders && waited.ElapsedMilliseconds > PlaceholderAfterMs * (sameChampion ? 3 : 1)) ShowPlaceholders();
                }
            }

            target = (championId, next.Position);
            Present(next, step);
            if (next.Phase == BuildPhase.Ready) BuildShown?.Invoke(championId, next.Position);
        }

        private bool Current(int mine) => mine == request && !IsDisposed;

        /// <summary>Never throws: what went wrong is the scene's phase.</summary>
        private static async Task<BuildScene> FetchAsync(long championId, string position, bool wantsMeta)
        {
            var result = new BuildScene { ChampionId = championId, Position = position };
            try
            {
                var assets = GameAssets.EnsureLoadedAsync();
                // Both files at once; the role may only be known after the first.
                var meta = wantsMeta ? UggBuilds.GetMetaAsync(championId, position) : Task.FromResult<ChampionMeta>(null);
                var build = await UggBuilds.GetAsync(championId, position).ConfigureAwait(false);
                if (build == null && position.Length > 0) build = await UggBuilds.GetAsync(championId, "").ConfigureAwait(false);
                await assets.ConfigureAwait(false);

                if (wantsMeta)
                {
                    try
                    {
                        result.Meta = await meta.ConfigureAwait(false);
                        if (build != null && result.Meta?.Position != build.Position)
                            result.Meta = await UggBuilds.GetMetaAsync(championId, build.Position).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Write("builds: no matchups, " + ex.Message);   // the build is worth showing without them
                    }
                }

                result.Build = build;
                result.Phase = build == null ? BuildPhase.NoData : BuildPhase.Ready;
                if (build != null)
                {
                    result.Position = build.Position;
                    result.Roles = new List<string>(build.Positions);
                    if (!result.Roles.Contains(build.Position)) result.Roles.Add(build.Position);
                }
            }
            catch (Exception ex)
            {
                Log.Write("builds: " + ex.Message);
                result.Phase = BuildPhase.Offline;
            }
            return result;
        }

        // ---------- Pictures ----------

        /// <summary>Draws the whole view, or just its cards when there is no champion to show.</summary>
        protected abstract void Render(BuildPainter painter, BuildScene scene);
        /// <summary>The parts that move when the content changes, one after the other.</summary>
        protected abstract Rectangle[] MovingAreas();
        protected abstract Rectangle MessageArea { get; }
        protected abstract void PlaceControls(BuildScene scene);

        private Picture MakePicture(BuildScene next)
        {
            var picture = new Picture { Image = new CardPicture(Width, Height) };
            using (var g = picture.Image.Open())
            {
                g.Clear(Parent?.BackColor ?? Theme.Canvas);
                painter.Begin(g);
                Render(painter, next);
                string message = MessageOf(next);
                if (message.Length > 0)
                    TextRenderer.DrawText(g, message, Theme.RowFont, Rectangle.Inflate(MessageArea, -8, 0), Theme.TextMuted,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            }
            (picture.Tips, picture.Missing) = painter.End();
            return picture;
        }

        private static string MessageOf(BuildScene next)
        {
            string name = GameAssets.ChampionName(next.ChampionId);
            switch (next.Phase)
            {
                case BuildPhase.Empty: return "Pick a champion to see its build.";
                case BuildPhase.NoData: return "u.gg has no build for " + (name.Length > 0 ? name : "this champion") + " yet.";
                case BuildPhase.Offline: return "Couldn't reach u.gg.\nCheck your internet connection.";
                default: return "";
            }
        }

        private void Present(BuildScene next, int step)
        {
            scene = next;
            UpdateControls();
            AccessibleName = MessageOf(next).Length > 0 ? MessageOf(next)
                : "Build for " + GameAssets.ChampionName(next.ChampionId) + " " + BuildPainter.RoleName(next.Position);
            if (Width <= 0 || Height <= 0) return;   // drawn by OnResize

            var picture = MakePicture(next);
            if (move != null && move.Running && moveMs < LeaveMs)
            {
                // The old content is still on its way out: only what comes after it changes.
                shown.Dispose();
                shown = picture;
                direction = step;
                CopyToBack();
                return;
            }

            move?.Cancel();
            leaving?.Dispose();
            leaving = shown;
            shown = picture;
            direction = step;
            if (leaving == null || !IsHandleCreated || !Visible) { EndMove(); return; }

            moveMs = 0;
            CopyToBack();
            Invalidate();
            double total = LeaveMs + ArriveMs + StaggerMs * (MovingAreas().Length - 1);
            move = Anim.Run(this, total, t =>
            {
                moveMs = t * total;
                foreach (var area in MovingAreas()) Invalidate(area);
            }, Anim.Linear, done: EndMove);
        }

        /// <summary>Everything around the moving areas is drawn once per move.</summary>
        private void CopyToBack()
        {
            if (back == null || back.Width != Width || back.Height != Height)
            {
                back?.Dispose();
                back = new CardPicture(Width, Height);
            }
            shown.Image.CopyPart(back.Dc, ClientRectangle);
        }

        private void EndMove()
        {
            move?.Cancel();
            move = null;
            leaving?.Dispose();
            back?.Dispose();
            leaving = null;
            back = null;
            Invalidate();
        }

        /// <summary>Draws the current content again: another size, or icons that came late.</summary>
        private void Repaint()
        {
            if (IsDisposed || Width <= 0 || Height <= 0) return;
            var old = shown;
            shown = MakePicture(scene);
            if (old != null && (old.Image.Width != shown.Image.Width || old.Image.Height != shown.Image.Height)) EndMove();
            old?.Dispose();
            Invalidate();
        }

        private void OnIconsLoaded()
        {
            if (shown != null && shown.Missing.Count > 0) Repaint();
            PlaceControls(scene);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Icons that arrived before there was a handle could not be announced.
            OnIconsLoaded();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width <= 0 || Height <= 0) return;
            UpdateControls();
            Repaint();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (shown == null) { e.Graphics.Clear(BackColor); return; }
            if (back != null) PaintMove();
            IntPtr target = e.Graphics.GetHdc();
            try { (back ?? shown.Image).CopyPart(target, Rectangle.Intersect(e.ClipRectangle, ClientRectangle)); }
            finally { e.Graphics.ReleaseHdc(target); }
        }

        /// <summary>
        /// Each part leaves (quickly) and arrives by itself. Pictures are only
        /// blended over the background, so a frame costs the same whatever is on them.
        /// </summary>
        private void PaintMove()
        {
            var areas = MovingAreas();
            using (var g = back.Open())
            using (var fill = new SolidBrush(BackColor))
            {
                foreach (var area in areas) g.FillRectangle(fill, area);
            }
            for (int i = 0; i < areas.Length; i++)
            {
                double ms = moveMs - i * StaggerMs;
                bool arriving = ms >= LeaveMs;
                double part = arriving ? Anim.EaseOut(Math.Min(1, (ms - LeaveMs) / ArriveMs)) : Anim.EaseIn(Math.Max(0, ms / LeaveMs));
                double hidden = arriving ? 1 - part : part;

                int distance = (int)Math.Round(hidden * (arriving ? 18 : -10));
                var offset = new Point(direction * distance, direction == 0 && arriving ? distance / 2 : 0);
                var picture = (arriving ? shown : leaving).Image;
                var visible = areas[i];
                visible.Intersect(new Rectangle(offset, new Size(picture.Width, picture.Height)));
                if (visible.Width <= 0 || visible.Height <= 0) continue;
                AlphaBlend(back.Dc, visible.X, visible.Y, visible.Width, visible.Height, picture.Dc, visible.X - offset.X, visible.Y - offset.Y,
                           visible.Width, visible.Height, (int)((1 - hidden) * 255) << 16);
            }
        }

        /// <param name="blend">A BLENDFUNCTION: opacity in the third byte, the rest 0.</param>
        [DllImport("msimg32.dll")]
        private static extern bool AlphaBlend(IntPtr target, int x, int y, int width, int height,
                                              IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, int blend);

        // ---------- Buttons and tooltips ----------

        private ExportButton MakeExportButton(string text, ExportParts parts, int tabIndex, string hint)
        {
            var button = new ExportButton { Text = text, TabIndex = tabIndex };
            if (parts == ExportParts.All) Theme.StylePrimaryButton(button); else Theme.StyleButton(button);
            button.Click += (s, e) => Export(button, parts);
            toolTip.SetToolTip(button, hint);
            Controls.Add(button);
            return button;
        }

        protected void Hint(Control control, string text) => toolTip.SetToolTip(control, text);

        private void UpdateControls()
        {
            bool ready = scene.Phase == BuildPhase.Ready && !exporting;
            foreach (var button in new[] { ExportAll, ExportRunes, ExportItems, ExportSpells }) button.Enabled = ready;

            var area = MessageArea;
            retry.SetBounds(area.X + (area.Width - 110) / 2, area.Y + area.Height / 2 + 32, 110, 30);
            retry.Visible = scene.Phase == BuildPhase.Offline;
            PlaceControls(scene);
        }

        private async void Export(ExportButton button, ExportParts parts)
        {
            // While the next champion is still settling, the build on screen isn't the one meant.
            var build = scene.Build;
            if (exporting || settling || build == null) return;

            bool hadFocus = button.Focused, ok;
            exporting = true;
            UpdateControls();
            button.ShowBusy();
            try
            {
                var task = export(build, parts);
                await task;
                ok = !(task is Task<bool> outcome) || outcome.Result;
            }
            catch (Exception ex)
            {
                Log.Write("export: " + ex.Message);
                ok = false;
            }
            exporting = false;
            if (IsDisposed) return;
            UpdateControls();
            if (hadFocus) button.Focus();
            button.ShowOutcome(ok);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string text = "";
            if (shown != null && leaving == null)
                foreach (var (bounds, name) in shown.Tips)
                    if (bounds.Contains(e.Location)) { text = name; break; }
            SetTip(text);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            SetTip("");
        }

        private void SetTip(string text)
        {
            if (text == tip) return;
            tip = text;
            toolTip.SetToolTip(this, text);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                request++;
                hoverPause.Dispose();
                toolTip.Dispose();
                move?.Cancel();
                shown?.Dispose();
                leaving?.Dispose();
                shown = leaving = null;
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Button that turns green (or red) for a moment to say how the export went.</summary>
    sealed class ExportButton : PoroButton
    {
        private string text;
        private Color[] colors;
        private Anim.Handle fade;
        private bool Primary => Font == Theme.PrimaryButtonFont;

        public void ShowBusy()
        {
            Reset();
            text = Text;
            colors = new[] { BackColor, FlatAppearance.MouseOverBackColor, FlatAppearance.BorderColor, ForeColor };
            if (Primary) Text = "Exporting...";
        }

        public async void ShowOutcome(bool ok)
        {
            var color = ok ? Theme.Success : Theme.Error;
            Text = ok ? Primary ? "Exported" : "Done" : "Failed";
            fade = Anim.Run(this, Theme.MotionBase, t => Tint(color, t));

            // Waited for apart from the animation, so it can also be read with animations off.
            var mine = colors;
            await Task.Delay(ok ? 1500 : 2200);
            if (IsDisposed || colors != mine) return;
            Text = text;
            fade = Anim.Run(this, Theme.MotionBase, t => Tint(color, 1 - t), done: Reset);
        }

        private void Tint(Color color, double t)
        {
            BackColor = Theme.Mix(colors[0], color, t);
            FlatAppearance.MouseOverBackColor = Theme.Mix(colors[1], color, t);
            FlatAppearance.BorderColor = Theme.Mix(colors[2], color, t);
            ForeColor = Theme.Mix(colors[3], Theme.OnPink, t);
        }

        private void Reset()
        {
            fade?.Cancel();
            fade = null;
            if (colors == null) return;
            Text = text;
            Tint(colors[0], 0);
            colors = null;
        }
    }

    enum IconShape { Free, Round, Rounded }

    /// <summary>Icon sizes and row heights of a drawn rune page.</summary>
    sealed class RuneSizes
    {
        public int Tree, Keystone, Rune, Shard;                       // icons
        public int HeaderRow, KeystoneRow, RuneRow, ShardRow;         // row heights
        public const int ShardGap = 5;

        public static readonly RuneSizes Compact = new RuneSizes
        {
            Tree = 18, Keystone = 30, Rune = 24, Shard = 16, HeaderRow = 23, KeystoneRow = 35, RuneRow = 28, ShardRow = 17
        };
        public static readonly RuneSizes Large = new RuneSizes
        {
            Tree = 20, Keystone = 38, Rune = 30, Shard = 20, HeaderRow = 30, KeystoneRow = 50, RuneRow = 40, ShardRow = 24
        };

        public int Height => Math.Max(HeaderRow + KeystoneRow + 3 * RuneRow, HeaderRow + 3 * RuneRow + ShardGap + 3 * ShardRow);

        /// <summary>The same icons with looser rows, up to the given height.</summary>
        public RuneSizes Spread(int height)
        {
            double factor = Math.Max(1, Math.Min(1.3, (double)height / Height));
            return new RuneSizes
            {
                Tree = Tree, Keystone = Keystone, Rune = Rune, Shard = Shard, HeaderRow = (int)(HeaderRow * factor),
                KeystoneRow = (int)(KeystoneRow * factor), RuneRow = (int)(RuneRow * factor), ShardRow = (int)(ShardRow * factor)
            };
        }
    }

    /// <summary>
    /// Draws the pieces of a build: rune trees, items, spells, skill order.
    /// Used while making a picture, so it may be slow-ish; it also collects
    /// the tooltips and the icons that were not in memory yet.
    /// </summary>
    sealed class BuildPainter
    {
        public const TextFormatFlags AlignRight = TextFormatFlags.Right | TextFormatFlags.VerticalCenter;
        public const TextFormatFlags AlignCenter = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;

        /// <summary>Runes that aren't taken: grey and mostly transparent.</summary>
        private static readonly ImageAttributes dimmed = MakeDimmed();

        private readonly LazyImages images;
        private Graphics g;
        private List<(Rectangle, string)> tips;
        private List<(string, Size)> missing;

        public BuildPainter(Control owner, Action loaded)
        {
            images = new LazyImages(owner, loaded);
        }

        /// <param name="graphics">Null draws nothing and only finds out which icons are missing.</param>
        public void Begin(Graphics graphics)
        {
            g = graphics;
            tips = new List<(Rectangle, string)>();
            missing = new List<(string, Size)>();
        }

        public (List<(Rectangle, string)> Tips, List<(string Url, Size Size)> Missing) End()
        {
            g = null;
            return (tips, missing);
        }

        private static ImageAttributes MakeDimmed()
        {
            const float light = 0.8f, alpha = 0.4f;
            var attributes = new ImageAttributes();
            attributes.SetColorMatrix(new ColorMatrix(new[]
            {
                new[] { 0.30f * light, 0.30f * light, 0.30f * light, 0, 0 },
                new[] { 0.59f * light, 0.59f * light, 0.59f * light, 0, 0 },
                new[] { 0.11f * light, 0.11f * light, 0.11f * light, 0, 0 },
                new float[] { 0, 0, 0, alpha, 0 },
                new float[] { 0, 0, 0, 0, 1 }
            }));
            return attributes;
        }

        // ---------- Words and numbers ----------

        public static string RoleName(string position)
        {
            string role = UggRunes.UggRoleOf(position);
            return role == null ? "" : UggRunes.RoleLabel(role);
        }

        public static string Percent(double value) => value.ToString("0.0", CultureInfo.InvariantCulture) + "%";
        public static string Full(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

        /// <summary>950, 9.5k, 124k, 1.2M</summary>
        public static string Short(long value)
        {
            if (value < 1000) return value.ToString(CultureInfo.InvariantCulture);
            if (value < 9950) return (value / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k";
            if (value < 999500) return (value / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "k";
            return (value / 1000000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M";
        }

        public static Color WinColor(double winRate) => winRate >= 50 ? Theme.Success : Theme.Error;

        /// <summary>Item ids in order, equal ones counted together (two potions).</summary>
        public static List<(long Id, int Count)> Counted(IEnumerable<long> ids)
        {
            return ids.GroupBy(id => id).Select(same => (same.Key, same.Count())).ToList();
        }

        // ---------- Basics ----------

        private void Box(Rectangle bounds, int radius, Color fill, Color border)
        {
            if (g != null) Draw.RoundedBox(g, bounds, radius, fill, border);
        }

        public void Card(Rectangle bounds) => Box(bounds, Theme.Radius + 2, Theme.Surface, Color.Empty);

        public void Text(string text, Font font, Rectangle bounds, Color color, TextFormatFlags align = TextFormatFlags.Left | TextFormatFlags.VerticalCenter)
        {
            if (g != null) Draw.Text(g, text, font, bounds, color, align);
        }

        public void Caption(string text, int x, int y, int width) => Text(text, Theme.CardFont, new Rectangle(x, y, width, 14), Theme.TextMuted);

        public void Line(int x1, int y1, int x2, int y2)
        {
            if (g == null) return;
            using (var pen = new Pen(Theme.Hairline)) g.DrawLine(pen, x1, y1, x2, y2);
        }

        public void Tip(Rectangle bounds, string text)
        {
            if (!string.IsNullOrEmpty(text)) tips.Add((bounds, text));
        }

        /// <summary>Stands in for a line of text while loading.</summary>
        public void Bar(Rectangle bounds) => Box(bounds, 3, Theme.SurfaceHover, Color.Empty);

        public void Placeholder(Rectangle bounds, IconShape shape)
        {
            Box(bounds, shape == IconShape.Rounded ? 4 : bounds.Width / 2, Theme.SurfaceHover, Color.Empty);
        }

        public void Icon(string url, Rectangle bounds, string tip, IconShape shape, bool dim = false)
        {
            Tip(bounds, tip);
            var image = images.Get(url, bounds.Width, bounds.Height);
            if (image == null)
            {
                if (url != null) missing.Add((url, bounds.Size));
                Placeholder(bounds, shape);
                return;
            }
            if (g == null) return;

            if (shape == IconShape.Free)
            {
                g.DrawImage(image, bounds, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, dim ? dimmed : null);
                return;
            }
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new TextureBrush(image))
            using (var path = Draw.RoundedPath(bounds, shape == IconShape.Rounded ? 4 : bounds.Width / 2f))
            {
                brush.TranslateTransform(bounds.X, bounds.Y);
                g.FillPath(brush, path);
            }
            g.SmoothingMode = old;
        }

        // ---------- Items, spells, skills ----------

        public void Item(long id, Rectangle bounds, int count, string more = "")
        {
            Icon(GameAssets.ItemIcon(id), bounds, GameAssets.ItemName(id) + more, IconShape.Rounded);
            if (count < 2) return;
            var badge = new Rectangle(bounds.Right - 13, bounds.Bottom - 14, 14, 15);
            Box(badge, 3, Theme.Sidebar, Color.Empty);
            Text(count.ToString(), Theme.CardStrongFont, badge, Theme.TextPrimary, AlignCenter);
        }

        /// <summary>One of several choices; how it does is in the tooltip.</summary>
        public void Option(BuildOption option, Rectangle bounds)
        {
            Item(option.Ids[0], bounds, 1, ": " + Percent(option.WinRate) + " win rate in " + Full(option.Games) + " games");
        }

        /// <summary>Items next to each other up to the right edge; placeholders is how many to stand in while loading.</summary>
        public void Items(List<long> ids, int x, int y, int size, int gap, int placeholders, int right)
        {
            for (int i = 0; i < placeholders; i++) Placeholder(new Rectangle(x + i * (size + gap), y, size, size), IconShape.Rounded);
            if (placeholders > 0) return;
            if (ids == null || ids.Count == 0) { Text("-", Theme.RowFont, new Rectangle(x, y, size, size), Theme.TextMuted); return; }
            foreach (var (id, count) in Counted(ids))
            {
                if (x + size > right) break;
                Item(id, new Rectangle(x, y, size, size), count);
                x += size + gap;
            }
        }

        public void Spells(BuildOption spells, int x, int y, int size, bool loading)
        {
            for (int i = 0; i < 2; i++)
            {
                var bounds = new Rectangle(x + i * (size + 4), y, size, size);
                if (loading) Placeholder(bounds, IconShape.Rounded);
                else if (spells != null && i < spells.Ids.Count)
                    Icon(GameAssets.SpellIcon(spells.Ids[i]), bounds, GameAssets.SpellName(spells.Ids[i]), IconShape.Rounded);
            }
            if (!loading && spells == null) Text("-", Theme.RowFont, new Rectangle(x, y, size, size), Theme.TextMuted);
        }

        /// <summary>Which ability to max first: Q > E > W.</summary>
        public void SkillPriority(string priority, int x, int y, int size, bool loading)
        {
            if (loading) priority = "   ";
            if (string.IsNullOrEmpty(priority)) { Text("-", Theme.RowFont, new Rectangle(x, y, size, size), Theme.TextMuted); return; }
            for (int i = 0; i < priority.Length && i < 3; i++)
            {
                var box = new Rectangle(x + i * (size + 16), y, size, size);
                Box(box, 4, loading ? Theme.SurfaceHover : Theme.SurfacePressed, Color.Empty);
                Text(priority.Substring(i, 1), Theme.CardStrongFont, box, Theme.TextPrimary, AlignCenter);
                if (i < 2 && i < priority.Length - 1) Arrow(box.Right + 8, box.Y + size / 2);
            }
        }

        private void Arrow(int x, int y)
        {
            if (g == null) return;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Theme.TextMuted, 1.5f)) g.DrawLines(pen, new[] { new PointF(x - 2, y - 3.5f), new PointF(x + 1.5f, y), new PointF(x - 2, y + 3.5f) });
            g.SmoothingMode = old;
        }

        /// <summary>One row per ability, one column per level; the level a point goes in is marked.</summary>
        public void SkillGrid(Rectangle area, List<string> order, int rowHeight)
        {
            const string abilities = "QWER";
            const int letter = 22, levels = 18;
            double cell = (area.Width - letter) / (double)levels;
            for (int row = 0; row < abilities.Length; row++)
            {
                int y = area.Y + row * rowHeight;
                Text(abilities.Substring(row, 1), Theme.CardStrongFont, new Rectangle(area.X, y, letter, rowHeight - 3), Theme.TextPrimary);
                for (int level = 0; level < levels; level++)
                {
                    int left = area.X + letter + (int)(level * cell), right = area.X + letter + (int)((level + 1) * cell);
                    var box = new Rectangle(left, y, right - left - 1, rowHeight - 3);
                    bool taken = level < order.Count && order[level].Length > 0 && order[level][0] == abilities[row];
                    Box(box, 2, !taken ? Theme.SurfaceAlt : row == 3 ? Theme.Pink : Theme.SurfacePressed, Color.Empty);
                    // Two digits need the pixel between the boxes as well.
                    if (taken) Text((level + 1).ToString(), Theme.CardFont, Rectangle.Inflate(box, 2, 0), row == 3 ? Theme.OnPink : Theme.TextPrimary, AlignCenter);
                }
            }
        }

        // ---------- Runes ----------

        /// <summary>Both trees like in the client: every option, with the ones not taken dimmed.</summary>
        public void RuneTrees(Rectangle area, UggRunes.RunePage page, RuneSizes sizes, bool loading)
        {
            var primary = page == null ? null : GameAssets.Style(page.PrimaryStyleId);
            var secondary = page == null ? null : GameAssets.Style(page.SubStyleId);
            if (!loading && (primary == null || secondary == null))
            {
                Text("u.gg has no runes for this role.", Theme.CardFont, area, Theme.TextMuted, AlignCenter);
                return;
            }

            // The first tree has rows of up to four, the second of three.
            int split = area.Width * 55 / 100, gap = 12;
            var left = new Rectangle(area.X, area.Y, split - gap / 2, area.Height);
            var right = Rectangle.FromLTRB(area.X + split + gap / 2, area.Y, area.Right, area.Bottom);
            Line(area.X + split, area.Y + 2, area.X + split, area.Y + sizes.Height - 2);

            int y = TreeHeader(left, primary, sizes);
            foreach (var slot in RowsOf(primary, "kKeyStone", 1)) y = RuneRow(left, y, sizes.KeystoneRow, sizes.Keystone, slot, page?.Perks);
            foreach (var slot in RowsOf(primary, "kMixedRegularSplashable", 3)) y = RuneRow(left, y, sizes.RuneRow, sizes.Rune, slot, page?.Perks);

            y = TreeHeader(right, secondary, sizes);
            foreach (var slot in RowsOf(secondary, "kMixedRegularSplashable", 3)) y = RuneRow(right, y, sizes.RuneRow, sizes.Rune, slot, page?.Perks);

            y += RuneSizes.ShardGap;
            int row = 0;
            foreach (var slot in RowsOf(primary, "kStatMod", 3))
            {
                // The same shard can be in two rows, so each row only knows its own choice.
                var taken = page != null && row < page.Shards.Count ? new List<long> { page.Shards[row] } : null;
                y = RuneRow(right, y, sizes.ShardRow, sizes.Shard, slot, taken);
                row++;
            }
        }

        private static IEnumerable<List<long>> RowsOf(GameAssets.RuneStyle style, string type, int placeholders)
        {
            if (style == null) return Enumerable.Repeat(new List<long> { 0, 0, 0 }, placeholders);
            return style.Slots.Where(slot => slot.Type == type).Take(placeholders).Select(slot => slot.Perks);
        }

        private int TreeHeader(Rectangle column, GameAssets.RuneStyle style, RuneSizes sizes)
        {
            var icon = new Rectangle(column.X + 3, column.Y, sizes.Tree, sizes.Tree);
            var name = new Rectangle(icon.Right + 6, column.Y, column.Right - icon.Right - 6, sizes.Tree);
            if (style == null)
            {
                Placeholder(icon, IconShape.Round);
                Bar(new Rectangle(name.X, name.Y + 4, Math.Min(56, name.Width), sizes.Tree - 8));
            }
            else
            {
                Icon(style.IconUrl, icon, style.Name, IconShape.Free);
                Text(style.Name, Theme.CardStrongFont, name, Theme.TextPrimary);
            }
            return column.Y + sizes.HeaderRow;
        }

        private int RuneRow(Rectangle column, int y, int height, int size, List<long> perks, List<long> taken)
        {
            double cell = column.Width / (double)perks.Count;
            for (int i = 0; i < perks.Count; i++)
            {
                var bounds = new Rectangle(column.X + (int)(cell * i + (cell - size) / 2), y + (height - size) / 2, size, size);
                if (perks[i] == 0) { Placeholder(bounds, IconShape.Round); continue; }

                bool chosen = taken != null && taken.Contains(perks[i]);
                if (chosen)
                {
                    int ring = size >= 30 ? 2 : size > 16 ? 1 : 0;   // small rows would let the rings touch
                    var disc = Rectangle.Inflate(bounds, ring, ring);
                    Box(disc, disc.Width / 2, Theme.Sidebar, Theme.Warning);
                }
                Icon(GameAssets.PerkIcon(perks[i]), bounds, GameAssets.PerkName(perks[i]), IconShape.Free, !chosen);
            }
            return y + height;
        }
    }
}
