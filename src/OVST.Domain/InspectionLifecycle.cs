namespace OVST.Domain;

public sealed class ClosedInspectionException : InvalidOperationException
{
    public ClosedInspectionException() : base("A Closed Inspection cannot be edited.") { }
}

/// <summary>Lifecycle rules P3, P5, P8, P14, P15, P20. Pure logic, no storage.</summary>
public static class InspectionLifecycle
{
    /// <summary>Any meaningful edit: Completed reopens, In Progress stays, Closed is refused.</summary>
    public static InspectionStatus ApplyMeaningfulEdit(InspectionStatus current) => current switch
    {
        InspectionStatus.Closed => throw new ClosedInspectionException(),
        InspectionStatus.Completed => InspectionStatus.InProgress,
        _ => current,
    };

    public static InspectionStatus MarkCompleted(InspectionStatus current) => current switch
    {
        InspectionStatus.InProgress => InspectionStatus.Completed,
        InspectionStatus.Closed => throw new ClosedInspectionException(),
        _ => throw new InvalidOperationException("Inspection is already Completed."),
    };

    public static void EnsureCanRecordAutomatedReview(InspectionStatus current)
    {
        if (current == InspectionStatus.Closed) throw new ClosedInspectionException();
        if (current == InspectionStatus.Completed)
            throw new InvalidOperationException("Automated Review cannot be recorded while an Inspection is Completed.");
    }

    /// <summary>P5: eligible one year after the most recent Completed date.</summary>
    public static bool IsEligibleToClose(InspectionStatus status, DateOnly? completedOn, DateOnly today) =>
        status == InspectionStatus.Completed && completedOn is { } c && today >= c.AddYears(1);

    public static InspectionStatus Close(InspectionStatus status, DateOnly? completedOn, DateOnly today) =>
        IsEligibleToClose(status, completedOn, today)
            ? InspectionStatus.Closed
            : throw new InvalidOperationException("Inspection is not eligible to be Closed.");
}
