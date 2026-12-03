using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace LinxLauncher.Services;

internal enum LaunchStep { Account, Version, Java, Dependencies, Backup, CreateProcess, WaitForWindow }

/// <summary>
/// 一次启动过程的进度。和 <see cref="DownloadJob"/> 是同一套思路：
/// 固定步骤文案 + 当前细节 + 失败原因，界面（LaunchSteps）只负责画。
/// </summary>
public sealed class LaunchJob : INotifyPropertyChanged
{
    /// <summary>按 LaunchStep 顺序展示。后台 Prepare 上报的 1–3 分别对应版本、Java 和依赖。</summary>
    public static readonly string[] Captions =
    {
        "检查游戏角色",
        "读取版本配置",
        "准备 Java 运行时",
        "校验游戏文件并按需下载",
        "启动前备份检查",
        "创建游戏进程",
        "等待游戏窗口"
    };

    public LaunchJob(string versionId)
    {
        VersionId = versionId;
        StartedAt = DateTime.Now;
    }

    public Guid SessionId { get; init; }
    internal Action? CancelPreparation { get; set; }
    internal void DisableCancellation() { CancelPreparation = null; OnPropertyChanged(nameof(CanCancel)); }
    public bool CanCancel => CancelPreparation != null;
    public string VersionId { get; }
    public DateTime StartedAt { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name ?? "");
    }

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private int _step;
    public int Step
    {
        get => _step;
        set { Set(ref _step, Math.Clamp(value, 0, Captions.Length - 1)); OnPropertyChanged(nameof(Fraction)); }
    }

    private string _detail = "准备中…";
    public string Detail { get => _detail; set => Set(ref _detail, value); }

    private string _statusText = "正在准备";
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

    private double? _overrideFraction;

    /// <summary>用于「下载 Java」这类带百分比的阶段：直接指定进度条位置。</summary>
    public void SetProgress(string detail, double fraction)
    {
        Detail = detail;
        _overrideFraction = Math.Clamp(fraction, 0, 0.99);
        OnPropertyChanged(nameof(Fraction));
        OnPropertyChanged(nameof(PercentText));
    }

    public void ClearOverrideFraction()
    {
        if (_overrideFraction is null) return;
        _overrideFraction = null;
        OnPropertyChanged(nameof(Fraction));
        OnPropertyChanged(nameof(PercentText));
    }

    private string? _logFile;
    public string? LogFile { get => _logFile; set => Set(ref _logFile, value); }

    private bool _isRunning = true;
    public bool IsRunning
    {
        get => _isRunning;
        private set { Set(ref _isRunning, value); OnPropertyChanged(nameof(IsFinished)); OnPropertyChanged(nameof(Fraction)); }
    }

    private bool _isFailed;
    public bool IsFailed
    {
        get => _isFailed;
        private set { Set(ref _isFailed, value); OnPropertyChanged(nameof(IsFinished)); OnPropertyChanged(nameof(Fraction)); }
    }

    public bool IsFinished => !IsRunning;

    private string _error = "";
    public string Error { get => _error; private set { Set(ref _error, value); OnPropertyChanged(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(Error);

    /// <summary>进度条取值：没跑完之前按「走到第几步」折算，跑完就是 100%。</summary>
    public double Fraction
    {
        get
        {
            if (IsFailed) return 0;
            if (!IsRunning) return 1;
            if (_overrideFraction is { } overridden) return overridden;
            return Math.Clamp((Step + 0.45) / Captions.Length, 0, 0.98);
        }
    }

    public string PercentText => $"{Fraction * 100:0}%";

    public string ElapsedText
    {
        get
        {
            var ts = DateTime.Now - StartedAt;
            if (ts.TotalMinutes >= 1) return $"已用时 {ts.Minutes} 分 {ts.Seconds} 秒";
            return $"已用时 {ts.TotalSeconds:0} 秒";
        }
    }

    /// <summary>后台上报可能晚于会话切换阶段，只更新当前阶段的细节。</summary>
    public void Apply(LaunchProgress p)
    {
        if (IsRunning && p.Step == Step && !string.IsNullOrWhiteSpace(p.Detail)) Detail = p.Detail;
    }

    /// <summary>进程起来了，但游戏窗口还没出现 —— 这期间窗口要一直留着给用户看。</summary>
    public void WaitingForWindow()
    {
        Step = (int)LaunchStep.WaitForWindow;
        ClearOverrideFraction();
        StatusText = "等待游戏启动";
        Detail = "游戏进程已启动，正在等待游戏窗口出现…";
    }

    /// <summary>更新等待时长提示。</summary>
    public void UpdateWaitDetail(string detail) => Detail = detail;

    public void Complete(string? logFile)
    {
        LogFile = logFile;
        Step = Captions.Length - 1;
        StatusText = "已启动";
        Detail = "已检测到游戏窗口。";
        IsRunning = false;
    }

    /// <summary>没跑起来就结束（Java 缺失、版本不完整等）。</summary>
    public void Fail(string error)
    {
        Error = error;
        StatusText = "启动失败";
        Detail = error;
        IsFailed = true;
        IsRunning = false;
    }
}
