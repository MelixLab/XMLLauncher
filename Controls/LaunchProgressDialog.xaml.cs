using Microsoft.UI.Xaml.Controls;
using LinxLauncher.Services;

namespace LinxLauncher.Controls;

/// <summary>
/// 启动进度对话框。内容复用 <see cref="LaunchSteps"/>，观感和安装进度窗口一致。
/// 点「后台运行」只是关掉对话框，启动过程留在 GameSession 里继续跑。
/// </summary>
public sealed partial class LaunchProgressDialog : ContentDialog
{
    public LaunchProgressDialog(LaunchJob job)
    {
        InitializeComponent();

        Title = "启动游戏";
        PrimaryButtonText = "后台等待";
        SecondaryButtonText = "取消启动";
        CloseButtonText = "查看本次输出";
        IsSecondaryButtonEnabled = job.CanCancel;
        SecondaryButtonClick += (_, _) => job.CancelPreparation?.Invoke();
        CloseButtonClick += (_, _) => GameSession.ShowDetails(job.SessionId);
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(job.CanCancel)) IsSecondaryButtonEnabled = job.CanCancel;
        }
        job.PropertyChanged += Changed;
        Closed += (_, _) => job.PropertyChanged -= Changed;
        DefaultButton = ContentDialogButton.Primary;

        Steps.Job = job;
        FontService.ApplyToDialog(this);
    }
}
