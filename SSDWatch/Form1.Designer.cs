namespace SSDWatch
{
    partial class Form1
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

        private void InitializeComponent()
        {
            components = new System.ComponentModel.Container();
            monitorTimer = new System.Windows.Forms.Timer(components);
            trayIcon = new NotifyIcon(components);
            trayMenu = new ContextMenuStrip(components);

            SuspendLayout();

            monitorTimer.Interval = 1000;

            AutoScaleDimensions = new SizeF(7F, 15F);
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(1240, 760);
            MinimumSize = new Size(960, 600);
            Name = "Form1";
            StartPosition = FormStartPosition.CenterScreen;
            Text = "SSDWatch — SSD Write & File Activity Monitor";
            WindowState = FormWindowState.Maximized;

            ResumeLayout(false);
        }

        private System.Windows.Forms.Timer monitorTimer = null!;
        private NotifyIcon trayIcon = null!;
        private ContextMenuStrip trayMenu = null!;
    }
}
