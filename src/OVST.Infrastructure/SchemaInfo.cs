namespace OVST.Infrastructure;

/// <summary>Read-only facts about the database schema that tests and other layers may use.</summary>
public static class SchemaInfo
{
    /// <summary>The newest database schema version this build of OVST understands.</summary>
    public static int LatestVersion => Migrations.All.Length;
}
