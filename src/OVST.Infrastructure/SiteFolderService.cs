using System.Text.Json;
using Microsoft.Data.Sqlite;
using OVST.Application;

namespace OVST.Infrastructure;

/// <summary>Thrown by test hooks to simulate the app dying at a named step.</summary>
public sealed class SimulatedCrashException(string point) : Exception($"Simulated crash at {point}");

/// <summary>P22: Site Names must be unique (case-insensitive). Message is safe to show to the user.</summary>
public sealed class SiteNameInUseException()
    : InvalidOperationException("That Site Name is already being used. Please choose another name.");

public enum RecoveryOutcome { RolledForward, Finalized, NeedsAttention }

public sealed record RecoveryResult(string OperationId, RecoveryOutcome Outcome, string Detail);

public sealed record SiteRecord(string Name, string FolderName);

/// <summary>
/// Spike of the "recoverable operation" pattern (P2): a Site rename changes a folder AND a database row,
/// which cannot be one atomic step. Pattern: write intent to the journal, do the folder move, then update
/// the row and mark the journal Done in one DB transaction. Recover() completes interrupted operations.
/// Identity is always the Site id; the folder name is just data.
/// </summary>
public sealed class SiteFolderService(OvstDatabase db, string dataRoot, Action<string>? crashHook = null) : ISiteRepository
{
    private const string Kind = "RenameSiteFolder";

    private sealed record RenamePayload(
        string SiteId, string NewName, string FromFolder, string ToFolder, string? IntermediateFolder = null);

    private string FolderPath(string folder) => Path.Combine(dataRoot, "Sites", folder);

    /// <summary>Makes a Windows-safe folder name while leaving the human-facing Site Name unchanged.</summary>
    public static string ToFolderName(string siteName)
    {
        var chars = siteName.Select(ch => Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch).ToArray();
        var name = new string(chars).Trim().TrimEnd('.', ' ');
        if (name.Length == 0) return "Site";
        return IsReservedDeviceName(name) ? name + "_" : name;
    }

