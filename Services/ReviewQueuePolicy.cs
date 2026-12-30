using TapeLadyCaptureSuite.Models;

namespace TapeLadyCaptureSuite.Services;

internal static class ReviewQueuePolicy
{
    public static bool Includes(CaptureHistoryItem item, Guid? projectId, bool allProjects, int filter) =>
        (allProjects || item.ProjectId == projectId) && filter switch
        {
            0 => !item.HiddenFromReview &&
                ((item.ReviewStatus == CaptureReviewStatus.NeedsReview && File.Exists(item.OutputPath)) ||
                 RecordingQualityPolicy.IsUnresolved(item)),
            1 => !item.HiddenFromReview &&
                item.ReviewStatus != CaptureReviewStatus.NeedsReview && !RecordingQualityPolicy.IsUnresolved(item),
            _ => true
        };

    public static bool SetHidden(IReadOnlyList<CaptureHistoryItem> items, bool hidden, Func<bool> persist)
    {
        bool[] previous = items.Select(item => item.HiddenFromReview).ToArray();
        foreach (CaptureHistoryItem item in items) item.HiddenFromReview = hidden;
        if (persist()) return true;
        for (int i = 0; i < items.Count; i++) items[i].HiddenFromReview = previous[i];
        return false;
    }
}
