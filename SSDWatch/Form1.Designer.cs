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
            // 
            // monitorTimer
            // 
            monitorTimer.Interval = 1000;
            // 
            // trayMenu
            // 
            trayMenu.Name = "trayMenu";
            trayMenu.Size = new Size(61, 4);
            // 
            // Form1
            // 
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1600, 1000);
            MinimumSize = new Size(1100, 760);
            Name = "Form1";
            StartPosition = FormStartPosition.CenterScreen;
            Text = "SSDWatch — SSD Write & File Activity Monitor";
            ResumeLayout(false);
        }

        private System.Windows.Forms.Timer monitorTimer = null!;
        private NotifyIcon trayIcon = null!;
        private ContextMenuStrip trayMenu = null!;
    }
}