    private static bool IsReservedDeviceName(string name)
    {
        var deviceName = name.Split('.')[0].TrimEnd(' ', '.');
        if (deviceName.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("NUL", StringComparison.OrdinalIgnoreCase))
            return true;

        return deviceName.Length == 4 &&
            (deviceName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             deviceName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            deviceName[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3';
    }

    private bool HasExactFolder(string folder) =>
        Directory.Exists(Path.Combine(dataRoot, "Sites")) &&
        Directory.EnumerateDirectories(Path.Combine(dataRoot, "Sites"))
            .Any(path => string.Equals(Path.GetFileName(path), folder, StringComparison.Ordinal));

    public Guid CreateSite(string name, string address, string? notes = null)
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("Site Name is required.", nameof(name));
        address = address.Trim();
        if (address.Length == 0) throw new ArgumentException("Address/Location is required.", nameof(address));
        if (NameInUse(name, null)) throw new SiteNameInUseException();
        var folder = ToFolderName(name);
        var path = FolderPath(folder);
        if (Directory.Exists(path))
            throw new InvalidOperationException("A Site folder with that name already exists.");
        Directory.CreateDirectory(path);
try
{
    var id = Guid.NewGuid();
    using var c = db.Open();
    Exec(c, "INSERT INTO sites(id,name,address,notes,folder_name) VALUES($i,$n,$a,$o,$f)",
        ("$i", id.ToString()), ("$n", name), ("$a", address), ("$o", notes), ("$f", folder));
    return id;
}
catch
{
    try
    {
        if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            Directory.Delete(path);
    }
    catch
    {
        // Preserve the original creation failure; never delete a non-empty Site folder.
    }

    throw;
}
    }

    public SiteRecord GetSite(Guid siteId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name, folder_name FROM sites WHERE id=$i";
        cmd.Parameters.AddWithValue("$i", siteId.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException("Site not found.");
        return new SiteRecord(r.GetString(0), r.GetString(1));
    }

    SiteDetails ISiteRepository.GetSite(Guid siteId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, address, notes FROM sites WHERE id=$i";
        cmd.Parameters.AddWithValue("$i", siteId.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException("Site not found.");
        return ReadSiteDetails(r);
    }

    public IReadOnlyList<SiteDetails> ListSites()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, address, notes FROM sites ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var sites = new List<SiteDetails>();
        while (r.Read()) sites.Add(ReadSiteDetails(r));
        return sites;
    }

    private static SiteDetails ReadSiteDetails(SqliteDataReader reader) =>
        new(
            Guid.Parse(reader.GetString(0)),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3));

    public void RenameSite(Guid siteId, string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0) throw new ArgumentException("Site Name is required.", nameof(newName));
        var current = GetSite(siteId);
        if (NameInUse(newName, siteId)) throw new SiteNameInUseException();
        var newFolder = ToFolderName(newName);

        JournalGuard.ThrowIfOperationsPending(db);

        if (string.Equals(current.FolderName, newFolder, StringComparison.Ordinal))
        {
            using var c0 = db.Open();
            Exec(c0, "UPDATE sites SET name=$n, folder_name=$f WHERE id=$i",
                ("$n", newName), ("$f", newFolder), ("$i", siteId.ToString()));
            return;
        }

        var isCaseOnlyRename = string.Equals(current.FolderName, newFolder, StringComparison.OrdinalIgnoreCase);
        if (isCaseOnlyRename)
        {
            var fromExists = HasExactFolder(current.FolderName);
            var toExists = HasExactFolder(newFolder);
            if (fromExists && toExists)
                throw new InvalidOperationException("The Site folders are ambiguous; no folder was changed.");
            if (!fromExists && toExists)
            {
                using var c0 = db.Open();
                Exec(c0, "UPDATE sites SET name=$n, folder_name=$f WHERE id=$i",
                    ("$n", newName), ("$f", newFolder), ("$i", siteId.ToString()));
                return;
            }
            if (!fromExists)
                throw new InvalidOperationException("The Site's folder is missing or has unexpected capitalization.");
        }

        if (!Directory.Exists(FolderPath(current.FolderName)))
            throw new InvalidOperationException("The Site's folder is missing.");
        if (!isCaseOnlyRename && Directory.Exists(FolderPath(newFolder)))
            throw new InvalidOperationException("A folder with the new name already exists.");

        var opId = Guid.NewGuid().ToString();
        var intermediateFolder = isCaseOnlyRename ? ".ovst-rename-" + opId : null;
        if (intermediateFolder is not null &&
            (Directory.Exists(FolderPath(intermediateFolder)) || File.Exists(FolderPath(intermediateFolder))))
            throw new InvalidOperationException("The temporary Site folder already exists.");
        var payload = new RenamePayload(siteId.ToString(), newName, current.FolderName, newFolder, intermediateFolder);

        using (var c = db.Open())
            Exec(c, "INSERT INTO operation_journal(id,kind,payload,state) VALUES($i,$k,$p,'Started')",
                ("$i", opId), ("$k", Kind), ("$p", JsonSerializer.Serialize(payload)));
        crashHook?.Invoke("AfterJournal");

        if (payload.IntermediateFolder is { } temporaryFolder)
        {
            Directory.Move(FolderPath(payload.FromFolder), FolderPath(temporaryFolder));
            crashHook?.Invoke("AfterIntermediateMove");
            Directory.Move(FolderPath(temporaryFolder), FolderPath(payload.ToFolder));
        }
        else
        {
            Directory.Move(FolderPath(payload.FromFolder), FolderPath(payload.ToFolder));
        }
        crashHook?.Invoke("AfterMove");

        Finalize(opId, payload);
    }

