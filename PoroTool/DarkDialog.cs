using System;
using System.Drawing;
using System.Windows.Forms;

namespace PoroTool
{
    /// <summary>
    /// Message box in the app's colours. Questions start on the "no" side:
    /// Enter or Esc in a hurry never confirms anything.
    /// </summary>
    sealed class DarkDialog : Form
    {
        private DarkDialog(string title, string text, string yes, string no, bool danger)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            BackColor = Theme.Canvas;

            const int width = 440, margin = 20, buttonHeight = 34, barHeight = 58, titleHeight = 44;
            const TextFormatFlags wrap = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl;
            int textHeight = Math.Min(420, TextRenderer.MeasureText(text, Theme.RowFont, new Size(width - margin * 2, int.MaxValue), wrap).Height + 6);
            ClientSize = new Size(width, titleHeight + textHeight + margin + barHeight);

            var bar = new Panel { Bounds = new Rectangle(1, ClientSize.Height - barHeight - 1, width - 2, barHeight), BackColor = Theme.Sidebar };
            var message = new Label
            {
                Text = text, Font = Theme.RowFont, ForeColor = Theme.TextPrimary, UseMnemonic = false,
                Bounds = new Rectangle(margin, titleHeight, width - margin * 2, textHeight)
            };

            // In the form before the buttons: the focus can only be put on a control that is.
            Controls.Add(message);
            Controls.Add(bar);

            PoroButton MakeButton(string caption, DialogResult result)
            {
                var button = new PoroButton { Text = caption, DialogResult = result };
                if (result == DialogResult.No) Theme.StyleButton(button);
                else if (danger) Theme.StyleDangerButton(button);
                else Theme.StylePrimaryButton(button);
                button.Size = new Size(Math.Max(96, Draw.TextWidth(caption, button.Font) + 34), buttonHeight);
                bar.Controls.Add(button);
                return button;
            }

            var confirm = MakeButton(yes, DialogResult.Yes);
            int right = width - margin;
            if (no != null)
            {
                var cancel = MakeButton(no, DialogResult.No);
                cancel.Location = new Point(right - cancel.Width, (barHeight - buttonHeight) / 2);
                right = cancel.Left - 10;
                CancelButton = cancel;
                cancel.TabIndex = 0;
                confirm.TabIndex = 1;
                ActiveControl = cancel;
            }
            else
            {
                CancelButton = AcceptButton = confirm;
            }
            confirm.Location = new Point(right - confirm.Width, (barHeight - buttonHeight) / 2);
        }

        // The Windows drop shadow, which a window without a frame doesn't get by itself.
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ClassStyle |= 0x20000;
                return parameters;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Draw.Title(e.Graphics, Text, new Rectangle(20, 12, Width - 40, 20));
            using (var pen = new Pen(Theme.Hairline)) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x0084 && m.Result == (IntPtr)1) m.Result = (IntPtr)2;   // drag it anywhere
        }

        /// <summary>Asks before doing something; true only when the action button was pressed.</summary>
        /// <param name="action">What the button does, e.g. "Unfriend 3".</param>
        /// <param name="danger">For things that can't be undone.</param>
        public static bool Confirm(IWin32Window owner, string title, string text, string action, bool danger = false)
        {
            using (var dialog = new DarkDialog(title, text, action, "Cancel", danger))
                return dialog.ShowDialog(owner) == DialogResult.Yes;
        }

        /// <summary>Tells something, with a single button.</summary>
        public static void Tell(IWin32Window owner, string title, string text)
        {
            using (var dialog = new DarkDialog(title, text, "OK", null, false)) dialog.ShowDialog(owner);
        }
    }
}
