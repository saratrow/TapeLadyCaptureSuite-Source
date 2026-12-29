using System.Diagnostics;
using TapeLadyCaptureSuite.Controls;
using TapeLadyCaptureSuite.Models;
using TapeLadyCaptureSuite.Services;

namespace TapeLadyCaptureSuite;

internal sealed class ReviewTrimForm : Form
{
    private readonly List<CaptureHistoryItem> _historyItems;
    private readonly string _ffmpegPath;
    private readonly Func<bool> _isCaptureActive;
    private readonly Func<bool> _persist;
    private readonly ReviewTrimService _trimService = new();
    private readonly SplitContainer _reviewSplit = new();
    private readonly ListView _videos = new();
    private readonly ComboBox _filter = new();
    private readonly Button _cleanOriginalsButton = new();
    private readonly WindowsMediaPlayerHost _player = new();
    private readonly PictureBox _scrubFrame = new();
    private readonly Panel _wmpSurface = new();
    private readonly Panel _scrubSurface = new();
    private readonly TrackBar _timeline = new();
    private readonly Label _title = new();
    private readonly Label _status = new();
    private readonly Label _position = new();
    private readonly Label _trimStart = new();
    private readonly Label _trimEnd = new();
    private readonly Button _play = new();
    private readonly Button _backTen = new();
    private readonly Button _backOne = new();
    private readonly Button _backFine = new();
    private readonly Button _forwardFine = new();
    private readonly Button _forwardOne = new();
    private readonly Button _forwardTen = new();
    private readonly Button _setStart = new();
    private readonly Button _setEnd = new();
    private readonly Button _saveTrim = new();
    private readonly ComboBox _trimMethod = new();
    private readonly Button _noTrim = new();
    private readonly Button _skip = new();
    private readonly Button _blank = new();
    private readonly Button _tvCommercial = new();
    private readonly Button _doNotTransfer = new();
    private readonly Button _verifySilentSource = new();
    private readonly Button _retryQuality = new();
    private readonly Button _resolvePendingCapture = new();
    private readonly Label _qualityText = new();
    private readonly System.Windows.Forms.Timer _playbackTimer = new();
    private CaptureHistoryItem? _selected;
    private TimeSpan _duration;
    private TimeSpan _start;
    private TimeSpan _end;
    private bool _scrubbing;
    private TimeSpan _selectedTimelinePosition;
    private bool _isPlaying;
    private MarkerEditPhase _markerPhase = MarkerEditPhase.FindingStart;
    private long _lastScrubFrameRequestTicks;
    private CancellationTokenSource? _scrubFrameCancellation;
    private ScrubFrameRequest? _pendingScrubFrameRequest;
    private long _scrubFrameRequestVersion;
    private long _lastDisplayedScrubFrameVersion;
    private bool _scrubFrameWorkerRunning;
    private readonly HashSet<Guid> _skippedThisPass = [];
    private int _videoSortColumn = -1;
    private bool _videoSortDescending;
    private bool _initialReviewSplitterApplied;
    private bool _busy;

    public ReviewTrimForm(
        List<CaptureHistoryItem> historyItems,
        string ffmpegPath,
        Func<bool> isCaptureActive,
        Func<bool> persist)
    {
        _historyItems = historyItems;
        _ffmpegPath = ffmpegPath;
        _isCaptureActive = isCaptureActive;
        _persist = persist;

        Text = "Tape Lady - Review & Trim";
        StartPosition = FormStartPosition.CenterParent;
        WindowState = FormWindowState.Maximized;
        MinimumSize = new Size(1180, 720);
        Size = new Size(1420, 880);
        BackColor = Color.FromArgb(34, 36, 39);
        ForeColor = Color.Gainsboro;
        Font = new Font("Segoe UI", 9F);

        BuildInterface();
        Shown += (_, _) => SetInitialReviewSplitterDistance();
        _playbackTimer.Interval = 200;
        _playbackTimer.Tick += (_, _) => UpdatePlaybackUi();
        _playbackTimer.Start();
        FormClosed += (_, _) =>
        {
            CancelScrubFrameRequest();
            _player.Stop();
        };
        RefreshVideoList();
    }

    public event EventHandler<QueuedTrimRequest>? FrameAccurateTrimRequested;

    public void RefreshFromOwner()
    {
        RefreshVideoList();
        if (_selected is not null)
        {
            UpdateSelectedLabels();
        }
    }

    private void BuildInterface()
    {
        _reviewSplit.Dock = DockStyle.Fill;
        _reviewSplit.SplitterWidth = 6;
        _reviewSplit.BackColor = Color.FromArgb(20, 21, 23);
        _reviewSplit.FixedPanel = FixedPanel.Panel1;
        _reviewSplit.Panel1MinSize = 0;
        _reviewSplit.Panel2MinSize = 0;
        _reviewSplit.Panel1.Padding = new Padding(10);
        _reviewSplit.Panel2.Padding = new Padding(10);
        _reviewSplit.Panel1.Controls.Add(BuildReviewList());
        _reviewSplit.Panel2.Controls.Add(BuildEditor());
        Controls.Add(_reviewSplit);
    }

    private void SetInitialReviewSplitterDistance()
    {
        if (_initialReviewSplitterApplied)
        {
            return;
        }

        const int desiredReviewQueueWidth = 395;
        const int preferredPanel1Minimum = 350;
        const int preferredPanel2Minimum = 520;
        int available = Math.Max(0, _reviewSplit.ClientSize.Width - _reviewSplit.SplitterWidth);
        int panel1Minimum = Math.Min(preferredPanel1Minimum, available);
        int panel2Minimum = Math.Min(preferredPanel2Minimum, Math.Max(0, available - panel1Minimum));
        int maximum = available - panel2Minimum;

        _reviewSplit.Panel1MinSize = panel1Minimum;
        _reviewSplit.Panel2MinSize = panel2Minimum;
        _reviewSplit.SplitterDistance = Math.Clamp(desiredReviewQueueWidth, panel1Minimum, maximum);
        _initialReviewSplitterApplied = true;
    }