    /// <summary>Call at startup. Completes or flags every operation that was interrupted.</summary>
    public IReadOnlyList<RecoveryResult> Recover()
    {
        var pending = new List<(string Id, string Payload)>();
        using (var c = db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id, payload FROM operation_journal WHERE kind=$k AND state='Started'";
            cmd.Parameters.AddWithValue("$k", Kind);
            using var r = cmd.ExecuteReader();
            while (r.Read()) pending.Add((r.GetString(0), r.GetString(1)));
        }

        var results = new List<RecoveryResult>();
        foreach (var (id, json) in pending)
        {
            var p = JsonSerializer.Deserialize<RenamePayload>(json)!;
            if (p.IntermediateFolder is { } temporaryFolder)
            {
                var caseFromExists = HasExactFolder(p.FromFolder);
                var temporaryExists = HasExactFolder(temporaryFolder);
                var caseToExists = HasExactFolder(p.ToFolder);

                if (caseFromExists && !temporaryExists && !caseToExists)
                {
                    Directory.Move(FolderPath(p.FromFolder), FolderPath(temporaryFolder));
                    caseFromExists = false;
                    temporaryExists = true;
                }

                if (!caseFromExists && temporaryExists && !caseToExists)
                {
                    Directory.Move(FolderPath(temporaryFolder), FolderPath(p.ToFolder));
                    Finalize(id, p);
                    results.Add(new(id, RecoveryOutcome.RolledForward, "Case-only folder rename completed."));
                }
                else if (!caseFromExists && !temporaryExists && caseToExists)
                {
                    Finalize(id, p);
                    results.Add(new(id, RecoveryOutcome.Finalized, "Folder was already renamed; database updated."));
                }
                else
                {
                    using var c = db.Open();
                    Exec(c, "UPDATE operation_journal SET state='NeedsAttention' WHERE id=$i", ("$i", id));
                    results.Add(new(id, RecoveryOutcome.NeedsAttention,
                        "Case-only rename folders are ambiguous; no further folders were changed."));
                }
                continue;
            }

            var fromExists = Directory.Exists(FolderPath(p.FromFolder));
            var toExists = Directory.Exists(FolderPath(p.ToFolder));

            if (fromExists && !toExists)
            {
                Directory.Move(FolderPath(p.FromFolder), FolderPath(p.ToFolder));
                Finalize(id, p);
                results.Add(new(id, RecoveryOutcome.RolledForward, "Folder move completed."));
            }
            else if (!fromExists && toExists)
            {
                Finalize(id, p);
                results.Add(new(id, RecoveryOutcome.Finalized, "Folder was already moved; database updated."));
            }
            else
            {
                // Both exist or neither exists: do not guess, never touch user data.
                using var c = db.Open();
                Exec(c, "UPDATE operation_journal SET state='NeedsAttention' WHERE id=$i", ("$i", id));
                results.Add(new(id, RecoveryOutcome.NeedsAttention,
                    fromExists ? "Both folders exist." : "Neither folder exists."));
            }
        }
        return results;
    }

    /// <summary>Case-insensitive name check. A Site never conflicts with itself (allows case-only renames).</summary>
    private bool NameInUse(string name, Guid? exceptSiteId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name FROM sites";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (exceptSiteId is { } ex && r.GetString(0) == ex.ToString()) continue;
            if (string.Equals(r.GetString(1).Trim(), name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public int PendingOperationCount()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM operation_journal WHERE state='Started'";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>Idempotent: safe to run twice. Row update and journal completion are one transaction.</summary>
    private void Finalize(string opId, RenamePayload p)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        Exec(c, tx, "UPDATE sites SET name=$n, folder_name=$f WHERE id=$i",
            ("$n", p.NewName), ("$f", p.ToFolder), ("$i", p.SiteId));
        Exec(c, tx, "UPDATE operation_journal SET state='Done' WHERE id=$i", ("$i", opId));
        tx.Commit();
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] p) => Exec(c, null, sql, p);

    private static void Exec(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] p)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }
}
