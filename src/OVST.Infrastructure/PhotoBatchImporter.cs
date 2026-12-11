using OVST.Domain;

namespace OVST.Infrastructure;

public sealed record PhotoImportFailure(string Path, string Message);

/// <summary>Result of importing several photos, for ONE summary notification afterwards (P24).</summary>
public sealed record BatchImportResult(IReadOnlyList<ImportResult> Imported, IReadOnlyList<PhotoImportFailure> Failed)
{
    /// <summary>P24: duplicates are imported, then reported once after the batch finishes.</summary>
    public int DuplicateCount => Imported.Count(r => r.PossibleDuplicate);
}

/// <summary>
/// Imports many photos without interrupting the inspector (P24). A problem with one file does not stop the
/// others. A Closed Inspection refuses the whole batch immediately (P15).
/// </summary>
public sealed class PhotoBatchImporter(PhotoImportService service)
{
    public BatchImportResult Import(Guid inspectionId, IEnumerable<string> sourcePaths)
    {
        var imported = new List<ImportResult>();
        var failed = new List<PhotoImportFailure>();
        foreach (var path in sourcePaths)
        {
            try
            {
                imported.Add(service.ImportPhoto(inspectionId, path));
            }
            catch (ClosedInspectionException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationsPendingException)
            {
                failed.Add(new PhotoImportFailure(path, ex.Message));
            }
        }
        return new BatchImportResult(imported, failed);
    }
}
