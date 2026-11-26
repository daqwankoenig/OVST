namespace OVST.Infrastructure;

/// <summary>Thrown when a destructive operation is attempted while another operation is unfinished (TR-1).</summary>
public sealed class OperationsPendingException()
    : InvalidOperationException("OVST is still finishing a previous operation. Restart OVST (or wait for recovery to complete) and try again.");

/// <summary>
/// TR-1 safety check. A journaled operation that is "Started" or "FileCleanup" was interrupted or is in flight.
/// Destructive operations (delete Inspection/Site, and later data-location move and restore) refuse to run
/// until recovery has resolved it. Deliberately conservative: it checks for ANY unfinished operation.
/// "NeedsAttention" entries do not block, because they are parked for the inspector and never resolve themselves.
/// </summary>
public static class JournalGuard
{
    public static int PendingCount(OvstDatabase db)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM operation_journal WHERE state IN ('Started','FileCleanup')";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public static void ThrowIfOperationsPending(OvstDatabase db)
    {
        if (PendingCount(db) > 0) throw new OperationsPendingException();
    }
}
