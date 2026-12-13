namespace OVST.Application;

/// <summary>
/// Application-facing Site data. Filesystem details such as the managed folder name
/// intentionally remain an Infrastructure concern.
/// </summary>
public sealed record SiteDetails(
    Guid Id,
    string Name,
    string Address,
    string? Notes);

/// <summary>
/// Application boundary for the Site operations required by the current MVP increment.
/// </summary>
public interface ISiteRepository
{
    Guid CreateSite(string name, string address, string? notes = null);

    IReadOnlyList<SiteDetails> ListSites();

    SiteDetails GetSite(Guid siteId);
}
