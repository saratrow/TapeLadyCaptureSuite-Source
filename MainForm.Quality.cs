using TapeLadyCaptureSuite.Models;
using TapeLadyCaptureSuite.Services;

namespace TapeLadyCaptureSuite;

internal sealed partial class MainForm
{
    private readonly RecordingQualityService _qualityService = new();
    private readonly System.Windows.Forms.Timer _qualityTimer = new();
    private CancellationTokenSource? _qualityCancellation;
    private Task? _qualityTask;
    private bool _qualitySuspended;
    private CaptureHistoryItem? _activePendingHistoryItem;
    private readonly HashSet<Guid> _failedReviewRecoveries = [];

    private void StartQualityScheduler()
    {
        _qualityTimer.Interval = 3000;
        _qualityTimer.Tick += (_, _) => StartPendingQualityWork();
        _qualityTimer.Start();
    }

    private void StartPendingQualityWork()
    {
        if (_closing || _stateLoadFailed || _stateSaveErrorShown || _qualitySuspended ||
            _qualityTask is { IsCompleted: false } ||
            _captureState is CaptureUiState.Recording or CaptureUiState.Paused or CaptureUiState.Finalizing ||
            string.IsNullOrWhiteSpace(_ffmpegPath))
        {
            return;
        }

        foreach (CaptureHistoryItem item in _historyItems.Where(item => item.Quality?.AwaitingFinalization == true))
        {
            TryRecoverPromotedRecording(item);
        }
        CaptureHistoryItem? pendingReview = _historyItems.FirstOrDefault(item =>
            item.PendingReviewPromotion is not null && !_failedReviewRecoveries.Contains(item.Id) &&
            !ReviewPromotionService.IsActive(item.Id));
        if (pendingReview is not null)
        {
            _qualityCancellation?.Dispose();
            _qualityCancellation = new CancellationTokenSource();
            _qualityTask = RecoverReviewPromotionAsync(pendingReview, _qualityCancellation.Token);
            return;
        }
        foreach (CaptureHistoryItem item in _historyItems.Where(item =>
                     item.Quality is { State: QualityState.Passed or QualityState.Warning } quality &&
                     !RecordingQualityPolicy.MatchesFile(item, quality)))
        {
            item.Quality = new RecordingQualityResult { AudioExpected = item.Quality!.AudioExpected };
        }

        CaptureHistoryItem? next = _historyItems.FirstOrDefault(item =>
            item.PendingReviewPromotion is null &&
            (item.Quality is null || item.Quality is { State: QualityState.Pending, AwaitingFinalization: false }));
        if (next is null)
        {
            return;
        }

        next.Quality ??= new RecordingQualityResult();
        if (!PersistWorkflowState())
        {
            return;
        }
        _qualityCancellation?.Dispose();
        _qualityCancellation = new CancellationTokenSource();
        _qualityTask = AnalyzeQualityAsync(next, _qualityCancellation.Token);
    }

    private async Task RecoverReviewPromotionAsync(CaptureHistoryItem item, CancellationToken token)
    {
        try
        {
            await ReviewPromotionService.RecoverAsync(item, PersistWorkflowState, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _failedReviewRecoveries.Add(item.Id);
            MessageBox.Show(this, ex.Message, "Review Recovery Needs Attention",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            RefreshHistoryList();
            _reviewTrimForm?.RefreshFromOwner();
        }
    }

    private void TryRecoverPromotedRecording(CaptureHistoryItem item)
    {
        if (!RecordingQualityPolicy.CanRecoverPromotedRecording(item))
        {
            return;
        }
        RecordingQualityResult quality = item.Quality!;
        quality.AwaitingFinalization = false;
        quality.Details = "Recovered finalized recording; quality analysis pending.";
        if (!PersistWorkflowState())
        {
            quality.AwaitingFinalization = true;
        }
    }

    private async Task AnalyzeQualityAsync(CaptureHistoryItem item, CancellationToken token)
    {
        RecordingQualityResult original = item.Quality!;
        try
        {
            RecordingQualityResult result = await _qualityService.AnalyzeAsync(
                _ffmpegPath!, item.OutputPath, original.AudioExpected, token, item.BlankScreenSignatures);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(item.Quality, original))
            {
                return;
            }
            item.Quality = result;
            if (!PersistWorkflowState())
            {
                item.Quality = original;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(item.Quality, original))
            {
                original.State = QualityState.Unavailable;
                original.Details = $"Quality analysis unavailable: {ex.Message}";
                PersistWorkflowState();
            }
        }
        finally
        {
            RefreshHistoryList();
            _reviewTrimForm?.RefreshFromOwner();
        }
    }

    private async Task SuspendQualityWorkAsync()
    {
        _qualitySuspended = true;
        _qualityCancellation?.Cancel();
        if (_qualityTask is not null)
        {
            await _qualityTask;
        }
        _qualityCancellation?.Dispose();
        _qualityCancellation = null;
        _qualityTask = null;
    }

    private void CreatePendingCapture(string outputPath, bool audioExpected)
    {
        var existing = new FileInfo(outputPath);
        _activePendingHistoryItem = new CaptureHistoryItem
        {
            CustomerId = _activeRecordingCustomer?.Id,
            ProjectId = _activeRecordingProject?.Id,
            Customer = _activeRecordingCustomer?.FullName ?? "",
            ProjectName = _activeRecordingProject?.DisplayName ?? "",
            TapeLabel = _activeRecordingTapeTitle ?? "",
            OutputPath = outputPath,
            FinishedOutputPath = Path.Combine(
                Path.GetDirectoryName(Path.GetDirectoryName(outputPath)!)!, Path.GetFileName(outputPath)),
            BlankScreenSignatures = GetSelectedBlankProfiles()
                .Where(profile => BlankScreenDetection.ValidCalibration(profile.AudioCalibration) &&
                    _audioDeviceCombo.SelectedItem is AudioSourceInfo source &&
                    profile.AudioCalibration?.Source?.Matches(source) == true)
                .Select(BlankEquipmentService.CopySignature).ToList(),
            Quality = new RecordingQualityResult
            {
                AudioExpected = audioExpected,
                AwaitingFinalization = true,
                PreviousSizeBytes = existing.Exists ? existing.Length : null,
                PreviousModifiedUtc = existing.Exists ? existing.LastWriteTimeUtc : null,
                Details = "Recording not yet finalized; check the recovery session."
            }
        };
        _historyItems.Insert(0, _activePendingHistoryItem);
        if (!PersistWorkflowState())
        {
            _historyItems.Remove(_activePendingHistoryItem);
            _activePendingHistoryItem = null;
            throw new IOException("The recording recovery record could not be saved; recording was not started.");
        }
    }

    private void RecordPromotionReady(string stagingPath)
    {
        RecordingQualityResult quality = _activePendingHistoryItem?.Quality
            ?? throw new InvalidOperationException("The recording recovery record is missing.");
        var staging = new FileInfo(stagingPath);
        quality.PromotionStagingPath = stagingPath;
        quality.PromotionSizeBytes = staging.Length;
        quality.PromotionModifiedUtc = staging.LastWriteTimeUtc;
        quality.Details = "Final recording promotion in progress.";
        if (!PersistWorkflowState())
        {
            throw new IOException("The recording promotion recovery record could not be saved.");
        }
    }
}
