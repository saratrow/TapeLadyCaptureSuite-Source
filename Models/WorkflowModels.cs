namespace TapeLadyCaptureSuite.Models;

internal sealed class Customer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string FullName { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public override string ToString() => FullName;
}

internal sealed class CustomerProject
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CustomerId { get; set; }
    public DateTime DropOffDate { get; set; } = DateTime.Today;
    public string? Name { get; set; }
    public bool IsCompleted { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DeliveryMethod? DeliveryMethod { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? DropOffDate.ToString("MM-dd-yyyy")
        : Name;

    public override string ToString() => DisplayName;
}

internal enum DeliveryMethod
{
    UsbVerified,
    ExternalManual
}

internal sealed class QueueItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? CustomerId { get; set; }
    public Guid? ProjectId { get; set; }
    public string Customer { get; set; } = string.Empty;
    public string ProjectName { get; set; } = string.Empty;
    public string TapeLabel { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public string Status { get; set; } = "Pending";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime? CompletedAt { get; set; }
    public string? OutputPath { get; set; }
}

internal sealed class CaptureHistoryItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? CustomerId { get; set; }
    public Guid? ProjectId { get; set; }
    public DateTime CapturedAt { get; set; } = DateTime.Now;
    public string Customer { get; set; } = string.Empty;
    public string ProjectName { get; set; } = string.Empty;
    public string TapeLabel { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;
    public string? FinishedOutputPath { get; set; }
    public ReviewPromotion? PendingReviewPromotion { get; set; }
    public long FileSizeBytes { get; set; }
    public CaptureReviewStatus ReviewStatus { get; set; } = CaptureReviewStatus.NeedsReview;
    public CaptureReviewDisposition? ReviewDisposition { get; set; }
    public string? OriginalBackupPath { get; set; }
    public double? OriginalDurationSeconds { get; set; }
    public double? FinalDurationSeconds { get; set; }
    public double? TrimStartSeconds { get; set; }
    public double? TrimEndSeconds { get; set; }
    public TrimMethod? TrimMethod { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public DateTime? DiscardedAt { get; set; }
    public RecordingQualityResult? Quality { get; set; }
    public bool HiddenFromReview { get; set; }
    public List<BlankScreenProfile> BlankScreenSignatures { get; set; } = [];
}

internal sealed class ReviewPromotion
{
    public string OriginalPath { get; set; } = string.Empty;
    public string FinishedPath { get; set; } = string.Empty;
    public string StagingPath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public bool AwaitingCopy { get; set; }
    public bool AwaitingHash { get; set; }
    public long OriginalSizeBytes { get; set; }
    public DateTime OriginalModifiedUtc { get; set; }
    public CaptureReviewStatus Status { get; set; }
    public double? OriginalDurationSeconds { get; set; }
    public double? FinalDurationSeconds { get; set; }
    public double? TrimStartSeconds { get; set; }
    public double? TrimEndSeconds { get; set; }
    public TrimMethod? TrimMethod { get; set; }
    public DateTime ReviewedAt { get; set; }
}

internal enum QualityState
{
    Pending,
    Passed,
    Warning,
    Failed,
    Unavailable
}

internal sealed class RecordingQualityResult
{
    public QualityState State { get; set; } = QualityState.Pending;
    public bool AudioExpected { get; set; } = true;
    public bool HasVideo { get; set; }
    public bool HasAudio { get; set; }
    public bool SilenceWarning { get; set; }
    public bool OtherWarning { get; set; }
    public bool SilentSourceVerified { get; set; }
    public DateTime? SilentSourceVerifiedAt { get; set; }
    public DateTime? AnalyzedAt { get; set; }
    public long FileSizeBytes { get; set; }
    public DateTime FileModifiedUtc { get; set; }
    public double? VideoDurationSeconds { get; set; }
    public double? AudioDurationSeconds { get; set; }
    public double? LeftPeakDb { get; set; }
    public double? LeftRmsDb { get; set; }
    public double? RightPeakDb { get; set; }
    public double? RightRmsDb { get; set; }
    public string Details { get; set; } = "Quality analysis pending.";
    public List<string> SilentSections { get; set; } = [];
    public bool AwaitingFinalization { get; set; }
    public string? PromotionStagingPath { get; set; }
    public long PromotionSizeBytes { get; set; }
    public DateTime PromotionModifiedUtc { get; set; }
    public long? PreviousSizeBytes { get; set; }
    public DateTime? PreviousModifiedUtc { get; set; }
}

internal sealed class BlankScreenProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Version { get; set; } = 1;
    public string Name { get; set; } = string.Empty;
    public string VideoDevice { get; set; } = string.Empty;
    public string Input { get; set; } = string.Empty;
    public DateTime LearnedAt { get; set; }
    public double Red { get; set; }
    public double Green { get; set; }
    public double Blue { get; set; }
    public double ColorVariation { get; set; }
    public double EdgeDetail { get; set; }
    public BlankAudioCalibration? AudioCalibration { get; set; }
    public override string ToString() => Name;
}

internal sealed class BlankAudioCalibration
{
    public AudioSourcePreference? Source { get; set; }
    public double LeftPeakDb { get; set; }
    public double LeftRmsDb { get; set; }
    public double RightPeakDb { get; set; }
    public double RightRmsDb { get; set; }
}

internal sealed class BlankEquipmentProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string VideoDevice { get; set; } = string.Empty;
    public string Input { get; set; } = string.Empty;
    public List<BlankScreenProfile> Signatures { get; set; } = [];
    public override string ToString() => Name;
}

internal sealed class BlankEquipmentSelection
{
    public string VideoDevice { get; set; } = string.Empty;
    public string Input { get; set; } = string.Empty;
    public AudioSourcePreference? AudioSource { get; set; }
    public Guid EquipmentId { get; set; }
}

internal enum CaptureReviewStatus
{
    NeedsReview,
    CompleteTrimmed,
    CompleteNoTrimNeeded,
    Discarded
}

internal enum CaptureReviewDisposition
{
    Blank,
    TvCommercial,
    DoNotTransfer
}

internal enum TrimMethod
{
    FastLossless,
    FrameAccurate
}

internal sealed class AppState
{
    public string SaveFolder { get; set; } = string.Empty;
    public string PreferredVideoDevice { get; set; } = string.Empty;
    public string PreferredAudioDevice { get; set; } = string.Empty;
    public AudioSourcePreference? PreferredAudioSource { get; set; }
    public List<Customer> Customers { get; set; } = [];
    public List<CustomerProject> Projects { get; set; } = [];
    public List<QueueItem> Queue { get; set; } = [];
    public List<CaptureHistoryItem> History { get; set; } = [];
    public List<BlankScreenProfile> BlankProfiles { get; set; } = [];
    public List<BlankEquipmentProfile> BlankEquipmentProfiles { get; set; } = [];
    public List<BlankEquipmentSelection> BlankEquipmentSelections { get; set; } = [];
    public bool LegacyBlankProfilesMigrated { get; set; }
}
