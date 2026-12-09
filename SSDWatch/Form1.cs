using SSDWatch.Advisories;
using SSDWatch.Detection;
using SSDWatch.Models;
using SSDWatch.Monitoring;
using SSDWatch.Storage;
using SSDWatch.UI;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace SSDWatch
{
    public partial class Form1 : Form
    {
        private enum SortDirection { Ascending, Descending }

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private readonly EventWaitHandle? _activateEvent;
        private RegisteredWaitHandle? _activateWaitHandle;

        private readonly DevicePathMapper _pathMapper = new();
        private readonly DriveInventory _driveInventory = new();
        private readonly WriteAggregator _aggregator;
        private readonly SettingsStore _settingsStore = new();
        private readonly DailyWriteTracker _dailyTracker = new();
        private readonly AbnormalWriteDetector _detector;
        private readonly AdvisoryEngine _advisoryEngine = new();
        private AppSettings _settings;
        private ThemePalette _theme = ThemePalette.Light;

        private EtwMonitor? _etwMonitor;
        private CancellationTokenSource? _etwCts;
        private Task? _etwReaderTask;

        private bool _isStopping;
        private bool _allowClose;
        private bool _isPaused;
        private bool _shownMinimizeHint;
        private bool _startHiddenHandled;

        // Selection & sorting state
        private (int ProcessId, long StartTicks)? _selectedProcessKey;
        private string _processSortColumn = "WindowBytes";
        private SortDirection _processSortDir = SortDirection.Descending;
        private string _procFilesSortColumn = "WindowBytes";
        private SortDirection _procFilesSortDir = SortDirection.Descending;
        private string _allFilesSortColumn = "WindowBytes";
        private SortDirection _allFilesSortDir = SortDirection.Descending;

        // UI controls
        private Panel _toolbarPanel = null!;
        private Panel _toolbarBorder = null!;
        private TableLayoutPanel _summaryHost = null!;
        private Panel _tabsWrapper = null!;
        private SplitContainer _dashboardSplit = null!;
        private SplitContainer _headerSplit = null!;
        private StatusStrip _statusStrip = null!;
        private readonly List<Panel> _kpiCards = new();
        private readonly List<Panel> _subHeaderPanels = new();
        private readonly List<Panel> _actionBars = new();
        private readonly List<Label> _toolbarLabels = new();
        private readonly List<Button> _toolbarButtons = new();
        private readonly List<SplitContainer> _splitters = new();
        private readonly ToolTip _tips = new() { InitialDelay = 400, ReshowDelay = 200, AutoPopDelay = 8000 };
        private FlowLayoutPanel _toolbarRow1 = null!;
        private FlowLayoutPanel _toolbarRow2 = null!;

        private ComboBox _cmbTimeframe = null!;
        private ComboBox _cmbDrives = null!;
        private ComboBox _cmbMode = null!;
        private TextBox _txtSearch = null!;
        private Button _btnClearSearch = null!;
        private CheckBox _chkHideIdle = null!;
        private Button _btnPause = null!;
        private Button _btnReset = null!;
        private Button _btnExport = null!;
        private Button _btnTheme = null!;
        private Button _btnScanIssues = null!;
        private Button _btnSettings = null!;

        private Label _lblRateVal = null!;
        private Label _lblRateSub = null!;
        private Label _lblWindowVal = null!;
        private Label _lblWindowSub = null!;
        private Label _lblTodayVal = null!;
        private Label _lblTodaySub = null!;
        private Label _lblTopWriterVal = null!;
        private Label _lblTopWriterSub = null!;
        private Label _lblAlertsVal = null!;
        private Label _lblAlertsSub = null!;
        private Panel _cardAlerts = null!;
        private WriteRateChartControl _rateChart = null!;

        private TabControl _mainTabs = null!;
        private TabPage _tabProcesses = null!;
        private TabPage _tabTopFiles = null!;
        private TabPage _tabAlerts = null!;
        private TabPage _tabAdvisories = null!;
        private TabPage _tabDrives = null!;

        private BufferedDataGridView _dgvProcesses = null!;
        private BufferedDataGridView _dgvProcessFiles = null!;
        private Label _lblSelectedProcHeader = null!;
        private BufferedDataGridView _dgvAllFiles = null!;
        private BufferedDataGridView _dgvAlerts = null!;
        private BufferedDataGridView _dgvAdvisories = null!;
        private CheckBox _chkShowAllAdvisories = null!;
        private Button _btnApplyAdvisoryFix = null!;
        private TextBox _txtAdvisoryDetails = null!;
        private BufferedDataGridView _dgvDrives = null!;
        private BufferedDataGridView _dgvDailyHistory = null!;
        private Label _lblDailySummary = null!;

        private ToolStripStatusLabel _statusEtw = null!;
        private ToolStripStatusLabel _statusCounts = null!;
        private ToolStripStatusLabel _statusLost = null!;
        private ToolStripStatusLabel _statusBgMode = null!;

        private ToolStripMenuItem _trayTogglePauseItem = null!;
        private Icon? _currentTrayIcon;
        private Icon? _currentWindowIcon;
        private TrayBadgeState _currentBadgeState = (TrayBadgeState)(-1);

        private readonly Dictionary<string, Bitmap> _processIconCache = new(StringComparer.OrdinalIgnoreCase);
        private Bitmap? _defaultProcessIcon;
        private double _sessionPeakBps;
        private DateTime _lastAlertBannerUtc = DateTime.MinValue;
        private AlertSeverity _highestRecentAlertSeverity = AlertSeverity.Info;
        private IReadOnlyList<AdvisoryEvaluationResult> _advisoryResults = Array.Empty<AdvisoryEvaluationResult>();

        private sealed record DriveComboItem(string Label, DriveFilter Filter)
        {
            public override string ToString() => Label;
        }

        private sealed record TimeframeComboItem(TimeframeOption Option)
        {
            public override string ToString() => Option.ToDisplayName();
        }

        public Form1() : this(null) { }

        public Form1(EventWaitHandle? activateEvent)
        {
            _activateEvent = activateEvent;
            _settings = _settingsStore.Load();
            _aggregator = new WriteAggregator(_driveInventory);
            _detector = new AbnormalWriteDetector(_settings.Alerts);

            InitializeComponent();
            BuildDashboardLayout();
            SetupTrayIcon();
            ApplySettingsToControls();
            ApplyTheme(_settings.DarkMode ? ThemePalette.Dark : ThemePalette.Light);
            UpdateIcons(TrayBadgeState.Normal);

            monitorTimer.Interval = 1000;
            monitorTimer.Tick += MonitorTimer_Tick;

            if (_activateEvent != null)
            {
                _activateWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                    _activateEvent,
                    (_, _) =>
                    {
                        if (!IsDisposed)
                        {
                            try { BeginInvoke(RestoreFromBackground); } catch { }
                        }
                    },
                    null,
                    -1,
                    false);
            }
        }

        private void BuildDashboardLayout()
        {
            Font = new Font("Segoe UI", 9f);

            // 1. Spacious Two-Row Top Toolbar
            _toolbarPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(10, 6, 10, 6)
            };
            _toolbarBorder = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 1
            };

            var row1 = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Padding = new Padding(0, 2, 0, 0)
            };

            row1.Controls.Add(MakeToolbarLabel("Timeframe:"));
            _cmbTimeframe = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 96, Margin = new Padding(4, 2, 14, 0) };
            foreach (TimeframeOption tf in Enum.GetValues<TimeframeOption>())
                _cmbTimeframe.Items.Add(new TimeframeComboItem(tf));
            _cmbTimeframe.SelectedIndexChanged += (_, _) =>
            {
                if (_cmbTimeframe.SelectedItem is TimeframeComboItem item)
                {
                    _settings.SelectedTimeframe = item.Option;
                    _settingsStore.Save(_settings);
                    RefreshDashboard();
                }
            };
            row1.Controls.Add(_cmbTimeframe);

            row1.Controls.Add(MakeToolbarLabel("Drives:"));
            _cmbDrives = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 225, Margin = new Padding(4, 2, 14, 0) };
            PopulateDriveFilterCombo();
            _cmbDrives.SelectedIndexChanged += (_, _) =>
            {
                if (_cmbDrives.SelectedItem is DriveComboItem item)
                {
                    _settings.DriveFilterMode = item.Filter.Mode;
                    _settings.SpecificDiskNumber = item.Filter.DiskNumber;
                    _settingsStore.Save(_settings);
                    RefreshDashboard();
                }
            };
            row1.Controls.Add(_cmbDrives);

            row1.Controls.Add(MakeToolbarLabel("Mode:"));
            _cmbMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 215, Margin = new Padding(4, 2, 14, 0) };
            _cmbMode.Items.Add("Physical SSD (PID 4 Fixed)");
            _cmbMode.Items.Add("File API Writes");
            _cmbMode.SelectedIndexChanged += (_, _) =>
            {
                var mode = _cmbMode.SelectedIndex == 0
                    ? WriteTrackingMode.PhysicalDiskWrites
                    : WriteTrackingMode.FileApiWrites;
                _settings.TrackingMode = mode;
                if (_etwMonitor != null)
                    _etwMonitor.TrackingMode = mode;
                _settingsStore.Save(_settings);
            };
            row1.Controls.Add(_cmbMode);

            row1.Controls.Add(MakeToolbarLabel("Search:"));
            _txtSearch = new TextBox
            {
                Width = 220,
                PlaceholderText = "Filter process or file path...",
                Margin = new Padding(4, 2, 4, 0)
            };
            _txtSearch.TextChanged += (_, _) => RefreshDashboard();
            row1.Controls.Add(_txtSearch);

            _btnClearSearch = new Button
            {
                Text = "✕",
                Width = 28,
                Height = 27,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Margin = new Padding(0, 1, 14, 0)
            };
            _btnClearSearch.Click += (_, _) => _txtSearch.Clear();
            _toolbarButtons.Add(_btnClearSearch);
            row1.Controls.Add(_btnClearSearch);

            _chkHideIdle = new CheckBox
            {
                Text = "Hide idle",
                AutoSize = true,
                Margin = new Padding(0, 5, 6, 0)
            };
            _chkHideIdle.CheckedChanged += (_, _) =>
            {
                _settings.HideIdleProcesses = _chkHideIdle.Checked;
                _settingsStore.Save(_settings);
                RefreshDashboard();
            };
            row1.Controls.Add(_chkHideIdle);

            var row2 = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Padding = new Padding(0, 3, 0, 0)
            };

            _btnPause = MakeToolbarButton("Pause", 82);
            _btnPause.Click += (_, _) => TogglePause();
            row2.Controls.Add(_btnPause);

            _btnReset = MakeToolbarButton("Reset Stats", 92);
            _btnReset.Click += (_, _) => ResetStats();
            row2.Controls.Add(_btnReset);

            _btnExport = MakeToolbarButton("Export CSV", 96);
            _btnExport.Click += (_, _) => ExportCsvReport();
            row2.Controls.Add(_btnExport);

            _btnTheme = MakeToolbarButton("Dark Mode", 100);
            _btnTheme.Click += (_, _) => ToggleDarkMode();
            row2.Controls.Add(_btnTheme);

            _btnScanIssues = MakeToolbarButton("Scan Known SSD Issues", 168);
            _btnScanIssues.Click += async (_, _) =>
            {
                _mainTabs.SelectedTab = _tabAdvisories;
                await RunAdvisoryScanAsync();
            };
            row2.Controls.Add(_btnScanIssues);

            _btnSettings = MakeToolbarButton("Settings...", 92);
            _btnSettings.Click += (_, _) => OpenSettingsDialog();
            row2.Controls.Add(_btnSettings);

            _toolbarRow1 = row1;
            _toolbarRow2 = row2;
            row1.SizeChanged += (_, _) => EnsureToolbarFits();
            row2.SizeChanged += (_, _) => EnsureToolbarFits();

            _tips.SetToolTip(_cmbTimeframe, "How far back the written-bytes totals look.");
            _tips.SetToolTip(_cmbDrives, "Which drives to include in the statistics.");
            _tips.SetToolTip(_cmbMode, "Physical SSD: real bytes hitting the disk (cache flushes attributed to the app).\nFile API: writes as the app issues them.");
            _tips.SetToolTip(_txtSearch, "Filter by process name or file path (Ctrl+F to focus, Esc to clear).");
            _tips.SetToolTip(_btnClearSearch, "Clear the filter (Esc)");
            _tips.SetToolTip(_chkHideIdle, "Hide processes that haven't written anything recently.");
            _tips.SetToolTip(_btnPause, "Pause or resume monitoring.");
            _tips.SetToolTip(_btnReset, "Reset the session statistics.");
            _tips.SetToolTip(_btnExport, "Export the current tables to a CSV report.");
            _tips.SetToolTip(_btnTheme, "Switch between light and dark theme.");
            _tips.SetToolTip(_btnScanIssues, "Check this PC for software known to cause excessive SSD writes.");
            _tips.SetToolTip(_btnSettings, "Alert rules, tray behaviour and tracking mode.");

            _toolbarPanel.Controls.Add(row2);
            _toolbarPanel.Controls.Add(row1);
            _toolbarPanel.Controls.Add(_toolbarBorder);

            // 2. KPI Summary Cards + Live Chart Strip
            _summaryHost = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(10, 8, 10, 6),
                ColumnCount = 6,
                RowCount = 1
            };
            _summaryHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 11.5f));
            _summaryHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 11.5f));
            _summaryHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 12.5f));
            _summaryHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 12.5f));
            _summaryHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 10.0f));
            _summaryHost.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42.0f));

            var cardRate = CreateKpiCard("LIVE WRITE RATE", "0 B/s", "Peak: 0 B/s", out _lblRateVal, out _lblRateSub);
            var cardWindow = CreateKpiCard("WRITTEN (1 MIN)", "0 B", "0% via Win Cache", out _lblWindowVal, out _lblWindowSub);
            var cardToday = CreateKpiCard("TODAY / SESSION", "0 B", "Session: 0 B", out _lblTodayVal, out _lblTodaySub);
            var cardTop = CreateKpiCard("TOP WRITER", "—", "0% of writes", out _lblTopWriterVal, out _lblTopWriterSub);
            _cardAlerts = CreateKpiCard("ABNORMAL ALERTS", "0", "Monitoring active", out _lblAlertsVal, out _lblAlertsSub);
            _cardAlerts.Cursor = Cursors.Hand;
            void GoToAlerts(object? s, EventArgs e) => _mainTabs.SelectedTab = _tabAlerts;
            _cardAlerts.Click += GoToAlerts;
            _lblAlertsVal.Click += GoToAlerts;
            _lblAlertsSub.Click += GoToAlerts;

            _rateChart = new WriteRateChartControl
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(6, 0, 0, 0)
            };

            _summaryHost.Controls.Add(cardRate, 0, 0);
            _summaryHost.Controls.Add(cardWindow, 1, 0);
            _summaryHost.Controls.Add(cardToday, 2, 0);
            _summaryHost.Controls.Add(cardTop, 3, 0);
            _summaryHost.Controls.Add(_cardAlerts, 4, 0);
            _summaryHost.Controls.Add(_rateChart, 5, 0);

            // 3. Main TabControl (Owner-drawn so dark mode styles tab headers cleanly)
            _mainTabs = new TabControl
            {
                Dock = DockStyle.Fill,
                Padding = new Point(12, 6),
                DrawMode = TabDrawMode.OwnerDrawFixed,
                SizeMode = TabSizeMode.Normal,
                ItemSize = new Size(150, 30)
            };
            _mainTabs.DrawItem += MainTabs_DrawItem;

            BuildProcessesAndFilesTab();
            BuildTopFilesTab();
            BuildAlertsTab();
            BuildAdvisoriesTab();
            BuildDrivesTab();

            _mainTabs.TabPages.Add(_tabProcesses);
            _mainTabs.TabPages.Add(_tabTopFiles);
            _mainTabs.TabPages.Add(_tabAlerts);
            _mainTabs.TabPages.Add(_tabAdvisories);
            _mainTabs.TabPages.Add(_tabDrives);

            // 4. Bottom StatusStrip
            _statusStrip = new StatusStrip
            {
                SizingGrip = true
            };
            _statusEtw = new ToolStripStatusLabel("ETW: Starting...") { Spring = false };
            _statusCounts = new ToolStripStatusLabel("Processes: 0 | Files: 0") { Spring = false };
            _statusLost = new ToolStripStatusLabel("Lost events: 0") { Spring = false };
            _statusBgMode = new ToolStripStatusLabel("Background tray: Enabled (Close minimizes to tray)") { Spring = true, TextAlign = ContentAlignment.MiddleRight };

            var statusVersion = new ToolStripStatusLabel($"v{GetAppVersion()}");
            _statusStrip.Items.AddRange(new ToolStripItem[]
            {
                _statusEtw,
                new ToolStripSeparator(),
                _statusCounts,
                new ToolStripSeparator(),
                _statusLost,
                _statusBgMode,
                new ToolStripSeparator(),
                statusVersion
            });

            _tabsWrapper = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(10, 0, 10, 6)
            };
            _tabsWrapper.Controls.Add(_mainTabs);

            _headerSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Size = new Size(1400, 420),
                Orientation = Orientation.Horizontal,
                SplitterWidth = SplitterThickness,
                SplitterDistance = 150,
                Panel1MinSize = 96,
                Panel2MinSize = 140
            };
            StyleSplitter(_headerSplit, 150);
            _headerSplit.Panel1.Controls.Add(_toolbarPanel);
            _headerSplit.Panel2.Controls.Add(_summaryHost);

            _dashboardSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Size = new Size(1400, 1000),
                Orientation = Orientation.Horizontal,
                SplitterWidth = SplitterThickness,
                SplitterDistance = 410,
                Panel1MinSize = 250,
                Panel2MinSize = 250
            };
            StyleSplitter(_dashboardSplit, 410);
            _dashboardSplit.Panel1.Controls.Add(_headerSplit);
            _dashboardSplit.Panel2.Controls.Add(_tabsWrapper);

            Controls.Add(_dashboardSplit);
            Controls.Add(_statusStrip);
        }

        private void BuildProcessesAndFilesTab()
        {
            _tabProcesses = new TabPage("Processes && Files") { Padding = new Padding(4) };

            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Size = new Size(1200, 700),
                Orientation = Orientation.Horizontal,
                SplitterDistance = 380,
                SplitterWidth = SplitterThickness,
                Panel1MinSize = 180,
                Panel2MinSize = 140
            };
            StyleSplitter(split, 380);

            _dgvProcesses = CreateStyledGrid();
            _dgvProcesses.Columns.Add(new DataGridViewImageColumn
            {
                Name = "Icon",
                HeaderText = "",
                ImageLayout = DataGridViewImageCellLayout.Zoom,
                FillWeight = 22,
                MinimumWidth = 28
            });
            AddCol(_dgvProcesses, "Process", "Process", 180);
            AddCol(_dgvProcesses, "PID", "PID", 52);
            AddCol(_dgvProcesses, "WindowBytes", "Written (1m)", 95);
            AddCol(_dgvProcesses, "Rate10s", "Live Rate (10s)", 95);
            AddCol(_dgvProcesses, "WindowOps", "Ops (1m)", 72);
            AddCol(_dgvProcesses, "TotalBytes", "Session Total", 95);
            AddCol(_dgvProcesses, "Share", "% Share", 65);
            AddCol(_dgvProcesses, "ViaCache", "Via Win Cache", 110);
            AddCol(_dgvProcesses, "Files", "Files", 48);

            _dgvProcesses.SelectionChanged += DgvProcesses_SelectionChanged;
            _dgvProcesses.ColumnHeaderMouseClick += (_, e) =>
            {
                string col = _dgvProcesses.Columns[e.ColumnIndex].Name;
                if (col == "Icon") return;
                ToggleSort(ref _processSortColumn, ref _processSortDir, col);
                RefreshDashboard();
            };
            _dgvProcesses.ContextMenuStrip = BuildProcessContextMenu();

            var bottomPanel = new Panel { Dock = DockStyle.Fill };
            var headerPanel = new Panel { Dock = DockStyle.Top, Height = 28, Padding = new Padding(8, 5, 8, 0) };
            _subHeaderPanels.Add(headerPanel);
            _lblSelectedProcHeader = new Label
            {
                Text = "Select a process above to inspect the files it wrote to",
                Dock = DockStyle.Fill,
                Font = new Font(Font, FontStyle.Bold)
            };
            headerPanel.Controls.Add(_lblSelectedProcHeader);

            _dgvProcessFiles = CreateStyledGrid();
            AddCol(_dgvProcessFiles, "FilePath", "File Path", 340);
            AddCol(_dgvProcessFiles, "Drive", "Drive", 48);
            AddCol(_dgvProcessFiles, "WindowBytes", "Written (1m)", 90);
            AddCol(_dgvProcessFiles, "Rate", "Avg Rate", 85);
            AddCol(_dgvProcessFiles, "WindowOps", "Ops", 65);
            AddCol(_dgvProcessFiles, "TotalBytes", "Session Total", 90);
            AddCol(_dgvProcessFiles, "ViaCache", "Via Win Cache", 95);
            AddCol(_dgvProcessFiles, "LastWrite", "Last Write", 75);

            _dgvProcessFiles.ColumnHeaderMouseClick += (_, e) =>
            {
                ToggleSort(ref _procFilesSortColumn, ref _procFilesSortDir, _dgvProcessFiles.Columns[e.ColumnIndex].Name);
                RefreshSelectedProcessFiles();
            };
            _dgvProcessFiles.CellDoubleClick += (_, e) => OpenSelectedFileLocation(_dgvProcessFiles, e.RowIndex);
            _dgvProcessFiles.ContextMenuStrip = BuildFileContextMenu(_dgvProcessFiles);

            bottomPanel.Controls.Add(_dgvProcessFiles);
            bottomPanel.Controls.Add(headerPanel);

            split.Panel1.Controls.Add(_dgvProcesses);
            split.Panel2.Controls.Add(bottomPanel);

            _tabProcesses.Controls.Add(split);
        }

        private void BuildTopFilesTab()
        {
            _tabTopFiles = new TabPage("Top Files (All Processes)") { Padding = new Padding(4) };

            _dgvAllFiles = CreateStyledGrid();
            AddCol(_dgvAllFiles, "FilePath", "File Path", 310);
            AddCol(_dgvAllFiles, "Process", "Process", 130);
            AddCol(_dgvAllFiles, "Drive", "Drive", 48);
            AddCol(_dgvAllFiles, "WindowBytes", "Written (1m)", 90);
            AddCol(_dgvAllFiles, "Rate", "Avg Rate", 85);
            AddCol(_dgvAllFiles, "WindowOps", "Ops", 65);
            AddCol(_dgvAllFiles, "TotalBytes", "Session Total", 90);
            AddCol(_dgvAllFiles, "ViaCache", "Via Win Cache", 95);
            AddCol(_dgvAllFiles, "LastWrite", "Last Write", 75);

            _dgvAllFiles.ColumnHeaderMouseClick += (_, e) =>
            {
                ToggleSort(ref _allFilesSortColumn, ref _allFilesSortDir, _dgvAllFiles.Columns[e.ColumnIndex].Name);
                RefreshDashboard();
            };
            _dgvAllFiles.CellDoubleClick += (_, e) => OpenSelectedFileLocation(_dgvAllFiles, e.RowIndex);
            _dgvAllFiles.ContextMenuStrip = BuildFileContextMenu(_dgvAllFiles);

            _tabTopFiles.Controls.Add(_dgvAllFiles);
        }

        private void BuildAlertsTab()
        {
            _tabAlerts = new TabPage("Alerts && Anomalies (0)") { Padding = new Padding(4) };

            var actionBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 38,
                Padding = new Padding(6, 5, 6, 4)
            };
            _actionBars.Add(actionBar);

            var btnClear = MakeToolbarButton("Clear Alerts", 95);
            btnClear.Click += (_, _) =>
            {
                _detector.ClearAlerts();
                _highestRecentAlertSeverity = AlertSeverity.Info;
                RefreshAlertsTab();
            };

            var btnMuteSelected = MakeToolbarButton("Mute Process", 105);
            btnMuteSelected.Click += (_, _) =>
            {
                if (_dgvAlerts.SelectedRows.Count > 0 && _dgvAlerts.SelectedRows[0].Tag is WriteAlert alert)
                    MuteProcess(alert.ProcessName);
            };

            var btnJumpProc = MakeToolbarButton("Inspect Process", 112);
            btnJumpProc.Click += (_, _) =>
            {
                if (_dgvAlerts.SelectedRows.Count > 0 && _dgvAlerts.SelectedRows[0].Tag is WriteAlert alert)
                {
                    _selectedProcessKey = (alert.ProcessId, alert.ProcessStartTimeUtc?.Ticks ?? 0);
                    _mainTabs.SelectedTab = _tabProcesses;
                    RefreshDashboard();
                }
            };

            var btnConfigAlerts = MakeToolbarButton("Configure Rules...", 122);
            btnConfigAlerts.Click += (_, _) => OpenSettingsDialog();

            actionBar.Controls.AddRange(new Control[] { btnClear, btnMuteSelected, btnJumpProc, btnConfigAlerts });

            _dgvAlerts = CreateStyledGrid();
            AddCol(_dgvAlerts, "Time", "Time", 80);
            AddCol(_dgvAlerts, "Severity", "Severity", 70);
            AddCol(_dgvAlerts, "Rule", "Rule", 130);
            AddCol(_dgvAlerts, "Process", "Process", 115);
            AddCol(_dgvAlerts, "PID", "PID", 52);
            AddCol(_dgvAlerts, "Metric", "Rate / Volume", 110);
            AddCol(_dgvAlerts, "File", "Top File", 220);
            AddCol(_dgvAlerts, "Message", "Details", 260);

            _tabAlerts.Controls.Add(_dgvAlerts);
            _tabAlerts.Controls.Add(actionBar);
        }

        private void BuildAdvisoriesTab()
        {
            _tabAdvisories = new TabPage("Software Issues && Fixes") { Padding = new Padding(4) };

            var actionBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 38,
                Padding = new Padding(6, 5, 6, 4)
            };
            _actionBars.Add(actionBar);

            var btnScan = MakeToolbarButton("Scan PC Now", 105);
            btnScan.Click += async (_, _) => await RunAdvisoryScanAsync();

            _btnApplyAdvisoryFix = MakeToolbarButton("Apply Fix for Selected", 155);
            _btnApplyAdvisoryFix.Enabled = false;
            _btnApplyAdvisoryFix.Click += async (_, _) => await ApplySelectedAdvisoryFixAsync();

            var btnCreateTemplate = MakeToolbarButton("Create Sample Rule", 135);
            btnCreateTemplate.Click += (_, _) =>
            {
                string path = _advisoryEngine.EnsureUserSampleTemplate();
                MessageBox.Show(
                    $"Created sample advisory rule template at:\n{path}\n\nCopy or rename it to <your-rule>.json, set \"enabled\": true, and click Scan PC Now.",
                    "SSDWatch Advisory Rules",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                OpenPathInExplorer(path);
            };

            var btnOpenRulesDir = MakeToolbarButton("Open Rules Folder", 130);
            btnOpenRulesDir.Click += (_, _) =>
            {
                Directory.CreateDirectory(_advisoryEngine.UserRulesDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_advisoryEngine.UserRulesDirectory}\"")
                {
                    UseShellExecute = true
                });
            };

            _chkShowAllAdvisories = new CheckBox
            {
                Text = "Show all rules (including OK / disabled)",
                AutoSize = true,
                Checked = true,
                Margin = new Padding(8, 5, 6, 0)
            };
            _chkShowAllAdvisories.CheckedChanged += (_, _) => PopulateAdvisoriesGrid();

            actionBar.Controls.AddRange(new Control[]
            {
                btnScan,
                _btnApplyAdvisoryFix,
                btnCreateTemplate,
                btnOpenRulesDir,
                _chkShowAllAdvisories
            });

            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Size = new Size(1200, 700),
                Orientation = Orientation.Horizontal,
                SplitterDistance = 260,
                SplitterWidth = SplitterThickness
            };
            StyleSplitter(split, 260);

            _dgvAdvisories = CreateStyledGrid();
            AddCol(_dgvAdvisories, "Status", "Status", 85);
            AddCol(_dgvAdvisories, "Name", "Software / Issue", 210);
            AddCol(_dgvAdvisories, "Severity", "Severity", 75);
            AddCol(_dgvAdvisories, "Detected", "Installed Version", 105);
            AddCol(_dgvAdvisories, "Affected", "Affected Range", 120);
            AddCol(_dgvAdvisories, "LiveProc", "Live Activity", 95);
            AddCol(_dgvAdvisories, "Source", "Rule Source", 145);

            _dgvAdvisories.SelectionChanged += (_, _) => UpdateSelectedAdvisoryDetails();

            var detailPanel = new Panel { Dock = DockStyle.Fill };
            var detailHeader = new Panel { Dock = DockStyle.Top, Height = 26, Padding = new Padding(8, 4, 8, 0) };
            _subHeaderPanels.Add(detailHeader);
            detailHeader.Controls.Add(new Label
            {
                Text = "Advisory Details, Fix Steps Preview & Execution Log",
                Dock = DockStyle.Fill,
                Font = new Font(Font, FontStyle.Bold)
            });

            _txtAdvisoryDetails = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9f)
            };

            detailPanel.Controls.Add(_txtAdvisoryDetails);
            detailPanel.Controls.Add(detailHeader);

            split.Panel1.Controls.Add(_dgvAdvisories);
            split.Panel2.Controls.Add(detailPanel);

            _tabAdvisories.Controls.Add(split);
            _tabAdvisories.Controls.Add(actionBar);
        }

        private void BuildDrivesTab()
        {
            _tabDrives = new TabPage("Drives && Daily History") { Padding = new Padding(4) };

            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Size = new Size(1200, 700),
                Orientation = Orientation.Horizontal,
                SplitterDistance = 240,
                SplitterWidth = SplitterThickness
            };
            StyleSplitter(split, 240);

            _dgvDrives = CreateStyledGrid();
            AddCol(_dgvDrives, "Disk", "Disk #", 60);
            AddCol(_dgvDrives, "Letters", "Volumes", 90);
            AddCol(_dgvDrives, "Media", "Type", 100);
            AddCol(_dgvDrives, "Model", "Drive Model", 240);
            AddCol(_dgvDrives, "Rate", "Write Rate", 100);
            AddCol(_dgvDrives, "WindowBytes", "Written (Window)", 115);
            AddCol(_dgvDrives, "TotalBytes", "Session Total", 115);

            var historyPanel = new Panel { Dock = DockStyle.Fill };
            var historyHeader = new Panel { Dock = DockStyle.Top, Height = 30, Padding = new Padding(8, 6, 8, 0) };
            _subHeaderPanels.Add(historyHeader);
            _lblDailySummary = new Label
            {
                Text = "Daily SSD Write History",
                Dock = DockStyle.Fill,
                Font = new Font(Font, FontStyle.Bold)
            };
            historyHeader.Controls.Add(_lblDailySummary);

            _dgvDailyHistory = CreateStyledGrid();
            AddCol(_dgvDailyHistory, "Date", "Date", 140);
            AddCol(_dgvDailyHistory, "Written", "Total Written", 140);
            AddCol(_dgvDailyHistory, "Notes", "Notes", 300);

            historyPanel.Controls.Add(_dgvDailyHistory);
            historyPanel.Controls.Add(historyHeader);

            split.Panel1.Controls.Add(_dgvDrives);
            split.Panel2.Controls.Add(historyPanel);
            _tabDrives.Controls.Add(split);
        }

        private void MainTabs_DrawItem(object? sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _mainTabs.TabPages.Count)
                return;

            var page = _mainTabs.TabPages[e.Index];
            bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;

            Color bg = selected ? _theme.SurfaceBg : _theme.WindowBg;
            Color fg = selected ? _theme.Accent : _theme.TextSecondary;

            using var bgBrush = new SolidBrush(bg);
            e.Graphics.FillRectangle(bgBrush, e.Bounds);

            if (selected)
            {
                using var accentPen = new Pen(_theme.Accent, 2f);
                e.Graphics.DrawLine(accentPen, e.Bounds.Left + 2, e.Bounds.Bottom - 1, e.Bounds.Right - 2, e.Bounds.Bottom - 1);
            }

            TextRenderer.DrawText(
                e.Graphics,
                page.Text,
                selected ? new Font(Font, FontStyle.Bold) : Font,
                e.Bounds,
                fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        private void ToggleDarkMode()
        {
            _settings.DarkMode = !_settings.DarkMode;
            _settingsStore.Save(_settings);
            ApplyTheme(_settings.DarkMode ? ThemePalette.Dark : ThemePalette.Light);
            RefreshDashboard();
            PopulateAdvisoriesGrid();
        }

        private void ApplyTheme(ThemePalette p)
        {
            _theme = p;
            BackColor = p.WindowBg;
            ForeColor = p.TextPrimary;

            // Enable dark window title bar on Windows 10/11 when Dark Mode is active
            if (IsHandleCreated)
            {
                int useDark = p.IsDark ? 1 : 0;
                DwmSetWindowAttribute(Handle, 20, ref useDark, sizeof(int));
            }

            _toolbarPanel.BackColor = p.SurfaceBg;
            _toolbarBorder.BackColor = p.Border;
            _summaryHost.BackColor = p.WindowBg;
            _tabsWrapper.BackColor = p.WindowBg;
            _mainTabs.BackColor = p.WindowBg;

            foreach (var lbl in _toolbarLabels)
                lbl.ForeColor = p.TextSecondary;

            foreach (var btn in _toolbarButtons)
            {
                btn.BackColor = p.ButtonBg;
                btn.ForeColor = p.TextPrimary;
                btn.FlatAppearance.BorderColor = p.Border;
            }
            _btnTheme.Text = p.IsDark ? "Light Mode" : "Dark Mode";

            foreach (var combo in new[] { _cmbTimeframe, _cmbDrives, _cmbMode })
            {
                combo.BackColor = p.InputBg;
                combo.ForeColor = p.TextPrimary;
            }
            _txtSearch.BackColor = p.InputBg;
            _txtSearch.ForeColor = p.TextPrimary;
            _chkHideIdle.ForeColor = p.TextPrimary;
            _chkShowAllAdvisories.ForeColor = p.TextPrimary;

            foreach (var card in _kpiCards)
            {
                card.BackColor = p.SurfaceBg;
                card.Invalidate();
                if (card.Controls.Count >= 3)
                {
                    card.Controls[0].ForeColor = p.TextSecondary; // subLabel
                    card.Controls[1].ForeColor = p.TextPrimary;   // valueLabel
                    card.Controls[2].ForeColor = p.TextSecondary; // title
                }
            }

            _rateChart.ApplyTheme(p);
            foreach (var sc in _splitters)
            {
                sc.BackColor = p.HeaderBg;
                sc.Invalidate();
            }

            foreach (TabPage page in _mainTabs.TabPages)
            {
                page.BackColor = p.WindowBg;
                page.ForeColor = p.TextPrimary;
            }
            _mainTabs.Invalidate();

            foreach (var bar in _actionBars)
            {
                bar.BackColor = p.SurfaceBg;
                bar.ForeColor = p.TextPrimary;
            }
            foreach (var hdr in _subHeaderPanels)
            {
                hdr.BackColor = p.HeaderBg;
                foreach (Control c in hdr.Controls)
                    c.ForeColor = p.TextPrimary;
            }

            _txtAdvisoryDetails.BackColor = p.SurfaceBg;
            _txtAdvisoryDetails.ForeColor = p.TextPrimary;

            foreach (var grid in new[] { _dgvProcesses, _dgvProcessFiles, _dgvAllFiles, _dgvAlerts, _dgvAdvisories, _dgvDrives, _dgvDailyHistory })
            {
                ApplyThemeToGrid(grid, p);
            }

            _statusStrip.BackColor = p.SurfaceBg;
            _statusStrip.ForeColor = p.TextPrimary;
            _statusStrip.Renderer = new ThemedMenuRenderer(p);
            _statusCounts.ForeColor = p.TextPrimary;
            _statusLost.ForeColor = p.TextPrimary;
            _statusBgMode.ForeColor = p.TextSecondary;

            var menuRenderer = new ThemedMenuRenderer(p);
            trayMenu.Renderer = menuRenderer;
            if (_dgvProcesses.ContextMenuStrip != null) _dgvProcesses.ContextMenuStrip.Renderer = menuRenderer;
            if (_dgvProcessFiles.ContextMenuStrip != null) _dgvProcessFiles.ContextMenuStrip.Renderer = menuRenderer;
            if (_dgvAllFiles.ContextMenuStrip != null) _dgvAllFiles.ContextMenuStrip.Renderer = menuRenderer;
        }

        private static void ApplyThemeToGrid(BufferedDataGridView grid, ThemePalette p)
        {
            grid.BackgroundColor = p.SurfaceBg;
            grid.GridColor = p.GridLine;
            grid.ColumnHeadersDefaultCellStyle.BackColor = p.HeaderBg;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = p.TextPrimary;
            grid.DefaultCellStyle.BackColor = p.SurfaceBg;
            grid.DefaultCellStyle.ForeColor = p.TextPrimary;
            grid.DefaultCellStyle.SelectionBackColor = p.SelectionBg;
            grid.DefaultCellStyle.SelectionForeColor = p.SelectionFg;
            grid.AlternatingRowsDefaultCellStyle.BackColor = p.SurfaceAltBg;
            grid.AlternatingRowsDefaultCellStyle.ForeColor = p.TextPrimary;
        }

        private async Task RunAdvisoryScanAsync()
        {
            _advisoryResults = await _advisoryEngine.EvaluateAllAsync();
            int affectedCount = _advisoryResults.Count(r => r.IsAffected);
            _tabAdvisories.Text = affectedCount > 0
                ? $"Software Issues ({affectedCount})"
                : "Software Issues && Fixes";

            PopulateAdvisoriesGrid();
        }

        private static string NormalizeProcessName(string name)
        {
            name = name.Trim();
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        }

        private static string StatusText(AdvisoryEvaluationResult r) => r.Status switch
        {
            AdvisoryStatus.Affected => "AFFECTED",
            AdvisoryStatus.NotAffected => "Not affected",
            AdvisoryStatus.NotInstalled => "Not installed",
            AdvisoryStatus.Disabled => "Disabled",
            _ => "Error"
        };

        private void PopulateAdvisoriesGrid()
        {
            if (_dgvAdvisories == null)
                return;

            var activeProcessNames = _aggregator
                .GetProcessSnapshot(TimeframeOption.Minute1, DriveFilter.All)
                .Where(p => p.WindowBytesWritten > 0 || p.Recent10sBytesWritten > 0)
                .Select(p => NormalizeProcessName(p.ProcessName))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            IEnumerable<AdvisoryEvaluationResult> items = _advisoryResults;
            if (!_chkShowAllAdvisories.Checked)
                items = items.Where(r => r.Status is AdvisoryStatus.Affected or AdvisoryStatus.Error);

            var list = items.ToList();
            _dgvAdvisories.SuspendLayout();
            try
            {
                _dgvAdvisories.Rows.Clear();
                foreach (var r in list)
                {
                    string status = StatusText(r);
                    bool liveProc = r.ProcessNames.Any(p => activeProcessNames.Contains(NormalizeProcessName(p)));
                    string liveStr = liveProc ? "Running now" : "—";

                    int idx = _dgvAdvisories.Rows.Add(
                        status,
                        r.Name,
                        r.Severity.ToString(),
                        r.DetectedVersion ?? (r.Status == AdvisoryStatus.NotInstalled ? "Not installed" : "—"),
                        r.AffectedVersionSpec ?? "Any",
                        liveStr,
                        r.SourceLabel);

                    var row = _dgvAdvisories.Rows[idx];
                    row.Tag = r;

                    Color back, fore;

                    switch (r.Status)
                    {
                        case AdvisoryStatus.Affected:
                            bool crit = r.Severity == AlertSeverity.Critical;
                            back = crit ? _theme.CriticalBg : _theme.WarningBg;
                            fore = crit ? _theme.CriticalText : _theme.WarningText;
                            break;
                        case AdvisoryStatus.Error:
                            back = _theme.WarningBg;
                            fore = _theme.WarningText;
                            break;
                        case AdvisoryStatus.NotAffected:
                            back = _theme.SurfaceBg;
                            fore = _theme.SuccessText;
                            break;
                        default: // Disabled, NotInstalled
                            back = _theme.SurfaceBg;
                            fore = _theme.TextSecondary;
                            break;
                    }
                    row.DefaultCellStyle.BackColor = back;
                    row.DefaultCellStyle.ForeColor = fore;

                    row.DefaultCellStyle.SelectionBackColor = ControlPaint.Dark(back, 0.1f);
                    row.DefaultCellStyle.SelectionForeColor = fore;
                }
            }
            finally
            {
                _dgvAdvisories.ResumeLayout();
            }

            if (_dgvAdvisories.Rows.Count > 0 && _dgvAdvisories.SelectedRows.Count == 0)
                _dgvAdvisories.Rows[0].Selected = true;

            UpdateSelectedAdvisoryDetails();
        }

        private void UpdateSelectedAdvisoryDetails()
        {
            if (_dgvAdvisories.SelectedRows.Count == 0 || _dgvAdvisories.SelectedRows[0].Tag is not AdvisoryEvaluationResult r)
            {
                _btnApplyAdvisoryFix.Enabled = false;
                _txtAdvisoryDetails.Text = "Select a rule above to inspect checks, affected versions, and fix steps.\r\n\r\nUse 'Create Sample Rule' to generate a modular JSON rule template you can customize.";
                return;
            }

            _btnApplyAdvisoryFix.Enabled = r.FixPreviewSteps.Count > 0;

            var sb = new StringBuilder();
            sb.AppendLine($"Rule ID      : {r.RuleId}");
            sb.AppendLine($"Software     : {r.Name} ({r.Vendor})");
            sb.AppendLine($"Status       : {r.Status switch
            {
                AdvisoryStatus.Affected => "AFFECTED ON THIS PC",
                AdvisoryStatus.NotAffected => "Not affected / up to date",
                AdvisoryStatus.NotInstalled => "Not installed on this PC",
                AdvisoryStatus.Disabled => "Disabled",
                _ => "ERROR - this rule could not be evaluated (see below)"
            }}");
            sb.AppendLine($"Installed    : {r.DetectedVersion ?? "Not detected"}   |   Affected range: {r.AffectedVersionSpec ?? "N/A"}");
            if (!string.IsNullOrWhiteSpace(r.EvidenceSource))
                sb.AppendLine($"Version from : {r.EvidenceSource}");
            if (!string.IsNullOrWhiteSpace(r.InstallLocation))
                sb.AppendLine($"Install Path : {r.InstallLocation}");
            if (!string.IsNullOrWhiteSpace(r.ReferenceUrl))
                sb.AppendLine($"Reference    : {r.ReferenceUrl}");
            sb.AppendLine();
            sb.AppendLine($"Description  : {r.Description}");
            sb.AppendLine();
            sb.AppendLine("Check Evaluation:");
            foreach (var c in r.CheckDetails)
                sb.AppendLine($"  • {c}");

            sb.AppendLine();
            sb.AppendLine("Configured Fix Steps:");
            if (r.FixPreviewSteps.Count == 0)
            {
                sb.AppendLine("  (None defined)");
            }
            else
            {
                for (int i = 0; i < r.FixPreviewSteps.Count; i++)
                    sb.AppendLine($"  {i + 1}. {r.FixPreviewSteps[i]}");
            }

            _txtAdvisoryDetails.Text = sb.ToString();
        }

        private async Task ApplySelectedAdvisoryFixAsync()
        {
            if (_dgvAdvisories.SelectedRows.Count == 0 || _dgvAdvisories.SelectedRows[0].Tag is not AdvisoryEvaluationResult r)
                return;

            if (!r.IsAffected)
            {
                MessageBox.Show(
                    $"\"{r.Name}\" does not affect this system. Nothing will be executed",
                    "Not Affected!",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information
                    );
                return;
            }

            string stepsPreview = string.Join("\n", r.FixPreviewSteps.Select((s, i) => $"{i + 1}. {s}"));
            var confirm = MessageBox.Show(
                $"Run fix for \"{r.Name}\"?\n\nSteps that will be executed:\n{stepsPreview}",
                "Confirm Fix Execution",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (confirm != DialogResult.Yes)
                return;

            _btnApplyAdvisoryFix.Enabled = false;
            _txtAdvisoryDetails.AppendText("\r\n\r\n=== Running Fix ===\r\n");

            var progress = new Progress<string>(line =>
            {
                if (!IsDisposed)
                    _txtAdvisoryDetails.AppendText(line + "\r\n");
            });

            var result = await _advisoryEngine.ApplyFixAsync(r.RuleId, progress);
            _txtAdvisoryDetails.AppendText($"\r\n=== Done: {result.Summary} ===\r\n");

            await RunAdvisoryScanAsync();
        }

        private ContextMenuStrip BuildProcessContextMenu()
        {
            var menu = new ContextMenuStrip();
            var mInspect = new ToolStripMenuItem("Inspect Files for Process");
            var mMute = new ToolStripMenuItem("Mute Alerts for This Process");
            var mOpenFolder = new ToolStripMenuItem("Open Executable Folder");
            var mCopyName = new ToolStripMenuItem("Copy Process Name");

            mInspect.Click += (_, _) =>
            {
                if (_dgvProcesses.SelectedRows.Count > 0 && _dgvProcesses.SelectedRows[0].Tag is ProcessWriteStats p)
                {
                    _selectedProcessKey = GetProcessKey(p);
                    RefreshSelectedProcessFiles();
                }
            };
            mMute.Click += (_, _) =>
            {
                if (_dgvProcesses.SelectedRows.Count > 0 && _dgvProcesses.SelectedRows[0].Tag is ProcessWriteStats p)
                    MuteProcess(p.ProcessName);
            };
            mOpenFolder.Click += (_, _) =>
            {
                if (_dgvProcesses.SelectedRows.Count > 0 && _dgvProcesses.SelectedRows[0].Tag is ProcessWriteStats p)
                    OpenPathInExplorer(p.ExecutablePath);
            };
            mCopyName.Click += (_, _) =>
            {
                if (_dgvProcesses.SelectedRows.Count > 0 && _dgvProcesses.SelectedRows[0].Tag is ProcessWriteStats p)
                    Clipboard.SetText(p.ProcessName);
            };

            menu.Items.AddRange(new ToolStripItem[] { mInspect, mMute, new ToolStripSeparator(), mOpenFolder, mCopyName });
            return menu;
        }

        private ContextMenuStrip BuildFileContextMenu(BufferedDataGridView grid)
        {
            var menu = new ContextMenuStrip();
            var mOpen = new ToolStripMenuItem("Open File Location in Explorer");
            var mCopyPath = new ToolStripMenuItem("Copy Full File Path");
            var mCopyName = new ToolStripMenuItem("Copy File Name");

            mOpen.Click += (_, _) =>
            {
                if (grid.SelectedRows.Count > 0)
                    OpenSelectedFileLocation(grid, grid.SelectedRows[0].Index);
            };
            mCopyPath.Click += (_, _) =>
            {
                if (grid.SelectedRows.Count > 0 && grid.SelectedRows[0].Tag is FileWriteStats f && !string.IsNullOrWhiteSpace(f.FilePath))
                    Clipboard.SetText(f.FilePath);
            };
            mCopyName.Click += (_, _) =>
            {
                if (grid.SelectedRows.Count > 0 && grid.SelectedRows[0].Tag is FileWriteStats f && !string.IsNullOrWhiteSpace(f.FilePath))
                    Clipboard.SetText(Path.GetFileName(f.FilePath));
            };

            menu.Items.AddRange(new ToolStripItem[] { mOpen, new ToolStripSeparator(), mCopyPath, mCopyName });
            return menu;
        }

        private void SetupTrayIcon()
        {
            var mOpen = new ToolStripMenuItem("Open SSDWatch", null, (_, _) => RestoreFromBackground());
            mOpen.Font = new Font(mOpen.Font, FontStyle.Bold);

            _trayTogglePauseItem = new ToolStripMenuItem("Pause Monitoring", null, (_, _) => TogglePause());
            var mAlerts = new ToolStripMenuItem("View Alerts", null, (_, _) =>
            {
                RestoreFromBackground();
                _mainTabs.SelectedTab = _tabAlerts;
            });
            var mSettings = new ToolStripMenuItem("Settings...", null, (_, _) =>
            {
                RestoreFromBackground();
                OpenSettingsDialog();
            });
            var mExit = new ToolStripMenuItem("Exit", null, (_, _) => ExitApplication());

            trayMenu.Items.AddRange(new ToolStripItem[]
            {
                mOpen,
                new ToolStripSeparator(),
                _trayTogglePauseItem,
                mAlerts,
                mSettings,
                new ToolStripSeparator(),
                mExit
            });

            trayIcon.ContextMenuStrip = trayMenu;
            trayIcon.Text = "SSDWatch — Starting...";
            trayIcon.Visible = true;
            trayIcon.DoubleClick += (_, _) => RestoreFromBackground();
            trayIcon.BalloonTipClicked += (_, _) =>
            {
                RestoreFromBackground();
                _mainTabs.SelectedTab = _tabAlerts;
            };
        }

        private void ApplySettingsToControls()
        {
            foreach (var item in _cmbTimeframe.Items.OfType<TimeframeComboItem>())
            {
                if (item.Option == _settings.SelectedTimeframe)
                {
                    _cmbTimeframe.SelectedItem = item;
                    break;
                }
            }
            if (_cmbTimeframe.SelectedIndex < 0 && _cmbTimeframe.Items.Count > 0)
                _cmbTimeframe.SelectedIndex = 1;

            SelectDriveFilterCombo(_settings.DriveFilterMode, _settings.SpecificDiskNumber);

            _cmbMode.SelectedIndex = _settings.TrackingMode == WriteTrackingMode.PhysicalDiskWrites ? 0 : 1;
            _chkHideIdle.Checked = _settings.HideIdleProcesses;

            _statusBgMode.Text = _settings.MinimizeToTrayOnClose
                ? "Background tray: Enabled (Close minimizes to tray)"
                : "Background tray: Disabled (Close exits app)";
        }

        private void PopulateDriveFilterCombo()
        {
            _cmbDrives.Items.Clear();
            _cmbDrives.Items.Add(new DriveComboItem("All SSDs (Recommended)", DriveFilter.SsdsOnly));
            _cmbDrives.Items.Add(new DriveComboItem("All Drives (SSD + HDD)", DriveFilter.All));
            foreach (var d in _driveInventory.GetDrives())
            {
                _cmbDrives.Items.Add(new DriveComboItem(d.DisplayName, DriveFilter.ForDisk(d.DiskNumber)));
            }
        }

        private void SelectDriveFilterCombo(DriveFilterMode mode, int diskNumber)
        {
            foreach (var item in _cmbDrives.Items.OfType<DriveComboItem>())
            {
                if (item.Filter.Mode == mode &&
                    (mode != DriveFilterMode.SpecificDisk || item.Filter.DiskNumber == diskNumber))
                {
                    _cmbDrives.SelectedItem = item;
                    return;
                }
            }
            if (_cmbDrives.Items.Count > 0)
                _cmbDrives.SelectedIndex = 0;
        }

        private DriveFilter GetCurrentDriveFilter()
        {
            return _cmbDrives.SelectedItem is DriveComboItem item
                ? item.Filter
                : DriveFilter.SsdsOnly;
        }

        private TimeframeOption GetCurrentTimeframe()
        {
            return _cmbTimeframe.SelectedItem is TimeframeComboItem item
                ? item.Option
                : TimeframeOption.Minute1;
        }

        protected override void SetVisibleCore(bool value)
        {
            if (!_startHiddenHandled && _settings.StartMinimizedToTray)
            {
                _startHiddenHandled = true;
                if (!IsHandleCreated)
                    CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        private const int SplitterThickness = 10;

        private int Dp(int logicalPixels) => (int)Math.Round(logicalPixels * DeviceDpi / 96.0);

        /// <summary>
        /// Makes a splitter easy to spot and grab: a thick bar with a grip of dots that
        /// highlights on hover. Double-click restores the default position.
        /// </summary>
        private void StyleSplitter(SplitContainer sc, int defaultDistance)
        {
            bool hot = false;
            sc.BackColor = _theme.HeaderBg;
            sc.Tag = defaultDistance;
            _splitters.Add(sc);
            _tips.SetToolTip(sc, "Drag to resize \u2022 Double-click to reset");

            sc.MouseMove += (_, e) =>
            {
                bool h = sc.SplitterRectangle.Contains(e.Location);
                if (h != hot) { hot = h; sc.Invalidate(sc.SplitterRectangle); }
            };
            sc.MouseLeave += (_, _) =>
            {
                if (hot) { hot = false; sc.Invalidate(sc.SplitterRectangle); }
            };
            sc.MouseDoubleClick += (_, e) =>
            {
                if (!sc.SplitterRectangle.Contains(e.Location)) return;
                int target = Dp((int)sc.Tag!);
                int max = (sc.Orientation == Orientation.Horizontal ? sc.Height : sc.Width) - sc.Panel2MinSize - sc.SplitterWidth;
                sc.SplitterDistance = Math.Clamp(target, sc.Panel1MinSize, Math.Max(sc.Panel1MinSize, max));
            };
            sc.Paint += (_, e) =>
            {
                var r = sc.SplitterRectangle;
                if (r.Width <= 0 || r.Height <= 0) return;
                var g = e.Graphics;

                Color fill = hot ? Blend(_theme.HeaderBg, _theme.Accent, 0.25f) : _theme.HeaderBg;
                using (var b = new SolidBrush(fill)) g.FillRectangle(b, r);
                using (var pen = new Pen(_theme.Border))
                {
                    if (sc.Orientation == Orientation.Horizontal)
                    {
                        g.DrawLine(pen, r.Left, r.Top, r.Right, r.Top);
                        g.DrawLine(pen, r.Left, r.Bottom - 1, r.Right, r.Bottom - 1);
                    }
                    else
                    {
                        g.DrawLine(pen, r.Left, r.Top, r.Left, r.Bottom);
                        g.DrawLine(pen, r.Right - 1, r.Top, r.Right - 1, r.Bottom);
                    }
                }

                int dot = Math.Max(2, Dp(3));
                int gap = Math.Max(dot + 2, Dp(7));
                const int dots = 7;
                Color dotColor = hot ? _theme.Accent : _theme.TextSecondary;
                using var db = new SolidBrush(dotColor);
                int span = dots * dot + (dots - 1) * (gap - dot);
                for (int i = 0; i < dots; i++)
                {
                    int off = i * gap;
                    int x, y;
                    if (sc.Orientation == Orientation.Horizontal)
                    {
                        x = r.Left + (r.Width - span) / 2 + off;
                        y = r.Top + (r.Height - dot) / 2;
                    }
                    else
                    {
                        x = r.Left + (r.Width - dot) / 2;
                        y = r.Top + (r.Height - span) / 2 + off;
                    }
                    g.FillEllipse(db, x, y, dot, dot);
                }
            };
        }

        private static Color Blend(Color a, Color b, float t) => Color.FromArgb(
            (int)(a.R + (b.R - a.R) * t),
            (int)(a.G + (b.G - a.G) * t),
            (int)(a.B + (b.B - a.B) * t));

        /// <summary>Re-applies sizes that WinForms cannot scale for us (row heights, tab strip, toolbar).</summary>
        private void ApplyDpiDependentSizes()
        {
            _mainTabs.ItemSize = new Size(Dp(150), Dp(32));

            foreach (var grid in new[] { _dgvProcesses, _dgvProcessFiles, _dgvAllFiles, _dgvAlerts, _dgvAdvisories, _dgvDrives, _dgvDailyHistory })
            {
                grid.ColumnHeadersHeight = Dp(34);
                grid.RowTemplate.Height = Dp(28);
                foreach (DataGridViewRow row in grid.Rows)
                    row.Height = Dp(28);
            }

            EnsureToolbarFits();
        }

        /// <summary>Keeps the top splitter from ever cutting the toolbar buttons off.</summary>
        private void EnsureToolbarFits()
        {
            if (_headerSplit == null || _toolbarRow1 == null || !IsHandleCreated) return;

            int need = _toolbarRow1.Height + _toolbarRow2.Height + _toolbarPanel.Padding.Vertical + _toolbarBorder.Height + Dp(6);
            int max = _headerSplit.Height - _headerSplit.Panel2MinSize - _headerSplit.SplitterWidth;
            if (need <= 0 || max <= 0) return;
            need = Math.Min(need, max);

            try
            {
                if (_headerSplit.SplitterDistance < need)
                    _headerSplit.SplitterDistance = need;
                _headerSplit.Panel1MinSize = need;
            }
            catch (InvalidOperationException) { /* container not laid out yet */ }
        }

        /// <summary>Don't open larger than the screen (e.g. 1600x1000 on a small laptop or a heavily scaled 4K display).</summary>
        private void FitToWorkingArea()
        {
            var wa = Screen.FromControl(this).WorkingArea;
            int w = Math.Min(Width, (int)(wa.Width * 0.95));
            int h = Math.Min(Height, (int)(wa.Height * 0.92));
            if (w == Width && h == Height) return;
            Size = new Size(w, h);
            Location = new Point(wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - h) / 2);
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            ApplyDpiDependentSizes();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            switch (keyData)
            {
                case Keys.Control | Keys.F:
                    _txtSearch.Focus();
                    _txtSearch.SelectAll();
                    return true;
                case Keys.Escape when _txtSearch.Focused && _txtSearch.TextLength > 0:
                    _txtSearch.Clear();
                    return true;
                case Keys.F5:
                    RefreshDashboard();
                    return true;
                case Keys.Control | Keys.D1: _mainTabs.SelectedTab = _tabProcesses; return true;
                case Keys.Control | Keys.D2: _mainTabs.SelectedTab = _tabTopFiles; return true;
                case Keys.Control | Keys.D3: _mainTabs.SelectedTab = _tabAlerts; return true;
                case Keys.Control | Keys.D4: _mainTabs.SelectedTab = _tabAdvisories; return true;
                case Keys.Control | Keys.D5: _mainTabs.SelectedTab = _tabDrives; return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            FitToWorkingArea();
            ApplyDpiDependentSizes();

            ApplyTheme(_theme);
            monitorTimer.Start();

            // Run initial software advisory scan asynchronously without blocking startup
            _ = RunAdvisoryScanAsync();

            try
            {
                await StartEtwMonitorAsync();
                _statusEtw.Text = "ETW: Live (PID 4 Cache Attribution Active)";
                _statusEtw.ForeColor = _theme.SuccessText;
            }
            catch (Exception ex)
            {
                _statusEtw.Text = "ETW: Failed to start";
                _statusEtw.ForeColor = _theme.CriticalText;
                MessageBox.Show(
                    $"Failed to start kernel ETW monitor (Administrator privileges required):\n\n{ex.Message}",
                    "SSDWatch",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private async Task StartEtwMonitorAsync()
        {
            var monitor = new EtwMonitor(_pathMapper, _driveInventory)
            {
                TrackingMode = _settings.TrackingMode,
                IsPaused = _isPaused
            };
            monitor.ProcessObserved += info => _aggregator.RecordObservedProcess(info);

            var cts = new CancellationTokenSource();
            _etwMonitor = monitor;
            _etwCts = cts;

            await monitor.StartAsync(cts.Token);
            _etwReaderTask = ReadEtwEventsAsync(monitor, cts.Token);
        }

        private async Task ReadEtwEventsAsync(EtwMonitor monitor, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var writeEvent in monitor.ReadEventsAsync(cancellationToken))
                {
                    _aggregator.Add(writeEvent);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Normal shutdown
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ETW reader error: {ex}");
            }
        }

        private void MonitorTimer_Tick(object? sender, EventArgs e)
        {
            var driveFilter = GetCurrentDriveFilter();

            var minuteProcesses = _aggregator.GetProcessSnapshot(TimeframeOption.Minute1, driveFilter);
            var minuteFiles = _aggregator.GetSnapshot(TimeframeOption.Minute1, driveFilter);

            ulong sessionTotalAll = 0;
            foreach (var p in _aggregator.GetProcessSnapshot(TimeframeOption.Session, DriveFilter.All))
                sessionTotalAll = unchecked(sessionTotalAll + p.TotalBytesWritten);
            _dailyTracker.RecordSessionTotal(sessionTotalAll);

            var newAlerts = _detector.Evaluate(minuteProcesses, minuteFiles);
            HandleNewAlerts(newAlerts);

            double liveTotalRate = minuteProcesses.Sum(p => p.Recent10sBytesPerSecond);
            if (liveTotalRate > _sessionPeakBps)
                _sessionPeakBps = liveTotalRate;

            var topWriter = minuteProcesses.OrderByDescending(p => p.Recent10sBytesPerSecond).FirstOrDefault();
            string trayTop = topWriter != null && topWriter.Recent10sBytesPerSecond > 0
                ? $" | Top: {topWriter.ProcessName} ({FormatRate(topWriter.Recent10sBytesPerSecond)})"
                : string.Empty;

            string trayText = _isPaused
                ? "SSDWatch — Paused"
                : $"SSDWatch — {FormatRate(liveTotalRate)}{trayTop}";
            trayIcon.Text = trayText.Length > 63 ? trayText[..63] : trayText;

            UpdateBadgeIconState();

            if (Visible && WindowState != FormWindowState.Minimized)
            {
                RefreshDashboard();
            }
        }

        private void HandleNewAlerts(IReadOnlyList<WriteAlert> newAlerts)
        {
            if (newAlerts.Count == 0)
                return;

            foreach (var alert in newAlerts)
            {
                if (alert.Severity > _highestRecentAlertSeverity)
                    _highestRecentAlertSeverity = alert.Severity;
                _lastAlertBannerUtc = DateTime.UtcNow;
            }

            if (_settings.Alerts.ShowTrayNotifications)
            {
                var top = newAlerts.OrderByDescending(a => a.Severity).First();
                var icon = top.Severity == AlertSeverity.Critical ? ToolTipIcon.Error : ToolTipIcon.Warning;
                trayIcon.ShowBalloonTip(5000, top.Title, top.Message, icon);
            }

            if (Visible)
                RefreshAlertsTab();
        }

        private void UpdateBadgeIconState()
        {
            TrayBadgeState desired;
            if (_isPaused)
            {
                desired = TrayBadgeState.Paused;
            }
            else if ((DateTime.UtcNow - _lastAlertBannerUtc).TotalSeconds < 60 &&
                     _highestRecentAlertSeverity == AlertSeverity.Critical)
            {
                desired = TrayBadgeState.Critical;
            }
            else if ((DateTime.UtcNow - _lastAlertBannerUtc).TotalSeconds < 60 &&
                     _highestRecentAlertSeverity == AlertSeverity.Warning)
            {
                desired = TrayBadgeState.Warning;
            }
            else
            {
                desired = TrayBadgeState.Normal;
                _highestRecentAlertSeverity = AlertSeverity.Info;
            }

            if (desired != _currentBadgeState)
                UpdateIcons(desired);
        }

        private void UpdateIcons(TrayBadgeState state)
        {
            _currentBadgeState = state;
            var newTray = TrayIconRenderer.CreateIcon(state, 16);
            var newWin = TrayIconRenderer.CreateIcon(state, 32);

            var oldTray = _currentTrayIcon;
            var oldWin = _currentWindowIcon;

            _currentTrayIcon = newTray;
            _currentWindowIcon = newWin;

            trayIcon.Icon = newTray;
            Icon = newWin;

            oldTray?.Dispose();
            oldWin?.Dispose();
        }

        private void RefreshDashboard()
        {
            var timeframe = GetCurrentTimeframe();
            var driveFilter = GetCurrentDriveFilter();
            string tfSuffix = timeframe.ToShortColumnSuffix();
            string search = _txtSearch.Text.Trim();

            var processes = _aggregator.GetProcessSnapshot(timeframe, driveFilter);
            var allFiles = _aggregator.GetSnapshot(timeframe, driveFilter);

            _dgvProcesses.Columns["WindowBytes"]!.HeaderText = $"Written ({tfSuffix})";
            _dgvProcesses.Columns["WindowOps"]!.HeaderText = $"Ops ({tfSuffix})";
            _dgvProcessFiles.Columns["WindowBytes"]!.HeaderText = $"Written ({tfSuffix})";
            _dgvAllFiles.Columns["WindowBytes"]!.HeaderText = $"Written ({tfSuffix})";

            double liveRate = processes.Sum(p => p.Recent10sBytesPerSecond);
            ulong liveOps10s = 0;
            ulong windowBytes = 0;
            ulong windowCacheAttrBytes = 0;
            ulong sessionBytes = 0;

            foreach (var p in processes)
            {
                liveOps10s += p.Recent10sOperations;
                windowBytes += p.WindowBytesWritten;
                windowCacheAttrBytes += p.WindowAttributedFromSystemBytes;
                sessionBytes += p.TotalBytesWritten;
            }

            double windowSec = timeframe == TimeframeOption.Session
                ? Math.Max(1.0, (DateTime.UtcNow - _aggregator.MonitorStartUtc).TotalSeconds)
                : Math.Clamp((DateTime.UtcNow - _aggregator.MonitorStartUtc).TotalSeconds, 1.0, (double)timeframe);

            double avgWindowRate = windowBytes / windowSec;
            double cachePct = windowBytes > 0 ? (windowCacheAttrBytes * 100.0 / windowBytes) : 0;

            _lblRateVal.Text = FormatRate(liveRate);
            _lblRateVal.ForeColor = liveRate >= _settings.Alerts.SustainedRateCriticalMBps * 1024 * 1024
                ? _theme.CriticalText
                : liveRate >= _settings.Alerts.SustainedRateWarningMBps * 1024 * 1024
                    ? _theme.WarningText
                    : _theme.TextPrimary;
            _lblRateSub.Text = $"{liveOps10s / 10.0:F0} ops/s | Peak: {FormatRate(_sessionPeakBps)}";

            var cardWinTitle = (Label)_lblWindowVal.Parent!.Controls[2];
            cardWinTitle.Text = $"WRITTEN ({tfSuffix.ToUpperInvariant()})";
            _lblWindowVal.Text = FormatBytes(windowBytes);
            _lblWindowSub.Text = $"{FormatRate(avgWindowRate)} avg | {cachePct:F0}% via Cache";

            ulong todayBytes = _dailyTracker.GetTodayBytes();
            double sessionSec = Math.Max(1.0, (DateTime.UtcNow - _aggregator.MonitorStartUtc).TotalSeconds);
            ulong projectedPerDay = (ulong)(sessionBytes / sessionSec * 86400.0);
            _lblTodayVal.Text = FormatBytes(todayBytes);
            _lblTodaySub.Text = $"Session: {FormatBytes(sessionBytes)} (~{FormatBytes(projectedPerDay)}/day)";

            var topProc = processes.OrderByDescending(p => p.WindowBytesWritten).FirstOrDefault();
            if (topProc != null && windowBytes > 0)
            {
                double share = topProc.WindowBytesWritten * 100.0 / windowBytes;
                _lblTopWriterVal.Text = topProc.ProcessName;
                _lblTopWriterSub.Text = $"{share:F1}% ({FormatBytes(topProc.WindowBytesWritten)})";
            }
            else
            {
                _lblTopWriterVal.Text = "—";
                _lblTopWriterSub.Text = "No active writes";
            }

            var alerts = _detector.GetAlerts();
            _lblAlertsVal.Text = alerts.Count.ToString();
            _lblAlertsVal.ForeColor = alerts.Any(a => a.Severity == AlertSeverity.Critical)
                ? _theme.CriticalText
                : alerts.Count > 0
                    ? _theme.WarningText
                    : _theme.SuccessText;
            _lblAlertsSub.Text = alerts.Count > 0
                ? $"Last: {alerts[0].ProcessName} ({alerts[0].TimestampUtc.ToLocalTime():HH:mm:ss})"
                : "No anomalies detected";
            _tabAlerts.Text = $"Alerts && Anomalies ({alerts.Count})";

            var timeline = _aggregator.GetRateTimeline(timeframe, driveFilter);
            _rateChart.SetData(
                timeline,
                $"SSD Write Rate ({timeframe.ToDisplayName()})",
                _settings.Alerts.EnableTotalSsdRateRule ? _settings.Alerts.TotalSsdRateWarningMBps : 0);

            HashSet<(int, long)>? processMatchesFromFiles = null;
            if (!string.IsNullOrEmpty(search))
            {
                processMatchesFromFiles = allFiles
                    .Where(f => f.FilePath != null && f.FilePath.Contains(search, StringComparison.OrdinalIgnoreCase))
                    .Select(f => (f.ProcessId, f.ProcessStartTimeUtc?.Ticks ?? 0))
                    .ToHashSet();
            }

            IEnumerable<ProcessWriteStats> filteredProcs = processes;
            if (_chkHideIdle.Checked)
                filteredProcs = filteredProcs.Where(p => p.WindowBytesWritten > 0 || p.Recent10sBytesWritten > 0);

            if (!string.IsNullOrEmpty(search))
            {
                filteredProcs = filteredProcs.Where(p =>
                    p.ProcessName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    p.ProcessId.ToString() == search ||
                    (processMatchesFromFiles?.Contains(GetProcessKey(p)) ?? false));
            }

            var sortedProcs = SortProcesses(filteredProcs, _processSortColumn, _processSortDir).ToList();

            PopulateProcessesGrid(sortedProcs, windowBytes);

            if (_mainTabs.SelectedTab == _tabProcesses)
                RefreshSelectedProcessFiles(allFiles);
            else if (_mainTabs.SelectedTab == _tabTopFiles)
                RefreshAllFilesGrid(allFiles, search);
            else if (_mainTabs.SelectedTab == _tabAlerts)
                RefreshAlertsTab();
            else if (_mainTabs.SelectedTab == _tabDrives)
                RefreshDrivesTab(timeframe);

            _statusCounts.Text = $"Processes: {processes.Count} | Files: {allFiles.Count}";
            _statusLost.Text = $"Lost events: {_etwMonitor?.LostEvents ?? 0}";
        }

        private void PopulateProcessesGrid(List<ProcessWriteStats> processes, ulong totalWindowBytes)
        {
            int firstDisplayed = _dgvProcesses.FirstDisplayedScrollingRowIndex;
            _dgvProcesses.SuspendLayout();
            _dgvProcesses.SelectionChanged -= DgvProcesses_SelectionChanged;

            try
            {
                _dgvProcesses.Rows.Clear();

                int selectedIdx = -1;
                for (int i = 0; i < processes.Count; i++)
                {
                    var p = processes[i];
                    var key = GetProcessKey(p);
                    double share = totalWindowBytes > 0 ? (p.WindowBytesWritten * 100.0 / totalWindowBytes) : 0;
                    double cachePct = p.WindowBytesWritten > 0
                        ? (p.WindowAttributedFromSystemBytes * 100.0 / p.WindowBytesWritten)
                        : 0;

                    string cacheLabel = p.WindowAttributedFromSystemBytes > 0
                        ? $"{FormatBytes(p.WindowAttributedFromSystemBytes)} ({cachePct:F0}%)"
                        : "—";

                    int rowIdx = _dgvProcesses.Rows.Add(
                        GetProcessIcon(p.ProcessName, p.ExecutablePath),
                        p.ProcessName,
                        p.ProcessId,
                        FormatBytes(p.WindowBytesWritten),
                        FormatRate(p.Recent10sBytesPerSecond),
                        p.WindowWriteOperations.ToString("N0"),
                        FormatBytes(p.TotalBytesWritten),
                        $"{share:F1}%",
                        cacheLabel,
                        p.ActiveFileCount
                    );

                    var row = _dgvProcesses.Rows[rowIdx];
                    row.Tag = p;

                    double rateMBps = p.Recent10sBytesPerSecond / (1024.0 * 1024.0);
                    if (rateMBps >= _settings.Alerts.SustainedRateCriticalMBps)
                    {
                        row.DefaultCellStyle.BackColor = _theme.CriticalBg;
                        row.DefaultCellStyle.ForeColor = _theme.CriticalText;
                    }
                    else if (rateMBps >= _settings.Alerts.SustainedRateWarningMBps)
                    {
                        row.DefaultCellStyle.BackColor = _theme.WarningBg;
                        row.DefaultCellStyle.ForeColor = _theme.WarningText;
                    }
                    else if (p.ProcessId == 4)
                    {
                        row.DefaultCellStyle.ForeColor = _theme.TextSecondary;
                    }

                    if (_selectedProcessKey.HasValue && key == _selectedProcessKey.Value)
                        selectedIdx = rowIdx;
                }

                if (selectedIdx >= 0)
                {
                    _dgvProcesses.Rows[selectedIdx].Selected = true;
                }
                else if (_dgvProcesses.Rows.Count > 0 && !_selectedProcessKey.HasValue)
                {
                    _dgvProcesses.Rows[0].Selected = true;
                    if (_dgvProcesses.Rows[0].Tag is ProcessWriteStats firstProc)
                        _selectedProcessKey = GetProcessKey(firstProc);
                }

                if (firstDisplayed >= 0 && firstDisplayed < _dgvProcesses.Rows.Count)
                {
                    _dgvProcesses.FirstDisplayedScrollingRowIndex = firstDisplayed;
                }
            }
            finally
            {
                _dgvProcesses.SelectionChanged += DgvProcesses_SelectionChanged;
                _dgvProcesses.ResumeLayout();
            }
        }

        private void DgvProcesses_SelectionChanged(object? sender, EventArgs e)
        {
            if (_dgvProcesses.SelectedRows.Count > 0 && _dgvProcesses.SelectedRows[0].Tag is ProcessWriteStats p)
            {
                _selectedProcessKey = GetProcessKey(p);
                RefreshSelectedProcessFiles();
            }
        }

        private void RefreshSelectedProcessFiles(IReadOnlyList<FileWriteStats>? preloadedFiles = null)
        {
            if (!_selectedProcessKey.HasValue)
            {
                _lblSelectedProcHeader.Text = "Select a process above to inspect the files it wrote to";
                _dgvProcessFiles.Rows.Clear();
                return;
            }

            var timeframe = GetCurrentTimeframe();
            var driveFilter = GetCurrentDriveFilter();
            var files = preloadedFiles ?? _aggregator.GetSnapshot(timeframe, driveFilter, _selectedProcessKey);

            var procFiles = files.Where(f =>
                f.ProcessId == _selectedProcessKey.Value.ProcessId &&
                (f.ProcessStartTimeUtc?.Ticks ?? 0) == _selectedProcessKey.Value.StartTicks);

            string search = _txtSearch.Text.Trim();
            if (!string.IsNullOrEmpty(search))
            {
                var procName = procFiles.FirstOrDefault()?.ProcessName ?? string.Empty;
                if (!procName.Contains(search, StringComparison.OrdinalIgnoreCase))
                {
                    procFiles = procFiles.Where(f =>
                        f.FilePath != null && f.FilePath.Contains(search, StringComparison.OrdinalIgnoreCase));
                }
            }

            var sorted = SortFiles(procFiles, _procFilesSortColumn, _procFilesSortDir).ToList();
            string headerProcName = sorted.FirstOrDefault()?.ProcessName
                ?? (_dgvProcesses.SelectedRows.Count > 0 && _dgvProcesses.SelectedRows[0].Tag is ProcessWriteStats ps
                    ? ps.ProcessName
                    : $"PID {_selectedProcessKey.Value.ProcessId}");

            _lblSelectedProcHeader.Text =
                $"Files written by: {headerProcName} (PID {_selectedProcessKey.Value.ProcessId}) — {sorted.Count} file(s) | Double-click to open in Explorer";

            PopulateFilesGrid(_dgvProcessFiles, sorted, includeProcessColumn: false);
        }

        private void RefreshAllFilesGrid(IReadOnlyList<FileWriteStats> allFiles, string search)
        {
            IEnumerable<FileWriteStats> filtered = allFiles;
            if (_chkHideIdle.Checked)
                filtered = filtered.Where(f => f.WindowBytesWritten > 0);
            if (!string.IsNullOrEmpty(search))
            {
                filtered = filtered.Where(f =>
                    (f.FilePath?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    f.ProcessName.Contains(search, StringComparison.OrdinalIgnoreCase));
            }

            var sorted = SortFiles(filtered, _allFilesSortColumn, _allFilesSortDir).Take(500).ToList();
            PopulateFilesGrid(_dgvAllFiles, sorted, includeProcessColumn: true);
        }

        private static void PopulateFilesGrid(
            BufferedDataGridView grid,
            List<FileWriteStats> files,
            bool includeProcessColumn)
        {
            int firstDisplayed = grid.FirstDisplayedScrollingRowIndex;
            string? selectedPath = grid.SelectedRows.Count > 0 && grid.SelectedRows[0].Tag is FileWriteStats sel
                ? sel.FilePath
                : null;

            grid.SuspendLayout();
            try
            {
                grid.Rows.Clear();
                int selIdx = -1;

                for (int i = 0; i < files.Count; i++)
                {
                    var f = files[i];
                    string path = f.FilePath ?? "<Unknown Path>";
                    string drive = f.DriveLetter ?? "—";
                    string cacheStr = f.WindowAttributedFromSystemBytes > 0
                        ? FormatBytes(f.WindowAttributedFromSystemBytes)
                        : "—";
                    string lastWrite = f.LastWriteUtc == DateTime.MinValue
                        ? "—"
                        : f.LastWriteUtc.ToLocalTime().ToString("HH:mm:ss");

                    int idx = includeProcessColumn
                        ? grid.Rows.Add(
                            path,
                            $"{f.ProcessName} ({f.ProcessId})",
                            drive,
                            FormatBytes(f.WindowBytesWritten),
                            FormatRate(f.WindowBytesPerSecond),
                            f.WindowWriteOperations.ToString("N0"),
                            FormatBytes(f.TotalBytesWritten),
                            cacheStr,
                            lastWrite)
                        : grid.Rows.Add(
                            path,
                            drive,
                            FormatBytes(f.WindowBytesWritten),
                            FormatRate(f.WindowBytesPerSecond),
                            f.WindowWriteOperations.ToString("N0"),
                            FormatBytes(f.TotalBytesWritten),
                            cacheStr,
                            lastWrite);

                    grid.Rows[idx].Tag = f;
                    grid.Rows[idx].Cells[0].ToolTipText = path;
                    if (selectedPath != null && string.Equals(selectedPath, f.FilePath, StringComparison.OrdinalIgnoreCase))
                        selIdx = idx;
                }

                if (selIdx >= 0)
                    grid.Rows[selIdx].Selected = true;

                if (firstDisplayed >= 0 && firstDisplayed < grid.Rows.Count)
                    grid.FirstDisplayedScrollingRowIndex = firstDisplayed;
            }
            finally
            {
                grid.ResumeLayout();
            }
        }

        private void RefreshAlertsTab()
        {
            var alerts = _detector.GetAlerts();
            _tabAlerts.Text = $"Alerts && Anomalies ({alerts.Count})";

            _dgvAlerts.SuspendLayout();
            try
            {
                _dgvAlerts.Rows.Clear();
                foreach (var a in alerts)
                {
                    string metric = a.Rule == AlertRuleKind.WindowVolumeBurst || a.Rule == AlertRuleKind.SingleFileHammering
                        ? $"{FormatBytes(a.WindowBytesWritten)} ({FormatRate(a.CurrentBytesPerSecond)})"
                        : $"{FormatRate(a.CurrentBytesPerSecond)} ({a.WindowOperations} ops)";

                    int idx = _dgvAlerts.Rows.Add(
                        a.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"),
                        a.Severity.ToString(),
                        a.Rule.ToString(),
                        a.ProcessName,
                        a.ProcessId,
                        metric,
                        a.FilePath ?? "—",
                        a.Message);

                    var row = _dgvAlerts.Rows[idx];
                    row.Tag = a;
                    if (a.Severity == AlertSeverity.Critical)
                    {
                        row.DefaultCellStyle.BackColor = _theme.CriticalBg;
                        row.DefaultCellStyle.ForeColor = _theme.CriticalText;
                    }
                    else if (a.Severity == AlertSeverity.Warning)
                    {
                        row.DefaultCellStyle.BackColor = _theme.WarningBg;
                        row.DefaultCellStyle.ForeColor = _theme.WarningText;
                    }
                }
            }
            finally
            {
                _dgvAlerts.ResumeLayout();
            }
        }

        private void RefreshDrivesTab(TimeframeOption timeframe)
        {
            var driveStats = _aggregator.GetDriveStatsSnapshot(timeframe).ToDictionary(d => d.DiskNumber);
            var physicalDrives = _driveInventory.GetDrives();

            _dgvDrives.SuspendLayout();
            try
            {
                _dgvDrives.Rows.Clear();
                foreach (var d in physicalDrives)
                {
                    driveStats.TryGetValue(d.DiskNumber, out var stats);
                    _dgvDrives.Rows.Add(
                        d.DiskNumber,
                        d.DriveLetters.Count > 0 ? string.Join(", ", d.DriveLetters) : "—",
                        d.MediaLabel,
                        d.Model,
                        FormatRate(stats?.WindowBytesPerSecond ?? 0),
                        FormatBytes(stats?.WindowBytesWritten ?? 0),
                        FormatBytes(stats?.TotalBytesWritten ?? 0));
                }

                if (driveStats.TryGetValue(-1, out var unmapped))
                {
                    _dgvDrives.Rows.Add(
                        "—",
                        "Other",
                        "Virtual / Network",
                        "Unmapped / Virtual Volume",
                        FormatRate(unmapped.WindowBytesPerSecond),
                        FormatBytes(unmapped.WindowBytesWritten),
                        FormatBytes(unmapped.TotalBytesWritten));
                }
            }
            finally
            {
                _dgvDrives.ResumeLayout();
            }

            ulong today = _dailyTracker.GetTodayBytes();
            ulong week = _dailyTracker.GetLastNDaysBytes(7);
            ulong month = _dailyTracker.GetLastNDaysBytes(30);
            _lblDailySummary.Text =
                $"Daily SSD Write History  —  Today: {FormatBytes(today)}   |   Last 7 days: {FormatBytes(week)}   |   Last 30 days: {FormatBytes(month)}";

            _dgvDailyHistory.SuspendLayout();
            try
            {
                _dgvDailyHistory.Rows.Clear();
                string todayStr = DateTime.Now.ToString("yyyy-MM-dd");
                foreach (var (date, bytes) in _dailyTracker.GetRecentDays(30))
                {
                    string note = date == todayStr ? "Today (active)" : string.Empty;
                    _dgvDailyHistory.Rows.Add(date, FormatBytes(bytes), note);
                }
            }
            finally
            {
                _dgvDailyHistory.ResumeLayout();
            }
        }

        private void TogglePause()
        {
            _isPaused = !_isPaused;
            if (_etwMonitor != null)
                _etwMonitor.IsPaused = _isPaused;

            _btnPause.Text = _isPaused ? "Resume" : "Pause";
            _trayTogglePauseItem.Text = _isPaused ? "Resume Monitoring" : "Pause Monitoring";
            _statusEtw.Text = _isPaused ? "ETW: Paused" : "ETW: Live (PID 4 Cache Attribution Active)";
            _statusEtw.ForeColor = _isPaused ? _theme.WarningText : _theme.SuccessText;

            UpdateIcons(_isPaused ? TrayBadgeState.Paused : TrayBadgeState.Normal);
        }

        private void ResetStats()
        {
            _aggregator.Reset();
            _detector.ResetState();
            _dailyTracker.NotifyReset();
            _sessionPeakBps = 0;
            _selectedProcessKey = null;
            RefreshDashboard();
        }

        private void ExportCsvReport()
        {
            using var sfd = new SaveFileDialog
            {
                Title = "Export SSDWatch Write Report",
                Filter = "CSV files (*.csv)|*.csv",
                FileName = $"SSDWatch_Report_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
            };

            if (sfd.ShowDialog(this) != DialogResult.OK)
                return;

            var timeframe = GetCurrentTimeframe();
            var driveFilter = GetCurrentDriveFilter();
            var procs = _aggregator.GetProcessSnapshot(timeframe, driveFilter);
            var files = _aggregator.GetSnapshot(timeframe, driveFilter);

            var sb = new StringBuilder();
            sb.AppendLine($"# SSDWatch Report - Generated {DateTime.Now:O} - Timeframe: {timeframe.ToDisplayName()}");
            sb.AppendLine("Type,Process,PID,Drive,FilePath,WindowBytes,WindowRateBps,WindowOps,SessionTotalBytes,ViaWindowsCacheBytes,LastWriteUtc");

            foreach (var p in procs)
            {
                sb.AppendLine(string.Join(",",
                    "Process",
                    CsvEscape(p.ProcessName),
                    p.ProcessId,
                    "",
                    CsvEscape(p.ExecutablePath ?? ""),
                    p.WindowBytesWritten,
                    p.Recent10sBytesPerSecond.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
                    p.WindowWriteOperations,
                    p.TotalBytesWritten,
                    p.WindowAttributedFromSystemBytes,
                    p.LastWriteUtc == DateTime.MinValue ? "" : p.LastWriteUtc.ToString("O")));
            }

            foreach (var f in files)
            {
                sb.AppendLine(string.Join(",",
                    "File",
                    CsvEscape(f.ProcessName),
                    f.ProcessId,
                    CsvEscape(f.DriveLetter ?? ""),
                    CsvEscape(f.FilePath ?? ""),
                    f.WindowBytesWritten,
                    f.WindowBytesPerSecond.ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
                    f.WindowWriteOperations,
                    f.TotalBytesWritten,
                    f.WindowAttributedFromSystemBytes,
                    f.LastWriteUtc == DateTime.MinValue ? "" : f.LastWriteUtc.ToString("O")));
            }

            File.WriteAllText(sfd.FileName, sb.ToString(), Encoding.UTF8);
            MessageBox.Show($"Exported {procs.Count} processes and {files.Count} files to:\n{sfd.FileName}",
                "SSDWatch Export", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OpenSettingsDialog()
        {
            using var dlg = new SettingsForm(_settings, _theme);
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                _settings = dlg.ResultSettings;
                _settingsStore.Save(_settings);
                _detector.UpdateSettings(_settings.Alerts);

                if (_etwMonitor != null)
                    _etwMonitor.TrackingMode = _settings.TrackingMode;

                ApplySettingsToControls();
                ApplyTheme(_settings.DarkMode ? ThemePalette.Dark : ThemePalette.Light);
                RefreshDashboard();
                PopulateAdvisoriesGrid();
            }
        }

        private void MuteProcess(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
                return;

            if (!_settings.Alerts.MutedProcesses.Any(s => s.Equals(processName, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.Alerts.MutedProcesses.Add(processName);
                _settingsStore.Save(_settings);
                _detector.UpdateSettings(_settings.Alerts);
                MessageBox.Show($"Alerts muted for \"{processName}\". You can manage muted processes in Settings.",
                    "SSDWatch", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void RestoreFromBackground()
        {
            if (!Visible)
                Show();

            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;

            Activate();
            BringToFront();
            RefreshDashboard();
        }

        private void ExitApplication()
        {
            _allowClose = true;
            Close();
        }

        protected override async void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowClose && _settings.MinimizeToTrayOnClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (_settings.ShowBackgroundHintOnMinimize && !_shownMinimizeHint)
                {
                    _shownMinimizeHint = true;
                    trayIcon.ShowBalloonTip(
                        3000,
                        "SSDWatch running in background",
                        "SSDWatch continues monitoring SSD writes and alerts. Double-click this icon to reopen, or right-click to exit.",
                        ToolTipIcon.Info);
                }
                return;
            }

            if (_isStopping)
            {
                base.OnFormClosing(e);
                return;
            }

            e.Cancel = true;
            _isStopping = true;
            monitorTimer.Stop();

            try
            {
                ulong finalTotal = 0;
                foreach (var p in _aggregator.GetProcessSnapshot(TimeframeOption.Session, DriveFilter.All))
                    finalTotal = unchecked(finalTotal + p.TotalBytesWritten);
                _dailyTracker.RecordSessionTotal(finalTotal, forceSave: true);
                _settingsStore.Save(_settings);

                _activateWaitHandle?.Unregister(null);
                _activateWaitHandle = null;

                _etwCts?.Cancel();
                if (_etwMonitor != null)
                    await _etwMonitor.StopAsync();
                if (_etwReaderTask != null)
                    await _etwReaderTask;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Shutdown error: {ex}");
            }
            finally
            {
                _etwCts?.Dispose();
                _etwCts = null;
                trayIcon.Visible = false;

                foreach (var bmp in _processIconCache.Values)
                    bmp.Dispose();
                _processIconCache.Clear();
                _defaultProcessIcon?.Dispose();
                _currentTrayIcon?.Dispose();
                _currentWindowIcon?.Dispose();
            }

            _allowClose = true;
            Close();
        }

        private Bitmap GetProcessIcon(string processName, string? executablePath)
        {
            string key = !string.IsNullOrWhiteSpace(executablePath) ? executablePath : processName;
            if (_processIconCache.TryGetValue(key, out var cached))
                return cached;

            Bitmap? result = null;
            if (!string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath))
            {
                try
                {
                    using var icon = Icon.ExtractAssociatedIcon(executablePath);
                    if (icon != null)
                        result = new Bitmap(icon.ToBitmap(), new Size(Dp(16), Dp(16)));
                }
                catch { }
            }

            if (result != null)
            {
                _processIconCache[key] = result;
                return result;
            }

            if (_defaultProcessIcon == null)
            {
                var bmp = new Bitmap(16, 16);
                using var g = Graphics.FromImage(bmp);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using var brush = new SolidBrush(Color.FromArgb(148, 163, 184));
                g.FillRectangle(brush, 2, 2, 12, 12);
                _defaultProcessIcon = bmp;
            }

            return _defaultProcessIcon;
        }

        private static void OpenSelectedFileLocation(BufferedDataGridView grid, int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= grid.Rows.Count)
                return;

            if (grid.Rows[rowIndex].Tag is FileWriteStats f)
                OpenPathInExplorer(f.FilePath);
        }

        private static void OpenPathInExplorer(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try
            {
                if (File.Exists(path))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                    return;
                }

                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                }
            }
            catch { }
        }

        private static IEnumerable<ProcessWriteStats> SortProcesses(
            IEnumerable<ProcessWriteStats> source,
            string column,
            SortDirection dir)
        {
            bool asc = dir == SortDirection.Ascending;
            return column switch
            {
                "Process" => asc ? source.OrderBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase) : source.OrderByDescending(p => p.ProcessName, StringComparer.OrdinalIgnoreCase),
                "PID" => asc ? source.OrderBy(p => p.ProcessId) : source.OrderByDescending(p => p.ProcessId),
                "Rate10s" => asc ? source.OrderBy(p => p.Recent10sBytesPerSecond) : source.OrderByDescending(p => p.Recent10sBytesPerSecond),
                "WindowOps" => asc ? source.OrderBy(p => p.WindowWriteOperations) : source.OrderByDescending(p => p.WindowWriteOperations),
                "TotalBytes" => asc ? source.OrderBy(p => p.TotalBytesWritten) : source.OrderByDescending(p => p.TotalBytesWritten),
                "Share" => asc ? source.OrderBy(p => p.WindowBytesWritten) : source.OrderByDescending(p => p.WindowBytesWritten),
                "ViaCache" => asc ? source.OrderBy(p => p.WindowAttributedFromSystemBytes) : source.OrderByDescending(p => p.WindowAttributedFromSystemBytes),
                "Files" => asc ? source.OrderBy(p => p.ActiveFileCount) : source.OrderByDescending(p => p.ActiveFileCount),
                _ => asc ? source.OrderBy(p => p.WindowBytesWritten) : source.OrderByDescending(p => p.WindowBytesWritten)
            };
        }

        private static IEnumerable<FileWriteStats> SortFiles(
            IEnumerable<FileWriteStats> source,
            string column,
            SortDirection dir)
        {
            bool asc = dir == SortDirection.Ascending;
            return column switch
            {
                "FilePath" => asc ? source.OrderBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase) : source.OrderByDescending(f => f.FilePath, StringComparer.OrdinalIgnoreCase),
                "Process" => asc ? source.OrderBy(f => f.ProcessName, StringComparer.OrdinalIgnoreCase) : source.OrderByDescending(f => f.ProcessName, StringComparer.OrdinalIgnoreCase),
                "Drive" => asc ? source.OrderBy(f => f.DriveLetter, StringComparer.OrdinalIgnoreCase) : source.OrderByDescending(f => f.DriveLetter, StringComparer.OrdinalIgnoreCase),
                "Rate" => asc ? source.OrderBy(f => f.WindowBytesPerSecond) : source.OrderByDescending(f => f.WindowBytesPerSecond),
                "WindowOps" => asc ? source.OrderBy(f => f.WindowWriteOperations) : source.OrderByDescending(f => f.WindowWriteOperations),
                "TotalBytes" => asc ? source.OrderBy(f => f.TotalBytesWritten) : source.OrderByDescending(f => f.TotalBytesWritten),
                "ViaCache" => asc ? source.OrderBy(f => f.WindowAttributedFromSystemBytes) : source.OrderByDescending(f => f.WindowAttributedFromSystemBytes),
                "LastWrite" => asc ? source.OrderBy(f => f.LastWriteUtc) : source.OrderByDescending(f => f.LastWriteUtc),
                _ => asc ? source.OrderBy(f => f.WindowBytesWritten) : source.OrderByDescending(f => f.WindowBytesWritten)
            };
        }

        private static void ToggleSort(ref string currentCol, ref SortDirection currentDir, string clickedCol)
        {
            if (currentCol == clickedCol)
            {
                currentDir = currentDir == SortDirection.Descending
                    ? SortDirection.Ascending
                    : SortDirection.Descending;
            }
            else
            {
                currentCol = clickedCol;
                currentDir = SortDirection.Descending;
            }
        }

        private static BufferedDataGridView CreateStyledGrid()
        {
            var grid = new BufferedDataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                ReadOnly = true,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BorderStyle = BorderStyle.None,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                EnableHeadersVisualStyles = false,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single,
                ColumnHeadersHeight = 32,
                RowTemplate = { Height = 26 }
            };

            grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 8.75f, FontStyle.Bold);
            grid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            grid.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

            return grid;
        }

        private static void AddCol(
            DataGridView grid,
            string name,
            string header,
            int fillWeight)
        {
            int idx = grid.Columns.Add(name, header);
            var col = grid.Columns[idx];
            col.FillWeight = fillWeight;
            col.SortMode = DataGridViewColumnSortMode.Programmatic;
            col.MinimumWidth = 56;
            var align = LeftAlignedColumns.Contains(name)
                ? DataGridViewContentAlignment.MiddleLeft
                : DataGridViewContentAlignment.MiddleCenter;
            col.HeaderCell.Style.Alignment = align;
            col.DefaultCellStyle.Alignment = align;
            if (align == DataGridViewContentAlignment.MiddleLeft)
            {
                col.DefaultCellStyle.Padding = new Padding(6, 0, 4, 0);
                col.HeaderCell.Style.Padding = new Padding(6, 0, 4, 0);
            }
        }

        private static readonly HashSet<string> LeftAlignedColumns = new(StringComparer.Ordinal)
        {
            "Process", "FilePath", "File", "Name", "Message", "Model", "Rule", "Notes", "Source"
        };

        private Panel CreateKpiCard(
            string title,
            string value,
            string subtitle,
            out Label valueLabel,
            out Label subLabel)
        {
            var card = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(10, 8, 10, 6),
                Margin = new Padding(0, 0, 6, 0)
            };
            card.Paint += (_, e) =>
            {
                using var pen = new Pen(_theme.Border);
                e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
            };

            var lblTitle = new Label
            {
                Text = title,
                Dock = DockStyle.Top,
                Height = 18,
                Font = new Font("Segoe UI", 8f, FontStyle.Bold)
            };

            valueLabel = new Label
            {
                Text = value,
                Dock = DockStyle.Top,
                Height = 38,
                Font = new Font("Segoe UI", 14.5f, FontStyle.Bold),
                AutoEllipsis = true
            };

            subLabel = new Label
            {
                Text = subtitle,
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 8.5f),
                AutoEllipsis = true
            };

            card.Controls.Add(subLabel);
            card.Controls.Add(valueLabel);
            card.Controls.Add(lblTitle);
            _kpiCards.Add(card);
            return card;
        }

        private Label MakeToolbarLabel(string text)
        {
            var lbl = new Label
            {
                Text = text,
                AutoSize = true,
                Margin = new Padding(0, 6, 2, 0)
            };
            _toolbarLabels.Add(lbl);
            return lbl;
        }

        private Button MakeToolbarButton(string text, int width)
        {
            var btn = new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(width, 28),
                Padding = new Padding(8, 0, 8, 0),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Margin = new Padding(0, 1, 8, 4)
            };
            _toolbarButtons.Add(btn);
            return btn;
        }

        private static (int ProcessId, long StartTicks) GetProcessKey(ProcessWriteStats process)
        {
            return (process.ProcessId, process.ProcessStartTimeUtc?.Ticks ?? 0);
        }

        private static string FormatRate(double bytesPerSecond)
        {
            if (bytesPerSecond <= 0)
                return "0 B/s";

            return $"{FormatBytes((ulong)bytesPerSecond)}/s";
        }

        private static string FormatBytes(ulong bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unit = 0;

            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return unit == 0 ? $"{value:F0} B" : $"{value:F2} {units[unit]}";
        }

        private static string GetAppVersion()
        {
            string? v = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;

            if (string.IsNullOrEmpty(v))
                return "?";

            int plus = v.IndexOf('+');
            if (plus >= 0 && v.Length > plus + 8)
                v = v[..(plus + 8)];

            return v;
        }

        private static string CsvEscape(string s)
        {
            if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
                return $"\"{s.Replace("\"", "\"\"")}\"";
            return s;
        }
    }
}
