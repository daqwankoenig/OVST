using OVST.Application;
using OVST.Domain;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class InspectionRepositoryTests
{
    [Fact]
    public void CreateInspection_PersistsWithCorrectSiteAndInProgressStatus()
    {
        using var f = new Fixture();
        var siteId = f.Sites.CreateSite("Church", "1 Main St");

        var inspectionId = f.Inspections.CreateInspection(siteId, new DateOnly(2026, 12, 13));
        var inspection = f.Inspections.GetInspection(inspectionId);

        Assert.Equal(inspectionId, inspection.Id);
        Assert.Equal(siteId, inspection.SiteId);
        Assert.Equal(new DateOnly(2026, 12, 13), inspection.Date);
        Assert.Equal(InspectionStatus.InProgress, inspection.Status);
    }

    [Fact]
    public void ListInspections_IsNewestDateFirst()
    {
        using var f = new Fixture();
        var siteId = f.Sites.CreateSite("Church", "1 Main St");
        f.Inspections.CreateInspection(siteId, new DateOnly(2026, 12, 10));
        f.Inspections.CreateInspection(siteId, new DateOnly(2026, 12, 13));

        var inspections = f.Inspections.ListInspectionsForSite(siteId);

        Assert.Collection(
            inspections,
            first => Assert.Equal(new DateOnly(2026, 12, 13), first.Date),
            second => Assert.Equal(new DateOnly(2026, 12, 10), second.Date));
    }

    [Fact]
    public void DuplicateDate_DoesNotAddRecordAndExistingCanBeLocated()
    {
        using var f = new Fixture();
        var siteId = f.Sites.CreateSite("Church", "1 Main St");
        var date = new DateOnly(2026, 12, 13);
        var existingId = f.Inspections.CreateInspection(siteId, date);

        Assert.Throws<DuplicateInspectionException>(
            () => f.Inspections.CreateInspection(siteId, date));

        var existing = f.Inspections.FindInspection(siteId, date);
        Assert.NotNull(existing);
        Assert.Equal(existingId, existing.Id);
        Assert.Single(f.Inspections.ListInspectionsForSite(siteId));
    }

    [Fact]
    public void SameDateOnDifferentSites_IsAllowed()
    {
        using var f = new Fixture();
        var firstSite = f.Sites.CreateSite("Church", "1 Main St");
        var secondSite = f.Sites.CreateSite("Chapel", "2 Main St");
        var date = new DateOnly(2026, 12, 13);

        var firstId = f.Inspections.CreateInspection(firstSite, date);
        var secondId = f.Inspections.CreateInspection(secondSite, date);

        Assert.NotEqual(firstId, secondId);
        Assert.Equal(firstSite, f.Inspections.GetInspection(firstId).SiteId);
        Assert.Equal(secondSite, f.Inspections.GetInspection(secondId).SiteId);
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; }
        public OvstDatabase Db { get; }
        public SiteFolderService Sites { get; }
        public IInspectionRepository Inspections { get; }

        public Fixture()
        {
            var root = Path.Combine(Path.GetTempPath(), "ovst-repository-" + Guid.NewGuid().ToString("N"));
            Root = root;
            Directory.CreateDirectory(Root);
            Db = new OvstDatabase(Path.Combine(Root, "ovst.db"));
            Db.Migrate();
            Sites = new SiteFolderService(Db, Root);
            Inspections = new InspectionFolderService(Db, Root);
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch { }
        }
    }
}
