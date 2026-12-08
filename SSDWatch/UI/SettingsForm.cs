using SSDWatch.Detection;
using SSDWatch.Models;
using SSDWatch.Storage;

namespace SSDWatch.UI
{
    public sealed class SettingsForm : Form
    {
        private readonly AppSettings _settings;
        private readonly ThemePalette _palette;

        private CheckBox _chkDarkMode = null!;
        private CheckBox _chkMinToTray = null!;
        private CheckBox _chkStartMin = null!;
        private CheckBox _chkShowHint = null!;
        private ComboBox _cmbMode = null!;

        private CheckBox _chkAlertsEnabled = null!;
        private CheckBox _chkTrayBalloons = null!;
        private CheckBox _chkSuppressInstallers = null!;
        private NumericUpDown _numCooldown = null!;
        private NumericUpDown _numSustainedSec = null!;

        private CheckBox _chkSustainedRate = null!;
        private NumericUpDown _numSustainedWarn = null!;
        private NumericUpDown _numSustainedCrit = null!;

        private CheckBox _chkBurst1M = null!;
        private NumericUpDown _numBurstWarn = null!;
        private NumericUpDown _numBurstCrit = null!;

        private CheckBox _chkHighIops = null!;
        private NumericUpDown _numIopsWarn = null!;

        private CheckBox _chkSingleFile = null!;
        private NumericUpDown _numSingleFileMB = null!;

        private CheckBox _chkSpike = null!;
        private NumericUpDown _numSpikeMult = null!;
        private NumericUpDown _numSpikeMinMBps = null!;

        private CheckBox _chkTotalRate = null!;
        private NumericUpDown _numTotalRateMBps = null!;

        private ListBox _lstMuted = null!;
        private TextBox _txtMuteProc = null!;

        public SettingsForm(AppSettings current, ThemePalette? palette = null)
        {
            _settings = CloneSettings(current);
            _palette = palette ?? (current.DarkMode ? ThemePalette.Dark : ThemePalette.Light);
            BuildUi();
            LoadValues();
            ApplyThemeToControlTree(this, _palette);
        }

        public AppSettings ResultSettings => _settings;

