using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// The Profile and API console tabs, plus the small building blocks every
    /// view with cards uses: labels, labelled inputs, switch rows, button rows
    /// and keeping all of that as wide as its card. The profile background and
    /// purchase date views live in their own files.
    /// </summary>
    public partial class MainForm
    {
        // ---------- Building blocks ----------

        /// <summary>Card content stops growing here: longer lines are hard to read, wider inputs look lost.</summary>
        private const int MaxContentWidth = 460;

        private Label MakeHeading(string text)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Font = Theme.RowHeaderFont,
                ForeColor = Theme.TextPrimary,
                Margin = new Padding(0, 0, 0, 4)
            };
        }

        private Label MakeMutedLabel(string text, int width)
        {
            // Tall enough for however many lines the text wraps to (at least
            // the two lines every description used to get).
            var measured = TextRenderer.MeasureText(text, Theme.StatusFont, new Size(width, int.MaxValue),
                                                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
            return new Label
            {
                Text = text,
                AutoSize = false,
                Width = width,
                Height = Math.Max(34, measured.Height + 4),
                Font = Theme.StatusFont,
                ForeColor = Theme.TextMuted,
                Margin = new Padding(0, 0, 0, 8)
            };
        }

        private Control MakeLabeled(string text, Control control)
        {
            var row = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                Margin = new Padding(0)
            };
            var caption = new WrapLabel { Text = text, Font = Theme.CardFont, ForeColor = Theme.TextMuted, Margin = new Padding(0, 0, 0, 3) };
            caption.FitTo(MaxContentWidth);
            row.Controls.Add(caption);
            row.Controls.Add(control);

            // The wheel over a closed box would change its value; people scrolling the page don't mean that.
            if (control is ComboBox combo)
                combo.MouseWheel += (s, e) => { if (!combo.DroppedDown && e is HandledMouseEventArgs wheel) wheel.Handled = true; };
            return row;
        }

        /// <summary>Fills a view with cards side by side; all as high as the tallest needs to be.</summary>
        private static void ShowCards(Panel panel, params Card[] cards)
        {
            // Three columns still fit in a 1000 px window.
            // Sized up front and laid out before there are window handles: moving
            // real windows about is what takes the time. (Not at the initial 200 px:
            // that would bring up a scroll bar and its width would stay reserved.)
            var row = new CardRow { MinColumnWidth = 300, RowHeight = 322, Size = panel.DisplayRectangle.Size };
            row.SuspendLayout();
            row.Controls.AddRange(cards);
            row.ResumeLayout(true);
            panel.Controls.Add(row);

            // The same when growing the window makes the scroll bar go away.
            bool relayout = false;
            row.ClientSizeChanged += (s, e) =>
            {
                if (relayout || !row.IsHandleCreated) return;
                relayout = true;
                row.BeginInvoke((Action)(() => { relayout = false; if (!row.IsDisposed) row.PerformLayout(); }));
            };
        }

        /// <summary>Muted text for a card made with FitToCard: wraps to the card's width, also when that changes.</summary>
        private static Label MakeCardText(string text)
        {
            return new WrapLabel
            {
                Text = text,
                Font = Theme.StatusFont,
                ForeColor = Theme.TextMuted,
                Margin = new Padding(0, 0, 0, Theme.Space3)
            };
        }

        /// <summary>
        /// Keeps what is in the card's body as wide as the card: text wraps
        /// again, inputs and button rows stretch. Call it before adding them.
        /// </summary>
        private static void FitToCard(Card card)
        {
            var body = card.Body;
            int fitted = 0;
            // Raised before the body places its children, so they already have
            // their new width by then and never bring up a horizontal scroll bar.
            body.Layout += (s, e) =>
            {
                int width = body.ClientSize.Width - 6;   // with the card's own padding: 14 px on both sides
                if (width < 80 || width == fitted) return;
                fitted = width;
                foreach (Control control in body.Controls) FitWidth(control, width);
            };
            body.ControlAdded += (s, e) => { if (fitted > 0) FitWidth(e.Control, fitted); };
            // A scroll bar that comes or goes during a layout changes the width once more.
            body.ClientSizeChanged += (s, e) =>
            {
                if (fitted > 0 && body.IsHandleCreated && body.ClientSize.Width - 6 != fitted)
                    body.BeginInvoke((Action)(() => { if (!body.IsDisposed) body.PerformLayout(); }));
            };
        }

        private static void FitWidth(Control control, int width)
        {
            switch (control)
            {
                case FitPanel panel: panel.FitTo(width); break;
                case WrapLabel label: label.FitTo(Math.Min(width, MaxContentWidth)); break;
                case Label label when !label.AutoSize: label.Size = label.GetPreferredSize(new Size(Math.Min(width, MaxContentWidth), 10000)); break;
                case InputFrame frame: frame.Width = Math.Min(width, MaxContentWidth); break;
                case FlowLayoutPanel labeled:   // from MakeLabeled
                    foreach (Control input in labeled.Controls)
                        if (input is ComboBox || input is InputFrame) input.Width = Math.Min(width, MaxContentWidth);
                    break;
            }
        }

        /// <summary>Buttons side by side, sharing the card's width equally.</summary>
        private static Control MakeButtonRow(params Button[] buttons)
        {
            const int height = 34, gap = Theme.Space2;
            var row = new FitPanel { Height = height, Margin = new Padding(0, 0, 0, Theme.Space2) };
            row.Controls.AddRange(buttons);
            row.Fit = width =>
            {
                width = Math.Min(width, MaxContentWidth);
                int each = (width - gap * (buttons.Length - 1)) / buttons.Length;
                for (int i = 0; i < buttons.Length; i++) buttons[i].SetBounds(i * (each + gap), 0, each, height);
                row.Width = width;
            };
            return row;
        }

        /// <summary>
        /// A switch with its text beside it. The text wraps when the card is
        /// narrow (the switch's own is one line) and clicking it works too.
        /// </summary>
        private static Control MakeSwitchRow(RowSwitch toggle, string text)
        {
            Theme.StyleCheckBox(toggle);
            toggle.AccessibleName = text;
            toggle.Location = Point.Empty;

            var label = new WrapLabel { Text = text, Font = Theme.RowFont, ForeColor = Theme.TextPrimary, Cursor = Cursors.Hand };
            label.Click += (s, e) => { toggle.Focus(); toggle.Checked = !toggle.Checked; };
            label.MouseEnter += (s, e) => toggle.SetHover(true);
            label.MouseLeave += (s, e) => toggle.SetHover(false);

            var row = new FitPanel { Margin = new Padding(0, 0, 0, Theme.Space2) };
            row.Controls.Add(toggle);
            row.Controls.Add(label);
            row.Fit = width =>
            {
                int left = toggle.Width + 8;
                label.FitTo(Math.Min(width, MaxContentWidth) - left);
                // The switch lines up with the first line of the text.
                label.Location = new Point(left, Math.Max(0, (toggle.Height - Theme.RowFont.Height) / 2));
                row.Size = new Size(label.Right, Math.Max(toggle.Height, label.Bottom) + 2);
            };
            return row;
        }

        private sealed class Choice
        {
            public string Text { get; }
            public string Value { get; }

            public Choice(string text, string value)
            {
                Text = text;
                Value = value;
            }

            public override string ToString()
            {
                return Text;
            }
        }

        /// <summary>A strip of controls inside a card that places them itself for the width it is given.</summary>
        private sealed class FitPanel : Panel
        {
            public Action<int> Fit;
            private int width;
            private bool fitting;

            public void FitTo(int newWidth)
            {
                if (fitting) return;
                fitting = true;
                width = newWidth;
                Fit?.Invoke(newWidth);
                fitting = false;
            }

            /// <summary>For when something inside changed its height.</summary>
            public void Refit() { if (width > 0) FitTo(width); }
        }

        /// <summary>Label without the stock one's 3 px inset, so its text starts exactly where the inputs do.</summary>
        private sealed class WrapLabel : Label
        {
            private const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
            private int wrapWidth;

            public WrapLabel()
            {
                AutoSize = false;
                UseMnemonic = false;
            }

            public void FitTo(int width)
            {
                wrapWidth = width;
                var size = TextRenderer.MeasureText(Text, Font, new Size(width, int.MaxValue), Flags);
                Size = new Size(Math.Min(width, size.Width + 1), size.Height);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor, Flags);
            }

            protected override void OnTextChanged(EventArgs e)
            {
                base.OnTextChanged(e);
                if (wrapWidth > 0) FitTo(wrapWidth);
            }
        }

        /// <summary>The switch of a MakeSwitchRow; the text next to it passes its hover on.</summary>
        private sealed class RowSwitch : ToggleSwitch
        {
            public void SetHover(bool on)
            {
                if (on) OnMouseEnter(EventArgs.Empty); else OnMouseLeave(EventArgs.Empty);
            }
        }

        /// <summary>
        /// Rounded frame around a text box (whose own border can't be
        /// coloured); it fades to the accent while the box has the focus.
        /// </summary>
        private sealed class InputFrame : Panel
        {
            private readonly TextBox box;
            private readonly AnimatedValue focus;

            public InputFrame(TextBox box)
            {
                this.box = box;
                Theme.SetDoubleBuffered(this);
                SetStyle(ControlStyles.ResizeRedraw, true);
                BackColor = box.BackColor = Theme.SurfaceAlt;
                Cursor = Cursors.IBeam;
                focus = new AnimatedValue(this, 0, Theme.MotionFast, () => Invalidate());
                box.BorderStyle = BorderStyle.None;
                box.Enter += (s, e) => focus.To(1);
                box.Leave += (s, e) => focus.To(0);
                MouseDown += (s, e) => box.Focus();
                Controls.Add(box);
            }

            protected override void OnLayout(LayoutEventArgs e)
            {
                base.OnLayout(e);
                if (box.Multiline)
                {
                    // Scroll bars sit close to the frame, text keeps its distance.
                    int right = box.ScrollBars == ScrollBars.None ? 8 : 3;
                    box.SetBounds(8, 6, Math.Max(10, Width - 8 - right), Math.Max(10, Height - 6 - (right == 8 ? 6 : 3)));
                }
                else box.SetBounds(9, (Height - box.Height) / 2, Math.Max(10, Width - 18), box.Height);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(Parent?.BackColor ?? Theme.Canvas);
                Draw.RoundedBox(e.Graphics, ClientRectangle, Theme.Radius, Theme.SurfaceAlt, Theme.Mix(Theme.Hairline, Theme.Pink, focus.Value));
            }
        }

        // ---------- Profile ----------

        private void BuildProfileView(Panel panel)
        {
            ShowCards(panel, BuildChatRankCard(), BuildStatusCard(), BuildTokensCard());
        }

        // ---------- Chat rank ----------

        private static readonly string[] ChatRankTiers =
            { "IRON", "BRONZE", "SILVER", "GOLD", "PLATINUM", "EMERALD", "DIAMOND", "MASTER", "GRANDMASTER", "CHALLENGER" };
        private static readonly string[] ChatRankDivisions = { "I", "II", "III", "IV", "NA" };
        private static readonly string[] ApexTiers = { "MASTER", "GRANDMASTER", "CHALLENGER" };

        private Card BuildChatRankCard()
        {
            var card = new Card("Chat rank");
            FitToCard(card);
            card.Body.Controls.Add(MakeCardText("The rank friends see when hovering your icon in chat. Visual only."));

            var queueBox = new PoroComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 0, 0, 8) };
            Theme.StyleComboBox(queueBox);
            queueBox.Items.Add(new Choice("Solo/Duo", "RANKED_SOLO_5x5"));
            queueBox.Items.Add(new Choice("TFT", "RANKED_TFT"));
            queueBox.SelectedIndex = 0;

            var tierBox = new PoroComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 0, 0, 8) };
            Theme.StyleComboBox(tierBox);
            foreach (string tier in ChatRankTiers) tierBox.Items.Add(new Choice(Capitalize(tier), tier));
            SelectChoice(tierBox, "CHALLENGER");

            var divisionBox = new PoroComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0) };
            Theme.StyleComboBox(divisionBox);
            foreach (string division in ChatRankDivisions) divisionBox.Items.Add(new Choice(division == "NA" ? "None" : division, division));
            SelectChoice(divisionBox, "NA");

            var preview = new RankPreview(viewCts.Token);
            string Chosen(ComboBox box) => ((Choice)box.SelectedItem).Value;
            void ShowPreview()
            {
                // Apex tiers have no division in the client.
                bool apex = Array.IndexOf(ApexTiers, Chosen(tierBox)) >= 0;
                if (apex) SelectChoice(divisionBox, "NA");
                divisionBox.Enabled = !apex;
                preview.SetRank(Chosen(tierBox), Chosen(divisionBox));
            }
            ShowPreview();
            tierBox.SelectedIndexChanged += (s, e) => ShowPreview();
            divisionBox.SelectedIndexChanged += (s, e) => ShowPreview();

            var setButton = new PoroButton { Text = "Set rank" };
            Theme.StylePrimaryButton(setButton);
            setButton.Click += async (s, e) =>
            {
                if (!EnsureConnected()) return;

                var body = new JsonObject
                {
                    ["lol"] = new JsonObject
                    {
                        ["rankedLeagueQueue"] = Chosen(queueBox),
                        ["rankedLeagueTier"] = Chosen(tierBox),
                        ["rankedLeagueDivision"] = Chosen(divisionBox),
                    }
                };

                try
                {
                    var (status, _) = await league.Put("/lol-chat/v1/me/", SimpleJson.SerializeObject(body));
                    if (status >= 200 && status < 300)
                        SetStatus("Chat rank updated.", StatusKind.Success);
                    else
                        SetStatus("Setting the chat rank failed (HTTP " + status + ").", StatusKind.Error);
                }
                catch (Exception ex)
                {
                    SetStatus("Setting the chat rank failed: " + ex.Message, StatusKind.Error);
                }
            };

            // The boxes on the left, the crest in the space next to them.
            var fields = new[] { MakeLabeled("Queue", queueBox), MakeLabeled("Tier", tierBox), MakeLabeled("Division", divisionBox) };
            var picker = new FitPanel { Margin = new Padding(0, 0, 0, Theme.Space3) };
            picker.Controls.AddRange(fields);
            picker.Controls.Add(preview);
            picker.Fit = width =>
            {
                width = Math.Min(width, MaxContentWidth);
                int boxWidth = width - preview.Width - Theme.Space2, top = 0;
                foreach (Control field in fields)
                {
                    var box = field.Controls[1];
                    box.Width = boxWidth;
                    field.AutoSize = false;
                    field.SetBounds(0, top, boxWidth, box.Top + box.Height + box.Margin.Bottom);
                    top = field.Bottom;
                }
                preview.Location = new Point(width - preview.Width, Math.Max(0, (top - preview.Height) / 2));
                picker.Size = new Size(width, Math.Max(top, preview.Height));
            };

            // The boxes get their final height only with their window handles.
            foreach (var box in new[] { queueBox, tierBox, divisionBox }) box.SizeChanged += (s, e) => picker.Refit();

            card.Body.Controls.Add(picker);
            card.Body.Controls.Add(MakeButtonRow(setButton));
            return card;
        }

        /// <summary>
        /// The crest of the chosen rank with its name below. Every choice is
        /// drawn once into an opaque picture; a change crossfades between the
        /// two, starting from whatever is on screen at that moment.
        /// </summary>
        private sealed class RankPreview : Control
        {
            private const int CrestSize = 116, NameHeight = 24;
            private readonly CancellationToken token;
            private Bitmap picture, previous;
            private double progress = 1;
            private Anim.Handle fade;
            private int version;

            public RankPreview(CancellationToken token)
            {
                this.token = token;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Opaque, true);
                SetStyle(ControlStyles.Selectable, false);
                Size = new Size(CrestSize + 4, CrestSize + NameHeight + 6);
                AccessibleRole = AccessibleRole.Graphic;
                _ = PreloadAsync();
            }

            private static string CrestUrl(string tier) => EmblemUrl + tier.ToLowerInvariant() + ".png";

            /// <summary>Has every crest ready by the time someone picks another tier.</summary>
            private async Task PreloadAsync()
            {
                try
                {
                    await Task.Delay(400, token).ConfigureAwait(false);   // the one on screen first
                    foreach (string tier in ChatRankTiers)
                        await ImageCache.GetIconAsync(CrestUrl(tier), CrestSize, CrestSize, token, true).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
            }

            public async void SetRank(string tier, string division)
            {
                int mine = ++version;
                string name = Capitalize(tier);
                if (Array.IndexOf(ApexTiers, tier) < 0 && division != "NA") name += " " + division;
                AccessibleName = name;

                string url = CrestUrl(tier);
                var crest = ImageCache.PeekIcon(url, CrestSize, CrestSize, true);
                if (crest == null)
                {
                    // Nothing on screen yet: the name stands alone until the crest is
                    // there. Otherwise the old rank stays up for that moment.
                    if (picture == null) Present(null, name, tier);
                    try { crest = await ImageCache.GetIconAsync(url, CrestSize, CrestSize, token, true); }
                    catch (OperationCanceledException) { return; }
                    if (mine != version || IsDisposed || token.IsCancellationRequested) return;
                }
                Present(crest, name, tier);
            }

            private void Present(Image crest, string name, string tier)
            {
                var next = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(next))
                {
                    g.Clear(Theme.Surface);
                    if (crest != null) g.DrawImage(crest, (Width - CrestSize) / 2, 0, CrestSize, CrestSize);
                    Draw.Text(g, name, Theme.TitleFont, new Rectangle(0, Height - NameHeight, Width, NameHeight), Theme.TierColor(tier),
                              TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }

                fade?.Cancel();
                Bitmap current = null;
                if (picture != null && IsHandleCreated)
                {
                    current = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(current)) DrawCurrent(g);
                }
                previous?.Dispose();
                picture?.Dispose();
                previous = current;
                picture = next;
                progress = current == null ? 1 : 0;
                Invalidate();
                if (current != null) fade = Anim.Run(this, Theme.MotionBase, t => { progress = t; Invalidate(); }, Anim.EaseInOut);
            }

            private void DrawCurrent(Graphics g)
            {
                var all = new Rectangle(0, 0, Width, Height);
                if (picture == null) { g.Clear(Theme.Surface); return; }
                if (previous == null || progress >= 1) { g.DrawImage(picture, all); return; }
                g.DrawImage(previous, all);
                if (progress <= 0) return;
                using (var attributes = new ImageAttributes())
                {
                    attributes.SetColorMatrix(new ColorMatrix { Matrix33 = (float)progress });
                    g.DrawImage(picture, all, 0, 0, Width, Height, GraphicsUnit.Pixel, attributes);
                }
            }

            protected override void OnPaint(PaintEventArgs e) => DrawCurrent(e.Graphics);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    fade?.Cancel();
                    previous?.Dispose();
                    picture?.Dispose();
                    previous = picture = null;
                }
                base.Dispose(disposing);
            }
        }

        // ---------- Chat status ----------

        private Card BuildStatusCard()
        {
            var card = new Card("Chat status");
            FitToCard(card);
            card.Body.Controls.Add(MakeCardText("The status message shown in your friends list. Long messages can bug out your chat."));

            var statusTextBox = new TextBox { Multiline = true, MaxLength = 300, AccessibleName = "Status message" };
            Theme.StyleTextBox(statusTextBox);
            card.Body.Controls.Add(new InputFrame(statusTextBox) { Height = 126, Margin = new Padding(0, 0, 0, Theme.Space3) });

            var setButton = new PoroButton { Text = "Set status" };
            Theme.StylePrimaryButton(setButton);
            setButton.Click += async (s, e) => await SendStatusMessage(statusTextBox.Text);

            var clearButton = new PoroButton { Text = "Clear status" };
            Theme.StyleButton(clearButton);
            clearButton.Click += async (s, e) =>
            {
                statusTextBox.Text = "";
                await SendStatusMessage("");
            };

            card.Body.Controls.Add(MakeButtonRow(setButton, clearButton));
            return card;
        }

        private async Task SendStatusMessage(string text)
        {
            if (!EnsureConnected()) return;

            var body = new JsonObject { ["statusMessage"] = text };
            try
            {
                var (status, _) = await league.Put("/lol-chat/v1/me/", SimpleJson.SerializeObject(body));
                if (status >= 200 && status < 300)
                    SetStatus(text.Length == 0 ? "Chat status cleared." : "Chat status updated.", StatusKind.Success);
                else
                    SetStatus("Setting the chat status failed (HTTP " + status + ").", StatusKind.Error);
            }
            catch (Exception ex)
            {
                SetStatus("Setting the chat status failed: " + ex.Message, StatusKind.Error);
            }
        }

        // ---------- Challenge tokens ----------

        private Card BuildTokensCard()
        {
            var card = new Card("Challenge tokens");
            FitToCard(card);
            card.Body.Controls.Add(MakeCardText("Takes the challenge tokens off your profile banner. You can put them back in the League client."));

            var removeButton = new PoroButton { Text = "Remove tokens" };
            Theme.StyleButton(removeButton);
            removeButton.Click += async (s, e) =>
            {
                if (!EnsureConnected()) return;
                try
                {
                    var (status, _) = await league.Request("POST", "/lol-challenges/v1/update-player-preferences/", "{\"challengeIds\": []}");
                    if (status >= 200 && status < 300)
                        SetStatus("Challenge tokens removed from your profile banner.", StatusKind.Success);
                    else
                        SetStatus("Removing the challenge tokens failed (HTTP " + status + ").", StatusKind.Error);
                }
                catch (Exception ex)
                {
                    SetStatus("Removing the challenge tokens failed: " + ex.Message, StatusKind.Error);
                }
            };
            card.Body.Controls.Add(MakeButtonRow(removeButton));
            return card;
        }

        // ---------- API console ----------

        private int consoleRequest;   // the newest request; an older answer arriving late is dropped

        private void BuildApiConsoleView(Panel panel)
        {
            var bodyTextBox = MakeConsoleTextBox(readOnly: false);
            bodyTextBox.AccessibleName = "Request body";
            bodyTextBox.Text = "{\r\n    \"\": \"\"\r\n}";
            var responseTextBox = MakeConsoleTextBox(readOnly: true);
            responseTextBox.AccessibleName = "Response";

            var row = new CardRow { MinColumnWidth = 300 };
            row.SuspendLayout();
            row.Controls.Add(MakeConsoleCard("Body (optional, not sent with GET)", bodyTextBox));
            row.Controls.Add(MakeConsoleCard("Response", responseTextBox));
            row.ResumeLayout(false);

            const int inputHeight = 30;
            var topBar = new TableLayoutPanel { Dock = DockStyle.Top, Height = inputHeight + Theme.Space3, Padding = new Padding(0, 0, 0, Theme.Space3), ColumnCount = 3, RowCount = 1 };
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
            topBar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var methodBox = new PoroComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 8, 0), AccessibleName = "Method" };
            Theme.StyleComboBox(methodBox);
            methodBox.ItemHeight = inputHeight - 6;
            methodBox.Items.AddRange(new object[] { "GET", "POST", "PUT", "PATCH", "DELETE" });
            methodBox.SelectedIndex = 0;

            var endpointTextBox = new TextBox { Text = "/lol-summoner/v1/current-summoner", AccessibleName = "Endpoint" };
            Theme.StyleTextBox(endpointTextBox);
            endpointTextBox.Font = Theme.MonoFont;

            var token = viewCts.Token;
            async Task Send() => await SendConsoleRequest((string)methodBox.SelectedItem, endpointTextBox.Text, bodyTextBox.Text, responseTextBox, token);

            var sendButton = new PoroButton { Text = "Send", Dock = DockStyle.Fill, Margin = new Padding(8, 0, 0, 0) };
            Theme.StylePrimaryButton(sendButton);
            sendButton.Click += async (s, e) => await Send();
            endpointTextBox.KeyDown += async (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;   // no "ding"
                await Send();
            };

            topBar.Controls.Add(methodBox, 0, 0);
            topBar.Controls.Add(new InputFrame(endpointTextBox) { Dock = DockStyle.Fill, Margin = new Padding(0) }, 1, 0);
            topBar.Controls.Add(sendButton, 2, 0);

            panel.Controls.Add(row);
            panel.Controls.Add(topBar);
        }

        private static Card MakeConsoleCard(string title, TextBox textBox)
        {
            var card = new Card(title);
            var frame = new InputFrame(textBox) { Margin = new Padding(0) };
            // The text box does its own scrolling and fills the card.
            card.Body.AutoScroll = false;
            card.Body.ClientSizeChanged += (s, e) => frame.Size = new Size(Math.Max(40, card.Body.ClientSize.Width - 6), Math.Max(40, card.Body.ClientSize.Height - 4));
            card.Body.Controls.Add(frame);
            return card;
        }

        private static TextBox MakeConsoleTextBox(bool readOnly)
        {
            var textBox = new TextBox
            {
                Multiline = true,
                ReadOnly = readOnly,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                AcceptsReturn = true,
                AcceptsTab = !readOnly   // Tab leaves the response; Ctrl+Tab leaves the body
            };
            Theme.StyleTextBox(textBox);
            textBox.Font = Theme.MonoFont;

            // A text box shows its scroll bars even with nothing to scroll; they
            // are only wanted when the text doesn't fit.
            (bool, bool)? shown = null;
            void UpdateScrollBars()
            {
                if (!textBox.IsHandleCreated) return;
                int longest = 0, lines = 1, start = 0;
                string text = textBox.Text;
                for (int i = 0; i <= text.Length; i++)
                {
                    if (i < text.Length && text[i] != '\n') continue;
                    longest = Math.Max(longest, i - start);
                    start = i + 1;
                    if (i < text.Length) lines++;
                }
                int charWidth = Draw.TextWidth("0000000000", textBox.Font) / 10;
                bool vertical = lines * textBox.Font.Height > textBox.Height - SystemInformation.HorizontalScrollBarHeight;
                bool horizontal = (longest + 2) * charWidth > textBox.Width - SystemInformation.VerticalScrollBarWidth;
                if (shown == (vertical, horizontal)) return;
                shown = (vertical, horizontal);
                ConsoleNativeMethods.ShowScrollBar(textBox.Handle, 0, horizontal);
                ConsoleNativeMethods.ShowScrollBar(textBox.Handle, 1, vertical);
                // Frame changed (no move, size, z-order or activation): the bars are drawn anew, in the dark style.
                ConsoleNativeMethods.SetWindowPos(textBox.Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0037);
            }
            textBox.TextChanged += (s, e) => UpdateScrollBars();
            textBox.SizeChanged += (s, e) => UpdateScrollBars();
            textBox.HandleCreated += (s, e) => { shown = null; UpdateScrollBars(); };
            return textBox;
        }

        private static class ConsoleNativeMethods
        {
            [System.Runtime.InteropServices.DllImport("user32.dll")]
            public static extern bool ShowScrollBar(IntPtr hWnd, int bar, bool show);

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int width, int height, uint flags);
        }

        private async Task SendConsoleRequest(string method, string endpoint, string body, TextBox responseTextBox, CancellationToken token)
        {
            if (!EnsureConnected()) return;

            endpoint = endpoint.Trim();
            if (endpoint.Length == 0)
            {
                responseTextBox.Text = "Enter an endpoint first.";
                return;
            }
            if (!endpoint.StartsWith("/")) endpoint = "/" + endpoint;

            int mine = ++consoleRequest;
            bool Outdated() => mine != consoleRequest || token.IsCancellationRequested || responseTextBox.IsDisposed;

            // net48 refuses to send a content body with GET.
            if (method == "GET") body = null;
            if (!string.IsNullOrWhiteSpace(body) && !await Task.Run(() => SimpleJson.TryDeserializeObject(body, out _)))
            {
                if (!Outdated()) responseTextBox.Text = "Invalid JSON body.";
                return;
            }
            if (Outdated()) return;

            try
            {
                responseTextBox.Text = "Sending...";
                var (status, content) = await league.Request(method, endpoint, body);
                // Answers can be megabytes; indenting them is worker work.
                string text = await Task.Run(() => "HTTP " + status + "\r\n\r\n" + JsonPretty.Format(content));
                if (!Outdated()) responseTextBox.Text = text;
            }
            catch (Exception ex)
            {
                if (!Outdated()) responseTextBox.Text = ex.Message;
                SetStatus("Request failed: " + ex.Message, StatusKind.Error);
            }
        }
    }
}
