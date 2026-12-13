using OVST.Application;
using OVST.Infrastructure;

namespace OVST.Desktop;

internal enum DesktopStartupStatus
{
    Ready,
    ReadyWithNoticeOrAction,
    AttentionRequired,
}

internal sealed record DesktopStartupResult(
    DesktopStartupStatus Status,
    string DataRoot,
    ISiteRepository? Sites,
    IInspectionRepository? Inspections,
    IReadOnlyList<string> Notices,
    string? PendingOldCopy,
    string? PendingPreviousData,
    Action? KeepOldCopy = null,
    Action? DeleteOldCopy = null,
    Action? KeepPreviousData = null,
    Action? DeletePreviousData = null);
    internal static class DesktopStartup
{
    public static DesktopStartupResult Run(string appBaseDirectory)
    {
        var notices = new List<string>();
        var settingsDir = OvstPaths.DefaultSettingsDir();
        var defaultDataRoot = OvstPaths.DefaultDataLocation();
        var installRoot = OvstPaths.InstallRootFor(appBaseDirectory);

        var dataLocation = new DataLocationService(
            settingsDir,
            appInstallDir: installRoot);

        DataMoveRecoveryResult moveRecovery;
        RestoreRecoveryResult restoreRecovery;

        try
        {
            moveRecovery = dataLocation.Recover();
            restoreRecovery = new RestoreService(settingsDir).Recover();
        }
        catch
        {
            return Attention(
                "OVST could not safely complete startup recovery. Your files have been preserved.");
        }

        AddMoveRecoveryNotice(moveRecovery, notices);
        AddRestoreRecoveryNotice(restoreRecovery, notices);

        if (restoreRecovery.Outcome == RestoreRecoveryOutcome.NeedsAttention)
        {
            return Attention(
                "OVST could not safely complete recovery. Your data has been preserved and normal inspection work is temporarily unavailable.",
                notices);
        }

        StartupLocation location;
        try
        {
            location = new DataLocationStartup(settingsDir, installRoot)
                .Prepare(defaultDataRoot);
        }
        catch
        {
            return Attention(
                "OVST could not safely prepare the configured Data Location. Your existing data has not been replaced.",
                notices);
        }

        if (location.Status is not (
            StartupLocationStatus.Ready or
            StartupLocationStatus.CreatedDefault or
            StartupLocationStatus.AdoptedExistingDefault))
        {
            return Attention(DataLocationMessage(location.Status), notices);
        }

        var dataRoot = location.Path;
        var db = new OvstDatabase(Path.Combine(dataRoot, "ovst.db"));

        try
        {
            db.Migrate();

            var recovery = new StartupRecovery(db, dataRoot).Run();
            AddStartupRecoveryNotices(recovery, notices);

            if (recovery.OperationsStillPending > 0 ||
                recovery.Items.Any(item =>
                    item.Action is RecoveryAction.NeedsAttention or RecoveryAction.Failed))
            {
                return Attention(
                    "OVST could not safely complete recovery. Your data has been preserved and normal inspection work is temporarily unavailable.",
                    notices,
                    dataRoot);
            }

            if (recovery.UnrecognizedTrashFolders > 0)
{
    return Attention(
        "OVST found recovery files it could not safely identify. The files were left unchanged and normal inspection work is temporarily unavailable.",
        notices,
        dataRoot);
}

            var pendingOldCopy = dataLocation.PendingOldCopyDecision();

            var restore = new RestoreService(settingsDir);
            var pendingPreviousData = restore.PendingPreviousDataDecision();

            var sites = new SiteFolderService(db, dataRoot);
            var inspections = new InspectionFolderService(db, dataRoot);

            var status =
                notices.Count > 0 ||
                pendingOldCopy is not null ||
                pendingPreviousData is not null
                    ? DesktopStartupStatus.ReadyWithNoticeOrAction
                    : DesktopStartupStatus.Ready;

            return new DesktopStartupResult(
                status,
                dataRoot,
                sites,
                inspections,
                notices,
                pendingOldCopy,
                pendingPreviousData,
                pendingOldCopy is null ? null : dataLocation.KeepOldCopy,
                pendingOldCopy is null ? null : dataLocation.DeleteOldCopy,
                pendingPreviousData is null ? null : restore.KeepPreviousData,
                pendingPreviousData is null ? null : restore.DeletePreviousData);
        }
        catch
        {
            return Attention(
                "OVST could not safely open the active Data Location. Normal inspection work is temporarily unavailable.",
                notices,
                dataRoot);
        }
    }

    private static DesktopStartupResult Attention(
        string notice,
        IReadOnlyList<string>? existingNotices = null,
        string dataRoot = "")
    {
        var notices = existingNotices?.ToList() ?? [];
        notices.Add(notice);

        return new DesktopStartupResult(
            DesktopStartupStatus.AttentionRequired,
            dataRoot,
            null,
            null,
            notices,
            null,
            null);
    }

    private static void AddMoveRecoveryNotice(
        DataMoveRecoveryResult recovery,
        List<string> notices)
    {
        if (recovery.Outcome is
            DataMoveRecoveryOutcome.RolledBack or
            DataMoveRecoveryOutcome.OldCopyDeletionFinished)
        {
            notices.Add(
                "OVST recovered from an interrupted Data Location operation. Active data is ready to use.");
        }
        else if (recovery.Outcome == DataMoveRecoveryOutcome.AwaitingOldCopyDecision)
        {
            notices.Add(
                "A previous Data Location move completed successfully. The old copy is still preserved.");
        }
    }

    private static void AddRestoreRecoveryNotice(
        RestoreRecoveryResult recovery,
        List<string> notices)
    {
        if (recovery.Outcome is
            RestoreRecoveryOutcome.RolledBack or
            RestoreRecoveryOutcome.Completed)
        {
            notices.Add(
                "OVST recovered from an interrupted restore. Active data is ready to use.");
        }
        else if (recovery.Outcome == RestoreRecoveryOutcome.AwaitingPreviousDataDecision)
        {
            notices.Add(
                "A restore completed successfully. The previous data is still preserved.");
        }
    }

    private static void AddStartupRecoveryNotices(
        StartupRecoveryReport recovery,
        List<string> notices)
    {
        if (recovery.Items.Any(item =>
            item.Action is RecoveryAction.Completed or RecoveryAction.RolledBack))
        {
            notices.Add(
                "OVST recovered from an interrupted operation. Active data is ready to use.");
        }
    }

    private static string DataLocationMessage(StartupLocationStatus status) =>
        status switch
        {
            StartupLocationStatus.Unavailable =>
                "The configured Data Location cannot currently be accessed. OVST did not create a replacement data store.",

            StartupLocationStatus.DefaultFolderOccupied =>
                "The intended OVST Data Location already contains content and cannot be safely initialized.",

            StartupLocationStatus.InsideAppInstallFolder =>
                "The configured Data Location is inside the OVST application installation folder and cannot be used for normal inspection work.",

            _ =>
                "OVST could not safely prepare the Data Location for normal inspection work.",
        };
}