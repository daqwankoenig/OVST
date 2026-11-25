namespace OVST.Domain;

public static class AutomatedReviewCalculator
{
    /// <summary>
    /// P9/P14/P19. Not Performed: no current photo analyzed (includes zero photos).
    /// Completed: every photo analyzed AND nothing needs review. Otherwise Partial.
    /// NOTE: "all photos analyzed but decisions pending" maps to Partial. The spec text for Partial
    /// only mentions unanalyzed photos, so this reading is flagged as a Product Decision Needed.
    /// </summary>
    public static AutomatedReviewStatus Calculate(IReadOnlyCollection<PhotoReviewState> photos)
    {
        if (photos.Count == 0 || !photos.Any(p => p.Analyzed))
            return AutomatedReviewStatus.NotPerformed;

        return photos.All(p => p.Analyzed && !p.NeedsReview)
            ? AutomatedReviewStatus.Completed
            : AutomatedReviewStatus.Partial;
    }
}
