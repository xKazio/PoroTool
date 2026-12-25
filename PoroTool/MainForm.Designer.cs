namespace PoroTool
{
    partial class MainForm
    {
        private System.ComponentModel.IContainer components = null;

        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }

            base.Dispose(disposing);
        }

        /// <summary>
        /// The window frame only: header with the tab strip, the area views are
        /// built into, and the status bar. The tabs live in MainForm.Shell.cs.
        /// </summary>
        private void InitializeComponent()
        {
            this.header = new System.Windows.Forms.Panel();
            this.tabStrip = new PoroTool.TabStrip();
            this.featurePanel = new System.Windows.Forms.Panel();
            this.statusStrip = new System.Windows.Forms.Panel();
            this.messageLabel = new System.Windows.Forms.Label();
            this.statusDivider = new System.Windows.Forms.Panel();
            this.header.SuspendLayout();
            this.statusStrip.SuspendLayout();
            this.SuspendLayout();
            //
            // header
            //
            this.header.Controls.Add(this.tabStrip);
            this.header.Dock = System.Windows.Forms.DockStyle.Top;
            this.header.Name = "header";
            this.header.Padding = new System.Windows.Forms.Padding(8, 0, 8, 0);
            this.header.Size = new System.Drawing.Size(1180, 44);
            this.header.TabIndex = 0;
            //
            // tabStrip
            //
            this.tabStrip.Dock = System.Windows.Forms.DockStyle.Fill;
            this.tabStrip.Name = "tabStrip";
            this.tabStrip.TabIndex = 0;
            //
            // featurePanel
            //
            this.featurePanel.Dock = System.Windows.Forms.DockStyle.Fill;
            this.featurePanel.Name = "featurePanel";
            this.featurePanel.Padding = new System.Windows.Forms.Padding(12);
            this.featurePanel.TabIndex = 1;
            //
            // statusStrip
            //
            this.statusStrip.Controls.Add(this.messageLabel);
            this.statusStrip.Controls.Add(this.statusDivider);
            this.statusStrip.Dock = System.Windows.Forms.DockStyle.Bottom;
            this.statusStrip.Name = "statusStrip";
            this.statusStrip.Size = new System.Drawing.Size(1180, 28);
            this.statusStrip.TabIndex = 2;
            //
            // messageLabel
            //
            this.messageLabel.AutoEllipsis = true;
            this.messageLabel.Dock = System.Windows.Forms.DockStyle.Fill;
            this.messageLabel.Name = "messageLabel";
            this.messageLabel.Padding = new System.Windows.Forms.Padding(12, 0, 0, 0);
            this.messageLabel.TextAlign = System.Drawing.ContentAlignment.MiddleLeft;
            this.messageLabel.UseMnemonic = false;
            this.messageLabel.TabIndex = 0;
            //
            // statusDivider
            //
            this.statusDivider.Dock = System.Windows.Forms.DockStyle.Top;
            this.statusDivider.Name = "statusDivider";
            this.statusDivider.Size = new System.Drawing.Size(1180, 1);
            this.statusDivider.TabIndex = 1;
            //
            // MainForm
            //
            this.ClientSize = new System.Drawing.Size(1180, 640);
            this.Controls.Add(this.featurePanel);
            this.Controls.Add(this.header);
            this.Controls.Add(this.statusStrip);
            this.MinimumSize = new System.Drawing.Size(720, 480);
            this.Name = "MainForm";
            this.StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
            this.Text = "Poro Tool";
            this.Load += new System.EventHandler(this.MainForm_Load);
            this.header.ResumeLayout(false);
            this.statusStrip.ResumeLayout(false);
            this.ResumeLayout(false);
        }

        private System.Windows.Forms.Panel header;
        private PoroTool.TabStrip tabStrip;
        private System.Windows.Forms.Panel featurePanel;
        private System.Windows.Forms.Panel statusStrip;
        private System.Windows.Forms.Label messageLabel;
        private System.Windows.Forms.Panel statusDivider;
    }
}
