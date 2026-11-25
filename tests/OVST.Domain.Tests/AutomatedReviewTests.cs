using OVST.Domain;
using Xunit;

namespace OVST.Domain.Tests;

public class AutomatedReviewTests
{
    private static PhotoReviewState Photo(bool analyzed, int warnings = 0, params ObservationDecision[] d) => new(analyzed, d, warnings);

    [Fact] public void NoPhotos_NotPerformed() =>
        Assert.Equal(AutomatedReviewStatus.NotPerformed, AutomatedReviewCalculator.Calculate([]));

    [Fact] public void NothingAnalyzed_NotPerformed() =>
        Assert.Equal(AutomatedReviewStatus.NotPerformed, AutomatedReviewCalculator.Calculate([Photo(false), Photo(false)]));

    [Fact] public void SomeAnalyzed_Partial() =>
        Assert.Equal(AutomatedReviewStatus.Partial, AutomatedReviewCalculator.Calculate([Photo(true), Photo(false)]));

    [Fact] public void AllAnalyzedAllDecided_Completed() =>
        Assert.Equal(AutomatedReviewStatus.Completed,
            AutomatedReviewCalculator.Calculate([Photo(true, 0, ObservationDecision.Accepted, ObservationDecision.Ignored), Photo(true)]));

    [Fact] public void PendingObservation_NotCompleted() =>
        Assert.Equal(AutomatedReviewStatus.Partial,
            AutomatedReviewCalculator.Calculate([Photo(true, 0, ObservationDecision.Pending)]));

    [Fact] public void UnacknowledgedWarning_NotCompleted_P19() =>
        Assert.Equal(AutomatedReviewStatus.Partial, AutomatedReviewCalculator.Calculate([Photo(true, 1)]));

    [Fact] public void NeedsReview_P6_P19()
    {
        Assert.True(Photo(true, 0, ObservationDecision.Pending).NeedsReview);
        Assert.True(Photo(true, 1).NeedsReview);
        Assert.False(Photo(true, 0, ObservationDecision.Accepted).NeedsReview);
    }

    [Fact] public void NewPhotoAfterCompleted_FlipsToPartial_P9()
    {
        var done = Photo(true);
        Assert.Equal(AutomatedReviewStatus.Completed, AutomatedReviewCalculator.Calculate([done]));
        Assert.Equal(AutomatedReviewStatus.Partial, AutomatedReviewCalculator.Calculate([done, Photo(false)]));
    }
}
