using System.Collections.Concurrent;
using System.Security.Cryptography;
using TapeLadyCaptureSuite.Models;

namespace TapeLadyCaptureSuite.Services;

internal static class ReviewPromotionService
{
    private static readonly ConcurrentDictionary<Guid, byte> Active = new();

    public static bool IsActive(Guid id) => Active.ContainsKey(id);

    public static void QueueCopy(CaptureHistoryItem item, Func<bool> persist)
    {
        ValidateOriginal(item);
        var source = new FileInfo(item.OutputPath);
        item.PendingReviewPromotion = new ReviewPromotion
        {
            OriginalPath = item.OutputPath,
            FinishedPath = item.FinishedOutputPath!,
            StagingPath = Path.Combine(Path.GetDirectoryName(item.FinishedOutputPath)!, $".tlcs-review-{Guid.NewGuid():N}.mp4"),
            OriginalSizeBytes = source.Length,
            OriginalModifiedUtc = source.LastWriteTimeUtc,
            Status = CaptureReviewStatus.CompleteNoTrimNeeded,
            ReviewedAt = DateTime.Now,
            AwaitingCopy = true
        };
        SaveQueue(item, persist);
    }

    public static void QueueTrim(CaptureHistoryItem item, string stagingPath, double originalDuration,
        double finalDuration, double start, double end, TrimMethod method, Func<bool> persist)
    {
        ValidateOriginal(item);
        var source = new FileInfo(item.OutputPath);
        var staging = new FileInfo(stagingPath);
        if (!staging.Exists || staging.Length == 0 ||
            !SamePath(Path.GetDirectoryName(stagingPath)!, Path.GetDirectoryName(item.FinishedOutputPath)!) ||
            !Path.GetFileName(stagingPath).StartsWith(".tlcs-review-", StringComparison.Ordinal))
            throw new IOException("The prepared trim is missing or invalid.");
        item.PendingReviewPromotion = new ReviewPromotion
        {
            OriginalPath = item.OutputPath,
            FinishedPath = item.FinishedOutputPath!,
            StagingPath = stagingPath,
            SizeBytes = staging.Length,
            ModifiedUtc = staging.LastWriteTimeUtc,
            OriginalSizeBytes = source.Length,
            OriginalModifiedUtc = source.LastWriteTimeUtc,
            Status = CaptureReviewStatus.CompleteTrimmed,
            OriginalDurationSeconds = originalDuration,
            FinalDurationSeconds = finalDuration,
            TrimStartSeconds = start,
            TrimEndSeconds = end,
            TrimMethod = method,
            ReviewedAt = DateTime.Now,
            AwaitingHash = true
        };
        SaveQueue(item, persist);
    }

    private static void ValidateOriginal(CaptureHistoryItem item)
    {
        if (item.PendingReviewPromotion is not null || string.IsNullOrWhiteSpace(item.FinishedOutputPath) ||
            !SamePath(item.OutputPath, CaptureFileLayout.OriginalPath(item.FinishedOutputPath)))
            throw new InvalidOperationException("The original is not ready for review promotion.");
        var source = new FileInfo(item.OutputPath);
        if (!source.Exists || source.Length == 0) throw new IOException("The original is missing or empty.");
        if (File.Exists(item.FinishedOutputPath))
            throw new IOException("A finished recording already exists at the destination; no file was overwritten.");
    }

    private static void SaveQueue(CaptureHistoryItem item, Func<bool> persist)
    {
        if (!persist())
        {
            item.PendingReviewPromotion = null;
            throw new IOException("The review recovery record could not be saved.");
        }
    }

    public static async Task RecoverAsync(CaptureHistoryItem item, Func<bool> persist, CancellationToken token)
    {
        if (!Active.TryAdd(item.Id, 0))
            throw new InvalidOperationException("This recording is already being promoted.");
        try { await RecoverCoreAsync(item, persist, token); }
        finally { Active.TryRemove(item.Id, out _); }
    }

