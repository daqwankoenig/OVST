namespace OVST.Domain;

public static class AutomatedReviewCalculator
{
    /// <summary>
    /// P9/P14/P19. Not Performed: no current photo analyzed (includes zero photos).
    /// Completed: every photo analyzed AND nothing needs review. Otherwise Partial.
    /// Partial also applies when every current photo is analyzed but any Automated Observation
    /// remains unresolved or any Image Suitability Warning remains unacknowledged.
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
