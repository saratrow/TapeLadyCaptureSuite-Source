using System.Diagnostics;
using TapeLadyCaptureSuite.Models;
using TapeLadyCaptureSuite.Services;

namespace TapeLadyCaptureSuite;

internal sealed partial class MainForm
{
    private readonly List<Customer> _customers = [];
    private readonly List<CustomerProject> _projects = [];
    private readonly List<QueueItem> _queueItems = [];
    private readonly List<CaptureHistoryItem> _historyItems = [];
    private readonly ListView _queueList = new();
    private readonly ListView _historyList = new();
    private readonly TextBox _notesText = new();
    private readonly Button _addQueueButton = new();
    private readonly Button _loadQueueButton = new();
    private readonly Button _completeQueueButton = new();
    private readonly Button _deleteQueueButton = new();
    private readonly Button _openFileButton = new();
    private readonly Button _openFolderButton = new();
    private readonly Button _editDetailsButton = new();
    private readonly Button _discardCaptureButton = new();
    private readonly Button _resolveMissingFileButton = new();
    private readonly Button _reviewVideosButton = new();
    private readonly Label _diskSpaceLabel = new();
    private QueueItem? _activeQueueItem;
    private ReviewTrimForm? _reviewTrimForm;
    private bool _stateLoadFailed;
    private bool _stateSaveErrorShown;
    private int _historySortColumn = 1;
    private bool _historySortDescending = true;
    private readonly NewCustomerChoice _newCustomerChoice = new();
    private readonly NewProjectChoice _newProjectChoice = new();

