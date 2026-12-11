using Microsoft.Data.Sqlite;
using OVST.Domain;

namespace OVST.Infrastructure;

public sealed class DuplicateInspectionException : Exception
{
    public DuplicateInspectionException() : base("An Inspection already exists for this Site and date.") { }
}

public sealed record AddPhotoResult(Guid PhotoId, bool PossibleDuplicate, InspectionStatus InspectionStatus);

/// <summary>Spike-level data access. Will be split behind Application interfaces later.</summary>
public sealed class InspectionStore(OvstDatabase db)
{
    public Guid CreateSite(string name, string address, string? notes = null)
    {
        var id = Guid.NewGuid();
        using var c = db.Open();
        Exec(c, "INSERT INTO sites(id,name,address,notes) VALUES($i,$n,$a,$o)",
            ("$i", id.ToString()), ("$n", name), ("$a", address), ("$o", notes));
        return id;
    }

    public Guid CreateInspection(Guid siteId, DateOnly date)
    {
        var id = Guid.NewGuid();
        using var c = db.Open();
        try
        {
            Exec(c, "INSERT INTO inspections(id,site_id,inspection_date) VALUES($i,$s,$d)",
                ("$i", id.ToString()), ("$s", siteId.ToString()), ("$d", date.ToString("yyyy-MM-dd")));
        }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067) // SQLITE_CONSTRAINT_UNIQUE
        {
            throw new DuplicateInspectionException();
        }
        return id;
    }

    public InspectionStatus GetStatus(Guid inspectionId)
    {
        using var c = db.Open();
        return ReadStatus(c, inspectionId);
    }

    /// <summary>P10 (exact hash, assumed per Inspection), P15 (reopens Completed), Closed refuses.</summary>
    public AddPhotoResult AddPhoto(Guid inspectionId, string fileName, string sha256, DateOnly today)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var status = InspectionLifecycle.ApplyMeaningfulEdit(ReadStatus(c, inspectionId, tx));

        var dup = Scalar(c, tx, "SELECT COUNT(*) FROM photos WHERE inspection_id=$i AND sha256=$h",
            ("$i", inspectionId.ToString()), ("$h", sha256)) > 0;

        var id = Guid.NewGuid();
        Exec(c, "INSERT INTO photos(id,inspection_id,file_name,sha256) VALUES($p,$i,$f,$h)", tx,
            ("$p", id.ToString()), ("$i", inspectionId.ToString()), ("$f", fileName), ("$h", sha256));
        Exec(c, "UPDATE inspections SET status=$s WHERE id=$i", tx,
            ("$s", status.ToString()), ("$i", inspectionId.ToString()));
        tx.Commit();
        return new AddPhotoResult(id, dup, status);
    }

    public void MarkCompleted(Guid inspectionId, DateOnly today)
    {
        using var c = db.Open();
        var next = InspectionLifecycle.MarkCompleted(ReadStatus(c, inspectionId));
        Exec(c, "UPDATE inspections SET status=$s, completed_on=$d WHERE id=$i",
            ("$s", next.ToString()), ("$d", today.ToString("yyyy-MM-dd")), ("$i", inspectionId.ToString()));
    }

    /// <summary>Records that Automated Review ran on a photo and stores its results.</summary>
    public void RecordAnalysis(Guid photoId, IEnumerable<string> observationTexts, int suitabilityWarnings = 0)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        string inspectionId;
        bool analyzed;
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT inspection_id, analyzed FROM photos WHERE id=$p";
            cmd.Parameters.AddWithValue("$p", photoId.ToString());
            using var r = cmd.ExecuteReader();
            if (!r.Read()) throw new InvalidOperationException("Photo not found.");
            inspectionId = r.GetString(0);
            analyzed = r.GetInt32(1) == 1;
        }

        InspectionLifecycle.EnsureCanRecordAutomatedReview(ReadStatus(c, Guid.Parse(inspectionId), tx));
        if (analyzed) throw new InvalidOperationException("Automated Review has already been performed for this photo.");

        Exec(c, "UPDATE photos SET analyzed=1 WHERE id=$p", tx, ("$p", photoId.ToString()));
        foreach (var t in observationTexts)
            Exec(c, "INSERT INTO automated_observations(id,photo_id,text) VALUES($i,$p,$t)", tx,
                ("$i", Guid.NewGuid().ToString()), ("$p", photoId.ToString()), ("$t", t));
        for (var i = 0; i < suitabilityWarnings; i++)
            Exec(c, "INSERT INTO image_suitability_warnings(id,photo_id) VALUES($i,$p)", tx,
                ("$i", Guid.NewGuid().ToString()), ("$p", photoId.ToString()));
        tx.Commit();
    }

    /// <summary>P8: change a decision. Reopens a Completed Inspection; Closed refuses.</summary>
    public void SetDecision(Guid observationId, ObservationDecision decision)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var inspectionId = ScalarText(c, tx,
            "SELECT p.inspection_id FROM automated_observations o JOIN photos p ON p.id=o.photo_id WHERE o.id=$o",
            ("$o", observationId.ToString()));
        var next = InspectionLifecycle.ApplyMeaningfulEdit(ReadStatus(c, Guid.Parse(inspectionId), tx));
        Exec(c, "UPDATE automated_observations SET decision=$d WHERE id=$o", tx,
            ("$d", decision.ToString()), ("$o", observationId.ToString()));
        Exec(c, "UPDATE inspections SET status=$s WHERE id=$i", tx,
            ("$s", next.ToString()), ("$i", inspectionId));
        tx.Commit();
    }

    /// <summary>P14: deleting a photo removes its observations/warnings (cascade); Completed reopens.</summary>
    public void DeletePhoto(Guid photoId)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var inspectionId = ScalarText(c, tx, "SELECT inspection_id FROM photos WHERE id=$p", ("$p", photoId.ToString()));
        var next = InspectionLifecycle.ApplyMeaningfulEdit(ReadStatus(c, Guid.Parse(inspectionId), tx));
        Exec(c, "DELETE FROM photos WHERE id=$p", tx, ("$p", photoId.ToString()));
        Exec(c, "UPDATE inspections SET status=$s WHERE id=$i", tx, ("$s", next.ToString()), ("$i", inspectionId));
        tx.Commit();
    }

    /// <summary>P11: Closed cannot be individually deleted.</summary>
    public void DeleteInspection(Guid inspectionId)
    {
        using var c = db.Open();
        if (ReadStatus(c, inspectionId) == InspectionStatus.Closed) throw new ClosedInspectionException();
        Exec(c, "DELETE FROM inspections WHERE id=$i", ("$i", inspectionId.ToString()));
    }

    /// <summary>P3: administrative; removes everything including Closed Inspections.</summary>
    public void DeleteSite(Guid siteId)
    {
        using var c = db.Open();
        Exec(c, "DELETE FROM sites WHERE id=$s", ("$s", siteId.ToString()));
    }

    /// <summary>Test/support helper to force status (e.g. to simulate a Closed Inspection).</summary>
    public void ForceStatus(Guid inspectionId, InspectionStatus status)
    {
        using var c = db.Open();
        Exec(c, "UPDATE inspections SET status=$s WHERE id=$i", ("$s", status.ToString()), ("$i", inspectionId.ToString()));
    }

    /// <summary>Loads review facts for every current photo; status is derived, never stored.</summary>
    public IReadOnlyList<PhotoReviewState> GetReviewStates(Guid inspectionId)
    {
        using var c = db.Open();
        var list = new List<PhotoReviewState>();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.analyzed,
                   (SELECT COUNT(*) FROM image_suitability_warnings w WHERE w.photo_id=p.id AND w.acknowledged=0)
            FROM photos p WHERE p.inspection_id=$i
            """;
        cmd.Parameters.AddWithValue("$i", inspectionId.ToString());
        var rows = new List<(string id, bool analyzed, int warnings)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((r.GetString(0), r.GetInt32(1) == 1, r.GetInt32(2)));
        foreach (var (id, analyzed, warnings) in rows)
        {
            using var oc = c.CreateCommand();
            oc.CommandText = "SELECT decision FROM automated_observations WHERE photo_id=$p";
            oc.Parameters.AddWithValue("$p", id);
            var decisions = new List<ObservationDecision>();
            using var r = oc.ExecuteReader();
            while (r.Read()) decisions.Add(Enum.Parse<ObservationDecision>(r.GetString(0)));
            list.Add(new PhotoReviewState(analyzed, decisions, warnings));
        }
        return list;
    }

    public AutomatedReviewStatus GetAutomatedReviewStatus(Guid inspectionId) =>
        AutomatedReviewCalculator.Calculate(GetReviewStates(inspectionId).ToList());

    // ---- helpers ----
    private static InspectionStatus ReadStatus(SqliteConnection c, Guid id, SqliteTransaction? tx = null) =>
        Enum.Parse<InspectionStatus>(ScalarText(c, tx, "SELECT status FROM inspections WHERE id=$i", ("$i", id.ToString())));

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] p) => Exec(c, sql, null, p);

    private static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx, params (string, object?)[] p)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] p)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string ScalarText(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] p)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return (string)(cmd.ExecuteScalar() ?? throw new InvalidOperationException("Record not found."));
    }
}