    private static async Task RecoverCoreAsync(CaptureHistoryItem item, Func<bool> persist, CancellationToken token)
    {
        ReviewPromotion promotion = item.PendingReviewPromotion
            ?? throw new InvalidOperationException("No review promotion is pending.");
        if (promotion.Status is not (CaptureReviewStatus.CompleteTrimmed or CaptureReviewStatus.CompleteNoTrimNeeded) ||
            string.IsNullOrWhiteSpace(item.FinishedOutputPath) ||
            !SamePath(item.OutputPath, promotion.OriginalPath) ||
            !SamePath(item.FinishedOutputPath, promotion.FinishedPath) ||
            !SamePath(CaptureFileLayout.OriginalPath(promotion.FinishedPath), promotion.OriginalPath) ||
            !SamePath(Path.GetDirectoryName(promotion.StagingPath)!, Path.GetDirectoryName(promotion.FinishedPath)!) ||
            !Path.GetFileName(promotion.StagingPath).StartsWith(".tlcs-review-", StringComparison.Ordinal) ||
            !File.Exists(promotion.OriginalPath))
            throw new InvalidDataException("The review recovery record is inconsistent; no files were changed.");

        var original = new FileInfo(promotion.OriginalPath);
        if (original.Length != promotion.OriginalSizeBytes || original.LastWriteTimeUtc != promotion.OriginalModifiedUtc)
            throw new IOException("The original changed after review; no file was promoted.");
        if (promotion.AwaitingCopy)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(promotion.FinishedPath)!);
            if (File.Exists(promotion.StagingPath))
            {
                string sourceHash = await HashAsync(promotion.OriginalPath, token);
                string stagingHash = await HashAsync(promotion.StagingPath, token);
                if (!string.Equals(sourceHash, stagingHash, StringComparison.Ordinal))
                    throw new IOException("The prepared approval copy does not match the original.");
            }
            else
            {
                await ProjectDeliveryService.CopyAndVerifyAsync(
                    new DeliveryCandidate(promotion.OriginalPath, Path.GetFileName(promotion.FinishedPath), original.Length),
                    promotion.StagingPath, 0, 1, null, token);
            }
            original.Refresh();
            if (!original.Exists || original.Length != promotion.OriginalSizeBytes ||
                original.LastWriteTimeUtc != promotion.OriginalModifiedUtc)
                throw new IOException("The original changed while the approved copy was made.");
            var staged = new FileInfo(promotion.StagingPath);
            promotion.SizeBytes = staged.Length;
            promotion.ModifiedUtc = staged.LastWriteTimeUtc;
            promotion.Sha256 = await HashAsync(promotion.StagingPath, token);
            promotion.AwaitingCopy = false;
            if (!persist())
            {
                promotion.AwaitingCopy = true;
                throw new IOException("The approved copy recovery record could not be saved.");
            }
        }
        else if (promotion.AwaitingHash)
        {
            var staged = new FileInfo(promotion.StagingPath);
            if (!staged.Exists || staged.Length != promotion.SizeBytes || staged.LastWriteTimeUtc != promotion.ModifiedUtc)
                throw new IOException("The prepared trim changed; no file was promoted.");
            promotion.Sha256 = await HashAsync(promotion.StagingPath, token);
            staged.Refresh();
            if (!staged.Exists || staged.Length != promotion.SizeBytes || staged.LastWriteTimeUtc != promotion.ModifiedUtc)
                throw new IOException("The prepared trim changed during verification.");
            promotion.AwaitingHash = false;
            if (!persist())
            {
                promotion.AwaitingHash = true;
                throw new IOException("The trim verification record could not be saved.");
            }
        }

        if (File.Exists(promotion.StagingPath))
        {
            if (!await MatchesAsync(promotion.StagingPath, promotion, token))
                throw new IOException("The staged review output changed; no files were promoted.");
            token.ThrowIfCancellationRequested();
            File.Move(promotion.StagingPath, promotion.FinishedPath, overwrite: false);
        }
        else if (!await MatchesAsync(promotion.FinishedPath, promotion, token))
        {
            throw new IOException("The review output cannot be recovered automatically.");
        }

        string oldOutput = item.OutputPath;
        string? oldBackup = item.OriginalBackupPath;
        CaptureReviewStatus oldStatus = item.ReviewStatus;
        CaptureReviewDisposition? oldDisposition = item.ReviewDisposition;
        double? oldOriginalDuration = item.OriginalDurationSeconds, oldFinalDuration = item.FinalDurationSeconds;
        double? oldStart = item.TrimStartSeconds, oldEnd = item.TrimEndSeconds;
        TrimMethod? oldMethod = item.TrimMethod;
        DateTime? oldReviewedAt = item.ReviewedAt;
        long oldSize = item.FileSizeBytes;
        RecordingQualityResult? oldQuality = item.Quality;
        item.OutputPath = promotion.FinishedPath;
        item.OriginalBackupPath = promotion.OriginalPath;
        item.ReviewStatus = promotion.Status;
        item.ReviewDisposition = null;
        item.OriginalDurationSeconds = promotion.OriginalDurationSeconds;
        item.FinalDurationSeconds = promotion.FinalDurationSeconds;
        item.TrimStartSeconds = promotion.TrimStartSeconds;
        item.TrimEndSeconds = promotion.TrimEndSeconds;
        item.TrimMethod = promotion.TrimMethod;
        item.ReviewedAt = promotion.ReviewedAt;
        item.FileSizeBytes = promotion.SizeBytes;
        item.Quality = new RecordingQualityResult { AudioExpected = oldQuality?.AudioExpected ?? true };
        item.PendingReviewPromotion = null;
        if (!persist())
        {
            item.OutputPath = oldOutput;
            item.OriginalBackupPath = oldBackup;
            item.ReviewStatus = oldStatus;
            item.ReviewDisposition = oldDisposition;
            item.OriginalDurationSeconds = oldOriginalDuration;
            item.FinalDurationSeconds = oldFinalDuration;
            item.TrimStartSeconds = oldStart;
            item.TrimEndSeconds = oldEnd;
            item.TrimMethod = oldMethod;
            item.ReviewedAt = oldReviewedAt;
            item.FileSizeBytes = oldSize;
            item.Quality = oldQuality;
            item.PendingReviewPromotion = promotion;
            throw new IOException("The review output was promoted, but the history update could not be saved.");
        }
    }

    private static bool SamePath(string first, string second) =>
        string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> MatchesAsync(string path, ReviewPromotion promotion, CancellationToken token)
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length == promotion.SizeBytes && file.LastWriteTimeUtc == promotion.ModifiedUtc &&
            string.Equals(await HashAsync(path, token), promotion.Sha256, StringComparison.Ordinal);
    }

    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
    }
}