    private Control BuildWorkflowPanel()
    {
        var tabs = new TabControl
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 9F),
            Padding = new Point(14, 6)
        };

        var queuePage = new TabPage("Tape Queue") { BackColor = Color.FromArgb(34, 36, 39), ForeColor = Color.White };
        var historyPage = new TabPage("Capture History") { BackColor = Color.FromArgb(34, 36, 39), ForeColor = Color.White };
        queuePage.Controls.Add(BuildQueuePage());
        historyPage.Controls.Add(BuildHistoryPage());
        tabs.TabPages.Add(queuePage);
        tabs.TabPages.Add(historyPage);
        return tabs;
    }

    private Control BuildQueuePage()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 6,
            ColumnCount = 1,
            Padding = new Padding(8),
            BackColor = Color.FromArgb(34, 36, 39)
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));

        var title = new Label
        {
            Text = "TODAY'S TAPE QUEUE",
            Dock = DockStyle.Fill,
            ForeColor = Color.White,
            Font = new Font("Segoe UI Semibold", 12F, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        };

        ConfigureListView(_queueList);
        _queueList.Columns.Add("Status", 74);
        _queueList.Columns.Add("Customer", 125);
        _queueList.Columns.Add("Project", 92);
        _queueList.Columns.Add("Tape", 120);

        var notesLabel = new Label
        {
            Text = "Tape Notes",
            Dock = DockStyle.Fill,
            ForeColor = Color.Silver,
            Font = new Font("Segoe UI", 8.5F, FontStyle.Bold)
        };
        ConfigureTextBox(_notesText);
        _notesText.Multiline = true;
        _notesText.ScrollBars = ScrollBars.Vertical;
        _notesText.Margin = new Padding(0, 2, 0, 6);

        var buttons = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        buttons.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        buttons.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        ConfigureWorkflowButton(_addQueueButton, "+ Add Current");
        ConfigureWorkflowButton(_loadQueueButton, "Load Selected");
        ConfigureWorkflowButton(_completeQueueButton, "Mark Complete");
        ConfigureWorkflowButton(_deleteQueueButton, "Delete");
        buttons.Controls.Add(_addQueueButton, 0, 0);
        buttons.Controls.Add(_loadQueueButton, 1, 0);
        buttons.Controls.Add(_completeQueueButton, 0, 1);
        buttons.Controls.Add(_deleteQueueButton, 1, 1);

        _diskSpaceLabel.Dock = DockStyle.Fill;
        _diskSpaceLabel.ForeColor = Color.Silver;
        _diskSpaceLabel.TextAlign = ContentAlignment.MiddleLeft;

        root.Controls.Add(title, 0, 0);
        root.Controls.Add(_queueList, 0, 1);
        root.Controls.Add(notesLabel, 0, 2);
        root.Controls.Add(_notesText, 0, 3);
        root.Controls.Add(buttons, 0, 4);
        root.Controls.Add(_diskSpaceLabel, 0, 5);
        return root;
    }

    private Control BuildHistoryPage()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 3,
            ColumnCount = 1,
            Padding = new Padding(8),
            BackColor = Color.FromArgb(34, 36, 39)
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 92));

        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 132));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        header.Controls.Add(new Label
        {
            Text = "RECENT CAPTURES",
            Dock = DockStyle.Fill,
            ForeColor = Color.White,
            Font = new Font("Segoe UI Semibold", 12F, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);
        ConfigureWorkflowButton(_reviewVideosButton, "Review Videos (0)");
        _reviewVideosButton.Dock = DockStyle.Fill;
        header.Controls.Add(_reviewVideosButton, 1, 0);
        ConfigureWorkflowButton(_discardCaptureButton, "Blank / TV / Do Not Keep");
        _discardCaptureButton.Dock = DockStyle.Fill;
        header.Controls.Add(_discardCaptureButton, 2, 0);
        root.Controls.Add(header, 0, 0);

        ConfigureListView(_historyList);
        _historyList.Columns.Add("Status", 86);
        _historyList.Columns.Add("Date", 92);
        _historyList.Columns.Add("Customer", 80);
        _historyList.Columns.Add("Project", 70);
        _historyList.Columns.Add("Tape", 100);
        _historyList.ColumnClick += (_, eventArgs) => ChangeHistorySort(eventArgs.Column);
        root.Controls.Add(_historyList, 0, 1);

        var buttons = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        buttons.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        buttons.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        ConfigureWorkflowButton(_openFileButton, "Play File");
        ConfigureWorkflowButton(_openFolderButton, "Open Folder");
        ConfigureWorkflowButton(_editDetailsButton, "Edit Details");
        ConfigureWorkflowButton(_resolveMissingFileButton, "Mark Missing as Discarded");
        _resolveMissingFileButton.Enabled = false;
        buttons.Controls.Add(_openFileButton, 0, 0);
        buttons.Controls.Add(_openFolderButton, 1, 0);
        buttons.Controls.Add(_editDetailsButton, 0, 1);
        buttons.Controls.Add(_resolveMissingFileButton, 1, 1);
        root.Controls.Add(buttons, 0, 2);
        return root;
    }

    private static void ConfigureListView(ListView list)
    {
        list.Dock = DockStyle.Fill;
        list.View = View.Details;
        list.FullRowSelect = true;
        list.MultiSelect = false;
        list.HideSelection = false;
        list.BackColor = Color.FromArgb(24, 26, 28);
        list.ForeColor = Color.WhiteSmoke;
        list.BorderStyle = BorderStyle.FixedSingle;
        list.HeaderStyle = ColumnHeaderStyle.Clickable;
    }

    private static void ConfigureWorkflowButton(Button button, string text)
    {
        button.Text = text;
        button.Dock = DockStyle.Fill;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = Color.FromArgb(100, 104, 110);
        button.BackColor = Color.FromArgb(65, 68, 73);
        button.ForeColor = Color.White;
        button.Margin = new Padding(3);
    }

    private void WireWorkflowEvents()
    {
        _addQueueButton.Click += (_, _) => AddCurrentToQueue();
        _loadQueueButton.Click += (_, _) => LoadSelectedQueueItem();
        _completeQueueButton.Click += (_, _) => MarkSelectedQueueComplete();
        _deleteQueueButton.Click += (_, _) => DeleteSelectedQueueItem();
        _queueList.DoubleClick += (_, _) => LoadSelectedQueueItem();
        _queueList.SelectedIndexChanged += (_, _) => ShowSelectedQueueNotes();
        _notesText.TextChanged += (_, _) => SaveNotesForSelection();
        _openFileButton.Click += (_, _) => OpenSelectedHistoryFile(false);
        _openFolderButton.Click += (_, _) => OpenSelectedHistoryFile(true);
        _editDetailsButton.Click += (_, _) => EditSelectedHistoryDetails();
        _discardCaptureButton.Click += (_, _) => DiscardSelectedCapture();
        _resolveMissingFileButton.Click += (_, _) => MarkSelectedMissingFileAsDiscarded();
        _historyList.SelectedIndexChanged += (_, _) => BeginInvoke((MethodInvoker)UpdateHistoryActions);
        _reviewVideosButton.Click += (_, _) => ShowReviewVideos();
        _saveFolderText.TextChanged += (_, _) => UpdateDiskSpaceLabel();
    }

    private void RestoreWorkflowState()
    {
        AppState state;
        bool migrated;
        try
        {
            state = AppStateService.Load();
            migrated = BlankEquipmentService.MigrateLegacy(state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            _stateLoadFailed = true;
            MessageBox.Show(this, $"Saved customer and recording data could not be loaded. Recording and saving are disabled to protect it.\n\n{ex.Message}",
                "Unable to Load Saved Data", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        _customers.Clear();
        _customers.AddRange(state.Customers);
        _projects.Clear();
        _projects.AddRange(state.Projects);
        _queueItems.Clear();
        _queueItems.AddRange(state.Queue);
        _historyItems.Clear();
        _historyItems.AddRange(state.History.OrderByDescending(item => item.CapturedAt));
        _blankProfiles.Clear();
        _blankProfiles.AddRange(state.BlankProfiles);
        _equipmentProfiles.Clear();
        _equipmentProfiles.AddRange(state.BlankEquipmentProfiles);
        _equipmentSelections.Clear();
        _equipmentSelections.AddRange(state.BlankEquipmentSelections);
        _legacyBlankProfilesMigrated = state.LegacyBlankProfilesMigrated;

        if (!string.IsNullOrWhiteSpace(state.SaveFolder))
        {
            _saveFolderText.Text = state.SaveFolder;
        }
        TrySelectText(_videoDeviceCombo, state.PreferredVideoDevice);
        RefreshAudioSources();
        RestorePreferredAudioSource(state.PreferredAudioSource, state.PreferredAudioDevice);
        RefreshBlankProfiles();
        MigrateLegacyOwnership();
        RefreshCustomerProjectSelectors(null, null);
        RefreshQueueList();
        RefreshHistoryList();
        UpdateReviewVideosButton();
        UpdateDiskSpaceLabel();
        if (migrated) PersistWorkflowState();
    }

    private bool PersistWorkflowState()
    {
        if (_stateLoadFailed)
        {
            return false;
        }
        try
        {
            AppStateService.Save(new AppState
            {
                SaveFolder = _saveFolderText.Text.Trim(),
                PreferredVideoDevice = _videoDeviceCombo.SelectedItem?.ToString() ?? string.Empty,
                PreferredAudioDevice = _audioDeviceCombo.SelectedItem?.ToString() ?? string.Empty,
                PreferredAudioSource = _audioDeviceCombo.SelectedItem is AudioSourceInfo audioSource
                    ? AudioSourcePreference.From(audioSource)
                    : null,
                Customers = _customers,
                Projects = _projects,
                Queue = _queueItems,
                History = _historyItems,
                BlankProfiles = _blankProfiles,
                BlankEquipmentProfiles = _equipmentProfiles,
                BlankEquipmentSelections = _equipmentSelections,
                LegacyBlankProfilesMigrated = _legacyBlankProfilesMigrated
            });
            _stateSaveErrorShown = false;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            if (!_stateSaveErrorShown)
            {
                _stateSaveErrorShown = true;
                MessageBox.Show(this, $"Changes could not be saved. Do not rely on project or QC status until saving succeeds.\n\n{ex.Message}",
                    "Unable to Save Data", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return false;
        }
    }

    private void AddCurrentToQueue()
    {
        var customer = SelectedCustomer;
        var project = SelectedProject;
        var tape = _activeRecordingTapeTitle ?? _tapeLabelText.Text;
        if (customer is null || project is null || string.IsNullOrWhiteSpace(tape))
        {
            MessageBox.Show(this, "Select a customer, project, and tape title first.", "Queue Item", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _queueItems.Add(new QueueItem
        {
            CustomerId = customer.Id,
            ProjectId = project.Id,
            Customer = customer.FullName,
            ProjectName = project.DisplayName,
            TapeLabel = tape,
            Notes = _notesText.Text.Trim()
        });
        RefreshQueueList();
        PersistWorkflowState();
    }

    private QueueItem? SelectedQueueItem() => _queueList.SelectedItems.Count == 0
        ? null
        : _queueList.SelectedItems[0].Tag as QueueItem;

    private CaptureHistoryItem? SelectedHistoryItem() => _historyList.SelectedItems.Count == 0
        ? null
        : _historyList.SelectedItems[0].Tag as CaptureHistoryItem;

    private void LoadSelectedQueueItem()
    {
        var item = SelectedQueueItem();
        if (item is null) return;
        _activeQueueItem = item;
        SelectCustomer(_customers.FirstOrDefault(customer => customer.Id == item.CustomerId));
        SelectProject(_projects.FirstOrDefault(project => project.Id == item.ProjectId));
        _tapeLabelText.Text = item.TapeLabel;
        _notesText.Text = item.Notes;
    }

    private void ShowSelectedQueueNotes()
    {
        var item = SelectedQueueItem();
        if (item is not null && !ReferenceEquals(item, _activeQueueItem))
        {
            _notesText.Text = item.Notes;
        }
    }

    private void SaveNotesForSelection()
    {
        var item = SelectedQueueItem();
        if (item is null) return;
        item.Notes = _notesText.Text;
        PersistWorkflowState();
    }

    private void MarkSelectedQueueComplete()
    {
        var item = SelectedQueueItem();
        if (item is null) return;
        item.Status = "Completed";
        item.CompletedAt ??= DateTime.Now;
        RefreshQueueList();
        PersistWorkflowState();
    }

    private void DeleteSelectedQueueItem()
    {
        var item = SelectedQueueItem();
        if (item is null) return;
        if (MessageBox.Show(this, $"Delete {item.Customer} — {item.TapeLabel} from the queue?", "Delete Queue Item", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        _queueItems.Remove(item);
        if (ReferenceEquals(_activeQueueItem, item)) _activeQueueItem = null;
        RefreshQueueList();
        PersistWorkflowState();
    }

    private void CompleteActiveQueueItem(string savedPath)
    {
        var customer = _activeRecordingCustomer ?? SelectedCustomer;
        var project = _activeRecordingProject ?? SelectedProject;
        if (customer is null || project is null)
        {
            return;
        }

        var tape = string.IsNullOrWhiteSpace(_activeRecordingTapeTitle)
            ? _tapeLabelText.Text.Trim()
            : _activeRecordingTapeTitle;
        var item = _activeQueueItem ?? _queueItems.FirstOrDefault(q =>
            q.Status != "Completed" &&
            q.CustomerId == customer.Id &&
            q.ProjectId == project.Id &&
            string.Equals(q.TapeLabel, tape, StringComparison.OrdinalIgnoreCase));

        if (item is not null)
        {
            item.Status = "Completed";
            item.CompletedAt = DateTime.Now;
            item.OutputPath = savedPath;
        }

        var historyItem = _activeRewriteHistoryItem ?? _activePendingHistoryItem;
        var previousOriginalBackupPath = _activeReplacementOriginalBackupPath;
        if (historyItem is null)
        {
            historyItem = new CaptureHistoryItem();
            _historyItems.Insert(0, historyItem);
        }

        historyItem.CapturedAt = DateTime.Now;
        historyItem.CustomerId = customer.Id;
        historyItem.ProjectId = project.Id;
        historyItem.Customer = customer.FullName;
        historyItem.ProjectName = project.DisplayName;
        if (!string.IsNullOrWhiteSpace(tape))
        {
            historyItem.TapeLabel = tape;
        }
        historyItem.Notes = _notesText.Text.Trim();
        historyItem.OutputPath = savedPath;
        historyItem.FileSizeBytes = File.Exists(savedPath) ? new FileInfo(savedPath).Length : 0;
        historyItem.ReviewStatus = CaptureReviewStatus.NeedsReview;
        historyItem.ReviewDisposition = null;
        if (TryDeleteReplacedOriginalBackup(previousOriginalBackupPath, savedPath))
        {
            historyItem.OriginalBackupPath = null;
        }
        historyItem.OriginalDurationSeconds = null;
        historyItem.FinalDurationSeconds = null;
        historyItem.TrimStartSeconds = null;
        historyItem.TrimEndSeconds = null;
        historyItem.TrimMethod = null;
        historyItem.ReviewedAt = null;
        historyItem.DiscardedAt = null;
        historyItem.Quality = new RecordingQualityResult
        {
            AudioExpected = _activePendingHistoryItem?.Quality?.AudioExpected ?? true
        };
        if (_activePendingHistoryItem is not null && !ReferenceEquals(historyItem, _activePendingHistoryItem))
        {
            _historyItems.Remove(_activePendingHistoryItem);
        }

        _activeQueueItem = null;
        _activePendingHistoryItem = null;
        _activeRewriteHistoryItem = null;
        _activeReplacementOriginalBackupPath = null;
        RefreshQueueList();
        RefreshHistoryList();
        UpdateReviewVideosButton();
        PersistWorkflowState();
    }

    private static bool TryDeleteReplacedOriginalBackup(string? originalBackupPath, string outputPath)
    {
        if (string.IsNullOrWhiteSpace(originalBackupPath))
        {
            return true;
        }

        try
        {
            string normalizedBackupPath = Path.GetFullPath(originalBackupPath);
            string normalizedOutputPath = Path.GetFullPath(outputPath);
            string? outputDirectory = Path.GetDirectoryName(normalizedOutputPath);
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                return false;
            }

            string originalsDirectory = Path.GetFullPath(Path.Combine(outputDirectory, "Originals"));
            if (string.Equals(normalizedBackupPath, normalizedOutputPath, StringComparison.OrdinalIgnoreCase) ||
                !IsPathWithinDirectory(normalizedBackupPath, originalsDirectory))
            {
                return false;
            }

            if (!File.Exists(normalizedBackupPath))
            {
                return true;
            }

            if ((File.GetAttributes(normalizedBackupPath) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(originalsDirectory) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            File.Delete(normalizedBackupPath);
            return !File.Exists(normalizedBackupPath);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool IsPathWithinDirectory(string filePath, string directoryPath)
    {
        string normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath)) +
            Path.DirectorySeparatorChar;
        return filePath.StartsWith(normalizedDirectory, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshQueueList()
    {
        _queueList.BeginUpdate();
        _queueList.Items.Clear();
        foreach (var item in _queueItems.OrderBy(q => q.Status == "Completed").ThenBy(q => q.CreatedAt))
        {
            var row = new ListViewItem(item.Status == "Completed" ? "✓ Done" : "Pending") { Tag = item };
            row.SubItems.Add(item.Customer);
            row.SubItems.Add(item.ProjectName);
            row.SubItems.Add(item.TapeLabel);
            if (item.Status == "Completed") row.ForeColor = Color.FromArgb(150, 205, 155);
            _queueList.Items.Add(row);
        }
        _queueList.EndUpdate();
    }

    private void RefreshHistoryList()
    {
        CaptureHistoryItem? desired = SelectedHistoryItem();
        _historyList.BeginUpdate();
        _historyList.Items.Clear();
        foreach (CaptureHistoryItem item in SortedHistoryItems().Take(500))
        {
            var row = new ListViewItem(HistoryStatusText(item)) { Tag = item };
            row.SubItems.Add(item.CapturedAt.ToString("MM/dd/yy HH:mm"));
            row.SubItems.Add(item.Customer);
            row.SubItems.Add(item.ProjectName);
            row.SubItems.Add(item.TapeLabel);
            _historyList.Items.Add(row);
            if (ReferenceEquals(item, desired))
            {
                row.Selected = true;
            }
        }
        _historyList.EndUpdate();
        UpdateReviewVideosButton();
        UpdateHistoryActions();
    }

    private void UpdateHistoryActions()
    {
        var item = SelectedHistoryItem();
        _resolveMissingFileButton.Enabled = item is not null && IsMissingFile(item);
    }

    private void ChangeHistorySort(int column)
    {
        if (_historySortColumn == column)
        {
            _historySortDescending = !_historySortDescending;
        }
        else
        {
            _historySortColumn = column;
            _historySortDescending = false;
        }

        RefreshHistoryList();
    }

    private IEnumerable<CaptureHistoryItem> SortedHistoryItems() => _historySortColumn switch
    {
        0 => CaptureHistoryDisplaySort.ByText(_historyItems, HistoryStatusText, _historySortDescending),
        1 => CaptureHistoryDisplaySort.ByKey(_historyItems, item => item.CapturedAt, _historySortDescending),
        2 => CaptureHistoryDisplaySort.ByText(_historyItems, item => item.Customer, _historySortDescending),
        3 => SortedHistoryProjects(),
        4 => CaptureHistoryDisplaySort.ByText(_historyItems, item => item.TapeLabel, _historySortDescending),
        _ => _historyItems
    };

    private IEnumerable<CaptureHistoryItem> SortedHistoryProjects()
    {
        var items = _historyItems.Select(item => new
        {
            Item = item,
            Project = _projects.FirstOrDefault(project => project.Id == item.ProjectId)
        });
        return _historySortDescending
            ? items.OrderByDescending(entry => entry.Project?.DropOffDate ?? DateTime.MinValue)
                .ThenByDescending(entry => entry.Item.ProjectName, StringComparer.OrdinalIgnoreCase)
                .Select(entry => entry.Item)
            : items.OrderBy(entry => entry.Project?.DropOffDate ?? DateTime.MaxValue)
                .ThenBy(entry => entry.Item.ProjectName, StringComparer.OrdinalIgnoreCase)
                .Select(entry => entry.Item);
    }

    private static string HistoryStatusText(CaptureHistoryItem item)
    {
        if (IsMissingFile(item))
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
            CaptureReviewStatus.Discarded => "Discarded",
            _ => item.ReviewStatus.ToString()
        };
    }

    private static bool IsMissingFile(CaptureHistoryItem item) =>
        item.ReviewStatus == CaptureReviewStatus.NeedsReview && !File.Exists(item.OutputPath);

    private void UpdateReviewVideosButton()
    {
        int needsReview = _historyItems.Count(item => IsReviewableNeedsReview(item) || RecordingQualityPolicy.IsUnresolved(item));
        _reviewVideosButton.Text = $"Review Videos ({needsReview})";
    }

    private static bool IsReviewableNeedsReview(CaptureHistoryItem item) =>
        item.ReviewStatus == CaptureReviewStatus.NeedsReview && File.Exists(item.OutputPath);

    private void ShowReviewVideos()
    {
        if (string.IsNullOrWhiteSpace(_ffmpegPath))
        {
            RefreshFfmpegStatus();
        }

        if (string.IsNullOrWhiteSpace(_ffmpegPath))
        {
            MessageBox.Show(this, "FFmpeg is required to trim completed recordings.", "Review & Trim", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (_reviewTrimForm is { IsDisposed: false })
        {
            _reviewTrimForm.Activate();
            return;
        }

        _reviewTrimForm = new ReviewTrimForm(
            _historyItems,
            _ffmpegPath,
            SelectedProject?.Id,
            () => _captureState is CaptureUiState.Recording or CaptureUiState.Paused or CaptureUiState.Finalizing,
            () =>
            {
                bool saved = PersistWorkflowState();
                RefreshHistoryList();
                return saved;
            });
        _reviewTrimForm.FrameAccurateTrimRequested += (_, request) => _reviewWorkQueue.Enqueue(request);
        _reviewTrimForm.FormClosed += (_, _) => _reviewTrimForm = null;
        _reviewTrimForm.Show(this);
    }

    private void ReviewWorkQueue_Completed(object? sender, QueuedTrimCompletedEventArgs e)
    {
        SafeBeginInvoke(() =>
        {
            if (e.Error is null && e.Result is not null)
            {
                CaptureHistoryItem item = e.Request.TrimRequest.HistoryItem;
                if (e.Result.StagingPath is not null)
                {
                    try
                    {
                        ReviewPromotionService.QueueTrim(item, e.Result.StagingPath,
                            e.Request.TrimRequest.OriginalDurationSeconds, e.Result.FinalDurationSeconds,
                            e.Request.TrimRequest.Start.TotalSeconds, e.Request.TrimRequest.End.TotalSeconds,
                            e.Request.TrimRequest.Method, PersistWorkflowState);
                    }
                    catch (Exception ex)
                    {
                        e = new QueuedTrimCompletedEventArgs(e.Request, null, ex);
                        if (_reviewTrimForm is not { IsDisposed: false })
                            MessageBox.Show(this, ex.Message, "Unable to Complete Trim",
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    RefreshHistoryList();
                    _reviewTrimForm?.CompleteQueuedTrim(e);
                    return;
                }
                item.ReviewStatus = CaptureReviewStatus.CompleteTrimmed;
                item.ReviewDisposition = null;
                if (item.FinishedOutputPath is null || item.OriginalBackupPath is null)
                    item.OriginalBackupPath = e.Result.BackupPath;
                item.OriginalDurationSeconds = e.Request.TrimRequest.OriginalDurationSeconds;
                item.FinalDurationSeconds = e.Result.FinalDurationSeconds;
                item.TrimStartSeconds = e.Request.TrimRequest.Start.TotalSeconds;
                item.TrimEndSeconds = e.Request.TrimRequest.End.TotalSeconds;
                item.TrimMethod = TrimMethod.FrameAccurate;
                item.ReviewedAt = DateTime.Now;
                item.FileSizeBytes = File.Exists(item.OutputPath) ? new FileInfo(item.OutputPath).Length : 0;
                item.Quality = new RecordingQualityResult { AudioExpected = item.Quality?.AudioExpected ?? true };
                if (!PersistWorkflowState())
                {
                    e = new QueuedTrimCompletedEventArgs(e.Request, null,
                        new IOException("The trim was applied, but its review record could not be saved. " +
                            "The original remains in the Originals folder; resolve the save error before continuing."));
                }
                RefreshHistoryList();
            }

            _reviewTrimForm?.CompleteQueuedTrim(e);
        });
    }

    private void OpenSelectedHistoryFile(bool folder)
    {
        var item = SelectedHistoryItem();
        if (item is null || string.IsNullOrWhiteSpace(item.OutputPath)) return;
        var target = folder ? Path.GetDirectoryName(item.OutputPath) : item.OutputPath;
        if (string.IsNullOrWhiteSpace(target) || (!File.Exists(target) && !Directory.Exists(target)))
        {
            MessageBox.Show(this, "That saved file or folder is no longer available.", "Capture History", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    private void DiscardSelectedCapture()
    {
        var item = SelectedHistoryItem();
        if (item is null || item.ReviewStatus == CaptureReviewStatus.Discarded ||
            item.PendingReviewPromotion is not null)
        {
            return;
        }

        bool isOriginal = item.FinishedOutputPath is not null && CaptureFileLayout.IsInsideOriginals(item.OutputPath);
        var prompt = $"Discard this capture?\n\n{item.Customer} - {item.ProjectName}\n{item.TapeLabel}\n\n" +
            (isOriginal ? "The original recording will remain untouched." :
                "The finished MP4 will be permanently deleted. Any Originals file will remain untouched.");
        if (MessageBox.Show(
                this,
                prompt,
                "Blank / TV / Do Not Keep",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        try
        {
            if (!isOriginal && File.Exists(item.OutputPath))
            {
                File.Delete(item.OutputPath);
            }

            if (!isOriginal) item.FileSizeBytes = 0;
            item.ReviewStatus = CaptureReviewStatus.Discarded;
            item.DiscardedAt = DateTime.Now;
            PersistWorkflowState();
            RefreshHistoryList();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Unable to Discard Capture", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void MarkSelectedMissingFileAsDiscarded()
    {
        var item = SelectedHistoryItem();
        if (item is null || !IsMissingFile(item))
        {
            return;
        }

        if (!ConfirmMarkMissingFileAsDiscarded(item))
        {
            return;
        }

        item.ReviewStatus = CaptureReviewStatus.Discarded;
        item.DiscardedAt = DateTime.Now;
        PersistWorkflowState();
        RefreshHistoryList();
    }

    private bool ConfirmMarkMissingFileAsDiscarded(CaptureHistoryItem item)
    {
        using var dialog = new Form
        {
            Text = "Mark Missing as Discarded",
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(550, 250),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = Color.FromArgb(34, 36, 39),
            ForeColor = Color.WhiteSmoke
        };
        var message = new Label
        {
            Text = "The saved MP4 for this recording cannot be found.\n\n" +
                "Only mark this recording Discarded if you know the missing video does not need to be recovered or recaptured.\n\n" +
                $"Customer: {item.Customer}\nProject: {item.ProjectName}\nTape: {item.TapeLabel}\n\n" +
                "This will keep the Capture History record but mark it Discarded.",
            Location = new Point(16, 16),
            Size = new Size(518, 165),
            ForeColor = Color.WhiteSmoke
        };
        var confirm = new Button { Text = "Mark as Discarded", Location = new Point(254, 202), Size = new Size(138, 30) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(458, 202), Size = new Size(76, 30) };
        confirm.Click += (_, _) => dialog.DialogResult = DialogResult.Yes;
        dialog.Controls.AddRange([message, confirm, cancel]);
        dialog.AcceptButton = confirm;
        dialog.CancelButton = cancel;
        return dialog.ShowDialog(this) == DialogResult.Yes;
    }

    private void EditSelectedHistoryDetails()
    {
        var item = SelectedHistoryItem();
        if (item is null)
        {
            return;
        }

        if (item.PendingReviewPromotion is not null)
        {
            MessageBox.Show(this, "Wait for the pending review output to finish before changing details.",
                "Edit Details", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var details = new RecordingDetailsForm(_customers, _projects, item);
        if (details.ShowDialog(this) != DialogResult.OK || details.Customer is null || details.Project is null)
        {
            return;
        }

        string targetPath;
        try
        {
            targetPath = BuildOutputPath(details.Customer, details.Project, details.TapeTitle);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Invalid Tape Title", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        string finishedTarget = targetPath;
        bool originalsFirstPending = item.FinishedOutputPath is not null &&
            string.Equals(Path.GetFullPath(item.OutputPath),
                Path.GetFullPath(CaptureFileLayout.OriginalPath(item.FinishedOutputPath)), StringComparison.OrdinalIgnoreCase);
        if (originalsFirstPending) targetPath = CaptureFileLayout.OriginalPath(finishedTarget);
        if (!string.Equals(item.OutputPath, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(targetPath) || (originalsFirstPending && File.Exists(finishedTarget)))
            {
                MessageBox.Show(this, "A recording already exists at the corrected customer, project, and title. Details were not changed.", "Edit Details", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var titleChanged = !string.Equals(item.TapeLabel, details.TapeTitle, StringComparison.Ordinal);
            var locationChanged = item.CustomerId != details.Customer.Id || item.ProjectId != details.Project.Id;
            var confirmation = titleChanged && locationChanged
                ? "This will move and rename the saved recording. Continue?"
                : locationChanged
                    ? "This will move the saved recording to the selected customer/project folder. Continue?"
                    : "This will rename the saved recording. Continue?";

            if (MessageBox.Show(this, confirmation, "Update Recording", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                return;
            }

            try
            {
                MoveRecordingFiles(item, targetPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Unable to Move Recording", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }
        if (item.FinishedOutputPath is not null) item.FinishedOutputPath = finishedTarget;

        item.CustomerId = details.Customer.Id;
        item.ProjectId = details.Project.Id;
        item.Customer = details.Customer.FullName;
        item.ProjectName = details.Project.DisplayName;
        if (!string.IsNullOrWhiteSpace(details.TapeTitle))
        {
            item.TapeLabel = details.TapeTitle;
        }
        PersistWorkflowState();
        RefreshHistoryList();
    }

    private static void MoveRecordingFiles(CaptureHistoryItem item, string targetPath)
    {
        if (!File.Exists(item.OutputPath))
        {
            throw new FileNotFoundException("The saved recording is no longer available.", item.OutputPath);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var sourcePath = item.OutputPath;
        var sourceBackupPath = item.OriginalBackupPath;
        string? targetBackupPath = null;
        if (!string.IsNullOrWhiteSpace(sourceBackupPath) && File.Exists(sourceBackupPath))
        {
            targetBackupPath = Path.Combine(Path.GetDirectoryName(targetPath)!, "Originals", Path.GetFileName(targetPath));
            if (File.Exists(targetBackupPath))
            {
                throw new IOException("An original backup already exists at the corrected project location.");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(targetBackupPath)!);
        }

        File.Move(sourcePath, targetPath);
        try
        {
            if (targetBackupPath is not null && sourceBackupPath is not null)
            {
                File.Move(sourceBackupPath, targetBackupPath);
                item.OriginalBackupPath = targetBackupPath;
            }
            item.OutputPath = targetPath;
        }
        catch
        {
            if (File.Exists(targetPath) && !File.Exists(sourcePath))
            {
                File.Move(targetPath, sourcePath);
            }
            throw;
        }
    }

    private void UpdateDiskSpaceLabel()
    {
        try
        {
            var path = _saveFolderText.Text.Trim();
            var root = Path.GetPathRoot(string.IsNullOrWhiteSpace(path) ? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) : path);
            if (string.IsNullOrWhiteSpace(root)) return;
            var drive = new DriveInfo(root);
            _diskSpaceLabel.Text = $"Free space: {FormatFileSize(drive.AvailableFreeSpace)}";
            _diskSpaceLabel.ForeColor = drive.AvailableFreeSpace < 20L * 1024 * 1024 * 1024
                ? Color.FromArgb(245, 190, 105)
                : Color.Silver;
        }
        catch
        {
            _diskSpaceLabel.Text = "Free space: unavailable";
        }
    }

    private Customer? SelectedCustomer => _customerText.SelectedItem as Customer;

    private CustomerProject? SelectedProject => _projectCombo.SelectedItem as CustomerProject;

    private void UseNextUnlabeledTitle()
    {
        if (SelectedProject is null)
        {
            MessageBox.Show(this, "Select a customer and project before choosing an unlabeled title.", "Next Unlabeled", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var usedNumbers = _historyItems
            .Where(item => item.ProjectId == SelectedProject.Id && File.Exists(item.OutputPath))
            .Select(item => TryGetUnlabeledNumber(item.TapeLabel))
            .Where(number => number.HasValue)
            .Select(number => number!.Value)
            .ToHashSet();
        var next = 1;
        while (usedNumbers.Contains(next))
        {
            next++;
        }

        _tapeLabelText.Text = $"Unlabeled {next}";
        _tapeLabelText.Focus();
        _tapeLabelText.SelectAll();
    }

    private static int? TryGetUnlabeledNumber(string title)
    {
        const string prefix = "Unlabeled ";
        if (!title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(title[prefix.Length..], out var number) ||
            number < 1)
        {
            return null;
        }

        return number;
    }

    private void RefreshCustomerProjectSelectors(Guid? customerId, Guid? projectId)
    {
        _customerText.BeginUpdate();
        _customerText.Items.Clear();
        foreach (var customer in _customers.OrderBy(customer => customer.FullName))
        {
            _customerText.Items.Add(customer);
        }
        _customerText.Items.Add(_newCustomerChoice);
        _customerText.EndUpdate();

        SelectComboItem<Customer>(_customerText, customerId, customer => customer.Id);
        RefreshProjectSelector(customerId, projectId);
    }

    private void RefreshProjectSelector(Guid? customerId, Guid? projectId)
    {
        _projectCombo.BeginUpdate();
        _projectCombo.Items.Clear();
        if (customerId.HasValue)
        {
            foreach (var project in _projects
                         .Where(project => project.CustomerId == customerId.Value && !project.IsCompleted)
                         .OrderByDescending(project => project.DropOffDate))
            {
                _projectCombo.Items.Add(project);
            }
            _projectCombo.Items.Add(_newProjectChoice);
        }
        _projectCombo.EndUpdate();
        SelectComboItem<CustomerProject>(_projectCombo, projectId, project => project.Id);
    }

    private void SelectProjectFromCombo()
    {
        if (_projectCombo.SelectedItem is NewProjectChoice)
        {
            ShowNewProjectDatePicker();
            return;
        }

        SelectProject(_projectCombo.SelectedItem as CustomerProject);
    }

    private void ShowNewProjectDatePicker()
    {
        Customer? customer = SelectedCustomer;
        if (customer is null)
        {
            MessageBox.Show(this, "Select a customer first.", "New Project", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var manager = new CustomerProjectForm(_customers, _projects, _historyItems, customer, null, chooseNewProjectDate: true);
        DialogResult result = manager.ShowDialog(this);
        if (manager.StateChanged)
        {
            PersistWorkflowState();
        }

        if (result == DialogResult.OK && manager.SelectedCustomer is not null && manager.SelectedProject is not null)
        {
            RefreshCustomerProjectSelectors(manager.SelectedCustomer.Id, manager.SelectedProject.Id);
        }
        else
        {
            RefreshCustomerProjectSelectors(customer.Id, null);
        }
    }

    private static void SelectComboItem<T>(ComboBox combo, Guid? id, Func<T, Guid> getId)
    {
        combo.SelectedIndex = -1;
        if (!id.HasValue)
        {
            return;
        }

        for (var index = 0; index < combo.Items.Count; index++)
        {
            if (combo.Items[index] is T item && getId(item) == id.Value)
            {
                combo.SelectedIndex = index;
                return;
            }
        }
    }

    private void SelectCustomer(Customer? customer)
    {
        SelectComboItem<Customer>(_customerText, customer?.Id, item => item.Id);
        RefreshProjectSelector(customer?.Id, null);
    }

    private void SelectCustomerFromCombo()
    {
        if (_customerText.SelectedItem is NewCustomerChoice)
        {
            ShowNewCustomerPrompt();
            return;
        }

        SelectCustomer(_customerText.SelectedItem as Customer);
    }

    private void ShowNewCustomerPrompt()
    {
        Customer? customer = CustomerProjectForm.PromptForCustomer(_customers, out bool created);
        if (customer is null)
        {
            RefreshCustomerProjectSelectors(null, null);
            return;
        }

        if (created)
        {
            PersistWorkflowState();
        }

        RefreshCustomerProjectSelectors(customer.Id, null);
    }

    private void SelectProject(CustomerProject? project)
    {
        if (project is null)
        {
            SelectComboItem<CustomerProject>(_projectCombo, null, item => item.Id);
            return;
        }

        var customer = _customers.FirstOrDefault(item => item.Id == project.CustomerId);
        SelectComboItem<Customer>(_customerText, customer?.Id, item => item.Id);
        RefreshProjectSelector(project.CustomerId, project.Id);
    }

    private void ShowCustomerProjectManager()
    {
        if (_stateLoadFailed || !PersistWorkflowState())
        {
            return;
        }
        bool statePersistedByCallback = false;
        using var manager = new CustomerProjectForm(
            _customers,
            _projects,
            _historyItems,
            SelectedCustomer,
            SelectedProject,
            projectStateChanged: () =>
            {
                statePersistedByCallback = true;
                RefreshAfterProjectStateChange();
            });
        var result = manager.ShowDialog(this);

        if (manager.StateChanged && !statePersistedByCallback)
        {
            PersistWorkflowState();
        }

        if (result == DialogResult.OK &&
            manager.SelectedCustomer is not null &&
            manager.SelectedProject is not null)
        {
            RefreshCustomerProjectSelectors(manager.SelectedCustomer.Id, manager.SelectedProject.Id);
        }
        else
        {
            RefreshCustomerProjectSelectors(SelectedCustomer?.Id, SelectedProject?.Id);
        }
    }

    private void RefreshAfterProjectStateChange()
    {
        Guid? customerId = SelectedCustomer?.Id;
        Guid? projectId = SelectedProject?.Id;
        if (customerId.HasValue && !_customers.Any(customer => customer.Id == customerId.Value))
        {
            customerId = null;
            projectId = null;
        }
        else if (projectId.HasValue && (!_projects.Any(project => project.Id == projectId.Value) ||
                                   _projects.Any(project => project.Id == projectId.Value && project.IsCompleted)))
        {
            projectId = null;
        }

        PersistWorkflowState();
        RefreshCustomerProjectSelectors(customerId, projectId);
        RefreshHistoryList();
    }

    private void MigrateLegacyOwnership()
    {
        foreach (var item in _queueItems)
        {
            var customerId = item.CustomerId;
            var projectId = item.ProjectId;
            EnsureOwnership(item.Customer, item.ProjectName, item.CreatedAt, ref customerId, ref projectId);
            item.CustomerId = customerId;
            item.ProjectId = projectId;
        }

        foreach (var item in _historyItems)
        {
            var customerId = item.CustomerId;
            var projectId = item.ProjectId;
            EnsureOwnership(item.Customer, item.ProjectName, item.CapturedAt, ref customerId, ref projectId);
            item.CustomerId = customerId;
            item.ProjectId = projectId;
        }
    }

    private void EnsureOwnership(
        string customerName,
        string projectName,
        DateTime date,
        ref Guid? customerId,
        ref Guid? projectId)
    {
        if (!customerId.HasValue)
        {
            var customer = _customers.FirstOrDefault(item =>
                string.Equals(item.FullName, customerName, StringComparison.OrdinalIgnoreCase));
            if (customer is null)
            {
                customer = new Customer { FullName = string.IsNullOrWhiteSpace(customerName) ? "Unassigned" : customerName };
                _customers.Add(customer);
            }
            customerId = customer.Id;
        }

        if (!projectId.HasValue)
        {
            var resolvedCustomerId = customerId.Value;
            var project = _projects.FirstOrDefault(item =>
                item.CustomerId == resolvedCustomerId &&
                string.Equals(item.DisplayName, projectName, StringComparison.OrdinalIgnoreCase));
            if (project is null)
            {
                project = new CustomerProject
                {
                    CustomerId = resolvedCustomerId,
                    DropOffDate = date.Date,
                    Name = string.IsNullOrWhiteSpace(projectName) ? null : projectName
                };
                _projects.Add(project);
            }
            projectId = project.Id;
        }
    }

    private void SetWorkflowEditingEnabled(bool enabled)
    {
        _addQueueButton.Enabled = enabled;
        _loadQueueButton.Enabled = enabled;
        _completeQueueButton.Enabled = enabled;
        _deleteQueueButton.Enabled = enabled;
        _queueList.Enabled = enabled;
        _notesText.Enabled = enabled;
        _discardCaptureButton.Enabled = enabled;
    }

    private sealed class NewCustomerChoice
    {
        public override string ToString() => "New Customer...";
    }

    private sealed class NewProjectChoice
    {
        public override string ToString() => "New Project...";
    }
}

internal static class CaptureHistoryDisplaySort
{
    public static IEnumerable<CaptureHistoryItem> ByText(
        IEnumerable<CaptureHistoryItem> items,
        Func<CaptureHistoryItem, string> selector,
        bool descending) =>
        descending
            ? items.OrderByDescending(selector, StringComparer.OrdinalIgnoreCase)
            : items.OrderBy(selector, StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<CaptureHistoryItem> ByKey<TKey>(
        IEnumerable<CaptureHistoryItem> items,
        Func<CaptureHistoryItem, TKey> selector,
        bool descending) =>
        descending ? items.OrderByDescending(selector) : items.OrderBy(selector);
}
