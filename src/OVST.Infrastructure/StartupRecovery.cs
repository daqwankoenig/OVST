namespace OVST.Infrastructure;

public enum RecoveryAction
{
    /// <summary>The interrupted operation was finished.</summary>
    Completed,
    /// <summary>The interrupted operation was undone; everything is as it was before it started.</summary>
    RolledBack,
    /// <summary>OVST could not tell what is correct, so it changed nothing. Files are preserved.</summary>
    NeedsAttention,
    /// <summary>The recovery step itself failed unexpectedly. Nothing further was changed for that step.</summary>
    Failed,
}

public sealed record RecoveryItem(string Operation, string OperationId, RecoveryAction Action, string Detail);

public sealed record StartupRecoveryReport(
    IReadOnlyList<RecoveryItem> Items,
    int OperationsStillPending,
    int NeedsAttentionTotal,
    int UnrecognizedTrashFolders)
{
    /// <summary>True when OVST had nothing to repair and nothing flagged.</summary>
    public bool IsClean => Items.Count == 0 && NeedsAttentionTotal == 0 && OperationsStillPending == 0;
}

/// <summary>One recovery step. Named so a failure can be reported and so tests can add their own.</summary>
public sealed record RecoveryStep(string Name, Func<IReadOnlyList<RecoveryItem>> Run);

/// <summary>
/// Runs every Recover() check once, at application startup, BEFORE the inspector can do anything (TR-1).
/// Guarantees: it only finishes or undoes OVST's own interrupted operations; in an ambiguous case it
/// flags the operation and leaves all files alone (evidence preservation). One failing step never stops
/// the others. Safe to run repeatedly. It reports what it found; it asks the inspector nothing (any
/// inspector-facing recovery behavior is a Product Decision Needed, not decided here).
/// </summary>
public sealed class StartupRecovery
{
    private readonly OvstDatabase _db;
    private readonly string _dataRoot;
    private readonly IReadOnlyList<RecoveryStep> _steps;

    public StartupRecovery(OvstDatabase db, string dataRoot) : this(db, dataRoot, DefaultSteps(db, dataRoot)) { }

    public StartupRecovery(OvstDatabase db, string dataRoot, IReadOnlyList<RecoveryStep> steps)
    {
        _db = db;
        _dataRoot = dataRoot;
        _steps = steps;
    }

    public static IReadOnlyList<RecoveryStep> DefaultSteps(OvstDatabase db, string dataRoot) =>
    [
        new("Change Inspection Date", () => new InspectionFolderService(db, dataRoot).Recover()
            .Select(r => Map("Change Inspection Date", r)).ToList()),
        new("Rename Site", () => new SiteFolderService(db, dataRoot).Recover()
            .Select(r => Map("Rename Site", r)).ToList()),
        new("Import Photo", () => new PhotoImportService(db, dataRoot).Recover()
            .Select(r => new RecoveryItem("Import Photo", r.OperationId, r.Outcome switch
            {
                ImportRecoveryOutcome.Completed => RecoveryAction.Completed,
                ImportRecoveryOutcome.DiscardedPartialCopy => RecoveryAction.RolledBack,
                _ => RecoveryAction.NeedsAttention,
            }, r.Detail)).ToList()),
        new("Delete Photo", () => new PhotoDeleteService(db, dataRoot).Recover()
            .Select(r => new RecoveryItem("Delete Photo", r.OperationId, r.Outcome switch
            {
                DeleteRecoveryOutcome.Completed => RecoveryAction.Completed,
                DeleteRecoveryOutcome.RestoredPhoto => RecoveryAction.RolledBack,
                _ => RecoveryAction.NeedsAttention,
            }, r.Detail)).ToList()),
        new("Delete Inspection", () => new InspectionDeleteService(db, dataRoot).Recover()
            .Select(r => new RecoveryItem("Delete Inspection", r.OperationId, r.Outcome switch
            {
                InspectionDeleteRecoveryOutcome.Completed => RecoveryAction.Completed,
                InspectionDeleteRecoveryOutcome.Restored => RecoveryAction.RolledBack,
                _ => RecoveryAction.NeedsAttention,
            }, r.Detail)).ToList()),
        new("Delete Site", () => new SiteDeleteService(db, dataRoot).Recover()
            .Select(r => new RecoveryItem("Delete Site", r.OperationId, r.Outcome switch
            {
                SiteDeleteRecoveryOutcome.Completed => RecoveryAction.Completed,
                SiteDeleteRecoveryOutcome.Restored => RecoveryAction.RolledBack,
                _ => RecoveryAction.NeedsAttention,
            }, r.Detail)).ToList()),
    ];

    private static RecoveryItem Map(string operation, RecoveryResult r) =>
        new(operation, r.OperationId, r.Outcome == RecoveryOutcome.NeedsAttention
            ? RecoveryAction.NeedsAttention : RecoveryAction.Completed, r.Detail);

    public StartupRecoveryReport Run()
    {
        var items = new List<RecoveryItem>();
        foreach (var step in _steps)
        {
            try { items.AddRange(step.Run()); }
            catch (Exception ex)
            {
                items.Add(new RecoveryItem(step.Name, "", RecoveryAction.Failed,
                    "Recovery step failed and was skipped: " + ex.Message));
            }
        }
        return new StartupRecoveryReport(items, JournalGuard.PendingCount(_db), CountNeedsAttention(), CountUnrecognizedTrash());
    }

    private int CountNeedsAttention()
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM operation_journal WHERE state='NeedsAttention'";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>Trash folders no journal entry accounts for. Reported only; never deleted automatically.</summary>
    private int CountUnrecognizedTrash()
    {
        var trash = Path.Combine(_dataRoot, ".ovst-trash");
        if (!Directory.Exists(trash)) return 0;
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var c = _db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id FROM operation_journal";
            using var r = cmd.ExecuteReader();
            while (r.Read()) known.Add(r.GetString(0));
        }
        return Directory.GetFileSystemEntries(trash).Count(p => !known.Contains(Path.GetFileName(p)));
    }
}