    private Control BuildReviewList()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));

        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        header.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
        header.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
        header.Controls.Add(new Label
        {
            Text = "REVIEW VIDEOS",
            Dock = DockStyle.Fill,
            ForeColor = Color.White,
            Font = new Font("Segoe UI Semibold", 12F, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);
        _filter.Items.AddRange(["Needs Review", "Complete", "All"]);
        _filter.SelectedIndex = 0;
        _filter.Dock = DockStyle.Fill;
        _filter.DropDownStyle = ComboBoxStyle.DropDownList;
        _filter.BackColor = Color.FromArgb(27, 29, 31);
        _filter.ForeColor = Color.WhiteSmoke;
        _filter.SelectedIndexChanged += (_, _) => RefreshVideoList();
        header.Controls.Add(_filter, 0, 1);

        ConfigureButton(_cleanOriginalsButton, "Clean Originals");
        _cleanOriginalsButton.Dock = DockStyle.Fill;
        _cleanOriginalsButton.Click += (_, _) => CleanOriginals();
        header.Controls.Add(_cleanOriginalsButton, 1, 0);
        header.SetRowSpan(_cleanOriginalsButton, 2);

        ConfigureList(_videos);
        _videos.Columns.Add("Status", 76);
        _videos.Columns.Add("Customer", 64);
        _videos.Columns.Add("Project", 68);
        _videos.Columns.Add("Video Title", 160);
        _videos.ColumnClick += (_, eventArgs) => ChangeVideoSort(eventArgs.Column);
        _videos.SelectedIndexChanged += (_, _) => OpenSelectedVideo();
        _videos.DoubleClick += (_, _) => OpenSelectedVideo();
        _videos.Resize += (_, _) => ResizeVideoTitleColumn();

        _status.Dock = DockStyle.Fill;
        _status.ForeColor = Color.Silver;
        _status.TextAlign = ContentAlignment.MiddleLeft;
        _status.Text = "Select a completed recording.";

        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(_videos, 0, 1);
        layout.Controls.Add(_status, 0, 2);
        return layout;
    }

    private void ResizeVideoTitleColumn()
    {
        if (_videos.Columns.Count < 4)
        {
            return;
        }

        const int minimumTitleWidth = 160;
        int fixedColumnsWidth = _videos.Columns[0].Width +
            _videos.Columns[1].Width +
            _videos.Columns[2].Width;
        int availableTitleWidth = _videos.ClientSize.Width - fixedColumnsWidth -
            SystemInformation.VerticalScrollBarWidth - 4;
        _videos.Columns[3].Width = Math.Max(minimumTitleWidth, availableTitleWidth);
    }

    private Control BuildEditor()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 108));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 98));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _title.Dock = DockStyle.Fill;
        _title.ForeColor = Color.White;
        _title.Font = new Font("Segoe UI Semibold", 12F, FontStyle.Bold);
        _title.Text = "No recording selected";
        _title.TextAlign = ContentAlignment.MiddleLeft;

        var playerSurface = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black, Padding = new Padding(1) };
        _wmpSurface.Dock = DockStyle.Fill;
        _wmpSurface.BackColor = Color.Black;
        _wmpSurface.Controls.Add(_player);
        _scrubSurface.Dock = DockStyle.Fill;
        _scrubSurface.BackColor = Color.Black;
        _scrubFrame.Dock = DockStyle.Fill;
        _scrubFrame.BackColor = Color.Black;
        _scrubFrame.SizeMode = PictureBoxSizeMode.Zoom;
        _scrubSurface.Controls.Add(_scrubFrame);
        playerSurface.Controls.Add(_wmpSurface);
        playerSurface.Controls.Add(_scrubSurface);
        _scrubSurface.Visible = false;

        var playback = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(0, 4, 0, 2) };
        playback.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        playback.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        playback.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        ConfigureButton(_play, "Play");
        ConfigureButton(_backTen, "-10s");
        ConfigureButton(_backOne, "-1s");
        ConfigureButton(_backFine, "◀");
        ConfigureButton(_forwardFine, "▶");
        ConfigureButton(_forwardOne, "+1s");
        ConfigureButton(_forwardTen, "+10s");
        _play.Click += (_, _) => ResumePlayback();
        _backTen.Click += (_, _) => NavigatePlayhead(-10);
        _backOne.Click += (_, _) => NavigatePlayhead(-1);
        _backFine.Click += (_, _) => NavigatePlayhead(-0.1, latestPreviewOnly: true);
        _forwardFine.Click += (_, _) => NavigatePlayhead(0.1, latestPreviewOnly: true);
        _forwardOne.Click += (_, _) => NavigatePlayhead(1);
        _forwardTen.Click += (_, _) => NavigatePlayhead(10);
        _position.Dock = DockStyle.Fill;
        _position.ForeColor = Color.WhiteSmoke;
        _position.TextAlign = ContentAlignment.MiddleCenter;
        _timeline.Dock = DockStyle.Fill;
        _timeline.Minimum = 0;
        _timeline.Maximum = 10_000;
        _timeline.TickStyle = TickStyle.None;
        _timeline.MouseDown += (_, eventArgs) =>
        {
            _scrubbing = true;
            _lastScrubFrameRequestTicks = 0;
            ShowScrubSurface();
            SetTimelinePositionFromMouse(eventArgs.X);
            RequestScrubFrame(force: true);
        };
        _timeline.Scroll += (_, _) => RequestScrubFrame(force: false);
        _timeline.MouseUp += (_, _) =>
        {
            RequestScrubFrame(force: true, accurate: true);
            Seek(_selectedTimelinePosition);
            _scrubbing = false;
        };
        var navigation = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 7,
            Padding = new Padding(0, 2, 0, 0)
        };
        navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));
        navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
        navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));
        navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));
        navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 48));
        navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));
        Button[] navigationButtons = [_backTen, _backOne, _backFine, _play, _forwardFine, _forwardOne, _forwardTen];
        for (int index = 0; index < navigationButtons.Length; index++)
        {
            navigationButtons[index].Dock = DockStyle.Fill;
            navigationButtons[index].Margin = new Padding(2);
            navigation.Controls.Add(navigationButtons[index], index, 0);
        }
        playback.Controls.Add(_timeline, 0, 0);
        playback.Controls.Add(_position, 0, 1);
        playback.Controls.Add(navigation, 0, 2);

        var trimPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(0, 4, 0, 4) };
        trimPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        trimPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        trimPanel.Controls.Add(BuildTrimMarkerGroup("START", _trimStart, _setStart, true), 0, 0);
        trimPanel.Controls.Add(BuildTrimMarkerGroup("END", _trimEnd, _setEnd, false), 1, 0);

        var operations = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            FlowDirection = FlowDirection.LeftToRight,
            Padding = new Padding(0, 8, 0, 4),
            WrapContents = true
        };
        _trimMethod.Items.AddRange(["Fast / Lossless", "Frame-Accurate"]);
        _trimMethod.SelectedIndex = 0;
        _trimMethod.DropDownStyle = ComboBoxStyle.DropDownList;
        _trimMethod.BackColor = Color.FromArgb(45, 47, 50);
        _trimMethod.ForeColor = Color.White;
        _trimMethod.Width = 142;
        _saveTrim.Text = "Save Trim";
        _noTrim.Text = "No Trim Needed";
        _skip.Text = "Skip for Now";
        ConfigureButton(_saveTrim, _saveTrim.Text);
        ConfigureButton(_noTrim, _noTrim.Text);
        ConfigureButton(_skip, _skip.Text);
        _saveTrim.Click += async (_, _) => await SaveTrimAsync();
        _noTrim.Click += (_, _) => MarkNoTrimNeeded();
        _skip.Click += (_, _) => SkipForNow();
        _blank.Text = "Blank";
        _tvCommercial.Text = "TV / Commercial";
        _doNotTransfer.Text = "Do Not Transfer";
        ConfigureButton(_blank, _blank.Text);
        ConfigureButton(_tvCommercial, _tvCommercial.Text);
        ConfigureButton(_doNotTransfer, _doNotTransfer.Text);
        _blank.BackColor = Color.FromArgb(104, 78, 42);
        _tvCommercial.BackColor = Color.FromArgb(104, 78, 42);
        _doNotTransfer.BackColor = Color.FromArgb(104, 58, 58);
        _blank.Click += (_, _) => ClassifySelected(CaptureReviewDisposition.Blank);
        _tvCommercial.Click += (_, _) => ClassifySelected(CaptureReviewDisposition.TvCommercial);
        _doNotTransfer.Click += (_, _) => ClassifySelected(CaptureReviewDisposition.DoNotTransfer);
        ConfigureButton(_verifySilentSource, "Verify Original Is Silent");
        ConfigureButton(_retryQuality, "Retry QC");
        ConfigureButton(_resolvePendingCapture, "Resolve Capture Recovery");
        _verifySilentSource.Click += (_, _) => VerifySilentSource();
        _retryQuality.Click += (_, _) => RetryQuality();
        _resolvePendingCapture.Click += (_, _) => ResolvePendingCapture();
        Button[] operationButtons = [_saveTrim, _noTrim, _skip, _blank, _tvCommercial, _doNotTransfer, _verifySilentSource, _retryQuality, _resolvePendingCapture];
        foreach (Button button in operationButtons)
        {
            button.AutoSize = true;
            button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        }
        operations.Controls.Add(_trimMethod);
        operations.Controls.Add(_saveTrim);
        operations.Controls.Add(_noTrim);
        operations.Controls.Add(_skip);
        operations.Controls.Add(_blank);
        operations.Controls.Add(_tvCommercial);
        operations.Controls.Add(_doNotTransfer);
        operations.Controls.Add(_verifySilentSource);
        operations.Controls.Add(_retryQuality);
        operations.Controls.Add(_resolvePendingCapture);
        _qualityText.AutoSize = true;
        _qualityText.ForeColor = Color.Gold;
        _qualityText.MaximumSize = new Size(950, 0);
        operations.Controls.Add(_qualityText);

        layout.Controls.Add(_title, 0, 0);
        layout.Controls.Add(playerSurface, 0, 1);
        layout.Controls.Add(playback, 0, 2);
        layout.Controls.Add(trimPanel, 0, 3);
        layout.Controls.Add(operations, 0, 4);
        return layout;
    }

    private Control BuildTrimMarkerGroup(string caption, Label value, Button setMarker, bool isStart)
    {
        var group = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding(4) };
        group.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        group.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));
        group.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        group.BackColor = Color.FromArgb(45, 47, 50);
        group.Controls.Add(new Label { Text = caption, Dock = DockStyle.Fill, ForeColor = Color.Silver, TextAlign = ContentAlignment.MiddleCenter }, 0, 0);
        value.Dock = DockStyle.Fill;
        value.ForeColor = Color.White;
        value.Font = new Font("Consolas", 12F, FontStyle.Bold);
        value.TextAlign = ContentAlignment.MiddleCenter;
        group.Controls.Add(value, 0, 1);
        ConfigureButton(setMarker, isStart ? "Set Start" : "Set End");
        setMarker.Dock = DockStyle.Fill;
        setMarker.Click += (_, _) => SetTrimAtCurrent(isStart);
        group.Controls.Add(setMarker, 0, 2);
        return group;
    }

    private void RefreshVideoList()
    {
        CaptureHistoryItem? desired = _selected;
        _videos.BeginUpdate();
        _videos.Items.Clear();
        foreach (CaptureHistoryItem item in FilteredItems())
        {
            var row = new ListViewItem(StatusText(item)) { Tag = item };
            row.SubItems.Add(item.Customer);
            row.SubItems.Add(item.ProjectName);
            row.SubItems.Add(ResolveVideoTitle(item));
            if (item.ReviewStatus == CaptureReviewStatus.NeedsReview)
            {
                row.ForeColor = Color.FromArgb(245, 190, 105);
            }
            _videos.Items.Add(row);
            if (ReferenceEquals(item, desired))
            {
                row.Selected = true;
            }
        }
        _videos.EndUpdate();
    }

    private IEnumerable<CaptureHistoryItem> FilteredItems()
    {
        IEnumerable<CaptureHistoryItem> filtered = _historyItems.Where(item => _filter.SelectedIndex switch
            {
                0 => IsReviewableNeedsReview(item) || RecordingQualityPolicy.IsUnresolved(item),
                1 => item.ReviewStatus != CaptureReviewStatus.NeedsReview && !RecordingQualityPolicy.IsUnresolved(item),
                _ => true
            });

        if (_videoSortColumn < 0)
        {
            return filtered
                .OrderBy(item => item.ReviewStatus == CaptureReviewStatus.NeedsReview ? 0 : 1)
                .ThenByDescending(item => item.CapturedAt);
        }

        return _videoSortColumn switch
        {
            0 => CaptureHistoryDisplaySort.ByText(filtered, StatusText, _videoSortDescending),
            1 => CaptureHistoryDisplaySort.ByText(filtered, item => item.Customer, _videoSortDescending),
            2 => CaptureHistoryDisplaySort.ByText(filtered, item => item.ProjectName, _videoSortDescending),
            3 => CaptureHistoryDisplaySort.ByText(filtered, ResolveVideoTitle, _videoSortDescending),
            _ => filtered
        };
    }

    private void ChangeVideoSort(int column)
    {
        if (_videoSortColumn == column)
        {
            _videoSortDescending = !_videoSortDescending;
        }
        else
        {
            _videoSortColumn = column;
            _videoSortDescending = false;
        }

        RefreshVideoList();
    }

    private void OpenSelectedVideo()
    {
        if (_videos.SelectedItems.Count == 0 || _videos.SelectedItems[0].Tag is not CaptureHistoryItem item)
        {
            return;
        }

        _selected = item;
        if (!File.Exists(item.OutputPath))
        {
            _player.Stop();
            _duration = TimeSpan.Zero;
            _start = TimeSpan.Zero;
            _end = TimeSpan.Zero;
            UpdateSelectedLabels();
            _status.Text = "The selected recording file is missing. It remains in Capture History.";
            return;
        }

        _duration = TimeSpan.Zero;
        _start = TimeSpan.Zero;
        _end = TimeSpan.Zero;
        _selectedTimelinePosition = TimeSpan.Zero;
        _isPlaying = false;
        _markerPhase = MarkerEditPhase.FindingStart;
        UpdatePlayButton();
        CancelScrubFrameRequest();
        ClearScrubFrame();
        ShowWmpSurface();
        _player.Stop();
        _timeline.Value = _timeline.Minimum;
        _position.Text = $"{FormatTime(TimeSpan.Zero)} / {FormatTime(TimeSpan.Zero)}";
        _player.Open(item.OutputPath);
        UpdateSelectedLabels();
        _status.Text = _isCaptureActive()
            ? "Reviewing a completed file while capture is active."
            : "Ready to review.";
    }

    private void UpdatePlaybackUi()
    {
        if (_selected is null)
        {
            return;
        }

        double playerDuration = _player.Duration;
        if (playerDuration > 0 && _duration == TimeSpan.Zero)
        {
            _duration = TimeSpan.FromSeconds(playerDuration);
            _end = _duration;
            UpdateSelectedLabels();
        }

        if (_duration == TimeSpan.Zero)
        {
            _timeline.Value = _timeline.Minimum;
            _position.Text = $"{FormatTime(TimeSpan.Zero)} / {FormatTime(TimeSpan.Zero)}";
            return;
        }

        TimeSpan current = TimeSpan.FromSeconds(Math.Max(0, _player.Position));
        if (_isPlaying && !_scrubbing && _duration > TimeSpan.Zero)
        {
            _selectedTimelinePosition = ClampToDuration(current);
            _timeline.Value = Math.Clamp((int)Math.Round(current.TotalSeconds / _duration.TotalSeconds * _timeline.Maximum), _timeline.Minimum, _timeline.Maximum);
        }
        if (_scrubbing || !_isPlaying)
        {
            _position.Text = $"{FormatTime(_selectedTimelinePosition)} / {FormatTime(_duration)}";
        }
        else
        {
            _position.Text = $"{FormatTime(current)} / {FormatTime(_duration)}";
        }
        UpdateSelectedLabels();
    }

    private void SetTrimAtCurrent(bool isStart)
    {
        if (isStart)
        {
            _start = ClampToDuration(_selectedTimelinePosition);
            _markerPhase = MarkerEditPhase.FindingEnd;
        }
        else
        {
            _end = ClampToDuration(_selectedTimelinePosition);
            _markerPhase = MarkerEditPhase.MarkersSet;
        }
        UpdateSelectedLabels();
    }

    private TimeSpan ClampToDuration(TimeSpan value) =>
        _duration <= TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Clamp(value.Ticks, 0, _duration.Ticks));

    private TimeSpan TimelinePosition()
    {
        return _duration <= TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(_duration.TotalSeconds * _timeline.Value / _timeline.Maximum);
    }

    private void SetTimelinePositionFromMouse(int x)
    {
        if (_duration <= TimeSpan.Zero || _timeline.ClientSize.Width <= 1)
        {
            return;
        }

        double fraction = Math.Clamp(x / (double)(_timeline.ClientSize.Width - 1), 0, 1);
        _timeline.Value = Math.Clamp(
            (int)Math.Round(_timeline.Minimum + fraction * (_timeline.Maximum - _timeline.Minimum)),
            _timeline.Minimum,
            _timeline.Maximum);
        _selectedTimelinePosition = TimelinePosition();
        _position.Text = $"{FormatTime(_selectedTimelinePosition)} / {FormatTime(_duration)}";
        Seek(_selectedTimelinePosition);
        UpdateSelectedLabels();
    }

    private void RequestScrubFrame(bool force, bool accurate = false)
    {
        if (!_scrubbing || _duration <= TimeSpan.Zero)
        {
            return;
        }

        TimeSpan target = TimelinePosition();
        _selectedTimelinePosition = target;
        _position.Text = $"{FormatTime(target)} / {FormatTime(_duration)}";
        UpdateSelectedLabels();

        const long minimumRequestIntervalMilliseconds = 180;
        long now = Environment.TickCount64;
        if (!force && now - _lastScrubFrameRequestTicks < minimumRequestIntervalMilliseconds)
        {
            return;
        }

        _lastScrubFrameRequestTicks = now;
        QueueScrubFrame(target, accurate);
    }

    private void Seek(TimeSpan position)
    {
        _player.Position = Math.Clamp(position.TotalSeconds, 0, _duration.TotalSeconds);
    }

    private void ResumePlayback()
    {
        if (_isPlaying)
        {
            PausePlayback();
            return;
        }

        CancelScrubFrameRequest();
        ClearScrubFrame();
        ShowWmpSurface();
        Seek(_selectedTimelinePosition);
        _player.Play();
        _isPlaying = true;
        UpdatePlayButton();
    }

    private void PausePlayback()
    {
        _player.Pause();
        _isPlaying = false;
        UpdatePlayButton();
        if (_duration > TimeSpan.Zero)
        {
            _selectedTimelinePosition = ClampToDuration(TimeSpan.FromSeconds(Math.Max(0, _player.Position)));
            _timeline.Value = Math.Clamp(
                (int)Math.Round(_selectedTimelinePosition.TotalSeconds / _duration.TotalSeconds * _timeline.Maximum),
                _timeline.Minimum,
                _timeline.Maximum);
            _position.Text = $"{FormatTime(_selectedTimelinePosition)} / {FormatTime(_duration)}";
            UpdateSelectedLabels();
        }
    }

    private void NavigatePlayhead(double seconds, bool latestPreviewOnly = false)
    {
        if (_duration <= TimeSpan.Zero)
        {
            return;
        }

        _player.Pause();
        _isPlaying = false;
        UpdatePlayButton();
        _selectedTimelinePosition = ClampToDuration(_selectedTimelinePosition + TimeSpan.FromSeconds(seconds));
        _timeline.Value = Math.Clamp(
            (int)Math.Round(_selectedTimelinePosition.TotalSeconds / _duration.TotalSeconds * _timeline.Maximum),
            _timeline.Minimum,
            _timeline.Maximum);
        _position.Text = $"{FormatTime(_selectedTimelinePosition)} / {FormatTime(_duration)}";
        UpdateSelectedLabels();
        ShowScrubSurface();
        QueueScrubFrame(_selectedTimelinePosition, accurate: true, latestPreviewOnly);
    }

    private void QueueScrubFrame(TimeSpan target, bool accurate = false, bool latestPreviewOnly = false)
    {
        if (_selected is null || !File.Exists(_selected.OutputPath))
        {
            return;
        }

        _pendingScrubFrameRequest = new ScrubFrameRequest(target, accurate, latestPreviewOnly);
        Interlocked.Increment(ref _scrubFrameRequestVersion);
        _scrubFrameCancellation ??= new CancellationTokenSource();
        StartScrubFrameWorker();
    }

    private void StartScrubFrameWorker()
    {
        if (_scrubFrameWorkerRunning || IsDisposed)
        {
            return;
        }

        _scrubFrameWorkerRunning = true;
        _ = ProcessScrubFrameRequestsAsync(_scrubFrameCancellation!);
    }

    private async Task ProcessScrubFrameRequestsAsync(CancellationTokenSource cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested && _pendingScrubFrameRequest.HasValue)
            {
                ScrubFrameRequest request = _pendingScrubFrameRequest.Value;
                _pendingScrubFrameRequest = null;
                long requestVersion = Volatile.Read(ref _scrubFrameRequestVersion);
                string? path = _selected?.OutputPath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    continue;
                }

                Bitmap? frame = await ExtractScrubFrameAsync(path, request.Target, request.Accurate, cancellation.Token);
                if (frame is null)
                {
                    continue;
                }

                if (IsDisposed || cancellation.IsCancellationRequested ||
                    (request.LatestPreviewOnly && requestVersion != Volatile.Read(ref _scrubFrameRequestVersion)) ||
                    requestVersion < _lastDisplayedScrubFrameVersion ||
                    !string.Equals(path, _selected?.OutputPath, StringComparison.OrdinalIgnoreCase))
                {
                    frame.Dispose();
                    continue;
                }

                ShowScrubFrame(frame, requestVersion);
            }
        }
        finally
        {
            if (ReferenceEquals(_scrubFrameCancellation, cancellation))
            {
                _scrubFrameCancellation = null;
            }

            cancellation.Dispose();
            _scrubFrameWorkerRunning = false;
            if (!IsDisposed && _pendingScrubFrameRequest.HasValue)
            {
                _scrubFrameCancellation ??= new CancellationTokenSource();
                StartScrubFrameWorker();
            }
        }
    }

    private async Task<Bitmap?> ExtractScrubFrameAsync(string path, TimeSpan target, bool accurate, CancellationToken cancellationToken)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("-hide_banner");
            startInfo.ArgumentList.Add("-loglevel");
            startInfo.ArgumentList.Add("error");
            startInfo.ArgumentList.Add("-probesize");
            startInfo.ArgumentList.Add("32k");
            startInfo.ArgumentList.Add("-analyzeduration");
            startInfo.ArgumentList.Add("0");
            if (!accurate)
            {
                startInfo.ArgumentList.Add("-noaccurate_seek");
            }
            startInfo.ArgumentList.Add("-ss");
            startInfo.ArgumentList.Add(target.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(path);
            startInfo.ArgumentList.Add("-an");
            startInfo.ArgumentList.Add("-sn");
            startInfo.ArgumentList.Add("-dn");
            startInfo.ArgumentList.Add("-vf");
            startInfo.ArgumentList.Add("scale=480:-2:flags=fast_bilinear");
            startInfo.ArgumentList.Add("-frames:v");
            startInfo.ArgumentList.Add("1");
            startInfo.ArgumentList.Add("-f");
            startInfo.ArgumentList.Add("image2pipe");
            startInfo.ArgumentList.Add("-vcodec");
            startInfo.ArgumentList.Add("bmp");
            startInfo.ArgumentList.Add("pipe:1");

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("FFmpeg could not start scrub-frame extraction.");
            using var registration = cancellationToken.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                }
            });
            using var imageBytes = new MemoryStream();
            Task copy = process.StandardOutput.BaseStream.CopyToAsync(imageBytes, cancellationToken);
            Task<string> errors = process.StandardError.ReadToEndAsync(cancellationToken);
            await Task.WhenAll(copy, errors, process.WaitForExitAsync(cancellationToken));
            if (process.ExitCode != 0 || imageBytes.Length == 0)
            {
                return null;
            }

            imageBytes.Position = 0;
            using var extracted = Image.FromStream(imageBytes);
            return new Bitmap(extracted);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            // Retain the previous frame rather than replacing it with an error image.
            return null;
        }
    }

    private void ShowScrubFrame(Bitmap frame, long requestVersion)
    {
        if (IsDisposed || requestVersion < _lastDisplayedScrubFrameVersion)
        {
            frame.Dispose();
            return;
        }

        _lastDisplayedScrubFrameVersion = requestVersion;
        var old = _scrubFrame.Image;
        _scrubFrame.Image = frame;
        _wmpSurface.Visible = false;
        _scrubSurface.Visible = true;
        _scrubSurface.BringToFront();
        _scrubSurface.Invalidate();
        old?.Dispose();
    }

    private void ClearScrubFrame()
    {
        var old = _scrubFrame.Image;
        _scrubFrame.Image = null;
        old?.Dispose();
    }

    private void ShowWmpSurface()
    {
        _scrubSurface.Visible = false;
        _wmpSurface.Visible = true;
        _wmpSurface.BringToFront();
    }

    private void ShowScrubSurface()
    {
        _wmpSurface.Visible = false;
        _scrubSurface.Visible = true;
        _scrubSurface.BringToFront();
        _scrubSurface.Invalidate();
    }

    private void CancelScrubFrameRequest()
    {
        Interlocked.Increment(ref _scrubFrameRequestVersion);
        _pendingScrubFrameRequest = null;
        CancellationTokenSource? cancellation = _scrubFrameCancellation;
        _scrubFrameCancellation = null;
        cancellation?.Cancel();
    }

    private async Task SaveTrimAsync()
    {
        if (_trimMethod.SelectedIndex == 1)
        {
            QueueFrameAccurateTrim();
            return;
        }

        await RunFastTrimAsync();
    }

    private async Task RunFastTrimAsync()
    {
        if (!CanTrim() || !ConfirmTrim(TrimMethod.FastLossless))
        {
            return;
        }

        SetBusy(true, "Fast / Lossless trim is running on the completed file...");
        try
        {
            var request = CreateTrimRequest(TrimMethod.FastLossless);
            TrimResult result = await _trimService.TrimAsync(_ffmpegPath, request, CancellationToken.None);
            ApplyTrimCompletion(request, result);
            AdvanceAfterSuccessfulCompletion(request.HistoryItem);
        }
        catch (Exception ex)
        {
            _status.Text = "Trim failed. The original recording was preserved.";
            MessageBox.Show(this, ex.Message, "Unable to Trim Recording", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void QueueFrameAccurateTrim()
    {
        if (!CanTrim() || !ConfirmTrim(TrimMethod.FrameAccurate))
        {
            return;
        }

        var queued = new QueuedTrimRequest(_ffmpegPath, CreateTrimRequest(TrimMethod.FrameAccurate));
        FrameAccurateTrimRequested?.Invoke(this, queued);
        _status.Text = _isCaptureActive()
            ? "Frame-accurate trim queued - waiting for active recording to finish."
            : "Frame-accurate trim queued.";
        SetBusy(true, null);
    }

    private void MarkNoTrimNeeded()
    {
        if (_selected is null || _busy)
        {
            return;
        }
        if (!File.Exists(_selected.OutputPath))
        {
            _status.Text = "The recording file is missing and cannot be marked complete.";
            return;
        }

        if (MessageBox.Show(
                this,
                "Mark this video as No Trim Needed?\n\nThe video file will not be modified. " +
                "This item will be marked Complete - No Trim Needed and removed from Needs Review.",
                "No Trim Needed",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        _selected.ReviewStatus = CaptureReviewStatus.CompleteNoTrimNeeded;
        _selected.ReviewDisposition = null;
        _selected.ReviewedAt = DateTime.Now;
        _selected.TrimMethod = null;
        _persist();
        AdvanceAfterSuccessfulCompletion(_selected);
    }

    private void ClassifySelected(CaptureReviewDisposition disposition)
    {
        if (_selected is null || _busy ||
            _selected.ReviewStatus != CaptureReviewStatus.NeedsReview)
        {
            return;
        }
        if (!File.Exists(_selected.OutputPath))
        {
            _status.Text = "Use Capture History to resolve a missing recording.";
            return;
        }

        string dispositionText = DispositionText(disposition);
        if (MessageBox.Show(
                this,
                $"Classify this recording as {dispositionText}?\n\n" +
                "The video file will be preserved and will not be deleted.",
                dispositionText,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        _selected.ReviewStatus = CaptureReviewStatus.Discarded;
        _selected.ReviewDisposition = disposition;
        _selected.ReviewedAt = DateTime.Now;
        _selected.DiscardedAt = DateTime.Now;
        _selected.TrimMethod = null;
        _persist();
        AdvanceAfterSuccessfulCompletion(_selected);
    }

    private void SkipForNow()
    {
        if (_selected is null || _busy || _selected.ReviewStatus != CaptureReviewStatus.NeedsReview)
        {
            return;
        }

        _skippedThisPass.Add(_selected.Id);
        List<CaptureHistoryItem> outstanding = OrderedNeedsReview();
        int currentIndex = outstanding.FindIndex(item => item.Id == _selected.Id);
        CaptureHistoryItem? next = outstanding
            .Skip(currentIndex + 1)
            .FirstOrDefault(item => !_skippedThisPass.Contains(item.Id));
        next ??= outstanding
            .Take(Math.Max(0, currentIndex))
            .FirstOrDefault(item => !_skippedThisPass.Contains(item.Id));

        if (next is null)
        {
            _status.Text = "All remaining Needs Review recordings have been skipped for now.";
            return;
        }

        SelectAndLoad(next);
    }

    private bool CanTrim()
    {
        if (_selected is null || _busy || _duration <= TimeSpan.Zero)
        {
            return false;
        }

        if (_end <= _start)
        {
            MessageBox.Show(
                this,
                "Set a Start marker before the End marker before saving the trim.",
                "Invalid Trim Range",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return false;
        }

        return true;
    }

    private TrimRequest CreateTrimRequest(TrimMethod method) =>
        new(_selected!, _start, _end, method, _duration.TotalSeconds);

    public void CompleteQueuedTrim(QueuedTrimCompletedEventArgs result)
    {
        if (result.Error is not null)
        {
            if (_selected?.Id == result.Request.TrimRequest.HistoryItem.Id)
            {
                _status.Text = "Frame-accurate trim failed. The original recording was preserved.";
                MessageBox.Show(this, result.Error.Message, "Unable to Trim Recording", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        else if (result.Result is not null)
        {
            if (_selected?.Id == result.Request.TrimRequest.HistoryItem.Id)
            {
                AdvanceAfterSuccessfulCompletion(result.Request.TrimRequest.HistoryItem);
            }
            else
            {
                RefreshVideoList();
            }
        }
        SetBusy(false, null);
    }

    private void ApplyTrimCompletion(TrimRequest request, TrimResult result)
    {
        CaptureHistoryItem item = request.HistoryItem;
        item.ReviewStatus = CaptureReviewStatus.CompleteTrimmed;
        item.ReviewDisposition = null;
        item.OriginalBackupPath = result.BackupPath;
        item.OriginalDurationSeconds = request.OriginalDurationSeconds;
        item.FinalDurationSeconds = result.FinalDurationSeconds;
        item.TrimStartSeconds = request.Start.TotalSeconds;
        item.TrimEndSeconds = request.End.TotalSeconds;
        item.TrimMethod = request.Method;
        item.ReviewedAt = DateTime.Now;
        item.FileSizeBytes = File.Exists(item.OutputPath) ? new FileInfo(item.OutputPath).Length : 0;
        item.Quality = new RecordingQualityResult { AudioExpected = item.Quality?.AudioExpected ?? true };
        _persist();
        RefreshVideoList();
    }

    private List<CaptureHistoryItem> OrderedNeedsReview() => _historyItems
        .Where(IsReviewableNeedsReview)
        .OrderByDescending(item => item.CapturedAt)
        .ToList();

    private void AdvanceAfterSuccessfulCompletion(CaptureHistoryItem completed)
    {
        List<CaptureHistoryItem> ordered = _historyItems
            .Where(item => IsReviewableNeedsReview(item) || item.Id == completed.Id)
            .OrderByDescending(item => item.CapturedAt)
            .ToList();
        int completedIndex = ordered.FindIndex(item => item.Id == completed.Id);
        CaptureHistoryItem? next = completedIndex < 0
            ? null
            : ordered.Skip(completedIndex + 1)
                .FirstOrDefault(IsReviewableNeedsReview);

        if (next is null)
        {
            RefreshVideoList();
            ShowNoMoreReviewItems();
            return;
        }

        _skippedThisPass.Clear();
        SelectAndLoad(next);
    }

    private void SelectAndLoad(CaptureHistoryItem item)
    {
        if (_filter.SelectedIndex != 0)
        {
            _filter.SelectedIndex = 0;
        }

        _selected = item;
        RefreshVideoList();
        foreach (ListViewItem row in _videos.Items)
        {
            if (row.Tag is CaptureHistoryItem candidate && candidate.Id == item.Id)
            {
                row.Selected = true;
                row.Focused = true;
                row.EnsureVisible();
                break;
            }
        }
        OpenSelectedVideo();
    }

    private void ShowNoMoreReviewItems()
    {
        _selected = null;
        _duration = TimeSpan.Zero;
        _start = TimeSpan.Zero;
        _end = TimeSpan.Zero;
        _selectedTimelinePosition = TimeSpan.Zero;
        _isPlaying = false;
        _markerPhase = MarkerEditPhase.FindingStart;
        CancelScrubFrameRequest();
        ClearScrubFrame();
        ShowWmpSurface();
        _player.Stop();
        _title.Text = "No recordings need review";
        _qualityText.Text = string.Empty;
        _verifySilentSource.Enabled = false;
        _retryQuality.Enabled = false;
        _resolvePendingCapture.Enabled = false;
        _trimStart.Text = FormatTime(TimeSpan.Zero);
        _trimEnd.Text = FormatTime(TimeSpan.Zero);
        _position.Text = "00:00:00.000 / 00:00:00.000";
        _timeline.Value = _timeline.Minimum;
        _status.Text = "Review queue complete.";
    }

    private bool ConfirmTrim(TrimMethod method)
    {
        TimeSpan resulting = _end - _start;
        string mode = method == TrimMethod.FastLossless ? "Fast / Lossless" : "Frame-Accurate";
        string message =
            $"Trim this video?\n\nStart: {FormatTime(_start)}\nEnd: {FormatTime(_end)}\n" +
            $"Resulting duration: approximately {FormatTime(resulting)}\n\nMode: {mode}\n\n" +
            "The untouched original recording will be preserved in the Originals folder.";
        return MessageBox.Show(
            this,
            message,
            "Confirm Trim",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    private void ReloadTrimmedVideo(double finalDurationSeconds)
    {
        if (_selected is null)
        {
            return;
        }

        CancelScrubFrameRequest();
        ClearScrubFrame();
        ShowWmpSurface();
        _player.Stop();
        _duration = TimeSpan.FromSeconds(Math.Max(0, finalDurationSeconds));
        _start = TimeSpan.Zero;
        _end = _duration;
        _selectedTimelinePosition = TimeSpan.Zero;
        _isPlaying = false;
        _markerPhase = MarkerEditPhase.FindingStart;
        _timeline.Value = _timeline.Minimum;
        _position.Text = $"{FormatTime(TimeSpan.Zero)} / {FormatTime(_duration)}";
        _player.Open(_selected.OutputPath);
        UpdateSelectedLabels();
        RefreshVideoList();
    }

    private void SetBusy(bool busy, string? status)
    {
        _busy = busy;
        _saveTrim.Enabled = !busy;
        _trimMethod.Enabled = !busy;
        _noTrim.Enabled = !busy;
        _skip.Enabled = !busy;
        _blank.Enabled = !busy;
        _tvCommercial.Enabled = !busy;
        _doNotTransfer.Enabled = !busy;
        _cleanOriginalsButton.Enabled = !busy;
        _videos.Enabled = !busy;
        if (status is not null)
        {
            _status.Text = status;
        }
    }

    private void UpdateSelectedLabels()
    {
        if (_selected is null)
        {
            return;
        }

        _title.Text = $"{_selected.Customer} - {ResolveVideoTitle(_selected)} ({StatusText(_selected)})";
        RecordingQualityResult? quality = _selected.Quality;
        _qualityText.Text = quality is null
            ? "QC: Pending"
            : $"QC: {quality.State} - {quality.Details}" +
              (quality.SilentSections.Count > 0 ? $" Silent sections: {string.Join(", ", quality.SilentSections)}" : "") +
              (quality.SilentSourceVerified ? " (original silence verified)" : "");
        _verifySilentSource.Enabled = quality is { State: QualityState.Warning, SilenceWarning: true, OtherWarning: false } &&
            RecordingQualityPolicy.MatchesFile(_selected, quality) && !quality.SilentSourceVerified;
        _retryQuality.Enabled = quality is not null && !quality.AwaitingFinalization;
        _resolvePendingCapture.Enabled = quality?.AwaitingFinalization == true;
        _trimStart.Text = FormatTime(_markerPhase == MarkerEditPhase.FindingStart ? _selectedTimelinePosition : _start);
        _trimEnd.Text = FormatTime(_markerPhase == MarkerEditPhase.FindingEnd ? _selectedTimelinePosition : _end);
    }

    private void VerifySilentSource()
    {
        RecordingQualityResult? quality = _selected?.Quality;
        if (_selected is null || quality is not { State: QualityState.Warning, SilenceWarning: true, OtherWarning: false } ||
            !RecordingQualityPolicy.MatchesFile(_selected, quality))
        {
            return;
        }
        if (MessageBox.Show(this,
                "Have you verified the original source itself is silent in the flagged section or channel? This does not certify missing streams or corrupt files.",
                "Verify Original Source", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }
        quality.SilentSourceVerified = true;
        quality.SilentSourceVerifiedAt = DateTime.UtcNow;
        if (!_persist())
        {
            quality.SilentSourceVerified = false;
            quality.SilentSourceVerifiedAt = null;
        }
        RefreshVideoList();
        UpdateSelectedLabels();
    }

    private void RetryQuality()
    {
        if (_selected?.Quality is not { AwaitingFinalization: false } quality)
        {
            return;
        }
        RecordingQualityResult replacement = new() { AudioExpected = quality.AudioExpected };
        _selected.Quality = replacement;
        if (!_persist())
        {
            _selected.Quality = quality;
        }
        RefreshVideoList();
        UpdateSelectedLabels();
    }

    private void ResolvePendingCapture()
    {
        CaptureHistoryItem? item = _selected;
        if (item?.Quality is not { AwaitingFinalization: true } quality)
        {
            return;
        }
        bool fileExists = File.Exists(item.OutputPath);
        string message = fileExists
            ? "Only continue if you have verified that the file at this path is the recovered recording from this capture, not an older file. It will be analyzed again."
            : "Only continue if this failed capture has been investigated and there is no finalized recording to retain. This removes its pending history entry but does not delete recovery files.";
        if (MessageBox.Show(this, message, "Resolve Capture Recovery", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }
        if (fileExists)
        {
            item.Quality = new RecordingQualityResult { AudioExpected = quality.AudioExpected };
            if (!_persist()) item.Quality = quality;
        }
        else
        {
            int index = _historyItems.IndexOf(item);
            if (index < 0) return;
            _historyItems.RemoveAt(index);
            if (!_persist()) _historyItems.Insert(index, item);
            else _selected = null;
        }
        RefreshVideoList();
        if (_selected is not null) UpdateSelectedLabels();
    }

    private void CleanOriginals()
    {
        const int retentionDays = 14;
        DateTime reviewedCutoff = DateTime.Now.AddDays(-retentionDays);
        DateTime cutoffUtc = DateTime.UtcNow.AddDays(-retentionDays);
        List<OriginalCleanupCandidate> eligible = _historyItems
            .Select(item => TryGetCleanupCandidate(item, reviewedCutoff, cutoffUtc, out var candidate)
                ? candidate
                : (OriginalCleanupCandidate?)null)
            .Where(candidate => candidate.HasValue)
            .Select(candidate => candidate!.Value)
            .ToList();

        if (eligible.Count == 0)
        {
            MessageBox.Show(
                this,
                "No original backup files are currently eligible for cleanup.",
                "Clean Originals",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        long eligibleBytes = eligible.Sum(candidate => candidate.Length);
        var confirmation = string.Join(
            Environment.NewLine + Environment.NewLine,
            $"Clean {eligible.Count} original backup file{(eligible.Count == 1 ? string.Empty : "s")} older than {retentionDays} days?",
            $"Space to reclaim: {FormatFileSize(eligibleBytes)}",
            "These are the pre-trim originals. After deletion, those recordings cannot be re-trimmed from the original capture.",
            "The final trimmed MP4 files will NOT be deleted.",
            "Continue?");

        if (MessageBox.Show(
                this,
                confirmation,
                "Confirm Originals Cleanup",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        int removed = 0;
        int skipped = 0;
        int failed = 0;
        long reclaimedBytes = 0;

        foreach (OriginalCleanupCandidate candidate in eligible)
        {
            if (!TryGetCleanupCandidate(
                    candidate.Item,
                    reviewedCutoff,
                    cutoffUtc,
                    out OriginalCleanupCandidate currentCandidate))
            {
                skipped++;
                continue;
            }

            try
            {
                File.Delete(currentCandidate.BackupPath);
                if (File.Exists(currentCandidate.BackupPath))
                {
                    failed++;
                    continue;
                }

                candidate.Item.OriginalBackupPath = null;
                removed++;
                reclaimedBytes += currentCandidate.Length;
            }
            catch
            {
                failed++;
            }
        }

        if (removed > 0)
        {
            _persist();
        }

        RefreshVideoList();
        MessageBox.Show(
            this,
            string.Join(
                Environment.NewLine,
                "Originals cleanup complete.",
                string.Empty,
                $"Removed: {removed}",
                $"Space reclaimed: {FormatFileSize(reclaimedBytes)}",
                $"Skipped: {skipped}",
                $"Failed: {failed}"),
            "Clean Originals",
            MessageBoxButtons.OK,
            failed == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private static bool TryGetCleanupCandidate(
        CaptureHistoryItem item,
        DateTime reviewedCutoff,
        DateTime cutoffUtc,
        out OriginalCleanupCandidate candidate)
    {
        candidate = default;

        if (item.ReviewStatus != CaptureReviewStatus.CompleteTrimmed ||
            item.TrimMethod is null ||
            string.IsNullOrWhiteSpace(item.OriginalBackupPath) ||
            string.IsNullOrWhiteSpace(item.OutputPath) ||
            !item.ReviewedAt.HasValue ||
            item.ReviewedAt.Value > reviewedCutoff)
        {
            return false;
        }

        try
        {
            string backupPath = Path.GetFullPath(item.OriginalBackupPath);
            string outputPath = Path.GetFullPath(item.OutputPath);
            if (string.Equals(backupPath, outputPath, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(backupPath) ||
                !File.Exists(outputPath))
            {
                return false;
            }

            string? outputDirectory = Path.GetDirectoryName(outputPath);
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                return false;
            }

            string originalsDirectory = Path.GetFullPath(
                Path.Combine(outputDirectory, "Originals"));
            if (!IsPathWithinDirectory(backupPath, originalsDirectory) ||
                HasReparsePoint(backupPath) ||
                HasReparsePoint(originalsDirectory))
            {
                return false;
            }

            var backupInfo = new FileInfo(backupPath);
            if (backupInfo.LastWriteTimeUtc > cutoffUtc)
            {
                return false;
            }

            candidate = new OriginalCleanupCandidate(item, backupPath, backupInfo.Length);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPathWithinDirectory(string filePath, string directoryPath)
    {
        string normalizedDirectory = directoryPath.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return filePath.StartsWith(normalizedDirectory, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasReparsePoint(string path)
    {
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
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

    private void UpdatePlayButton() => _play.Text = _isPlaying ? "Pause" : "Play";

    private static void ConfigureList(ListView list)
    {
        list.Dock = DockStyle.Fill;
        list.View = View.Details;
        list.FullRowSelect = true;
        list.MultiSelect = false;
        list.HideSelection = false;
        list.BackColor = Color.FromArgb(24, 26, 28);
        list.ForeColor = Color.WhiteSmoke;
        list.BorderStyle = BorderStyle.FixedSingle;
    }

    private static Button CreateButton(string text, EventHandler handler)
    {
        var button = new Button();
        ConfigureButton(button, text);
        button.AutoSize = true;
        button.Click += handler;
        return button;
    }

    private static void ConfigureButton(Button button, string text)
    {
        button.Text = text;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = Color.FromArgb(112, 116, 122);
        button.BackColor = Color.FromArgb(72, 75, 80);
        button.ForeColor = Color.White;
        button.Margin = new Padding(3);
    }

    private static string ResolveVideoTitle(CaptureHistoryItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.TapeLabel))
        {
            return item.TapeLabel.Trim();
        }

        if (!string.IsNullOrWhiteSpace(item.OutputPath))
        {
            string fileName = Path.GetFileNameWithoutExtension(item.OutputPath);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                return fileName;
            }
        }

        return "(Untitled)";
    }

    private static bool IsReviewableNeedsReview(CaptureHistoryItem item) =>
        item.ReviewStatus == CaptureReviewStatus.NeedsReview && File.Exists(item.OutputPath);

    private static string StatusText(CaptureHistoryItem item)
    {
        if (item.ReviewStatus == CaptureReviewStatus.NeedsReview && !File.Exists(item.OutputPath))
        {
            return "Missing File";
        }
        if (RecordingQualityPolicy.IsUnresolved(item))
        {
            return "QC Verify";
        }

        return item.ReviewStatus switch
        {
            CaptureReviewStatus.NeedsReview => "Needs Review",
            CaptureReviewStatus.CompleteTrimmed => "Complete - Trimmed",
            CaptureReviewStatus.CompleteNoTrimNeeded => "Complete - No Trim",
            CaptureReviewStatus.Discarded when item.ReviewDisposition is not null =>
                DispositionText(item.ReviewDisposition.Value),
            _ => "Discarded"
        };
    }

    private static string DispositionText(CaptureReviewDisposition disposition) =>
        disposition switch
        {
            CaptureReviewDisposition.Blank => "Blank",
            CaptureReviewDisposition.TvCommercial => "TV / Commercial",
            CaptureReviewDisposition.DoNotTransfer => "Do Not Transfer",
            _ => disposition.ToString()
        };

    private static string FormatTime(TimeSpan value) =>
        $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}.{value.Milliseconds:000}";

    private readonly record struct OriginalCleanupCandidate(
        CaptureHistoryItem Item,
        string BackupPath,
        long Length);

    private readonly record struct ScrubFrameRequest(TimeSpan Target, bool Accurate, bool LatestPreviewOnly);

    private enum MarkerEditPhase
    {
        FindingStart,
        FindingEnd,
        MarkersSet
    }
}