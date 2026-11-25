using OVST.Domain;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class PersistenceTests
{
    private static readonly DateOnly D = new(2026, 11, 23);

    [Fact] public void Migrate_IsRepeatable()
    {
        using var t = new TempDb();
        t.Db.Migrate();
        t.Db.Migrate();
var v = t.Db.SchemaVersion();
t.Db.Migrate();
Assert.Equal(v, t.Db.SchemaVersion()); // running migrations again changes nothing
Assert.True(v >= 4);
    }

    [Fact] public void SecondInspectionSameDate_Rejected_P1()
    {
        using var t = new TempDb();
        var site = t.Store.CreateSite("Church", "1 Main St");
        t.Store.CreateInspection(site, D);
        Assert.Throws<DuplicateInspectionException>(() => t.Store.CreateInspection(site, D));
        t.Store.CreateInspection(site, D.AddDays(1)); // different date is fine
    }

    [Fact] public void SameDateDifferentSite_Allowed()
    {
        using var t = new TempDb();
        t.Store.CreateInspection(t.Store.CreateSite("A", "x"), D);
        t.Store.CreateInspection(t.Store.CreateSite("B", "y"), D);
    }

    [Fact] public void DuplicateContent_Warns_RegardlessOfFileName_P10()
    {
        using var t = new TempDb();
        var i = t.Store.CreateInspection(t.Store.CreateSite("A", "x"), D);
        Assert.False(t.Store.AddPhoto(i, "a.jpg", "HASH1", D).PossibleDuplicate);
        Assert.True(t.Store.AddPhoto(i, "renamed.jpg", "HASH1", D).PossibleDuplicate);
        Assert.False(t.Store.AddPhoto(i, "b.jpg", "HASH2", D).PossibleDuplicate);
    }

    [Fact] public void AddPhoto_ToCompleted_ReopensAndFlipsReview_P15()
    {
        using var t = new TempDb();
        var i = t.Store.CreateInspection(t.Store.CreateSite("A", "x"), D);
        var p = t.Store.AddPhoto(i, "a.jpg", "H1", D).PhotoId;
        t.Store.RecordAnalysis(p, []);
        Assert.Equal(AutomatedReviewStatus.Completed, t.Store.GetAutomatedReviewStatus(i));
        t.Store.MarkCompleted(i, D);
        Assert.Equal(InspectionStatus.Completed, t.Store.GetStatus(i));

        t.Store.AddPhoto(i, "b.jpg", "H2", D);
        Assert.Equal(InspectionStatus.InProgress, t.Store.GetStatus(i));
        Assert.Equal(AutomatedReviewStatus.Partial, t.Store.GetAutomatedReviewStatus(i));
    }

    [Fact] public void AddPhoto_ToClosed_Refused_P15()
    {
        using var t = new TempDb();
        var i = t.Store.CreateInspection(t.Store.CreateSite("A", "x"), D);
        t.Store.ForceStatus(i, InspectionStatus.Closed);
        Assert.Throws<ClosedInspectionException>(() => t.Store.AddPhoto(i, "a.jpg", "H1", D));
    }

    [Fact] public void ChangingDecision_OnCompleted_Reopens_P8()
    {
        using var t = new TempDb();
        var i = t.Store.CreateInspection(t.Store.CreateSite("A", "x"), D);
        var p = t.Store.AddPhoto(i, "a.jpg", "H1", D).PhotoId;
        t.Store.RecordAnalysis(p, ["Possible moss"]);
        t.Store.MarkCompleted(i, D);
        var obsId = FirstObservationId(t, p);
        t.Store.SetDecision(obsId, ObservationDecision.Accepted);
        Assert.Equal(InspectionStatus.InProgress, t.Store.GetStatus(i));
    }

    [Fact] public void DeletingOnlyUnreviewedPhoto_CanFlipPartialToCompleted_P14()
    {
        using var t = new TempDb();
        var i = t.Store.CreateInspection(t.Store.CreateSite("A", "x"), D);
        var good = t.Store.AddPhoto(i, "a.jpg", "H1", D).PhotoId;
        var bad = t.Store.AddPhoto(i, "b.jpg", "H2", D).PhotoId;
        t.Store.RecordAnalysis(good, []);
        Assert.Equal(AutomatedReviewStatus.Partial, t.Store.GetAutomatedReviewStatus(i));
        t.Store.DeletePhoto(bad);
        Assert.Equal(AutomatedReviewStatus.Completed, t.Store.GetAutomatedReviewStatus(i));
    }

    [Fact] public void Closed_CannotBeDeletedIndividually_ButSiteDeleteRemovesIt_P11_P3()
    {
        using var t = new TempDb();
        var site = t.Store.CreateSite("A", "x");
        var i = t.Store.CreateInspection(site, D);
        t.Store.ForceStatus(i, InspectionStatus.Closed);
        Assert.Throws<ClosedInspectionException>(() => t.Store.DeleteInspection(i));
        t.Store.DeleteSite(site);
        Assert.Throws<InvalidOperationException>(() => t.Store.GetStatus(i)); // gone
    }

    [Fact] public void DeletingInspection_CascadesToPhotosAndObservations_P11()
    {
        using var t = new TempDb();
        var i = t.Store.CreateInspection(t.Store.CreateSite("A", "x"), D);
        var p = t.Store.AddPhoto(i, "a.jpg", "H1", D).PhotoId;
        t.Store.RecordAnalysis(p, ["x"], 1);
        t.Store.DeleteInspection(i);
        using var c = t.Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT (SELECT COUNT(*) FROM photos)+(SELECT COUNT(*) FROM automated_observations)+(SELECT COUNT(*) FROM image_suitability_warnings)";
        Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
    }

    private static Guid FirstObservationId(TempDb t, Guid photoId)
    {
        using var c = t.Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM automated_observations WHERE photo_id=$p";
        cmd.Parameters.AddWithValue("$p", photoId.ToString());
        return Guid.Parse((string)cmd.ExecuteScalar()!);
    }
}
