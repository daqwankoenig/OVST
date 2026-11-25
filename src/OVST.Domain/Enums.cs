namespace OVST.Domain;

public enum InspectionStatus { InProgress, Completed, Closed }

/// <summary>Spec P9 (+P19): derived from current data, never stored.</summary>
public enum AutomatedReviewStatus { NotPerformed, Partial, Completed }

/// <summary>Spec P8: Pending until the inspector chooses; Accepted and Ignored can swap while editable.</summary>
public enum ObservationDecision { Pending, Accepted, Ignored }
