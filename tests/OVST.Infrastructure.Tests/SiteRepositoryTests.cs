using OVST.Application;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class SiteRepositoryTests
{
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } =
            Path.Combine(Path.GetTempPath(), "ovst-sites-" + Guid.NewGuid().ToString("N"));

        public OvstDatabase Db { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Db = new OvstDatabase(Path.Combine(Root, "ovst.db"));
            Db.Migrate();
        }

        public ISiteRepository Repository() => new SiteFolderService(Db, Root);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, true);
            }
            catch
            {
                // Best-effort test cleanup.
            }
        }
    }

    [Fact]
    public void CreateAndGetSite_PreservesApplicationFacingFields()
    {
        using var fixture = new Fixture();
        var repository = fixture.Repository();

        var id = repository.CreateSite(
            "Community Center",
            "1 Main Street",
            "Use the east entrance.");

        var site = repository.GetSite(id);

        Assert.Equal(id, site.Id);
        Assert.Equal("Community Center", site.Name);
        Assert.Equal("1 Main Street", site.Address);
        Assert.Equal("Use the east entrance.", site.Notes);
    }

    [Fact]
    public void ListSites_ReturnsCreatedSitesWithStableIds()
    {
        using var fixture = new Fixture();
        var repository = fixture.Repository();

        var firstId = repository.CreateSite("Church", "1 Main Street");
        var secondId = repository.CreateSite("Community Center", "2 Oak Street", "Rear parking lot.");

        var sites = repository.ListSites();

        Assert.Equal(2, sites.Count);
        Assert.Contains(sites, site =>
            site.Id == firstId &&
            site.Name == "Church" &&
            site.Address == "1 Main Street" &&
            site.Notes is null);
        Assert.Contains(sites, site =>
            site.Id == secondId &&
            site.Name == "Community Center" &&
            site.Address == "2 Oak Street" &&
            site.Notes == "Rear parking lot.");
    }

    [Fact]
    public void CreateSite_EmptyNameIsRefused()
    {
        using var fixture = new Fixture();
        var repository = fixture.Repository();

        Assert.Throws<ArgumentException>(() =>
            repository.CreateSite("   ", "1 Main Street"));
    }

    [Fact]
    public void CreateSite_EmptyAddressIsRefused()
    {
        using var fixture = new Fixture();
        var repository = fixture.Repository();

        Assert.Throws<ArgumentException>(() =>
            repository.CreateSite("Church", "   "));
    }

    [Fact]
    public void CreateSite_DuplicateNameIsRefusedCaseInsensitively()
    {
        using var fixture = new Fixture();
        var repository = fixture.Repository();

        repository.CreateSite("Community Center", "1 Main Street");

        Assert.Throws<SiteNameInUseException>(() =>
            repository.CreateSite("community center", "2 Oak Street"));
    }

    [Fact]
    public void CreateSite_DatabaseFailure_DoesNotLeaveEmptySiteFolder()
    {
        using var fixture = new Fixture();

        using (var connection = fixture.Db.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER fail_site_insert
                BEFORE INSERT ON sites
                BEGIN
                    SELECT RAISE(ABORT, 'simulated site insert failure');
                END;
                """;
            command.ExecuteNonQuery();
        }

        var repository = fixture.Repository();

        Assert.ThrowsAny<Exception>(() =>
            repository.CreateSite("Failure Test", "1 Main Street"));

        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "Sites", "Failure Test")));
        Assert.Empty(repository.ListSites());
    }
}
