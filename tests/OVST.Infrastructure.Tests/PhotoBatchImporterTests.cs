using Microsoft.Data.Sqlite;
using OVST.Domain;
using OVST.Infrastructure;
using Xunit;

namespace OVST.Infrastructure.Tests;

public class PhotoBatchImporterTests
{
    private static readonly DateOnly D1 = new(2026, 11, 23);

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ovst-batch-" + Guid.NewGuid().ToString("N"));
        public string SourceDir => Path.Combine(Root, "source");
        public OvstDatabase Db { get; }
        public Guid InspectionId { get; }
        public InspectionStore Store { get; }
        public PhotoBatchImporter Batch { get; }

        public Fixture()
        {
            Directory.CreateDirectory(SourceDir);
            Db = new OvstDatabase(Path.Combine(Root, "ovst.db"));
            Db.Migrate();
            var site = new SiteFolderService(Db, Root).CreateSite("Church", "1 Main St");
            InspectionId = new InspectionFolderService(Db, Root).CreateInspection(site, D1);
            Store = new InspectionStore(Db);
            Batch = new PhotoBatchImporter(new PhotoImportService(Db, Root));
        }

        public string MakePhoto(string name, int seed)
        {
            var path = Path.Combine(SourceDir, name);
            var bytes = new byte[10 * 1024];
            new Random(seed).NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public List<string> OriginalNames()
        {
            using var c = Db.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT file_name FROM photos ORDER BY file_name";
            var list = new List<string>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }

        public void Dispose() { try { Directory.Delete(Root, true); } catch { /* best effort */ } }
    }

    [Fact] public void Batch_ImportsDuplicates_AndReportsOneCount_P24()
    {
        using var f = new Fixture();
        var a = f.MakePhoto("a.jpg", 1);
        var copyOfA = Path.Combine(f.SourceDir, "a_copy.jpg");
        File.Copy(a, copyOfA);
        var b = f.MakePhoto("b.jpg", 2);

        var result = f.Batch.Import(f.InspectionId, [a, copyOfA, b]);

        Assert.Equal(3, result.Imported.Count);
        Assert.Equal(1, result.DuplicateCount);
        Assert.Empty(result.Failed);
        Assert.Equal(3, f.Store.GetReviewStates(f.InspectionId).Count);
    }

    [Fact] public void Batch_OneBadFile_DoesNotStopTheOthers()
    {
        using var f = new Fixture();
        var good1 = f.MakePhoto("a.jpg", 1);
        var missing = Path.Combine(f.SourceDir, "gone.jpg");
        var good2 = f.MakePhoto("b.jpg", 2);

        var result = f.Batch.Import(f.InspectionId, [good1, missing, good2]);

        Assert.Equal(2, result.Imported.Count);
        var failure = Assert.Single(result.Failed);
        Assert.Equal(missing, failure.Path);
    }

    [Fact] public void Batch_IntoClosedInspection_RefusedOutright_P15()
    {
        using var f = new Fixture();
        f.Store.ForceStatus(f.InspectionId, InspectionStatus.Closed);
        Assert.Throws<ClosedInspectionException>(() => f.Batch.Import(f.InspectionId, [f.MakePhoto("a.jpg", 1)]));
    }

    [Fact] public void Batch_PendingOperation_ReportsEachFailureAndContinues()
    {
        using var f = new Fixture();
        var first = f.MakePhoto("a.jpg", 1);
        var interrupted = f.MakePhoto("b.jpg", 2);
        var third = f.MakePhoto("c.jpg", 3);
        var fourth = f.MakePhoto("d.jpg", 4);
        var journalCount = 0;
        var importer = new PhotoBatchImporter(new PhotoImportService(f.Db, f.Root, point =>
        {
            if (point == "AfterJournal" && ++journalCount == 2) throw new IOException("Copy failed.");
        }));

        var result = importer.Import(f.InspectionId, [first, interrupted, third, fourth]);

        Assert.Equal("a.jpg", Assert.Single(result.Imported).StoredName);
        Assert.Equal(0, result.DuplicateCount);
        Assert.Collection(result.Failed,
            failure => Assert.Equal(new PhotoImportFailure(interrupted, "Copy failed."), failure),
            failure => Assert.Equal(new PhotoImportFailure(third, new OperationsPendingException().Message), failure),
            failure => Assert.Equal(new PhotoImportFailure(fourth, new OperationsPendingException().Message), failure));
        Assert.Equal(2, journalCount);
        Assert.Equal(1, JournalGuard.PendingCount(f.Db));
        Assert.Equal(["a.jpg"], f.OriginalNames());
        Assert.True(File.Exists(interrupted));
        Assert.True(File.Exists(third));
        Assert.True(File.Exists(fourth));
    }

    [Fact] public void Batch_ClosedInspectionStillRefusesWhenOperationPending()
    {
        using var f = new Fixture();
        var source = f.MakePhoto("a.jpg", 1);
        var importer = new PhotoImportService(f.Db, f.Root, point =>
        {
            if (point == "AfterJournal") throw new SimulatedCrashException(point);
        });
        Assert.Throws<SimulatedCrashException>(() => importer.ImportPhoto(f.InspectionId, source));
        f.Store.ForceStatus(f.InspectionId, InspectionStatus.Closed);

        Assert.Throws<ClosedInspectionException>(() => f.Batch.Import(f.InspectionId, [source]));
        Assert.Empty(f.OriginalNames());
        Assert.Equal(1, JournalGuard.PendingCount(f.Db));
    }

    [Fact] public void SameFileName_Collisions_NumberedAndOriginalNameKept_P28()
    {
        using var f = new Fixture();
        var names = new List<string>();
        for (var seed = 1; seed <= 3; seed++)
        {
            var p = f.MakePhoto("IMG_001.jpg", seed); // same name, different content each time
            names.Add(f.Batch.Import(f.InspectionId, [p]).Imported[0].StoredName);
        }

        Assert.Equal(["IMG_001.jpg", "IMG_001 (2).jpg", "IMG_001 (3).jpg"], names);
        // the record of the photographer's original filename is kept separately for every photo
        Assert.Equal(["IMG_001.jpg", "IMG_001.jpg", "IMG_001.jpg"], f.OriginalNames());
    }
}
