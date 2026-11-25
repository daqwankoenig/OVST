namespace OVST.Domain;

/// <summary>The review facts about one photo, as needed to derive status.</summary>
public sealed record PhotoReviewState(
    bool Analyzed,
    IReadOnlyList<ObservationDecision> ObservationDecisions,
    int UnacknowledgedWarnings)
{
    /// <summary>Spec P6 + P19: an undecided Automated Observation or unacknowledged suitability warning.</summary>
    public bool NeedsReview =>
        UnacknowledgedWarnings > 0 || ObservationDecisions.Any(d => d == ObservationDecision.Pending);
}
