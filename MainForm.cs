using System.Diagnostics;
using TapeLadyCaptureSuite.Controls;
using TapeLadyCaptureSuite.Models;
using TapeLadyCaptureSuite.Services;
using TapeLadyCaptureSuite.Services.Capture;

namespace TapeLadyCaptureSuite;

internal sealed partial class MainForm : Form
{
    private readonly PreviewService _previewService = new();
    private DirectShowPreviewSession? _directShowPreviewSession;
    private readonly RecordingService _recordingService = new();
    private readonly ReviewWorkQueue _reviewWorkQueue;
    private readonly System.Windows.Forms.Timer _recordingTimer = new();
    private readonly System.Windows.Forms.Timer _fileTimer = new();
    private readonly System.Windows.Forms.Timer _audioActivityTimer = new();

    private readonly ComboBox _videoDeviceCombo = new();
    private readonly ComboBox _audioDeviceCombo = new();
    private readonly ComboBox _inputCombo = new();
    private readonly PictureBox _previewBox = new();
    private readonly Panel _openCvPreviewContainer = new();
    private readonly Panel _nativePreviewHost = new();
    private readonly Button _startPreviewButton = new();
    private readonly Button _refreshButton = new();
    private readonly Button _installFfmpegButton = new();
    private readonly Button _hardwareDiagnosticsButton = new();
    private readonly Button _recordButton = new();
    private readonly Button _pauseButton = new();
    private readonly Button _stopButton = new();
    private readonly Button _fullScreenButton = new();
    private readonly Button _reviewTrimButton = new();
    private readonly PictureBox _logoBox = new();
    private readonly CheckBox _stopAfterEnabled = new();
    private readonly NumericUpDown _stopAfterHours = new();
    private readonly NumericUpDown _stopAfterMinutes = new();
    private readonly CheckBox _stopAfterBlankEnabled = new();
    private readonly ComboBox _equipmentProfileCombo = new();
    private readonly Button _manageEquipmentButton = new();
    private readonly Button _learnBlankButton = new();
    private readonly NumericUpDown _stopAfterBlankHours = new();
    private readonly NumericUpDown _stopAfterBlankMinutes = new();
    private readonly Button _browseButton = new();
    private readonly ComboBox _customerText = new();
    private readonly ComboBox _projectCombo = new();
    private readonly Button _manageCustomersButton = new();
    private readonly TextBox _tapeLabelText = new();
    private readonly Button _nextUnlabeledButton = new();
    private readonly TextBox _saveFolderText = new();
    private readonly Label _statusText = new();
    private readonly StatusLamp _statusLamp = new();
    private readonly Label _audioStatusText = new();
    private readonly Label _audioLevelsText = new();
    private readonly Label _timerText = new();
    private readonly Label _resolutionText = new();
    private readonly Label _fileSizeText = new();
    private readonly Label _droppedFramesText = new();
    private readonly Label _engineText = new();

    private DateTime _recordingStarted;
    private TimeSpan _pausedDuration;
    private DateTime? _pauseStarted;
    private CaptureUiState _captureState = CaptureUiState.Ready;
    private Form? _fullScreenForm;
    private string? _activeOutputPath;
    private string? _ffmpegPath;
    private Customer? _activeRecordingCustomer;
    private CustomerProject? _activeRecordingProject;
    private string? _activeRecordingTapeTitle;
    private CaptureHistoryItem? _activeRewriteHistoryItem;
    private string? _activeReplacementOriginalBackupPath;
    private bool _closing;
    private bool _autoStopRequested;
    private bool _contentDetected;
    private DateTime _lastBlankSample;
    private DateTime _lastBlankDiagnosticsLogUtc;
    private string? _lastBlankDiagnosticsState;
    private double? _lastBlankMeanLuminance;
    private double? _lastBlankStandardDeviation;
    private bool? _lastBlankClassification;
    private Size _lastBlankFrameSize;
    private DateTime _lastAudioActivityUtc;
    private DateTime? _previewAudioMonitoringStartedUtc;
    private bool _audioActivityDetected;
    private bool _audioSelectionNeedsConfirmation;
    private readonly List<BlankScreenProfile> _blankProfiles = [];
    private readonly List<BlankEquipmentProfile> _equipmentProfiles = [];
    private readonly List<BlankEquipmentSelection> _equipmentSelections = [];
    private bool _legacyBlankProfilesMigrated;
    private bool _refreshingEquipmentProfiles;
    private readonly BlankScreenTimer _blankTimer = new();
    private readonly List<BlankFrameFeatures> _calibrationFrames = [];
    private readonly List<AudioMeasurement> _calibrationAudio = [];
    private string? _calibrationName;
    private Guid? _calibrationEquipmentId;
    private bool _calibrationConfirming;
    private BlankFrameFeatures? _previousBlankFrame;
    private long _lastClassifiedFrameTicks;
    private long _quietAudioSinceTicks;
    private long _leftQuietSinceTicks;
    private long _rightQuietSinceTicks;
    private int _recordingPreviewPending;
    private BlankClassification _blankClassification;
    private Guid? _classifiedBlankProfile;

    private static readonly TimeSpan BlankSampleInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan BlankDiagnosticsLogInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FreshRecordingPreviewFrameMaximumAge = TimeSpan.FromSeconds(3);
    private const long MaximumBlankDiagnosticsLogSize = 256 * 1024;
    private static readonly object BlankDiagnosticsLogLock = new();
    private const long MaximumPreviewStartDiagnosticsLogSize = 256 * 1024;
    private static readonly object PreviewStartDiagnosticsLogLock = new();
    private const int AudioActivityThreshold = 2;
    private static readonly TimeSpan AudioIdleWarningDelay = TimeSpan.FromSeconds(5);

    private enum CaptureUiState
    {
        Ready,
        Preview,
        Recording,
        Paused,
        Finalizing
    }

    public MainForm()
    {
        _reviewWorkQueue = new ReviewWorkQueue(() => _captureState is CaptureUiState.Recording
            or CaptureUiState.Paused or CaptureUiState.Finalizing);
        Text = "Tape Lady Capture Suite";
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Maximized;
        MinimumSize = new Size(1280, 780);
        Size = new Size(1580, 900);
        BackColor = Color.FromArgb(34, 36, 39);
        ForeColor = Color.Gainsboro;
        Font = new Font("Segoe UI", 10F);
        KeyPreview = true;

        BuildInterface();
        WireEvents();
        _reviewWorkQueue.Completed += ReviewWorkQueue_Completed;

        _recordingTimer.Interval = 250;
        _recordingTimer.Tick += (_, _) => UpdateRecordingClock();

        _fileTimer.Interval = 1000;
        _fileTimer.Tick += (_, _) => UpdateRecordingStatistics();

        _audioActivityTimer.Interval = 500;
        _audioActivityTimer.Tick += (_, _) => UpdateAudioActivityStatus();
        _audioActivityTimer.Start();
        StartQualityScheduler();

        Shown += async (_, _) =>
        {
            _saveFolderText.Text = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                "Tape Lady Captures");

            RefreshFfmpegStatus();
            RefreshDevices();
            RestoreWorkflowState();
            await StartSelectedPreviewAsync();
        };

