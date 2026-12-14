using OVST.Domain;

namespace OVST.Application;

public sealed record InspectionDetails(
    Guid Id,
    Guid SiteId,
    DateOnly Date,
    InspectionStatus Status);

public interface IInspectionRepository
{
    Guid CreateInspection(Guid siteId, DateOnly date);
    IReadOnlyList<InspectionDetails> ListInspectionsForSite(Guid siteId);
    InspectionDetails GetInspection(Guid inspectionId);
    InspectionDetails? FindInspection(Guid siteId, DateOnly date);
}
