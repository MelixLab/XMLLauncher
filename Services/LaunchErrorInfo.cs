using System;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace LinxLauncher.Services;

/// <summary>启动失败 / 游戏异常退出时给独立报错窗口用的信息。</summary>
public sealed class LaunchErrorInfo
{
    /// <summary>窗口标题，例如「启动失败」「游戏异常退出」。</summary>
    public string Title { get; init; } = "启动失败";

    /// <summary>一句话结论，直接展示在标题下面。</summary>
    public string Summary { get; init; } = "";

    /// <summary>从 crash-report / 日志里解析出来的具体崩溃原因（异常类名 + 消息 + 第一处 Caused by）。</summary>
    public string? CrashDetail { get; init; }

    /// <summary>可操作的建议（从日志里认出来的常见原因），没有就留空。</summary>
    public string? Advice { get; init; }

    public string? VersionId { get; init; }

    public int? ExitCode { get; init; }

    /// <summary>本次启动的脱敏输出。</summary>
    public string? LogFile { get; init; }

    /// <summary>日志尾部若干行，给用户直接看个大概。</summary>
    public string? LogTail { get; init; }

    public Guid SessionId { get; init; }
    public Guid? InstanceId { get; init; }
    public static LaunchErrorInfo From(SessionRecord r)
    {
        var clean = new SessionRedactor(r);
        var tail = SessionHistory.Tail(r.SessionId);
        if (tail.Contains(ReportLabel, StringComparison.Ordinal))
            tail = string.Join('\n', tail.Split('\n').Select(line => CleanReportLabel(line, clean)));
        var error = r.Error;
        if (error == null && r.ExitCode is not (null or 0))
            error = tail.Split('\n').FirstOrDefault(line => line.Contains("Caused by:", StringComparison.OrdinalIgnoreCase))?.Trim();
        var summary = r.WindowUtc is { } window ? $"游戏窗口出现于 {window.ToLocalTime():g}。" : "尚无游戏窗口出现记录。";
        if (r.Destination != null)
            summary += r.Entries.Count == 0 ? "尚无进入所选目标的记录。" : $"已记录进入所选目标，最近一次在 {r.Entries.Max(e => e.AtUtc).ToLocalTime():g}。";
        if (r.ObservationInterrupted) summary += "部分时段的运行情况未知。";
        return new LaunchErrorInfo { SessionId = r.SessionId, InstanceId = r.Target?.InstanceId, Title = r.Stage, Summary = summary,
            CrashDetail = error, VersionId = clean.Clean(r.VersionId), ExitCode = r.ExitCode, LogFile = SessionHistory.Output(r.SessionId), LogTail = tail,
            Advice = r.Error != null || r.ExitCode is not (null or 0) ? Diagnose(error + "\n" + tail) : null };
    }

    // Older snapshots include a raw filename on the report label. The rest of the log was cleaned on capture.
    private const string ReportLabel = "[游戏崩溃报告] ";
    private static string CleanReportLabel(string line, SessionRedactor clean) =>
        line.StartsWith(ReportLabel, StringComparison.Ordinal) ? clean.Clean(line) : line;

    internal string Header => $"{Title} · {VersionId}\n{Summary}\n退出码 {ExitCode?.ToString() ?? "未取得"}\n{CrashDetail}\n";

    // The picker and every preview page read exactly these bytes, even if Java is still writing.
    internal FileStream OpenExport()
    {
        var record = SessionRecorder.ReadSnapshot(SessionId) ?? throw new IOException("找不到本次启动记录。");
        var clean = new SessionRedactor(record);
        Directory.CreateDirectory(Paths.CacheDir);
        var snapshot = new FileStream(Path.Combine(Paths.CacheDir, $"export-{Guid.NewGuid():N}.tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
        try
        {
            using (var writer = new StreamWriter(snapshot, new UTF8Encoding(false), 65536, leaveOpen: true))
            {
                writer.WriteLine($"启动记录 {SessionId:N}");
                writer.Write(From(record).Header);
                try
                {
                    using var log = new FileStream(SessionHistory.Output(SessionId), FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    long length = log.Length;
                    if (length > 0)
                    {
                        using var mapping = MemoryMappedFile.CreateFromFile(log, null, 0, MemoryMappedFileAccess.Read,
                            HandleInheritability.None, leaveOpen: true);
                        using var view = mapping.CreateViewStream(0, length, MemoryMappedFileAccess.Read);
                        using var reader = new StreamReader(view);
                        while (reader.ReadLine() is { } line)
                            writer.WriteLine(CleanReportLabel(line, clean));
                    }
                }
                catch (FileNotFoundException) { /* Preparation can fail before producing output. */ }
            }
            snapshot.Position = 0;
            return snapshot;
        }
        catch { snapshot.Dispose(); throw; }
    }

    private static string? Diagnose(string text)
    {
        bool Has(string term) => text.Contains(term, StringComparison.OrdinalIgnoreCase);
        if (Has("UnsupportedClassVersionError")) return "某个类需要不同的 Java 版本，可核对运行时和模组要求。";
        if (Has("insufficient memory for the Java Runtime Environment") || Has("Native memory allocation (mmap) failed"))
            return "系统可能无法分配启动所需内存，可关闭其他游戏或降低本实例的内存设置。";
        if (Has("OutOfMemoryError")) return "游戏可能耗尽了可用内存，可核对实例的内存设置。";
        if (Has("Could not find or load main class") || Has("NoClassDefFoundError") || Has("ClassNotFoundException"))
            return "可能缺少主类或依赖库，可从原实例运行文件检查。";
        if (Has("GLFW error") || Has("Pixel format not accelerated") || Has("Failed to create window"))
            return "游戏窗口初始化可能失败，可核对显卡和驱动。";
        if (Has("Missing or unsupported mandatory dependencies") || Has("Incompatible mod set"))
            return "模组版本或前置依赖可能不匹配，可核对最近改动。";
        return null;
    }

    public DateTime At { get; } = DateTime.Now;
}