        FormClosing += MainForm_FormClosing;
    }

    private void BuildInterface()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(12),
            BackColor = BackColor
        };

        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 104));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 126));

        root.Controls.Add(BuildHeader(), 0, 0);
        root.Controls.Add(BuildDeviceBar(), 0, 1);
        root.Controls.Add(BuildJobBar(), 0, 2);
        root.Controls.Add(BuildPreviewPanel(), 0, 3);
        root.Controls.Add(BuildStatusBar(), 0, 4);
        root.Controls.Add(BuildTransportBar(), 0, 5);

        Controls.Add(root);
    }

    private Control BuildHeader()
    {
        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(18, 19, 21),
            Padding = new Padding(18, 10, 18, 10)
        };

        using var sourceLogo = LoadCaptureSuiteLogo();
        _logoBox.Image = new Bitmap(sourceLogo);
        _logoBox.SizeMode = PictureBoxSizeMode.Zoom;
        _logoBox.BackColor = Color.Transparent;
        _logoBox.Size = new Size(330, 60);
        _logoBox.Location = new Point(18, 8);
        _logoBox.Anchor = AnchorStyles.Left | AnchorStyles.Top;

        var station = new Label
        {
            AutoSize = true,
            Text = $"Capture Station: {Environment.MachineName}",
            ForeColor = Color.Silver,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Location = new Point(0, 14)
        };

        station.Left = panel.ClientSize.Width - station.Width - 190;

        ConfigureSmallButton(_reviewTrimButton, "Review & Trim");
        _reviewTrimButton.Dock = DockStyle.None;
        _reviewTrimButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _reviewTrimButton.Size = new Size(150, 34);
        _reviewTrimButton.Location = new Point(panel.ClientSize.Width - 168, 18);

        panel.Controls.Add(_logoBox);
        panel.Controls.Add(station);
        panel.Controls.Add(_reviewTrimButton);

        panel.Resize += (_, _) =>
        {
            station.Left = panel.ClientSize.Width - station.Width - 190;
            _reviewTrimButton.Left = panel.ClientSize.Width - _reviewTrimButton.Width - 18;
        };

        return panel;
    }

    private static Bitmap LoadCaptureSuiteLogo()
    {
        var fileName = Path.Combine("Assets", "TapeLadyCaptureSuiteLogo.png");
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, fileName),
            Path.Combine(Directory.GetCurrentDirectory(), fileName)
        };

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var level = 0; level < 5 && directory.Parent is not null; level++)
        {
            directory = directory.Parent;
            candidates.Add(Path.Combine(directory.FullName, fileName));
        }

        var path = candidates.FirstOrDefault(File.Exists);
        if (path is null)
        {
            throw new FileNotFoundException(
                "The TLCS header logo was not found at Assets\\TapeLadyCaptureSuiteLogo.png.",
                fileName);
        }

        using var image = Image.FromFile(path);
        return new Bitmap(image);
    }

    private Control BuildDeviceBar()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 11,
            RowCount = 2,
            Padding = new Padding(10, 6, 10, 6),
            BackColor = Color.FromArgb(52, 55, 59)
        };

        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 55));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 94));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 155));

        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));

        AddBarLabel(panel, "Video", 0);
        AddBarLabel(panel, "Audio Source", 2);
        AddBarLabel(panel, "Input", 4);
        _audioStatusText.Dock = DockStyle.Fill;
        _audioStatusText.Text = "AUDIO: SELECT SOURCE";
        _audioStatusText.ForeColor = Color.Goldenrod;
        _audioStatusText.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
        _audioStatusText.TextAlign = ContentAlignment.MiddleRight;
        panel.Controls.Add(_audioStatusText, 6, 0);
        panel.SetColumnSpan(_audioStatusText, 5);

        ConfigureCombo(_videoDeviceCombo);
        ConfigureCombo(_audioDeviceCombo);
        ConfigureCombo(_inputCombo);

        _inputCombo.Items.AddRange(["Composite / RCA", "S-Video"]);
        _inputCombo.SelectedIndex = 0;

        panel.Controls.Add(_videoDeviceCombo, 1, 1);
        panel.Controls.Add(_audioDeviceCombo, 3, 1);
        panel.Controls.Add(_inputCombo, 5, 1);

        ConfigureSmallButton(_refreshButton, "Refresh");
        ConfigureSmallButton(_startPreviewButton, "Start");
        ConfigureSmallButton(_fullScreenButton, "Full Screen");
        ConfigureSmallButton(_installFfmpegButton, "Install FFmpeg");
        ConfigureSmallButton(_hardwareDiagnosticsButton, "Hardware Diagnostics");

        panel.Controls.Add(_refreshButton, 6, 1);
        panel.Controls.Add(_startPreviewButton, 7, 1);
        panel.Controls.Add(_fullScreenButton, 8, 1);
        panel.Controls.Add(_installFfmpegButton, 9, 1);
        panel.Controls.Add(_hardwareDiagnosticsButton, 10, 1);

        return panel;
    }

    private Control BuildJobBar()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 7,
            RowCount = 4,
            Padding = new Padding(10, 8, 10, 8),
            BackColor = Color.FromArgb(42, 44, 47)
        };

        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 62));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 37));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));

        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 16));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));

        AddJobLabel(panel, "Customer", 0);
        AddJobLabel(panel, "Project", 2);
        AddJobLabel(panel, "Tape Title", 4);

        ConfigureCombo(_customerText);
        _customerText.DropDownStyle = ComboBoxStyle.DropDownList;
        _customerText.AutoCompleteMode = AutoCompleteMode.None;
        _customerText.AutoCompleteSource = AutoCompleteSource.None;
        ConfigureCombo(_projectCombo);
        _projectCombo.DropDownStyle = ComboBoxStyle.DropDownList;
        ConfigureTextBox(_tapeLabelText);
        ConfigureSmallButton(_nextUnlabeledButton, "Next Unlabeled");
        ConfigureTextBox(_saveFolderText);

        panel.Controls.Add(_customerText, 1, 1);
        panel.Controls.Add(_projectCombo, 3, 1);
        panel.Controls.Add(_tapeLabelText, 5, 1);

        ConfigureSmallButton(_manageCustomersButton, "Customers / Projects");
        ConfigureSmallButton(_browseButton, "Browse...");
        panel.Controls.Add(_manageCustomersButton, 7, 1);

        AddJobLabel(panel, "Save Folder", 0);
        panel.Controls.Add(_saveFolderText, 0, 3);
        panel.SetColumnSpan(_saveFolderText, 6);
        panel.Controls.Add(_browseButton, 6, 3);

        return panel;
    }

    private static void AddJobLabel(TableLayoutPanel panel, string text, int column)
    {
        panel.Controls.Add(
            new Label
            {
                Text = text,
                AutoSize = true,
                ForeColor = Color.Silver,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                Anchor = AnchorStyles.Left | AnchorStyles.Bottom
            },
            column,
            0);
    }

    private static void ConfigureTextBox(TextBox textBox)
    {
        textBox.Dock = DockStyle.Fill;
        textBox.BackColor = Color.FromArgb(27, 29, 31);
        textBox.ForeColor = Color.WhiteSmoke;
        textBox.BorderStyle = BorderStyle.FixedSingle;
        textBox.Margin = new Padding(0, 2, 8, 3);
    }

    private static void AddBarLabel(TableLayoutPanel panel, string text, int column)
    {
        panel.Controls.Add(
            new Label
            {
                Text = text,
                AutoSize = true,
                ForeColor = Color.Silver,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                Anchor = AnchorStyles.Left | AnchorStyles.Bottom
            },
            column,
            0);
    }

    private static void ConfigureCombo(ComboBox combo)
    {
        combo.Dock = DockStyle.Fill;
        combo.DropDownStyle = ComboBoxStyle.DropDownList;
        combo.FlatStyle = FlatStyle.Flat;
        combo.BackColor = Color.FromArgb(30, 32, 35);
        combo.ForeColor = Color.WhiteSmoke;
        combo.Margin = new Padding(0, 0, 8, 0);
    }

    private static void ConfigureSmallButton(Button button, string text)
    {
        button.Text = text;
        button.Dock = DockStyle.Fill;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = Color.FromArgb(112, 116, 122);
        button.BackColor = Color.FromArgb(72, 75, 80);
        button.ForeColor = Color.White;
        button.Margin = new Padding(5, 0, 0, 0);
    }

    private Control BuildPreviewPanel()
    {
        var outer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(8),
            BackColor = Color.FromArgb(12, 13, 14),
            ColumnCount = 1,
            RowCount = 2
        };
        outer.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var previewLabel = new Label
        {
            Text = "LIVE PREVIEW",
            Dock = DockStyle.Fill,
            ForeColor = Color.FromArgb(165, 165, 165),
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            Padding = new Padding(10, 4, 0, 4)
        };

        var previewSurface = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black
        };

        _previewBox.Dock = DockStyle.Fill;
        _previewBox.BackColor = Color.Black;
        _previewBox.SizeMode = PictureBoxSizeMode.Zoom;
        _previewBox.BorderStyle = BorderStyle.FixedSingle;

        _openCvPreviewContainer.Dock = DockStyle.Fill;
        _openCvPreviewContainer.BackColor = Color.Black;
        _openCvPreviewContainer.Controls.Add(_previewBox);

        _nativePreviewHost.Dock = DockStyle.Fill;
        _nativePreviewHost.BackColor = Color.Black;
        _nativePreviewHost.BorderStyle = BorderStyle.FixedSingle;
        _nativePreviewHost.Visible = false;
        _nativePreviewHost.Resize += (_, _) =>
        {
            _directShowPreviewSession?.RecordPreviewHostEvent("Resize", _nativePreviewHost);
            if (_directShowPreviewSession?.IsRunning == true)
            {
                _directShowPreviewSession.Resize(_nativePreviewHost.ClientSize);
            }
        };
        _nativePreviewHost.Paint += (_, e) =>
        {
            DirectShowPreviewSession? previewSession = _directShowPreviewSession;
            if (previewSession is null)
            {
                return;
            }

            previewSession.RecordPreviewHostEvent("Paint", _nativePreviewHost);
            IntPtr hdc = e.Graphics.GetHdc();
            try
            {
                previewSession.RepaintVideo(hdc);
            }
            finally
            {
                e.Graphics.ReleaseHdc(hdc);
            }
        };

        previewSurface.Controls.Add(_openCvPreviewContainer);
        previewSurface.Controls.Add(_nativePreviewHost);
        outer.Controls.Add(previewLabel, 0, 0);
        outer.Controls.Add(previewSurface, 0, 1);

        return outer;
    }

    private Control BuildStatusBar()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 10,
            RowCount = 2,
            Padding = new Padding(16, 8, 16, 6),
            BackColor = Color.FromArgb(45, 47, 50)
        };

        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 32));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 70));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 175));

        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));

        _statusLamp.Anchor = AnchorStyles.Left;
        panel.Controls.Add(_statusLamp, 0, 0);

        _statusText.AutoSize = true;
        _statusText.Font = new Font("Segoe UI Semibold", 14F, FontStyle.Bold);
        _statusText.ForeColor = Color.White;
        _statusText.Anchor = AnchorStyles.Left;
        panel.Controls.Add(_statusText, 1, 0);

        AddStatusCaption(panel, "TIME", 2);
        _timerText.Text = "00:00:00";
        _timerText.AutoSize = true;
        _timerText.Font = new Font("Consolas", 17F, FontStyle.Bold);
        _timerText.ForeColor = Color.White;
        _timerText.Anchor = AnchorStyles.Left;
        panel.Controls.Add(_timerText, 3, 0);

        AddStatusCaption(panel, "FILE", 4);
        _fileSizeText.Text = "0 MB";
        _fileSizeText.AutoSize = true;
        _fileSizeText.ForeColor = Color.WhiteSmoke;
        _fileSizeText.Anchor = AnchorStyles.Left;
        panel.Controls.Add(_fileSizeText, 5, 0);

        AddStatusCaption(panel, "DROPPED", 6);
        _droppedFramesText.Text = "0";
        _droppedFramesText.AutoSize = true;
        _droppedFramesText.ForeColor = Color.WhiteSmoke;
        _droppedFramesText.Anchor = AnchorStyles.Left;
        panel.Controls.Add(_droppedFramesText, 7, 0);

        _resolutionText.Text = "720 × 480 source • 640 × 480 MP4";
        _resolutionText.AutoSize = true;
        _resolutionText.ForeColor = Color.Silver;
        _resolutionText.Anchor = AnchorStyles.Right;
        panel.Controls.Add(_resolutionText, 9, 0);

        _engineText.AutoSize = true;
        _engineText.ForeColor = Color.FromArgb(190, 190, 190);
        _engineText.Font = new Font("Segoe UI", 8.5F);
        _engineText.Anchor = AnchorStyles.Left;
        panel.SetColumnSpan(_engineText, 5);
        panel.Controls.Add(_engineText, 0, 1);
        _audioLevelsText.Dock = DockStyle.Fill;
        _audioLevelsText.ForeColor = Color.Silver;
        _audioLevelsText.Font = new Font("Consolas", 8.5F);
        _audioLevelsText.TextAlign = ContentAlignment.MiddleRight;
        _audioLevelsText.Text = "Audio levels unavailable";
        panel.SetColumnSpan(_audioLevelsText, 5);
        panel.Controls.Add(_audioLevelsText, 5, 1);

        SetUiState(CaptureUiState.Ready);
        return panel;
    }

    private static void AddStatusCaption(
        TableLayoutPanel panel,
        string text,
        int column)
    {
        panel.Controls.Add(
            new Label
            {
                Text = text,
                AutoSize = true,
                ForeColor = Color.Silver,
                Font = new Font("Segoe UI", 8F, FontStyle.Bold),
                Anchor = AnchorStyles.Right
            },
            column,
            0);
    }

    private Control BuildTransportBar()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 7,
            RowCount = 3,
            Padding = new Padding(10, 8, 10, 8),
            BackColor = Color.FromArgb(25, 27, 29)
        };
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));

        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 135));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 135));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 15));

        ConfigureTransportButton(
            _recordButton,
            "●  RECORD",
            Color.FromArgb(139, 34, 38));

        ConfigureTransportButton(
            _pauseButton,
            "Ⅱ  PAUSE",
            Color.FromArgb(78, 82, 87));

        ConfigureTransportButton(
            _stopButton,
            "■  STOP",
            Color.FromArgb(78, 82, 87));

        panel.Controls.Add(_recordButton, 1, 0);
        panel.Controls.Add(_pauseButton, 2, 0);
        panel.Controls.Add(_stopButton, 3, 0);

        var autoStopPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0),
            Padding = new Padding(0, 3, 0, 0)
        };

        ConfigureAutoStopControls();
        autoStopPanel.Controls.Add(_stopAfterEnabled);
        autoStopPanel.Controls.Add(_stopAfterHours);
        autoStopPanel.Controls.Add(CreateAutoStopUnitLabel("hr"));
        autoStopPanel.Controls.Add(_stopAfterMinutes);
        autoStopPanel.Controls.Add(CreateAutoStopUnitLabel("min"));
        autoStopPanel.Controls.Add(_stopAfterBlankEnabled);
        autoStopPanel.Controls.Add(_stopAfterBlankHours);
        autoStopPanel.Controls.Add(CreateAutoStopUnitLabel("hr"));
        autoStopPanel.Controls.Add(_stopAfterBlankMinutes);
        autoStopPanel.Controls.Add(CreateAutoStopUnitLabel("min"));
        panel.Controls.Add(autoStopPanel, 1, 1);
        panel.SetColumnSpan(autoStopPanel, 4);

        var profiles = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        profiles.Controls.Add(new Label { Text = "Equipment:", ForeColor = Color.Silver, AutoSize = true, Margin = new Padding(0, 6, 4, 0) });
        _equipmentProfileCombo.DropDownStyle = ComboBoxStyle.DropDownList;
        _equipmentProfileCombo.Width = 210;
        _equipmentProfileCombo.SelectionChangeCommitted += (_, _) => RememberEquipmentSelection();
        profiles.Controls.Add(_equipmentProfileCombo);
        _learnBlankButton.Text = "Learn Blank Screen";
        _learnBlankButton.AutoSize = true;
        _learnBlankButton.Click += (_, _) => BeginBlankCalibration();
        profiles.Controls.Add(_learnBlankButton);
        _manageEquipmentButton.Text = "Manage...";
        _manageEquipmentButton.AutoSize = true;
        _manageEquipmentButton.Click += (_, _) => ManageEquipment();
        profiles.Controls.Add(_manageEquipmentButton);
        panel.Controls.Add(profiles, 1, 2);
        panel.SetColumnSpan(profiles, 4);

        panel.Controls.Add(
            new Label
            {
                Text = "Space: Record / Pause",
                AutoSize = true,
                ForeColor = Color.Gray,
                Anchor = AnchorStyles.Right
            },
            5,
            0);

        return panel;
    }

    private static Label CreateAutoStopUnitLabel(string unit)
    {
        return new Label
        {
            Text = unit,
            AutoSize = true,
            ForeColor = Color.Silver,
            Margin = new Padding(2, 6, 0, 0)
        };
    }

    private void ConfigureAutoStopControls()
    {
        _stopAfterEnabled.Text = "Stop after";
        _stopAfterEnabled.AutoSize = true;
        _stopAfterEnabled.ForeColor = Color.WhiteSmoke;
        _stopAfterEnabled.Margin = new Padding(0, 5, 4, 0);

        ConfigureDurationField(_stopAfterHours, 1, 12);
        ConfigureDurationField(_stopAfterMinutes, 15, 59);

        _stopAfterBlankEnabled.Text = "Stop after blank video for";
        _stopAfterBlankEnabled.AutoSize = true;
        _stopAfterBlankEnabled.ForeColor = Color.WhiteSmoke;
        _stopAfterBlankEnabled.Margin = new Padding(12, 5, 4, 0);

        ConfigureDurationField(_stopAfterBlankHours, 0, 12);
        ConfigureDurationField(_stopAfterBlankMinutes, 5, 59);

        _stopAfterEnabled.CheckedChanged += (_, _) =>
            EnsureMinimumAutoStopDuration(
                _stopAfterEnabled,
                _stopAfterHours,
                _stopAfterMinutes);
        _stopAfterBlankEnabled.CheckedChanged += (_, _) =>
        {
            EnsureMinimumAutoStopDuration(
                _stopAfterBlankEnabled,
                _stopAfterBlankHours,
                _stopAfterBlankMinutes);
            if (!_stopAfterBlankEnabled.Checked)
            {
                ResetBlankEvidence();
                return;
            }
            if (GetSelectedBlankProfiles().Count == 0)
            {
                _stopAfterBlankEnabled.Checked = false;
                MessageBox.Show(this, "Select equipment and learn a blank screen before enabling blank auto-stop.",
                    "Enable Blank Auto-Stop", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (MessageBox.Show(this,
                    "Automatic blank stop can mistake silent, stationary footage for a standby screen. Use it only with the selected equipment. Continue?",
                    "Enable Blank Auto-Stop", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                _stopAfterBlankEnabled.Checked = false;
            }
        };
        _stopAfterHours.ValueChanged += (_, _) =>
            EnsureMinimumAutoStopDuration(
                _stopAfterEnabled,
                _stopAfterHours,
                _stopAfterMinutes);
        _stopAfterMinutes.ValueChanged += (_, _) =>
            EnsureMinimumAutoStopDuration(
                _stopAfterEnabled,
                _stopAfterHours,
                _stopAfterMinutes);
        _stopAfterBlankHours.ValueChanged += (_, _) =>
            EnsureMinimumAutoStopDuration(
                _stopAfterBlankEnabled,
                _stopAfterBlankHours,
                _stopAfterBlankMinutes);
        _stopAfterBlankMinutes.ValueChanged += (_, _) =>
            EnsureMinimumAutoStopDuration(
                _stopAfterBlankEnabled,
                _stopAfterBlankHours,
                _stopAfterBlankMinutes);
    }

    private static void ConfigureDurationField(
        NumericUpDown field,
        decimal defaultValue,
        decimal maximum)
    {
        field.Minimum = 0;
        field.Maximum = maximum;
        field.Value = defaultValue;
        field.Width = 42;
        field.DecimalPlaces = 0;
        field.Increment = 1;
        field.TextAlign = HorizontalAlignment.Center;
        field.Margin = new Padding(0, 2, 0, 0);
        field.ValueChanged += (_, _) => field.Text = field.Value.ToString("00");
        field.Text = field.Value.ToString("00");
    }

    private static void ConfigureTransportButton(
        Button button,
        string text,
        Color color)
    {
        button.Text = text;
        button.Dock = DockStyle.Fill;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = ControlPaint.Light(color);
        button.FlatAppearance.BorderSize = 1;
        button.BackColor = color;
        button.ForeColor = Color.White;
        button.Font = new Font("Segoe UI Semibold", 11F, FontStyle.Bold);
        button.Margin = new Padding(6, 0, 6, 0);
    }

    private void WireEvents()
    {
        _refreshButton.Click += (_, _) =>
        {
            RefreshFfmpegStatus();
            RefreshDevices();
        };

        _installFfmpegButton.Click += async (_, _) => await InstallFfmpegAsync();
        _hardwareDiagnosticsButton.Click += (_, _) =>
        {
            using var diagnosticsForm = new HardwareDiagnosticsForm(
                () => _directShowPreviewSession?.Vmr9DiagnosticsReport
                    ?? "No active preview graph is available from this window.");
            diagnosticsForm.ShowDialog(this);
        };

        _startPreviewButton.Click += async (_, _) =>
        {
            if (_captureState is CaptureUiState.Recording
                or CaptureUiState.Paused
                or CaptureUiState.Finalizing)
            {
                return;
            }

            if (IsPreviewRunning)
            {
                await StopPreviewAsync();
            }
            else
            {
                await StartSelectedPreviewAsync();
            }
        };

        _videoDeviceCombo.SelectionChangeCommitted += async (_, _) =>
        {
            RefreshAudioSources();
            RefreshBlankProfiles();

            if (IsPreviewRunning)
            {
                await StartSelectedPreviewAsync();
            }
        };

        _audioDeviceCombo.SelectionChangeCommitted += (_, _) =>
        {
            _audioSelectionNeedsConfirmation = false;
            RefreshBlankProfiles();
            UpdateAudioActivityStatus();
        };

        _inputCombo.SelectionChangeCommitted += async (_, _) =>
        {
            RefreshBlankProfiles();
            if (_videoDeviceCombo.SelectedItem is not CaptureDeviceInfo selected ||
                selected.Index < 0)
            {
                return;
            }

            if (IsPreviewRunning)
            {
                await StartSelectedPreviewAsync();
            }
        };

        _recordButton.Click += async (_, _) => await BeginRecordingAsync();
        _pauseButton.Click += async (_, _) => await TogglePauseAsync();
        _stopButton.Click += async (_, _) => await StopRecordingAsync();
        _reviewTrimButton.Click += (_, _) => ShowReviewVideos();
        _fullScreenButton.Click += (_, _) => ShowFullScreenPreview();
        _browseButton.Click += (_, _) => BrowseForSaveFolder();
        _manageCustomersButton.Click += (_, _) => ShowCustomerProjectManager();
        _nextUnlabeledButton.Click += (_, _) => UseNextUnlabeledTitle();
        _customerText.SelectionChangeCommitted += (_, _) => SelectCustomerFromCombo();
        _projectCombo.SelectionChangeCommitted += (_, _) => SelectProjectFromCombo();

        _previewService.FrameReady += PreviewService_FrameReady;
        _previewService.PreviewError += (_, message) =>
            SafeBeginInvoke(() =>
            {
                SetUiState(CaptureUiState.Ready);
                MessageBox.Show(
                    this,
                    message,
                    "Preview Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            });

        _recordingService.PreviewFrameReady += RecordingService_PreviewFrameReady;

        _recordingService.StatisticsChanged += (_, _) =>
            SafeBeginInvoke(UpdateRecordingStatistics);

        _recordingService.RecordingError += (_, message) =>
            SafeBeginInvoke(() =>
            {
                MessageBox.Show(
                    this,
                    message,
                    "Recording Engine",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            });

        WireWorkflowEvents();
        KeyDown += MainForm_KeyDown;
    }

    private void RefreshFfmpegStatus()
    {
        _ffmpegPath = FfmpegLocator.Find();
        var available = !string.IsNullOrWhiteSpace(_ffmpegPath);

        _installFfmpegButton.Visible = !available;
        _engineText.Text = available
            ? $"Recording engine ready: {Path.GetFileName(_ffmpegPath)}"
            : "FFmpeg recording engine is not installed. Click Install FFmpeg before recording.";

        _engineText.ForeColor = available
            ? Color.FromArgb(175, 210, 175)
            : Color.FromArgb(245, 190, 105);
    }

    private async Task InstallFfmpegAsync()
    {
        _installFfmpegButton.Enabled = false;
        _engineText.Text =
            "Installing FFmpeg with Windows Package Manager. Follow the installer window...";

        try
        {
            var exitCode = await FfmpegLocator.InstallWithWingetAsync();
            RefreshFfmpegStatus();

            if (_ffmpegPath is null)
            {
                MessageBox.Show(
                    this,
                    $"The installer finished with code {exitCode}, but FFmpeg was not found yet. " +
                    "Close and reopen Tape Lady Capture Suite.",
                    "FFmpeg Installation",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            else
            {
                MessageBox.Show(
                    this,
                    "FFmpeg is installed and the recording engine is ready.",
                    "FFmpeg Installation",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                ex.Message,
                "Unable to Install FFmpeg",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        finally
        {
            _installFfmpegButton.Enabled = true;
        }
    }

    private void RefreshDevices()
    {
        var priorVideo = _videoDeviceCombo.SelectedItem?.ToString();
        var priorAudio = _audioDeviceCombo.SelectedItem as AudioSourceInfo;

        _videoDeviceCombo.BeginUpdate();
        _videoDeviceCombo.Items.Clear();

        foreach (var device in DeviceService.GetVideoDevices())
        {
            _videoDeviceCombo.Items.Add(device);
        }

        _videoDeviceCombo.EndUpdate();

        if (_videoDeviceCombo.Items.Count == 0)
        {
            _videoDeviceCombo.Items.Add(
                new CaptureDeviceInfo(-1, "No video devices found", string.Empty));
        }

        SelectPreferredVideoDevice(_videoDeviceCombo, priorVideo);

        RefreshAudioSources(priorAudio);
    }

    private void RefreshAudioSources(AudioSourceInfo? previous = null)
    {
        previous ??= _audioDeviceCombo.SelectedItem as AudioSourceInfo;

        _audioDeviceCombo.BeginUpdate();
        _audioDeviceCombo.Items.Clear();
        _audioDeviceCombo.Items.Add(new AudioSourceInfo(
            AudioSourceKind.None,
            "(No audio)",
            string.Empty));

        if (_videoDeviceCombo.SelectedItem is CaptureDeviceInfo videoDevice &&
            videoDevice.Index >= 0)
        {
            foreach (var pinName in DeviceService.GetVideoDeviceAudioPins(videoDevice))
            {
                _audioDeviceCombo.Items.Add(new AudioSourceInfo(
                    AudioSourceKind.VideoDevicePin,
                    $"Audio Pin Source ({videoDevice.Name} - {pinName})",
                    videoDevice.Name,
                    pinName));
            }
        }

        var audioDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var deviceName in DeviceService.GetAudioCaptureDevices())
        {
            audioDevices.Add(deviceName);
        }

        if (!string.IsNullOrWhiteSpace(_ffmpegPath))
        {
            foreach (var deviceName in DeviceService.GetFfmpegAudioCaptureDevices(_ffmpegPath))
            {
                audioDevices.Add(deviceName);
            }
        }

        foreach (var deviceName in audioDevices.OrderBy(name => name))
        {
            _audioDeviceCombo.Items.Add(new AudioSourceInfo(
                AudioSourceKind.WindowsDevice,
                deviceName,
                deviceName));
        }

        _audioDeviceCombo.EndUpdate();
        if (previous is not null && TrySelectAudioSource(_audioDeviceCombo, previous))
        {
            _audioSelectionNeedsConfirmation = false;
        }
        else
        {
            SelectNoAudioSource();
            _audioSelectionNeedsConfirmation = previous is not null && previous.Kind != AudioSourceKind.None;
        }
        UpdateAudioActivityStatus();
    }

    private static void SelectPreferredVideoDevice(
        ComboBox combo,
        string? previous)
    {
        if (TrySelectText(combo, previous))
        {
            return;
        }

        var preferredWords = new[]
        {
            "EZCAP", "USB Video", "Video Grabber", "AV TO USB", "OEM Device"
        };

        for (var index = 0; index < combo.Items.Count; index++)
        {
            var name = combo.Items[index]?.ToString() ?? string.Empty;
            if (preferredWords.Any(word =>
                    name.Contains(word, StringComparison.OrdinalIgnoreCase)))
            {
                combo.SelectedIndex = index;
                return;
            }
        }

        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private void RestorePreferredAudioSource(
        AudioSourcePreference? preferredSource,
        string? legacyDisplayName)
    {
        if (preferredSource is not null && TrySelectAudioSource(_audioDeviceCombo, preferredSource))
        {
            _audioSelectionNeedsConfirmation = false;
            UpdateAudioActivityStatus();
            return;
        }

        if (preferredSource is null && !string.IsNullOrWhiteSpace(legacyDisplayName))
        {
            var matches = _audioDeviceCombo.Items
                .OfType<AudioSourceInfo>()
                .Where(source => string.Equals(source.DisplayName, legacyDisplayName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 1 && TrySelectAudioSource(_audioDeviceCombo, matches[0]))
            {
                _audioSelectionNeedsConfirmation = false;
                UpdateAudioActivityStatus();
                return;
            }
        }

        SelectNoAudioSource();
        _audioSelectionNeedsConfirmation = preferredSource is not null || !string.IsNullOrWhiteSpace(legacyDisplayName);
        UpdateAudioActivityStatus();
    }

    private static bool TrySelectAudioSource(ComboBox combo, AudioSourceInfo source)
    {
        for (int index = 0; index < combo.Items.Count; index++)
        {
            if (combo.Items[index] is AudioSourceInfo candidate &&
                candidate.Kind == source.Kind &&
                string.Equals(candidate.DeviceName, source.DeviceName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.PinName, source.PinName, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = index;
                return true;
            }
        }

        return false;
    }

    private static bool TrySelectAudioSource(ComboBox combo, AudioSourcePreference source)
    {
        for (int index = 0; index < combo.Items.Count; index++)
        {
            if (combo.Items[index] is AudioSourceInfo candidate && source.Matches(candidate))
            {
                combo.SelectedIndex = index;
                return true;
            }
        }

        return false;
    }

    private void SelectNoAudioSource()
    {
        for (int index = 0; index < _audioDeviceCombo.Items.Count; index++)
        {
            if (_audioDeviceCombo.Items[index] is AudioSourceInfo { Kind: AudioSourceKind.None })
            {
                _audioDeviceCombo.SelectedIndex = index;
                return;
            }
        }

        _audioDeviceCombo.SelectedIndex = -1;
    }

    private static bool TrySelectText(ComboBox combo, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        for (var index = 0; index < combo.Items.Count; index++)
        {
            if (string.Equals(
                    combo.Items[index]?.ToString(),
                    text,
                    StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = index;
                return true;
            }
        }

        return false;
    }

    private void PreviewSession_AudioLevelChanged(object? sender, AudioLevelEventArgs eventArgs)
    {
        if (_closing || IsDisposed || !IsHandleCreated || eventArgs.Level < AudioActivityThreshold)
        {
            return;
        }

        SafeBeginInvoke(() =>
        {
            if (IsDisposed || !ReferenceEquals(sender, _directShowPreviewSession))
            {
                return;
            }

            _audioActivityDetected = true;
            _lastAudioActivityUtc = DateTime.UtcNow;
            UpdateAudioActivityStatus();
        });
    }

    private bool HasRecentAudioActivity() =>
        _audioActivityDetected && DateTime.UtcNow - _lastAudioActivityUtc < AudioIdleWarningDelay;

    private void UpdateAudioActivityStatus()
    {
        if (IsDisposed)
        {
            return;
        }

        if (_captureState is CaptureUiState.Recording
            or CaptureUiState.Paused
            or CaptureUiState.Finalizing)
        {
            if (_captureState != CaptureUiState.Recording)
            {
                _quietAudioSinceTicks = _leftQuietSinceTicks = _rightQuietSinceTicks = 0;
                _audioLevelsText.Text = "Audio levels unavailable";
                _audioStatusText.Text = "AUDIO: MONITOR PAUSED";
                _audioStatusText.ForeColor = Color.Silver;
                return;
            }

            AudioMeasurement? measurement = _recordingService.LatestAudioMeasurement;
            RecordingAudioAvailability availability = RecordingAudioMonitoring.GetAvailability(
                measurement, FreshRecordingPreviewFrameMaximumAge, GetRecordingElapsed(), AudioIdleWarningDelay);
            if (measurement is null || availability != RecordingAudioAvailability.Available)
            {
                _quietAudioSinceTicks = _leftQuietSinceTicks = _rightQuietSinceTicks = 0;
                _audioLevelsText.Text = "Audio levels unavailable";
                bool waiting = availability == RecordingAudioAvailability.Waiting;
                _audioStatusText.Text = waiting ? "AUDIO: WAITING FOR RECORDING DATA" : "WARNING: AUDIO MONITOR UNAVAILABLE";
                _audioStatusText.ForeColor = waiting ? Color.Silver : Color.OrangeRed;
                return;
            }

            _audioLevelsText.Text = $"L RMS {measurement.LeftRmsDb:0.0} Peak {measurement.LeftPeakDb:0.0}  R RMS {measurement.RightRmsDb:0.0} Peak {measurement.RightPeakDb:0.0} dB";
            if (!measurement.HasMeaningfulActivity)
            {
                if (_quietAudioSinceTicks == 0)
                {
                    _quietAudioSinceTicks = Stopwatch.GetTimestamp();
                }
                bool sustained = Stopwatch.GetElapsedTime(_quietAudioSinceTicks) >= TimeSpan.FromSeconds(10);
                _audioStatusText.Text = sustained ? "WARNING: AUDIO SILENT OR VERY QUIET" : "AUDIO: LISTENING";
                _audioStatusText.ForeColor = sustained ? Color.OrangeRed : Color.Silver;
                return;
            }

            _quietAudioSinceTicks = 0;
            bool leftQuiet = measurement.LeftRmsDb <= -55 && measurement.LeftPeakDb <= -45;
            bool rightQuiet = measurement.RightRmsDb <= -55 && measurement.RightPeakDb <= -45;
            _leftQuietSinceTicks = UpdateQuietChannel(leftQuiet, _leftQuietSinceTicks);
            _rightQuietSinceTicks = UpdateQuietChannel(rightQuiet, _rightQuietSinceTicks);
            if ((_leftQuietSinceTicks != 0 && Stopwatch.GetElapsedTime(_leftQuietSinceTicks) >= TimeSpan.FromSeconds(10)) ||
                (_rightQuietSinceTicks != 0 && Stopwatch.GetElapsedTime(_rightQuietSinceTicks) >= TimeSpan.FromSeconds(10)))
            {
                _audioStatusText.Text = leftQuiet ? "WARNING: LEFT AUDIO SILENT OR QUIET" : "WARNING: RIGHT AUDIO SILENT OR QUIET";
                _audioStatusText.ForeColor = Color.OrangeRed;
                return;
            }
            _audioStatusText.Text = $"AUDIO L {measurement.LeftRmsDb:0} dB / {measurement.LeftPeakDb:0} peak  R {measurement.RightRmsDb:0} dB / {measurement.RightPeakDb:0} peak";
            _audioStatusText.ForeColor = Color.LightGreen;
            return;
        }

        _audioLevelsText.Text = "Recording audio levels unavailable";
        if (_audioSelectionNeedsConfirmation)
        {
            _audioStatusText.Text = "AUDIO: SELECT SOURCE";
            _audioStatusText.ForeColor = Color.Goldenrod;
            return;
        }

        if (_audioDeviceCombo.SelectedItem is not AudioSourceInfo { Kind: not AudioSourceKind.None })
        {
            _audioStatusText.Text = "AUDIO: SELECT SOURCE";
            _audioStatusText.ForeColor = Color.Goldenrod;
            return;
        }

        DirectShowPreviewSession? previewSession = _directShowPreviewSession;
        if (previewSession is null || !previewSession.IsRunning)
        {
            _audioStatusText.Text = "AUDIO: WAITING FOR PREVIEW";
            _audioStatusText.ForeColor = Color.Silver;
            return;
        }

        if (!_previewAudioMonitoringStartedUtc.HasValue ||
            DateTime.UtcNow - _previewAudioMonitoringStartedUtc.Value < AudioIdleWarningDelay)
        {
            _audioStatusText.Text = "AUDIO: WAITING FOR PREVIEW";
            _audioStatusText.ForeColor = Color.Silver;
            return;
        }

        if (!previewSession.IsAudioConnected || !HasRecentAudioActivity())
        {
            _audioStatusText.Text = "NO AUDIO DETECTED (EZCAP)";
            _audioStatusText.ForeColor = Color.Goldenrod;
            return;
        }

        _audioStatusText.Text = "AUDIO: ACTIVE (EZCAP PREVIEW)";
        _audioStatusText.ForeColor = Color.FromArgb(150, 205, 155);
    }

    private static long UpdateQuietChannel(bool quiet, long started) =>
        !quiet ? 0 : started == 0 ? Stopwatch.GetTimestamp() : started;

    private async Task StartSelectedPreviewAsync()
    {
        if (_videoDeviceCombo.SelectedItem is not CaptureDeviceInfo device ||
            device.Index < 0)
        {
            SetUiState(CaptureUiState.Ready);
            return;
        }

        VideoInputKind selectedInput = VideoInputKind.Composite;
        AudioSourceInfo? selectedAudioSource = null;
        DirectShowPreviewStartDiagnostics? previewDiagnostics = null;
        DirectShowPreviewSession? previewSessionForDiagnostics = null;

        try
        {
            _startPreviewButton.Enabled = false;
            _statusText.Text = "CONNECTING...";
            _statusLamp.LampColor = Color.Goldenrod;

            await StopActivePreviewEngineAsync();
            ClearPreviewImage();

            selectedInput = _inputCombo.SelectedIndex == 1
                ? VideoInputKind.SVideo
                : VideoInputKind.Composite;
            selectedAudioSource = _audioDeviceCombo.SelectedItem as AudioSourceInfo;

            DeviceService.TrySetVideoInput(
                device,
                selectedInput,
                out var inputMessage);

            if (UseNativeDirectShowPreview(device))
            {
                _openCvPreviewContainer.Visible = false;
                _nativePreviewHost.Visible = true;
                _nativePreviewHost.CreateControl();
                var previewSession = new DirectShowPreviewSession();
                _directShowPreviewSession = previewSession;
                previewSessionForDiagnostics = previewSession;
                previewSession.AudioLevelChanged += PreviewSession_AudioLevelChanged;
                previewDiagnostics = new DirectShowPreviewStartDiagnostics(
                    device.Name,
                    device.DevicePath,
                    DirectShowRendererMode.Vmr9Windowless,
                    startedAfterPreviousStop: false,
                    _nativePreviewHost);
                await previewSession.StartAsync(
                    device.DevicePath,
                    _nativePreviewHost.Handle,
                    _nativePreviewHost.ClientSize,
                    DirectShowRendererMode.Vmr9Windowless,
                    previewDiagnostics);

                _engineText.Text =
                    $"Native DirectShow / VMR9 • {inputMessage} • Video: {previewSession.VideoStandardDescription} • Format: {previewSession.VideoFormatDescription}";
                _fullScreenButton.Enabled = false;
                _audioActivityDetected = false;
                _lastAudioActivityUtc = DateTime.MinValue;
                _previewAudioMonitoringStartedUtc = DateTime.UtcNow;
                UpdateAudioActivityStatus();
            }
            else
            {
                _nativePreviewHost.Visible = false;
                _openCvPreviewContainer.Visible = true;
                await _previewService.StartAsync(device.Index);

                _engineText.Text = $"OpenCV fallback • {inputMessage}";
                _fullScreenButton.Enabled = true;
            }
            _engineText.ForeColor = Color.FromArgb(190, 195, 200);

            _startPreviewButton.Text = "Stop";
            SetUiState(CaptureUiState.Preview);
        }
        catch (Exception ex)
        {
            string diagnosticLogPath = PersistPreviewStartDiagnostics(
                ex,
                previewDiagnostics,
                previewSessionForDiagnostics,
                device,
                selectedInput,
                selectedAudioSource);
            await StopActivePreviewEngineAsync();
            SetUiState(CaptureUiState.Ready);
            MessageBox.Show(
                this,
                $"{ex.Message}\r\n\r\nPreview diagnostics: {diagnosticLogPath}",
                "Unable to Start Preview",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        finally
        {
            _startPreviewButton.Enabled = true;
        }
    }

    private static string PersistPreviewStartDiagnostics(
        Exception exception,
        DirectShowPreviewStartDiagnostics? diagnostics,
        DirectShowPreviewSession? previewSession,
        CaptureDeviceInfo device,
        VideoInputKind selectedInput,
        AudioSourceInfo? selectedAudioSource)
    {
        var logFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TapeLady",
            "CaptureSuite");
        var logPath = Path.Combine(logFolder, "preview-start-diagnostics.log");
        string graphReport = previewSession?.Vmr9DiagnosticsReport
            ?? diagnostics?.BuildReport("No DirectShow graph report was available.")
            ?? "No DirectShow diagnostics were created.";
        string entry =
            $"{DateTime.UtcNow:O} | preview startup failure{Environment.NewLine}" +
            $"phase={diagnostics?.CurrentPhase ?? "not started"}{Environment.NewLine}" +
            $"exceptionType={exception.GetType().FullName}{Environment.NewLine}" +
            $"message={exception.Message}{Environment.NewLine}" +
            $"stackTrace={exception.StackTrace ?? "<none>"}{Environment.NewLine}" +
            $"innerException={exception.InnerException?.ToString() ?? "<none>"}{Environment.NewLine}" +
            $"videoDeviceName={device.Name}{Environment.NewLine}" +
            $"videoDevicePath={device.DevicePath}{Environment.NewLine}" +
            $"selectedInput={selectedInput}{Environment.NewLine}" +
            $"selectedAudioSource={selectedAudioSource?.DisplayName ?? "<none>"}; " +
            $"kind={selectedAudioSource?.Kind.ToString() ?? "<none>"}; " +
            $"device={selectedAudioSource?.DeviceName ?? "<none>"}; " +
            $"pin={selectedAudioSource?.PinName ?? "<none>"}{Environment.NewLine}" +
            $"exception={exception}{Environment.NewLine}" +
            $"directShowDiagnostics={Environment.NewLine}{graphReport}{Environment.NewLine}" +
            $"---{Environment.NewLine}";

        try
        {
            lock (PreviewStartDiagnosticsLogLock)
            {
                Directory.CreateDirectory(logFolder);
                if (File.Exists(logPath) &&
                    new FileInfo(logPath).Length >= MaximumPreviewStartDiagnosticsLogSize)
                {
                    File.WriteAllText(logPath, string.Empty);
                }

                File.AppendAllText(logPath, entry);
            }
        }
        catch (Exception writeException)
        {
            Debug.WriteLine($"Preview startup diagnostics could not be written to {logPath}: {writeException}");
        }

        return logPath;
    }

    private async Task StopPreviewAsync()
    {
        _startPreviewButton.Enabled = false;
        _statusText.Text = "STOPPING...";
        _statusLamp.LampColor = Color.Goldenrod;

        await StopActivePreviewEngineAsync();
        ClearPreviewImage();
        _nativePreviewHost.Visible = false;
        _openCvPreviewContainer.Visible = true;
        _fullScreenButton.Enabled = true;

        _startPreviewButton.Text = "Start";
        SetUiState(CaptureUiState.Ready);
        _startPreviewButton.Enabled = true;
    }

    private async Task BeginRecordingAsync()
    {
        if (_captureState == CaptureUiState.Paused)
        {
            await ResumeRecordingAsync();
            return;
        }

        if (_captureState != CaptureUiState.Preview)
        {
            return;
        }
        if (_stateLoadFailed)
        {
            MessageBox.Show(this, "Recording is disabled because saved application data could not be loaded.", "Saved Data Unavailable", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        RefreshFfmpegStatus();

        if (string.IsNullOrWhiteSpace(_ffmpegPath))
        {
            MessageBox.Show(
                this,
                "Install FFmpeg before recording. Use the Install FFmpeg button at the top.",
                "Recording Engine Required",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        if (_videoDeviceCombo.SelectedItem is not CaptureDeviceInfo videoDevice ||
            videoDevice.Index < 0)
        {
            MessageBox.Show(
                this,
                "Select a video capture device.",
                "Video Device Required",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        var audioSource = _audioDeviceCombo.SelectedItem as AudioSourceInfo;
        if (audioSource is null || audioSource.Kind == AudioSourceKind.None)
        {
            string message = _audioSelectionNeedsConfirmation
                ? "The previously saved audio source could not be resolved. TLCS will record video without audio if you continue.\n\nSelect an audio source before recording, or continue anyway?"
                : "No audio source is selected. TLCS will record video without audio if you continue.\n\nContinue recording anyway?";
            if (MessageBox.Show(
                    this,
                    message,
                    "No Audio Source Selected",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(_tapeLabelText.Text))
        {
            _tapeLabelText.Focus();
            MessageBox.Show(
                this,
                "Enter the tape label before recording. This becomes the MP4 filename.",
                "Tape Label Required",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        if (SelectedCustomer is null || SelectedProject is null)
        {
            MessageBox.Show(
                this,
                "Select a customer and project before recording.",
                "Customer and Project Required",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        if (SelectedProject.IsCompleted)
        {
            MessageBox.Show(
                this,
                "This project is completed. Reopen Project in Customers / Projects before recording another tape.",
                "Project Complete",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        if (!TryPrepareRecordingOutput(out var outputPath))
        {
            return;
        }

        try
        {
            LockRecordingControls(true);
            await SuspendQualityWorkAsync();

            await StopActivePreviewEngineAsync();
            ClearPreviewImage();
            _nativePreviewHost.Visible = false;
            _openCvPreviewContainer.Visible = true;
            _fullScreenButton.Enabled = true;

            _activeOutputPath = outputPath;
            _activeRecordingCustomer = SelectedCustomer;
            _activeRecordingProject = SelectedProject;
            _activeRecordingTapeTitle = _tapeLabelText.Text;
            _pausedDuration = TimeSpan.Zero;
            _pauseStarted = null;
            CreatePendingCapture(outputPath, audioSource is { Kind: not AudioSourceKind.None });

            await _recordingService.StartSessionAsync(
                _ffmpegPath,
                videoDevice.Name,
                audioSource,
                outputPath);

            _recordingStarted = DateTime.Now;
            ResetAutoStopState();
            _recordingTimer.Start();
            _fileTimer.Start();
            SetUiState(CaptureUiState.Recording);
        }
        catch (Exception ex)
        {
            _activeOutputPath = null;
            _activeRecordingCustomer = null;
            _activeRecordingProject = null;
            _activeRecordingTapeTitle = null;
            _activeRewriteHistoryItem = null;
            _activeReplacementOriginalBackupPath = null;
            SetUiState(CaptureUiState.Ready);

            MessageBox.Show(
                this,
                ex.Message,
                "Unable to Start Recording",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);

            await StartSelectedPreviewAsync();
        }
        finally
        {
            _qualitySuspended = false;
            LockRecordingControls(false);
        }
    }

    private async Task TogglePauseAsync()
    {
        if (_captureState == CaptureUiState.Recording)
        {
            await PauseRecordingAsync();
        }
        else if (_captureState == CaptureUiState.Paused)
        {
            await ResumeRecordingAsync();
        }
    }

    private async Task PauseRecordingAsync()
    {
        try
        {
            LockRecordingControls(true);
            _pauseStarted = DateTime.Now;
            _calibrationName = null;
            _calibrationEquipmentId = null;
            _equipmentProfileCombo.Enabled = true;
            _calibrationFrames.Clear();
            _calibrationAudio.Clear();
            _learnBlankButton.Text = "Learn Blank Screen";
            ResetBlankEvidence();
            await _recordingService.PauseAsync();
            SetUiState(CaptureUiState.Paused);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                ex.Message,
                "Unable to Pause",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        finally
        {
            LockRecordingControls(false);
        }
    }

    private async Task ResumeRecordingAsync()
    {
        try
        {
            LockRecordingControls(true);
            ResetBlankEvidence();

            if (_pauseStarted.HasValue)
            {
                _pausedDuration += DateTime.Now - _pauseStarted.Value;
                _pauseStarted = null;
            }
            await _recordingService.ResumeAsync();
            SetUiState(CaptureUiState.Recording);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                ex.Message,
                "Unable to Resume",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        finally
        {
            LockRecordingControls(false);
        }
    }

    private async Task StopRecordingAsync()
    {
        if (_captureState is not CaptureUiState.Recording
            and not CaptureUiState.Paused)
        {
            return;
        }

        string? savedPath = null;
        var recordingSaved = false;

        try
        {
            LockRecordingControls(true);
            SetUiState(CaptureUiState.Finalizing);

            if (_pauseStarted.HasValue)
            {
                _pausedDuration += DateTime.Now - _pauseStarted.Value;
                _pauseStarted = null;
            }

            _recordingTimer.Stop();
            _fileTimer.Stop();

            savedPath = await _recordingService.StopSessionAsync(RecordPromotionReady);
            recordingSaved = true;
            _activeOutputPath = savedPath;
            _tapeLabelText.Clear();
            UpdateRecordingStatistics();
            CompleteActiveQueueItem(savedPath);
        }
        catch (Exception ex)
        {
            var message = recordingSaved
                ? $"Recording saved successfully at:{Environment.NewLine}{savedPath}{Environment.NewLine}{Environment.NewLine}" +
                  $"Post-save workflow update failed: {ex.Message}"
                : ex.Message;
            MessageBox.Show(
                this,
                message,
                recordingSaved
                    ? "Recording Saved, Workflow Update Failed"
                    : "Unable to Finalize Recording",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        finally
        {
            _stopAfterBlankEnabled.Checked = false;
            _activeOutputPath = null;
            _activeRecordingCustomer = null;
            _activeRecordingProject = null;
            _activeRecordingTapeTitle = null;
            _activeRewriteHistoryItem = null;
            _activeReplacementOriginalBackupPath = null;
            ClearPreviewImage();
            SetUiState(CaptureUiState.Ready);
            LockRecordingControls(false);
            try
            {
                await StartSelectedPreviewAsync();
            }
            catch (Exception ex)
            {
                var message = recordingSaved
                    ? $"Recording saved successfully at:{Environment.NewLine}{savedPath}{Environment.NewLine}{Environment.NewLine}" +
                      $"Preview restart failed: {ex.Message}"
                    : $"Preview restart failed after recording finalization: {ex.Message}";
                MessageBox.Show(
                    this,
                    message,
                    "Preview Restart Failed",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
    }

    private void ResetAutoStopState()
    {
        _autoStopRequested = false;
        _contentDetected = false;
        _calibrationName = null;
        _calibrationEquipmentId = null;
        _equipmentProfileCombo.Enabled = true;
        _calibrationFrames.Clear();
        _calibrationAudio.Clear();
        _learnBlankButton.Text = "Learn Blank Screen";
        _quietAudioSinceTicks = 0;
        _lastBlankSample = DateTime.MinValue;
        _lastBlankDiagnosticsLogUtc = DateTime.MinValue;
        _lastBlankDiagnosticsState = null;
        _lastBlankMeanLuminance = null;
        _lastBlankStandardDeviation = null;
        _lastBlankClassification = null;
        _lastBlankFrameSize = Size.Empty;
        ResetBlankEvidence();
        _engineText.Text = "Waiting for picture...";
    }

    private async Task CheckAutoStopAsync()
    {
        if (_autoStopRequested || _captureState != CaptureUiState.Recording)
        {
            return;
        }

        var elapsed = GetRecordingElapsed();
        if (_stopAfterEnabled.Checked &&
            elapsed >= TimeSpan.FromMinutes(GetStopAfterMinutes()))
        {
            _autoStopRequested = true;
            await StopRecordingAsync();
            return;
        }

        if (!_stopAfterBlankEnabled.Checked)
        {
            return;
        }

        DrainBlankAudio();
        string? blocked = BlankMonitoringBlockReason(_classifiedBlankProfile, false);
        if (blocked is not null && _blankTimer.IsActive)
        {
            _blankTimer.Reset();
            WriteBlankDiagnostics("timer reset: " + blocked);
        }

        if (_blankTimer.ShouldStop(_contentDetected, HasFreshBlankEvidence(),
                TimeSpan.FromMinutes(GetBlankStopAfterMinutes()), Stopwatch.GetTimestamp()))
        {
            _autoStopRequested = true;
            WriteBlankDiagnostics("auto-stop triggered");
            await StopRecordingAsync();
        }
    }

    private TimeSpan GetRecordingElapsed()
    {
        var now = _pauseStarted ?? DateTime.Now;
        var elapsed = now - _recordingStarted - _pausedDuration;
        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
    }

    private void UpdateAutoStopStatus()
    {
        if (_captureState is not CaptureUiState.Recording
            and not CaptureUiState.Paused
            and not CaptureUiState.Finalizing)
        {
            return;
        }

        if (_calibrationName is not null)
        {
            _engineText.Text = $"Learning standby: {_calibrationFrames.Count} / 10 video, {_calibrationAudio.Count} / 5 audio samples";
            return;
        }
        if (!_stopAfterBlankEnabled.Checked)
        {
            _engineText.Text = "Auto stop: blank monitoring off";
            return;
        }

        UpdateBlankMonitorDiagnosticsStatus();
    }

    private static string FormatDuration(TimeSpan duration)
    {
        return $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
    }

    private TimeSpan GetBlankElapsed()
    {
        return _blankTimer.GetElapsed(Stopwatch.GetTimestamp());
    }

    private int GetStopAfterMinutes() =>
        GetTotalMinutes(_stopAfterHours, _stopAfterMinutes);

    private int GetBlankStopAfterMinutes() =>
        GetTotalMinutes(_stopAfterBlankHours, _stopAfterBlankMinutes);

    private static int GetTotalMinutes(
        NumericUpDown hours,
        NumericUpDown minutes)
    {
        return checked((int)(hours.Value * 60 + minutes.Value));
    }

    private static void EnsureMinimumAutoStopDuration(
        CheckBox enabled,
        NumericUpDown hours,
        NumericUpDown minutes)
    {
        if (enabled.Checked && hours.Value == 0 && minutes.Value == 0)
        {
            minutes.Value = 1;
        }
    }

    private string BuildOutputPath()
    {
        return BuildOutputPath(SelectedCustomer!, SelectedProject!, _tapeLabelText.Text);
    }

    private string BuildOutputPath(Customer customer, CustomerProject project, string tapeTitle)
    {
        var baseFolder = string.IsNullOrWhiteSpace(_saveFolderText.Text)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                "Tape Lady Captures")
            : _saveFolderText.Text.Trim();

        var customerFolder = SanitizeFileName(customer.FullName);
        var projectFolder = SanitizeFileName(project.DisplayName);
        var tape = SanitizeFileName(tapeTitle);

        var folder = string.IsNullOrWhiteSpace(customerFolder)
            ? baseFolder
            : Path.Combine(baseFolder, customerFolder, projectFolder);

        return Path.Combine(folder, $"{tape}.mp4");
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(
            value.Select(character =>
                    invalid.Contains(character) || "\\/:*?\"<>|".Contains(character) ? '_' : character)
                .ToArray());

        cleaned = cleaned.TrimEnd(' ', '.');
        if (string.IsNullOrEmpty(cleaned))
        {
            throw new InvalidOperationException("The tape title does not produce a valid Windows filename.");
        }

        var reservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };
        return reservedNames.Contains(cleaned) ? $"_{cleaned}" : cleaned;
    }

    private bool TryPrepareRecordingOutput(out string outputPath)
    {
        outputPath = string.Empty;
        _activeRewriteHistoryItem = null;
        _activeReplacementOriginalBackupPath = null;

        while (true)
        {
            var title = _tapeLabelText.Text;
            string finishedPath;
            try
            {
                finishedPath = BuildOutputPath();
                outputPath = CaptureFileLayout.OriginalPath(finishedPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Invalid Tape Title", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }

            var titleDuplicate = _historyItems.FirstOrDefault(item =>
                item.ProjectId == SelectedProject!.Id &&
                string.Equals(item.TapeLabel, title, StringComparison.OrdinalIgnoreCase));
            string originalPath = outputPath;
            var pathDuplicate = _historyItems.FirstOrDefault(item =>
                item.ProjectId == SelectedProject!.Id &&
                (string.Equals(item.OutputPath, originalPath, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(item.OutputPath, finishedPath, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(item.FinishedOutputPath, finishedPath, StringComparison.OrdinalIgnoreCase)));
            if (titleDuplicate is not null || pathDuplicate is not null ||
                File.Exists(outputPath) || File.Exists(finishedPath))
            {
                _tapeLabelText.Text = GetSuggestedTitle(title);
                continue;
            }

            return true;
        }
    }

    private bool TryRenameTapeTitle(string title)
    {
        var suggestedTitle = GetSuggestedTitle(title);
        var replacement = PromptForTapeTitle("Rename New Recording", "Tape title:", suggestedTitle);
        if (replacement is null || string.IsNullOrWhiteSpace(replacement))
        {
            return false;
        }

        _tapeLabelText.Text = replacement;
        return true;
    }

    private string GetSuggestedTitle(string title)
    {
        var suffix = 2;
        while (true)
        {
            var candidate = $"{title} {suffix++}";
            var titleExists = _historyItems.Any(item =>
                item.ProjectId == SelectedProject!.Id &&
                string.Equals(item.TapeLabel, candidate, StringComparison.OrdinalIgnoreCase));
            if (titleExists)
            {
                continue;
            }

            try
            {
                string path = BuildOutputPath(SelectedCustomer!, SelectedProject!, candidate);
                if (!File.Exists(path) && !File.Exists(CaptureFileLayout.OriginalPath(path)) &&
                    !_historyItems.Any(item => string.Equals(item.FinishedOutputPath, path, StringComparison.OrdinalIgnoreCase)))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }
    }

    private DuplicateTitleChoice ShowDuplicateTitleDialog(string title, string outputPath)
    {
        using var dialog = new Form
        {
            Text = "Existing Recording",
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(620, 165),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = Color.FromArgb(34, 36, 39),
            ForeColor = Color.WhiteSmoke
        };
        var message = new Label
        {
            Text = $"An existing recording was found for {title} ({Path.GetFileName(outputPath)}). What would you like to do?",
            Location = new Point(16, 20),
            Size = new Size(588, 46),
            ForeColor = Color.WhiteSmoke
        };
        var rewrite = new Button { Text = "Replace Existing Recording", Location = new Point(16, 110), Size = new Size(180, 30) };
        var rename = new Button { Text = "Use New Name", Location = new Point(204, 110), Size = new Size(120, 30) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(528, 110), Size = new Size(76, 30) };
        rewrite.Click += (_, _) => dialog.DialogResult = DialogResult.Yes;
        rename.Click += (_, _) => dialog.DialogResult = DialogResult.Retry;
        dialog.Controls.AddRange([message, rewrite, rename, cancel]);
        dialog.CancelButton = cancel;
        return dialog.ShowDialog() switch
        {
            DialogResult.Yes => DuplicateTitleChoice.RewriteExisting,
            DialogResult.Retry => DuplicateTitleChoice.RenameNewRecording,
            _ => DuplicateTitleChoice.Cancel
        };
    }

    private static string? PromptForTapeTitle(string title, string label, string initialValue)
    {
        using var dialog = new Form
        {
            Text = title,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(420, 140),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = Color.FromArgb(34, 36, 39),
            ForeColor = Color.WhiteSmoke
        };
        var caption = new Label { Text = label, Location = new Point(16, 16), AutoSize = true, ForeColor = Color.WhiteSmoke };
        var input = new TextBox { Text = initialValue, Location = new Point(16, 42), Width = 388 };
        var save = new Button { Text = "Use Title", DialogResult = DialogResult.OK, Location = new Point(248, 92), Width = 75 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(329, 92), Width = 75 };
        dialog.Controls.AddRange([caption, input, save, cancel]);
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        return dialog.ShowDialog() == DialogResult.OK ? input.Text : null;
    }

    private enum DuplicateTitleChoice
    {
        RewriteExisting,
        RenameNewRecording,
        Cancel
    }

    private void BrowseForSaveFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose where Tape Lady Capture Suite saves MP4 files",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(_saveFolderText.Text)
                ? _saveFolderText.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _saveFolderText.Text = dialog.SelectedPath;
        }
    }

    private void UpdateRecordingClock()
    {
        if (_captureState is not CaptureUiState.Recording
            and not CaptureUiState.Paused
            and not CaptureUiState.Finalizing)
        {
            return;
        }

        var elapsed = GetRecordingElapsed();

        _timerText.Text = FormatDuration(elapsed);
        UpdateAutoStopStatus();
        _ = CheckAutoStopAsync();
    }

    private void UpdateRecordingStatistics()
    {
        _droppedFramesText.Text = _recordingService.DroppedFrames.ToString();

        if (!string.IsNullOrWhiteSpace(_activeOutputPath) &&
            File.Exists(_activeOutputPath))
        {
            _fileSizeText.Text = FormatFileSize(new FileInfo(_activeOutputPath).Length);
            return;
        }

        _fileSizeText.Text = _captureState is CaptureUiState.Recording
            or CaptureUiState.Paused
            or CaptureUiState.Finalizing
            ? "Recording..."
            : "0 MB";
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024d:0.0} KB";
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / 1024d / 1024d:0.0} MB";
        }

        return $"{bytes / 1024d / 1024d / 1024d:0.00} GB";
    }

    private void SetUiState(CaptureUiState state)
    {
        _captureState = state;
        _reviewWorkQueue.CaptureStateChanged();

        switch (state)
        {
            case CaptureUiState.Ready:
                _statusText.Text = "READY";
                _statusLamp.LampColor = Color.Gray;
                _recordButton.Enabled = false;
                _pauseButton.Enabled = false;
                _stopButton.Enabled = false;
                _pauseButton.Text = "Ⅱ  PAUSE";
                _timerText.Text = "00:00:00";
                _engineText.Text = string.Empty;
                break;

            case CaptureUiState.Preview:
                _statusText.Text = "PREVIEW";
                _statusLamp.LampColor = Color.LimeGreen;
                _recordButton.Enabled = true;
                _pauseButton.Enabled = false;
                _stopButton.Enabled = false;
                _pauseButton.Text = "Ⅱ  PAUSE";
                break;

            case CaptureUiState.Recording:
                _statusText.Text = "RECORDING";
                _statusLamp.LampColor = Color.Red;
                _recordButton.Enabled = false;
                _pauseButton.Enabled = true;
                _stopButton.Enabled = true;
                _pauseButton.Text = "Ⅱ  PAUSE";
                UpdateAutoStopStatus();
                break;

            case CaptureUiState.Paused:
                _statusText.Text = "PAUSED";
                _statusLamp.LampColor = Color.Goldenrod;
                _recordButton.Enabled = true;
                _pauseButton.Enabled = true;
                _stopButton.Enabled = true;
                _pauseButton.Text = "▶  RESUME";
                UpdateAutoStopStatus();
                break;

            case CaptureUiState.Finalizing:
                _statusText.Text = "SAVING MP4...";
                _statusLamp.LampColor = Color.DeepSkyBlue;
                _recordButton.Enabled = false;
                _pauseButton.Enabled = false;
                _stopButton.Enabled = false;
                _engineText.Text = "Finalizing recording...";
                break;
        }

        var sessionActive = state is CaptureUiState.Recording
            or CaptureUiState.Paused
            or CaptureUiState.Finalizing;

        _videoDeviceCombo.Enabled = !sessionActive;
        _audioDeviceCombo.Enabled = !sessionActive;
        _inputCombo.Enabled = !sessionActive;
        _refreshButton.Enabled = !sessionActive;
        _startPreviewButton.Enabled = !sessionActive;
        _customerText.Enabled = !sessionActive;
        _projectCombo.Enabled = !sessionActive;
        _manageCustomersButton.Enabled = !sessionActive;
        _tapeLabelText.Enabled = !sessionActive;
        _nextUnlabeledButton.Enabled = !sessionActive;
        _saveFolderText.Enabled = !sessionActive;
        _browseButton.Enabled = !sessionActive;
        _reviewTrimButton.Enabled = !sessionActive;
        _stopAfterEnabled.Enabled = !sessionActive;
        _stopAfterHours.Enabled = !sessionActive;
        _stopAfterMinutes.Enabled = !sessionActive;
        _stopAfterBlankEnabled.Enabled = !sessionActive;
        _stopAfterBlankHours.Enabled = !sessionActive;
        _stopAfterBlankMinutes.Enabled = !sessionActive;
        SetWorkflowEditingEnabled(!sessionActive);
        UpdateAudioActivityStatus();
    }

    private void LockRecordingControls(bool locked)
    {
        UseWaitCursor = locked;

        if (locked)
        {
            _recordButton.Enabled = false;
            _pauseButton.Enabled = false;
            _stopButton.Enabled = false;
        }
        else
        {
            SetUiState(_captureState);
        }
    }

    private bool IsPreviewRunning =>
        _previewService.IsRunning || _directShowPreviewSession?.IsRunning == true;

    private static bool UseNativeDirectShowPreview(CaptureDeviceInfo device) =>
        device.Name.Contains("ezcap", StringComparison.OrdinalIgnoreCase);

    private async Task StopActivePreviewEngineAsync()
    {
        await RetireCurrentDirectShowSessionAsync();
        await _previewService.StopAsync();
    }

    private async Task RetireCurrentDirectShowSessionAsync()
    {
        DirectShowPreviewSession? previewSession = _directShowPreviewSession;
        _directShowPreviewSession = null;
        _previewAudioMonitoringStartedUtc = null;
        if (previewSession is null)
        {
            return;
        }

        try
        {
            previewSession.AudioLevelChanged -= PreviewSession_AudioLevelChanged;
            await previewSession.StopAsync();
        }
        finally
        {
            previewSession.Dispose();
        }
    }

    private void PreviewService_FrameReady(object? sender, Bitmap frame)
    {
        DispatchPreviewFrame(frame, false, 0, Stopwatch.GetTimestamp());
    }

    private void RecordingService_PreviewFrameReady(object? sender, RecordingPreviewFrame preview)
    {
        if (Interlocked.CompareExchange(ref _recordingPreviewPending, 1, 0) != 0)
        {
            preview.Image.Dispose();
            return;
        }
        DispatchPreviewFrame(preview.Image, true, preview.SegmentGeneration, preview.Timestamp);
    }

    private void DispatchPreviewFrame(Bitmap frame, bool recordingFrame, long generation, long received)
    {
        if (_closing || IsDisposed || !IsHandleCreated)
        {
            frame.Dispose();
            if (recordingFrame) Interlocked.Exchange(ref _recordingPreviewPending, 0);
            return;
        }

        try
        {
            BeginInvoke((MethodInvoker)(() =>
            {
                try
                {
                    if (recordingFrame && (_captureState != CaptureUiState.Recording ||
                        generation != _recordingService.SegmentGeneration ||
                        Stopwatch.GetElapsedTime(received) > FreshRecordingPreviewFrameMaximumAge))
                    {
                        frame.Dispose();
                        return;
                    }
                    if (!recordingFrame && _captureState == CaptureUiState.Recording)
                    {
                        frame.Dispose();
                        return;
                    }
                    if (recordingFrame)
                    {
                        UpdateBlankDetection(frame, received);
                    }

                    var old = _previewBox.Image;
                    _previewBox.Image = frame;
                    old?.Dispose();

                    if (_fullScreenForm is { IsDisposed: false } &&
                        _fullScreenForm.Controls
                            .OfType<PictureBox>()
                            .FirstOrDefault() is { } fullScreenBox)
                    {
                        var fullOld = fullScreenBox.Image;
                        fullScreenBox.Image = new Bitmap(frame);
                        fullOld?.Dispose();
                    }
                }
                finally
                {
                    if (recordingFrame) Interlocked.Exchange(ref _recordingPreviewPending, 0);
                }
            }));
        }
        catch (InvalidOperationException)
        {
            frame.Dispose();
            if (recordingFrame) Interlocked.Exchange(ref _recordingPreviewPending, 0);
        }
    }

    private void UpdateBlankDetection(Bitmap frame, long received)
    {
        DrainBlankAudio();
        var now = DateTime.Now;
        if (now - _lastBlankSample < BlankSampleInterval)
        {
            return;
        }

        _lastBlankSample = now;
        if (!BlankScreenDetection.HasContinuousFrames(_lastClassifiedFrameTicks, received, FreshRecordingPreviewFrameMaximumAge))
        {
            _previousBlankFrame = null;
            _calibrationFrames.Clear();
            _calibrationAudio.Clear();
            if (_blankTimer.IsActive) WriteBlankDiagnostics("timer reset: video frame gap");
            _blankTimer.Reset();
        }
        BlankFrameFeatures features = BlankScreenDetection.Analyze(frame, _previousBlankFrame);
        _previousBlankFrame = features;
        _lastClassifiedFrameTicks = received;
        CollectCalibrationFrame(features);
        BlankFrameAssessment assessment = BlankScreenDetection.Assess(
            features, GetSelectedBlankProfiles(), _blankTimer.LastProfileId);
        _blankClassification = assessment.Classification;
        _classifiedBlankProfile = assessment.ProfileId;
        if (_blankClassification == BlankClassification.Content)
        {
            _contentDetected = true;
        }

        string? blocked = BlankMonitoringBlockReason(assessment.ProfileId, false);
        bool wasActive = _blankTimer.IsActive;
        _blankTimer.Update(assessment, _contentDetected, blocked is null, 0, received);
        if (wasActive && !_blankTimer.IsActive)
            WriteBlankDiagnostics("timer reset: " + (blocked ?? assessment.Classification.ToString()));

        _lastBlankMeanLuminance = (features.Red + features.Green + features.Blue) / 3;
        _lastBlankStandardDeviation = features.ColorVariation;
        _lastBlankClassification = _blankClassification is BlankClassification.Unknown or BlankClassification.ProfileTransition
            ? null
            : _blankClassification == BlankClassification.BlankCandidate;
        _lastBlankFrameSize = frame.Size;
        WriteBlankDiagnostics(blocked is null ? _blankClassification.ToString() : "blocked: " + blocked);
        UpdateAutoStopStatus();
    }

    private bool HasFreshBlankEvidence()
    {
        return BlankMonitoringBlockReason(_classifiedBlankProfile, true) is null;
    }

    private string? BlankMonitoringBlockReason(Guid? profileId, bool requireStable)
    {
        var profile = GetSelectedBlankProfiles().FirstOrDefault(item => item.Id == profileId);
        string? reason = BlankScreenDetection.BlockReason(_stopAfterBlankEnabled.Checked,
            _calibrationName is not null || _calibrationConfirming, profile,
            _audioDeviceCombo.SelectedItem as AudioSourceInfo, _blankClassification, _lastClassifiedFrameTicks,
            _recordingService.LatestAudioMeasurement, FreshRecordingPreviewFrameMaximumAge, requireStable);
        if (reason is not null) return reason;
        if (!_contentDetected) return "content has not been detected";
        if (_blankClassification == BlankClassification.ProfileTransition && !_blankTimer.IsActive)
            return "waiting for a stable blank screen";
        return null;
    }

    private void DrainBlankAudio()
    {
        bool overflow = _recordingService.TakeBlankAudioOverflow();
        while (_recordingService.TryReadBlankAudio(out BlankAudioEvent? item))
        {
            AudioMeasurement? audio = item?.Measurement;
            bool valid = audio is not null && audio.SegmentGeneration == _recordingService.SegmentGeneration &&
                         audio.IsFresh(FreshRecordingPreviewFrameMaximumAge);
            if (_calibrationName is not null)
            {
                if (!valid || audio!.HasMeaningfulActivity)
                {
                    _calibrationFrames.Clear();
                    _calibrationAudio.Clear();
                }
                else if (_calibrationAudio.Count == 0 || _calibrationAudio[^1].Timestamp != audio!.Timestamp)
                {
                    if (_calibrationAudio.Count > 0 &&
                        (audio!.Timestamp <= _calibrationAudio[^1].Timestamp ||
                         Stopwatch.GetElapsedTime(_calibrationAudio[^1].Timestamp, audio.Timestamp) > FreshRecordingPreviewFrameMaximumAge))
                    {
                        _calibrationFrames.Clear();
                        _calibrationAudio.Clear();
                    }
                    _calibrationAudio.Add(audio!);
                    if (_calibrationAudio.Count > 10) _calibrationAudio.RemoveAt(0);
                }
            }
            if (!_blankTimer.IsActive) continue;
            BlankScreenProfile? profile = GetSelectedBlankProfiles()
                .FirstOrDefault(candidate => candidate.Id == _blankTimer.AudioProfileId);
            string? reason = _blankTimer.ObserveAudio(audio, profile,
                _audioDeviceCombo.SelectedItem as AudioSourceInfo, _recordingService.SegmentGeneration,
                FreshRecordingPreviewFrameMaximumAge);
            if (reason is not null) WriteBlankDiagnostics("timer reset: " + reason);
        }
        if (_recordingService.TakeBlankAudioOverflow() || overflow)
        {
            _blankTimer.Reset();
            _calibrationFrames.Clear();
            _calibrationAudio.Clear();
            WriteBlankDiagnostics("timer reset: audio monitoring queue overflow");
        }
    }

    private void ResetBlankEvidence()
    {
        if (_blankTimer.IsActive) WriteBlankDiagnostics("timer reset: settings or session changed");
        _blankTimer.Reset();
        _lastClassifiedFrameTicks = 0;
        _blankClassification = BlankClassification.Unknown;
        _classifiedBlankProfile = null;
        _previousBlankFrame = null;
    }

    private void RefreshBlankProfiles(BlankEquipmentProfile? selected = null)
    {
        _stopAfterBlankEnabled.Checked = false;
        ResetBlankEvidence();
        _refreshingEquipmentProfiles = true;
        try
        {
            _equipmentProfileCombo.Items.Clear();
            if (_videoDeviceCombo.SelectedItem is not CaptureDeviceInfo device) return;
            string input = _inputCombo.SelectedItem?.ToString() ?? string.Empty;
            foreach (BlankEquipmentProfile equipment in _equipmentProfiles.Where(item =>
                         BlankEquipmentService.Matches(item, device.DevicePath, input)))
                _equipmentProfileCombo.Items.Add(equipment);
            AudioSourceInfo? audio = _audioDeviceCombo.SelectedItem as AudioSourceInfo;
            Guid? saved = _equipmentSelections.LastOrDefault(item =>
                BlankEquipmentService.Matches(item, device.DevicePath, input, audio))?.EquipmentId;
            BlankEquipmentProfile? choice = selected ?? _equipmentProfiles.FirstOrDefault(item => item.Id == saved);
            if (choice is not null && _equipmentProfileCombo.Items.Contains(choice))
                _equipmentProfileCombo.SelectedItem = choice;
        }
        finally { _refreshingEquipmentProfiles = false; }
    }

    private void RememberEquipmentSelection()
    {
        if (_refreshingEquipmentProfiles || _videoDeviceCombo.SelectedItem is not CaptureDeviceInfo device) return;
        _stopAfterBlankEnabled.Checked = false;
        ResetBlankEvidence();
        string input = _inputCombo.SelectedItem?.ToString() ?? string.Empty;
        AudioSourceInfo? audio = _audioDeviceCombo.SelectedItem as AudioSourceInfo;
        if (_equipmentProfileCombo.SelectedItem is BlankEquipmentProfile equipment)
            BlankEquipmentService.RememberSelection(_equipmentSelections, device.DevicePath, input, audio, equipment.Id);
        else
            _equipmentSelections.RemoveAll(item => BlankEquipmentService.Matches(item, device.DevicePath, input, audio));
        PersistWorkflowState();
    }

    private List<BlankScreenProfile> GetSelectedBlankProfiles()
    {
        if (_videoDeviceCombo.SelectedItem is not CaptureDeviceInfo device) return [];
        AudioSourceInfo? source = _audioDeviceCombo.SelectedItem as AudioSourceInfo;
        AudioMeasurement? audio = _recordingService.LatestAudioMeasurement;
        return BlankEquipmentService.ActiveSignatures(_equipmentProfileCombo.SelectedItem as BlankEquipmentProfile,
            device.DevicePath, _inputCombo.SelectedItem?.ToString() ?? string.Empty, source, audio);
    }

    private void BeginBlankCalibration()
    {
        if (_calibrationName is not null)
        {
            _calibrationName = null;
            _calibrationEquipmentId = null;
            _equipmentProfileCombo.Enabled = true;
            _calibrationFrames.Clear();
            _calibrationAudio.Clear();
            _learnBlankButton.Text = "Learn Blank Screen";
            ResetBlankEvidence();
            return;
        }
        if (_captureState != CaptureUiState.Recording || _videoDeviceCombo.SelectedItem is not CaptureDeviceInfo)
        {
            MessageBox.Show(this, "During a test recording, display the playback device's standby screen, then select Learn Blank Screen.", "Learn Blank Screen", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_audioDeviceCombo.SelectedItem is not AudioSourceInfo { Kind: not AudioSourceKind.None })
        {
            MessageBox.Show(this, "Select a recording audio source before learning a blank screen.", "Learn Blank Screen",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_equipmentProfileCombo.SelectedItem is not BlankEquipmentProfile equipment)
        {
            MessageBox.Show(this, "Select an equipment profile first. Use Manage to add one if needed.", "Learn Blank Screen",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _calibrationConfirming = true;
        ResetBlankEvidence();
        DialogResult confirmation;
        try
        {
            confirmation = MessageBox.Show(this,
                $"Is '{equipment.Name}' displaying its genuine blank screen with only normal background audio? Keep it displayed while learning.",
                "Learn Blank Screen", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        }
        finally
        {
            _calibrationConfirming = false;
        }
        if (confirmation != DialogResult.Yes || _captureState != CaptureUiState.Recording)
        {
            return;
        }
        DrainBlankAudio();
        _calibrationName = equipment.Name;
        _calibrationEquipmentId = equipment.Id;
        _equipmentProfileCombo.Enabled = false;
        _calibrationFrames.Clear();
        _calibrationAudio.Clear();
        _learnBlankButton.Text = "Cancel Calibration";
        ResetBlankEvidence();
        _engineText.Text = "Learning standby screen; keep it displayed.";
    }

    private void CollectCalibrationFrame(BlankFrameFeatures frame)
    {
        if (_calibrationName is null || !frame.FrameDifference.HasValue)
        {
            return;
        }
        if (_calibrationAudio.Count > 0 && !_calibrationAudio[^1].IsFresh(FreshRecordingPreviewFrameMaximumAge))
        {
            _calibrationFrames.Clear();
            _calibrationAudio.Clear();
        }
        if (frame.FrameDifference > 3 || frame.ColorVariation > 18 || frame.EdgeDetail > 18)
        {
            _calibrationFrames.Clear();
            _calibrationAudio.Clear();
            return;
        }
        _calibrationFrames.Add(frame);
        if (_calibrationFrames.Count > 10) _calibrationFrames.RemoveAt(0);
        if (_calibrationFrames.Count < 10 || _calibrationAudio.Count < 5)
        {
            return;
        }
        BlankAudioCalibration? audioCalibration = BlankScreenDetection.LearnAudio(
            _calibrationAudio, _audioDeviceCombo.SelectedItem as AudioSourceInfo);
        if (audioCalibration is null)
        {
            _calibrationFrames.Clear();
            _calibrationAudio.Clear();
            _engineText.Text = "Audio too loud or invalid for calibration; waiting for quiet background.";
            return;
        }
        if (_equipmentProfileCombo.SelectedItem is not BlankEquipmentProfile equipment ||
            equipment.Id != _calibrationEquipmentId ||
            _videoDeviceCombo.SelectedItem is not CaptureDeviceInfo device ||
            !BlankEquipmentService.Matches(equipment, device.DevicePath, _inputCombo.SelectedItem?.ToString() ?? string.Empty))
        {
            _calibrationName = null;
            _calibrationEquipmentId = null;
            _equipmentProfileCombo.Enabled = true;
            _calibrationFrames.Clear();
            _calibrationAudio.Clear();
            _learnBlankButton.Text = "Learn Blank Screen";
            MessageBox.Show(this, "The equipment selection changed. The blank screen was not saved.", "Learn Blank Screen",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        int number = 1;
        while (equipment.Signatures.Any(item => string.Equals(item.Name, $"Screen {number}", StringComparison.OrdinalIgnoreCase))) number++;
        var profile = new BlankScreenProfile
        {
            Name = $"Screen {number}",
            VideoDevice = device.DevicePath,
            Input = _inputCombo.SelectedItem?.ToString() ?? string.Empty,
            LearnedAt = DateTime.Now,
            Red = _calibrationFrames.Average(item => item.Red),
            Green = _calibrationFrames.Average(item => item.Green),
            Blue = _calibrationFrames.Average(item => item.Blue),
            ColorVariation = _calibrationFrames.Max(item => item.ColorVariation),
            EdgeDetail = _calibrationFrames.Max(item => item.EdgeDetail),
            AudioCalibration = audioCalibration
        };
        _calibrationName = null;
        _calibrationEquipmentId = null;
        _equipmentProfileCombo.Enabled = true;
        _calibrationFrames.Clear();
        _calibrationAudio.Clear();
        _learnBlankButton.Text = "Learn Blank Screen";
        _calibrationConfirming = true;
        DialogResult confirmation;
        try
        {
            confirmation = MessageBox.Show(this, $"Save this blank screen for '{equipment.Name}'? Use it only with this playback device, input and audio source.", "Confirm Blank Screen", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        }
        finally
        {
            _calibrationConfirming = false;
        }
        if (confirmation == DialogResult.Yes)
        {
            equipment.Signatures.Add(profile);
            RefreshBlankProfiles(equipment);
            if (!PersistWorkflowState())
            {
                equipment.Signatures.Remove(profile);
                RefreshBlankProfiles();
            }
        }
    }

    private void UpdateBlankMonitorDiagnosticsStatus()
    {
        DateTime? lastFrameUtc = _recordingService.LastPreviewFrameUtc;
        TimeSpan? frameAge = lastFrameUtc.HasValue
            ? DateTime.UtcNow - lastFrameUtc.Value
            : null;

        if (!frameAge.HasValue || frameAge.Value > FreshRecordingPreviewFrameMaximumAge)
        {
            var lastFrame = frameAge.HasValue
                ? $"Last frame {frameAge.Value.TotalSeconds:0.0}s ago"
                : "No decoded frame received";
            _engineText.Text = $"Blank monitor: NO FRESH FRAME | {lastFrame}";
            WriteBlankDiagnostics("no fresh frame");
            return;
        }

        if (_blankTimer.IsTransitioning)
        {
            _engineText.Text = "Blank monitor: screen changing; countdown paused";
            return;
        }

        if (!_lastBlankClassification.HasValue ||
            !_lastBlankMeanLuminance.HasValue ||
            !_lastBlankStandardDeviation.HasValue)
        {
            _engineText.Text =
                $"Blank monitor: awaiting sample | Frame age {frameAge.Value.TotalSeconds:0.0}s";
            return;
        }

        string? blocked = BlankMonitoringBlockReason(_classifiedBlankProfile, true);
        if (_lastBlankClassification.Value && blocked is not null)
        {
            _engineText.Text = $"Blank monitor: BLANK | blocked: {blocked}";
            return;
        }

        if (_lastBlankClassification.Value && _blankTimer.IsActive)
        {
            _engineText.Text =
                $"Blank stop in {FormatDuration(TimeSpan.FromTicks(Math.Max(0, (TimeSpan.FromMinutes(GetBlankStopAfterMinutes()) - GetBlankElapsed()).Ticks)))}";
            return;
        }

        _engineText.Text =
            $"Blank monitor: {(_lastBlankClassification.Value ? "waiting for blank timer" : "waiting for blank screen")}";
    }

    private void WriteBlankDiagnostics(string reason)
    {
        var now = DateTime.UtcNow;
        bool isTransition = !string.Equals(
            reason,
            _lastBlankDiagnosticsState,
            StringComparison.Ordinal);
        if (!isTransition && now - _lastBlankDiagnosticsLogUtc < BlankDiagnosticsLogInterval)
        {
            return;
        }

        _lastBlankDiagnosticsState = reason;
        _lastBlankDiagnosticsLogUtc = now;
        DateTime? lastFrameUtc = _recordingService.LastPreviewFrameUtc;
        TimeSpan? frameAge = lastFrameUtc.HasValue ? now - lastFrameUtc.Value : null;
        var entry =
            $"{now:O} | reason={reason} | lastFrameUtc={lastFrameUtc?.ToString("O") ?? "none"} | " +
            $"frameAgeSeconds={frameAge?.TotalSeconds.ToString("0.0") ?? "n/a"} | " +
            $"decodedFrames={_recordingService.DecodedPreviewFrameCount} | " +
            $"invalidJpegs={_recordingService.InvalidPreviewFrameCount} | " +
            $"frame={_lastBlankFrameSize.Width}x{_lastBlankFrameSize.Height} | " +
            $"rgbMean={_lastBlankMeanLuminance?.ToString("0.0") ?? "n/a"} | " +
            $"sd={_lastBlankStandardDeviation?.ToString("0.0") ?? "n/a"} | " +
            $"classification={(_lastBlankClassification == true ? "BLANK" : _lastBlankClassification == false ? "CONTENT" : "n/a")} | " +
            $"contentDetected={_contentDetected} | " +
            $"blankRunning={_blankTimer.IsActive} | " +
            $"blankElapsed={GetBlankElapsed():c}";

        Debug.WriteLine($"Blank monitor: {entry}");
        try
        {
            var logFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TapeLady",
                "CaptureSuite");
            var logPath = Path.Combine(logFolder, "blank-monitor-diagnostics.log");
            lock (BlankDiagnosticsLogLock)
            {
                Directory.CreateDirectory(logFolder);
                if (File.Exists(logPath) &&
                    new FileInfo(logPath).Length >= MaximumBlankDiagnosticsLogSize)
                {
                    File.WriteAllText(logPath, string.Empty);
                }

                File.AppendAllText(logPath, entry + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Blank monitor diagnostics could not be written: {ex}");
        }
    }

    private void ClearPreviewImage()
    {
        var old = _previewBox.Image;
        _previewBox.Image = null;
        old?.Dispose();
    }

    private void SafeBeginInvoke(Action action)
    {
        if (_closing || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // Window is closing.
        }
    }

    private void ShowFullScreenPreview()
    {
        if (_fullScreenForm is { IsDisposed: false })
        {
            _fullScreenForm.Activate();
            return;
        }

        var fullScreenBox = new PictureBox
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black,
            SizeMode = PictureBoxSizeMode.Zoom
        };

        if (_previewBox.Image is not null)
        {
            fullScreenBox.Image = new Bitmap(_previewBox.Image);
        }

        _fullScreenForm = new Form
        {
            Text = "Tape Lady Capture Suite — Full Screen Preview",
            BackColor = Color.Black,
            FormBorderStyle = FormBorderStyle.None,
            WindowState = FormWindowState.Maximized,
            KeyPreview = true,
            TopMost = true
        };

        _fullScreenForm.Controls.Add(fullScreenBox);
        _fullScreenForm.KeyDown += (_, e) =>
        {
            if (e.KeyCode is Keys.Escape or Keys.F11)
            {
                _fullScreenForm.Close();
            }
        };

        _fullScreenForm.FormClosed += (_, _) =>
        {
            fullScreenBox.Image?.Dispose();
            _fullScreenForm = null;
        };

        _fullScreenForm.Show(this);
    }

    private async void MainForm_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F11)
        {
            ShowFullScreenPreview();
            e.Handled = true;
            return;
        }

        // Recording is controlled only by the on-screen buttons.
        // Do not use Space as a global shortcut because typing in Customer,
        // Tape Label, or Notes must never start or pause a recording.
    }

    private async void MainForm_FormClosing(
        object? sender,
        FormClosingEventArgs e)
    {
        if (_closing)
        {
            return;
        }

        if (_captureState is CaptureUiState.Recording or CaptureUiState.Paused)
        {
            var result = MessageBox.Show(
                this,
                "A recording is still active.\n\nStop and save it before closing?",
                "Recording in Progress",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Warning);

            if (result == DialogResult.Cancel)
            {
                e.Cancel = true;
                return;
            }

            if (result == DialogResult.Yes)
            {
                e.Cancel = true;
                await StopRecordingAsync();
                Close();
                return;
            }

            await _recordingService.CancelSessionAsync();
            if (_activePendingHistoryItem is not null)
            {
                _historyItems.Remove(_activePendingHistoryItem);
                _activePendingHistoryItem = null;
            }
        }

        PersistWorkflowState();
        _closing = true;
        _recordingTimer.Stop();
        _fileTimer.Stop();
        _audioActivityTimer.Stop();
        _qualityTimer.Stop();
        await SuspendQualityWorkAsync();
        DisposeCurrentDirectShowSession();
        await _previewService.StopAsync();

        ClearPreviewImage();
        _previewService.Dispose();
        _recordingService.Dispose();
    }

    private void DisposeCurrentDirectShowSession()
    {
        DirectShowPreviewSession? previewSession = _directShowPreviewSession;
        _directShowPreviewSession = null;
        previewSession?.Dispose();
    }
}