        private void BuildUi()
        {
            Text = "SSDWatch Settings";
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(560, 520);
            Font = new Font("Segoe UI", 9f);

            var tabs = new TabControl
            {
                Dock = DockStyle.Fill,
                Padding = new Point(10, 6)
            };

            // Tab 1: General & Background
            var tabGeneral = new TabPage("General & Background") { Padding = new Padding(14) };
            var genPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                AutoSize = true
            };
            genPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
            genPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));

            _chkDarkMode = new CheckBox { Text = "Enable Dark Mode theme", AutoSize = true };
            _chkMinToTray = new CheckBox { Text = "Minimize to system tray when closing (X)", AutoSize = true };
            _chkStartMin = new CheckBox { Text = "Start minimized in background tray", AutoSize = true };
            _chkShowHint = new CheckBox { Text = "Show notification when minimized to tray", AutoSize = true };

            var lblMode = new Label { Text = "Write Tracking Mode:", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 0, 0) };
            _cmbMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260, DropDownWidth = 320 };
            _cmbMode.Items.Add("Physical SSD Writes (PID 4 Cache Fixed)");
            _cmbMode.Items.Add("File API Writes (Immediate)");

            var lblModeHelp = new Label
            {
                Text = "Physical SSD mode tracks actual bytes written to disk and attributes Windows Cache Manager (PID 4) flushes back to the originating app.",
                AutoSize = false,
                Height = 46,
                Dock = DockStyle.Top,
                ForeColor = Color.FromArgb(100, 116, 139)
            };

            genPanel.Controls.Add(_chkDarkMode, 0, 0);
            genPanel.SetColumnSpan(_chkDarkMode, 2);
            genPanel.Controls.Add(_chkMinToTray, 0, 1);
            genPanel.SetColumnSpan(_chkMinToTray, 2);
            genPanel.Controls.Add(_chkStartMin, 0, 2);
            genPanel.SetColumnSpan(_chkStartMin, 2);
            genPanel.Controls.Add(_chkShowHint, 0, 3);
            genPanel.SetColumnSpan(_chkShowHint, 2);
            genPanel.Controls.Add(lblMode, 0, 4);
            genPanel.Controls.Add(_cmbMode, 1, 4);
            genPanel.Controls.Add(lblModeHelp, 0, 5);
            genPanel.SetColumnSpan(lblModeHelp, 2);
            tabGeneral.Controls.Add(genPanel);

            // Tab 2: Abnormal Write Alerts
            var tabAlerts = new TabPage("Abnormal Write Alerts") { Padding = new Padding(12), AutoScroll = true };
            var alertLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 3
            };
            alertLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            alertLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
            alertLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));

            _chkAlertsEnabled = new CheckBox { Text = "Enable abnormal write activity detection", AutoSize = true, Font = new Font(Font, FontStyle.Bold) };
            _chkTrayBalloons = new CheckBox { Text = "Show Windows tray balloon notifications on alerts", AutoSize = true };
            _chkSuppressInstallers = new CheckBox { Text = "Ignore warning-level bursts from installers / setup processes", AutoSize = true };

            alertLayout.Controls.Add(_chkAlertsEnabled, 0, 0);
            alertLayout.SetColumnSpan(_chkAlertsEnabled, 3);
            alertLayout.Controls.Add(_chkTrayBalloons, 0, 1);
            alertLayout.SetColumnSpan(_chkTrayBalloons, 3);
            alertLayout.Controls.Add(_chkSuppressInstallers, 0, 2);
            alertLayout.SetColumnSpan(_chkSuppressInstallers, 3);

            int row = 3;
            _numCooldown = AddNumericRow(alertLayout, row++, "Alert cooldown per process (sec):", 10, 3600, 1);
            _numSustainedSec = AddNumericRow(alertLayout, row++, "Sustained duration before alerting (sec):", 2, 120, 1);

            alertLayout.Controls.Add(new Label { Text = "Rule", Font = new Font(Font, FontStyle.Bold), AutoSize = true, Padding = new Padding(0, 10, 0, 4) }, 0, row);
            alertLayout.Controls.Add(new Label { Text = "Warning", Font = new Font(Font, FontStyle.Bold), AutoSize = true, Padding = new Padding(0, 10, 0, 4) }, 1, row);
            alertLayout.Controls.Add(new Label { Text = "Critical", Font = new Font(Font, FontStyle.Bold), AutoSize = true, Padding = new Padding(0, 10, 0, 4) }, 2, row);
            row++;

            (_chkSustainedRate, _numSustainedWarn, _numSustainedCrit) = AddRuleTwoCol(alertLayout, row++, "Sustained Process Rate (MB/s)", 1, 2000);
            (_chkBurst1M, _numBurstWarn, _numBurstCrit) = AddRuleTwoCol(alertLayout, row++, "1-Min Process Volume (MB)", 10, 100000);
            (_chkHighIops, _numIopsWarn, _) = AddRuleOneCol(alertLayout, row++, "High Small-Write IOPS (ops/s)", 50, 50000);
            (_chkSingleFile, _numSingleFileMB, _) = AddRuleOneCol(alertLayout, row++, "Single File 1-Min Hammer (MB)", 10, 100000);
            (_chkSpike, _numSpikeMult, _numSpikeMinMBps) = AddRuleTwoCol(alertLayout, row++, "Baseline Spike (x mult | min MB/s)", 2, 100, 1, 500);
            (_chkTotalRate, _numTotalRateMBps, _) = AddRuleOneCol(alertLayout, row++, "Total SSD Write Rate (MB/s)", 10, 5000);

            tabAlerts.Controls.Add(alertLayout);

            // Tab 3: Muted Processes
            var tabMuted = new TabPage("Muted Processes") { Padding = new Padding(12) };
            var lblMuteInfo = new Label
            {
                Text = "Processes in this list are still monitored in the dashboard, but will not trigger abnormal write alerts.",
                Dock = DockStyle.Top,
                Height = 36,
                ForeColor = Color.FromArgb(100, 116, 139)
            };
            _lstMuted = new ListBox { Dock = DockStyle.Fill };
            var muteInputPanel = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 38, FlowDirection = FlowDirection.LeftToRight };
            _txtMuteProc = new TextBox { Width = 240, PlaceholderText = "Process name (without .exe)" };
            var btnAddMute = new Button { Text = "Add", Width = 80 };
            var btnRemMute = new Button { Text = "Remove Selected", Width = 120 };
            btnAddMute.Click += (_, _) =>
            {
                string val = _txtMuteProc.Text.Trim();
                if (val.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    val = val[..^4];
                if (!string.IsNullOrWhiteSpace(val) &&
                    !_lstMuted.Items.Cast<string>().Any(s => s.Equals(val, StringComparison.OrdinalIgnoreCase)))
                {
                    _lstMuted.Items.Add(val);
                    _txtMuteProc.Clear();
                }
            };
            btnRemMute.Click += (_, _) =>
            {
                if (_lstMuted.SelectedIndex >= 0)
                    _lstMuted.Items.RemoveAt(_lstMuted.SelectedIndex);
            };
            muteInputPanel.Controls.Add(_txtMuteProc);
            muteInputPanel.Controls.Add(btnAddMute);
            muteInputPanel.Controls.Add(btnRemMute);

            tabMuted.Controls.Add(_lstMuted);
            tabMuted.Controls.Add(muteInputPanel);
            tabMuted.Controls.Add(lblMuteInfo);

            tabs.TabPages.Add(tabGeneral);
            tabs.TabPages.Add(tabAlerts);
            tabs.TabPages.Add(tabMuted);

            var bottomPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 46,
                FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(10, 8, 10, 8)
            };
            var btnCancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 90, Height = 28 };
            var btnSave = new Button { Text = "Save", DialogResult = DialogResult.OK, Width = 90, Height = 28 };
            btnSave.Click += (_, _) => SaveValues();

            bottomPanel.Controls.Add(btnCancel);
            bottomPanel.Controls.Add(btnSave);

            Controls.Add(tabs);
            Controls.Add(bottomPanel);
            AcceptButton = btnSave;
            CancelButton = btnCancel;
        }

        private static NumericUpDown AddNumericRow(TableLayoutPanel panel, int row, string label, decimal min, decimal max, decimal inc)
        {
            panel.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 0, 0) }, 0, row);
            var num = new NumericUpDown { Minimum = min, Maximum = max, Increment = inc, Width = 90 };
            panel.Controls.Add(num, 1, row);
            return num;
        }

        private static (CheckBox, NumericUpDown, NumericUpDown) AddRuleTwoCol(
            TableLayoutPanel panel,
            int row,
            string label,
            decimal min1,
            decimal max1,
            decimal? min2 = null,
            decimal? max2 = null)
        {
            var chk = new CheckBox { Text = label, AutoSize = true, Anchor = AnchorStyles.Left };
            var n1 = new NumericUpDown { Minimum = min1, Maximum = max1, Width = 90, DecimalPlaces = 0 };
            var n2 = new NumericUpDown { Minimum = min2 ?? min1, Maximum = max2 ?? max1, Width = 90, DecimalPlaces = 0 };
            panel.Controls.Add(chk, 0, row);
            panel.Controls.Add(n1, 1, row);
            panel.Controls.Add(n2, 2, row);
            return (chk, n1, n2);
        }

        private static (CheckBox, NumericUpDown, NumericUpDown?) AddRuleOneCol(
            TableLayoutPanel panel,
            int row,
            string label,
            decimal min,
            decimal max)
        {
            var chk = new CheckBox { Text = label, AutoSize = true, Anchor = AnchorStyles.Left };
            var n1 = new NumericUpDown { Minimum = min, Maximum = max, Width = 90, DecimalPlaces = 0 };
            panel.Controls.Add(chk, 0, row);
            panel.Controls.Add(n1, 1, row);
            return (chk, n1, null);
        }

        private void LoadValues()
        {
            _chkDarkMode.Checked = _settings.DarkMode;
            _chkMinToTray.Checked = _settings.MinimizeToTrayOnClose;
            _chkStartMin.Checked = _settings.StartMinimizedToTray;
            _chkShowHint.Checked = _settings.ShowBackgroundHintOnMinimize;
            _cmbMode.SelectedIndex = _settings.TrackingMode == WriteTrackingMode.PhysicalDiskWrites ? 0 : 1;

            var a = _settings.Alerts;
            _chkAlertsEnabled.Checked = a.AlertsEnabled;
            _chkTrayBalloons.Checked = a.ShowTrayNotifications;
            _chkSuppressInstallers.Checked = a.SuppressInstallerBurstWarnings;
            _numCooldown.Value = Math.Clamp(a.CooldownSeconds, 10, 3600);
            _numSustainedSec.Value = Math.Clamp(a.SustainedSecondsRequired, 2, 120);

            _chkSustainedRate.Checked = a.EnableSustainedRateRule;
            _numSustainedWarn.Value = Math.Clamp((decimal)a.SustainedRateWarningMBps, 1, 2000);
            _numSustainedCrit.Value = Math.Clamp((decimal)a.SustainedRateCriticalMBps, 1, 2000);

            _chkBurst1M.Checked = a.EnableBurst1MinRule;
            _numBurstWarn.Value = Math.Clamp((decimal)a.Burst1MinWarningMB, 10, 100000);
            _numBurstCrit.Value = Math.Clamp((decimal)a.Burst1MinCriticalMB, 10, 100000);

            _chkHighIops.Checked = a.EnableHighIopsRule;
            _numIopsWarn.Value = Math.Clamp((decimal)a.HighIopsWarningPerSec, 50, 50000);

            _chkSingleFile.Checked = a.EnableSingleFileHammerRule;
            _numSingleFileMB.Value = Math.Clamp((decimal)a.SingleFile1MinWarningMB, 10, 100000);

            _chkSpike.Checked = a.EnableSpikeDetectionRule;
            _numSpikeMult.Value = Math.Clamp((decimal)a.SpikeMultiplier, 2, 100);
            _numSpikeMinMBps.Value = Math.Clamp((decimal)a.SpikeMinimumMBps, 1, 500);

            _chkTotalRate.Checked = a.EnableTotalSsdRateRule;
            _numTotalRateMBps.Value = Math.Clamp((decimal)a.TotalSsdRateWarningMBps, 10, 5000);

            _lstMuted.Items.Clear();
            foreach (var proc in a.MutedProcesses)
                _lstMuted.Items.Add(proc);
        }

        private void SaveValues()
        {
            _settings.DarkMode = _chkDarkMode.Checked;
            _settings.MinimizeToTrayOnClose = _chkMinToTray.Checked;
            _settings.StartMinimizedToTray = _chkStartMin.Checked;
            _settings.ShowBackgroundHintOnMinimize = _chkShowHint.Checked;
            _settings.TrackingMode = _cmbMode.SelectedIndex == 0
                ? WriteTrackingMode.PhysicalDiskWrites
                : WriteTrackingMode.FileApiWrites;

            var a = _settings.Alerts;
            a.AlertsEnabled = _chkAlertsEnabled.Checked;
            a.ShowTrayNotifications = _chkTrayBalloons.Checked;
            a.SuppressInstallerBurstWarnings = _chkSuppressInstallers.Checked;
            a.CooldownSeconds = (int)_numCooldown.Value;
            a.SustainedSecondsRequired = (int)_numSustainedSec.Value;

            a.EnableSustainedRateRule = _chkSustainedRate.Checked;
            a.SustainedRateWarningMBps = (double)_numSustainedWarn.Value;
            a.SustainedRateCriticalMBps = Math.Max(a.SustainedRateWarningMBps, (double)_numSustainedCrit.Value);

            a.EnableBurst1MinRule = _chkBurst1M.Checked;
            a.Burst1MinWarningMB = (double)_numBurstWarn.Value;
            a.Burst1MinCriticalMB = Math.Max(a.Burst1MinWarningMB, (double)_numBurstCrit.Value);

            a.EnableHighIopsRule = _chkHighIops.Checked;
            a.HighIopsWarningPerSec = (double)_numIopsWarn.Value;

            a.EnableSingleFileHammerRule = _chkSingleFile.Checked;
            a.SingleFile1MinWarningMB = (double)_numSingleFileMB.Value;

            a.EnableSpikeDetectionRule = _chkSpike.Checked;
            a.SpikeMultiplier = (double)_numSpikeMult.Value;
            a.SpikeMinimumMBps = (double)_numSpikeMinMBps.Value;

            a.EnableTotalSsdRateRule = _chkTotalRate.Checked;
            a.TotalSsdRateWarningMBps = (double)_numTotalRateMBps.Value;

            a.MutedProcesses = _lstMuted.Items.Cast<string>().ToList();
        }

        private static AppSettings CloneSettings(AppSettings s)
        {
            return new AppSettings
            {
                SettingsVersion = s.SettingsVersion,
                DarkMode = s.DarkMode,
                MinimizeToTrayOnClose = s.MinimizeToTrayOnClose,
                StartMinimizedToTray = s.StartMinimizedToTray,
                ShowBackgroundHintOnMinimize = s.ShowBackgroundHintOnMinimize,
                SelectedTimeframe = s.SelectedTimeframe,
                TrackingMode = s.TrackingMode,
                DriveFilterMode = s.DriveFilterMode,
                SpecificDiskNumber = s.SpecificDiskNumber,
                HideIdleProcesses = s.HideIdleProcesses,
                Alerts = new AlertSettings
                {
                    AlertsEnabled = s.Alerts.AlertsEnabled,
                    ShowTrayNotifications = s.Alerts.ShowTrayNotifications,
                    SuppressInstallerBurstWarnings = s.Alerts.SuppressInstallerBurstWarnings,
                    CooldownSeconds = s.Alerts.CooldownSeconds,
                    SustainedSecondsRequired = s.Alerts.SustainedSecondsRequired,
                    EnableSustainedRateRule = s.Alerts.EnableSustainedRateRule,
                    SustainedRateWarningMBps = s.Alerts.SustainedRateWarningMBps,
                    SustainedRateCriticalMBps = s.Alerts.SustainedRateCriticalMBps,
                    EnableBurst1MinRule = s.Alerts.EnableBurst1MinRule,
                    Burst1MinWarningMB = s.Alerts.Burst1MinWarningMB,
                    Burst1MinCriticalMB = s.Alerts.Burst1MinCriticalMB,
                    EnableHighIopsRule = s.Alerts.EnableHighIopsRule,
                    HighIopsWarningPerSec = s.Alerts.HighIopsWarningPerSec,
                    EnableSingleFileHammerRule = s.Alerts.EnableSingleFileHammerRule,
                    SingleFile1MinWarningMB = s.Alerts.SingleFile1MinWarningMB,
                    EnableSpikeDetectionRule = s.Alerts.EnableSpikeDetectionRule,
                    SpikeMultiplier = s.Alerts.SpikeMultiplier,
                    SpikeMinimumMBps = s.Alerts.SpikeMinimumMBps,
                    EnableTotalSsdRateRule = s.Alerts.EnableTotalSsdRateRule,
                    TotalSsdRateWarningMBps = s.Alerts.TotalSsdRateWarningMBps,
                    MutedProcesses = new List<string>(s.Alerts.MutedProcesses)
                }
            };
        }

        private static void ApplyThemeToControlTree(Control root, ThemePalette p)
        {
            if (root is Form or TabPage)
                root.BackColor = p.WindowBg;
            else if (root is TextBox or ListBox or ComboBox or NumericUpDown)
                root.BackColor = p.InputBg;
            else if (root is Button)
            {
                root.BackColor = p.ButtonBg;
                if (root is Button b)
                {
                    b.FlatStyle = FlatStyle.Flat;
                    b.FlatAppearance.BorderColor = p.Border;
                }
            }
            else if (root is Panel)
                root.BackColor = p.SurfaceBg;

            root.ForeColor = p.TextPrimary;

            foreach (Control child in root.Controls)
                ApplyThemeToControlTree(child, p);
        }
    }
}
