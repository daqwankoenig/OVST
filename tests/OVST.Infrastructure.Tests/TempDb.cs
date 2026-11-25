using OVST.Infrastructure;

namespace OVST.Infrastructure.Tests;

public sealed class TempDb : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ovst-test-" + Guid.NewGuid().ToString("N"));
    public OvstDatabase Db { get; }
    public InspectionStore Store { get; }

    public TempDb()
    {
        Directory.CreateDirectory(_dir);
        Db = new OvstDatabase(Path.Combine(_dir, "ovst.db"));
        Db.Migrate();
        Store = new InspectionStore(Db);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }
}
