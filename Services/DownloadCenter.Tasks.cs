using Microsoft.UI.Xaml;

namespace LinxLauncher.Services;

public sealed partial class DownloadCenter
{
    public IReadOnlyList<DownloadTaskState> PersistentTasks => DownloadTasks.List();
    public bool HasPersistentWorker => PersistentTasks.Any(s => DownloadTasks.IsWorking(s.Phase));
    public void ClearPersistentHistory() => DownloadTasks.ClearFinished();
}

[Microsoft.UI.Xaml.Data.Bindable]
public sealed class DownloadTaskRow(DownloadTaskState state)
{
    internal DownloadTaskState State { get; } = state;
    public string Title => State.Title;
    public string PathText => State.TargetPath;
    public string StatusText => (State.Phase switch
    {
        DownloadPhase.Queued => "排队中", DownloadPhase.Transfer => "传输与核验", DownloadPhase.Manual => "等待补件",
        DownloadPhase.Paused => "已暂停", DownloadPhase.Waiting => "等待目标", DownloadPhase.Committing => "正在提交",
        DownloadPhase.Registering => "核对安装登记", DownloadPhase.Completed => "已完成", DownloadPhase.Canceled => "已取消",
        DownloadPhase.TargetChanged => "目标已变更", DownloadPhase.Interrupted => "中断待恢复", DownloadPhase.RollingBack => "正在还原",
        _ => "失败"
    }) + (State.Total > 0 ? $" · {State.Verified:N0}/{State.Total:N0}" : "");
    public string? Detail => State.Detail;
    public string TransferText => string.Join(" · ", new[] { State.SourceHost,
        State.ReceivedBytes > 0 ? $"本次已接收 {GameInstaller.FormatSize(State.ReceivedBytes)}" : null,
        State.TotalBytes > 0 ? $"已核对 {GameInstaller.FormatSize(State.VerifiedBytes)} / {GameInstaller.FormatSize(State.TotalBytes)}" : null }.Where(x => x != null));
    public Visibility Transfer => Show(TransferText.Length != 0);
    public Visibility Resume => Show(State.Phase is DownloadPhase.Queued or DownloadPhase.Failed or DownloadPhase.Interrupted or DownloadPhase.Paused);
    public Visibility Pause => Show(State.Phase is DownloadPhase.Transfer or DownloadPhase.Waiting);
    public Visibility Supply => Show(State.Phase == DownloadPhase.Manual || State.Phase == DownloadPhase.Failed && State.FileId != null && State.CanSupply != false);
    public Visibility Release => Show(State.Phase is DownloadPhase.Completed or DownloadPhase.Canceled);
    public Visibility Rebind => Show(State.Phase == DownloadPhase.TargetChanged);
    public Visibility Cancel => Show(State.Phase is DownloadPhase.Queued or DownloadPhase.Transfer or DownloadPhase.Manual or DownloadPhase.Waiting or DownloadPhase.Paused or DownloadPhase.Failed or DownloadPhase.Interrupted or DownloadPhase.TargetChanged);
    public Visibility Open => Show(State.Phase == DownloadPhase.Completed);
    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
