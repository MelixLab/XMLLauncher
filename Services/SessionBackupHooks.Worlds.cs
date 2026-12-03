namespace LinxLauncher.Services;

internal static partial class SessionBackupHooks
{
    static partial void Prepare(InstanceTarget target, Guid sessionId, bool afterNormalExit, CancellationToken ct, ref Task? work)
    {
        // 记录进程直接读配置。它可以在没有主窗口、也没有调用 AppState.Init 的情况下工作。
        var settings = SettingsService.ReadLifecycleSettings();
        if (!(afterNormalExit ? settings.BackupAfterNormalExit : settings.BackupBeforeLaunch)) return;
        work = WorldBackupService.AutoAsync(target, sessionId, afterNormalExit, settings.AutoBackupsToKeep, ct);
    }
}
