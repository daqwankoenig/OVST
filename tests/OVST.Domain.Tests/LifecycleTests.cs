using OVST.Domain;
using Xunit;

namespace OVST.Domain.Tests;

public class LifecycleTests
{
    [Fact] public void MeaningfulEdit_ReopensCompleted() =>
        Assert.Equal(InspectionStatus.InProgress, InspectionLifecycle.ApplyMeaningfulEdit(InspectionStatus.Completed));

    [Fact] public void MeaningfulEdit_KeepsInProgress() =>
        Assert.Equal(InspectionStatus.InProgress, InspectionLifecycle.ApplyMeaningfulEdit(InspectionStatus.InProgress));

    [Fact] public void MeaningfulEdit_RefusedWhenClosed() =>
        Assert.Throws<ClosedInspectionException>(() => InspectionLifecycle.ApplyMeaningfulEdit(InspectionStatus.Closed));

    [Fact] public void CloseEligibility_StartsFromLatestCompletedDate_P5()
    {
        var completed = new DateOnly(2027, 3, 12);
        Assert.False(InspectionLifecycle.IsEligibleToClose(InspectionStatus.Completed, completed, new DateOnly(2028, 3, 11)));
        Assert.True(InspectionLifecycle.IsEligibleToClose(InspectionStatus.Completed, completed, new DateOnly(2028, 3, 12)));
    }

    [Fact] public void CloseEligibility_RequiresCompletedStatus() =>
        Assert.False(InspectionLifecycle.IsEligibleToClose(InspectionStatus.InProgress, new DateOnly(2020, 1, 1), new DateOnly(2030, 1, 1)));
}
