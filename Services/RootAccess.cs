using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LinxLauncher.Services;

public enum RootStatus { Available, Offline, Missing, NeedsRelink }
public enum InstanceLayout { Shared, Isolated, Custom }
public sealed record RootRef(Guid RootId, string FullPath, string? PhysicalKey, RootStatus Status);
public sealed record InstanceTarget(Guid InstanceId, long PathRevision, string DisplayName, string VersionId,
    string? BaseVersionId, string? Loader, InstanceLayout Layout, RootRef LibraryRoot, RootRef VersionRoot, RootRef GameRoot);

/// <summary>Physical directory identity and no-follow checks shared by discovery, leases and filesystem commits.</summary>
public static partial class RootAccess
{
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint DeleteAccess = 0x00010000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, void* info, uint length);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern unsafe bool SetFileInformationByHandle(SafeFileHandle handle, int kind, void* info, uint length);

    // Only Win32 receives the extended form. RootRef stores the validated, ordinary path.
    private static string NativePath(string fullPath) => fullPath.StartsWith(@"\\", StringComparison.Ordinal)
        ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;

    private static SafeFileHandle Open(string path, FileShare share, uint access = 0, bool follow = false) =>
        OpenNormalized(Normalize(path), share, access, follow);

    private static SafeFileHandle OpenNormalized(string path, FileShare share, uint access = 0, bool follow = false)
    {
        var handle = CreateFileW(NativePath(path), access, share, IntPtr.Zero, 3, BackupSemantics | (follow ? 0 : OpenReparsePoint), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"无法访问 {path}：{new Win32Exception(error).Message}", unchecked((int)0x80070000) | error);
        }
        return handle;
    }

    private static unsafe string Identity(SafeFileHandle handle)
    {
        byte* info = stackalloc byte[24]; // FILE_ID_INFO: volume serial plus FILE_ID_128.
        if (!GetFileInformationByHandleEx(handle, 18, info, 24)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return Convert.ToHexString(new ReadOnlySpan<byte>(info, 24));
    }

    private static unsafe FileAttributes Attributes(SafeFileHandle handle)
    {
        uint* info = stackalloc uint[2]; // FILE_ATTRIBUTE_TAG_INFO
        if (!GetFileInformationByHandleEx(handle, 9, info, 8)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return (FileAttributes)info[0];
    }

    internal static string Normalize(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException($"需要完整的普通文件系统路径：{path}");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new IOException($"需要完整的普通文件系统路径：{path}");
        var root = Path.GetPathRoot(full)!;
        // A UNC root ends at the share name. A drive root includes its trailing separator.
        var relative = full.AsSpan(root.Length).TrimStart('\\');
        if (!relative.IsEmpty) ValidateSegments(relative.ToString());
        return full;
    }

    internal static void ValidateSegments(string relative)
    {
        foreach (var name in relative.Replace('/', '\\').Split('\\'))
        {
            var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                stem is "CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3])))
                throw new IOException($"无效的相对路径段：{name}");
        }
    }

    internal static string Segment(string name)
    {
        ValidateSegments(name);
        if (name.Contains('/') || name.Contains('\\')) throw new IOException("名称只能包含一个路径段。");
        return name;
    }

    private static IEnumerable<string> Ancestors(string path)
    {
        var parts = new Stack<string>();
        for (string? item = path; item != null; item = Path.GetDirectoryName(item)) parts.Push(item);
        return parts;
    }

    internal sealed class Pins : IDisposable
    {
        internal readonly List<SafeFileHandle> Handles = new();
        public void Dispose() { foreach (var h in Handles) h.Dispose(); }
    }

    internal static Pins Pin(string path, bool allowMissing = false)
    {
        var result = new Pins();
        try
        {
            foreach (var part in Ancestors(Normalize(path)))
            {
                SafeFileHandle handle;
                try { handle = OpenNormalized(part, FileShare.ReadWrite); }
                catch (IOException ex) when (allowMissing && (ex.HResult & 0xffff) is 2 or 3) { break; }
                result.Handles.Add(handle);
                if (Attributes(handle).HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"路径包含重解析点：{part}");
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public static RootRef Inspect(string path)
    {
        var full = Normalize(path);
        try
        {
            // Identification is read-only and follows directory aliases. Pin/Child reject reparse points for mutations.
            using var h = OpenNormalized(full, FileShare.ReadWrite | FileShare.Delete, follow: true);
            if (!Attributes(h).HasFlag(FileAttributes.Directory)) throw new IOException($"目标并非目录：{full}");
            var key = Identity(h);
            return new RootRef(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16)), full, key, RootStatus.Available);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3)
        {
            var status = Directory.Exists(Path.GetPathRoot(full)) ? RootStatus.Missing : RootStatus.Offline;
            return new RootRef(Guid.Empty, full, null, status);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 15 or 21 or 53 or 64 or 67 or 1167 or 1231)
        { return new RootRef(Guid.Empty, full, null, RootStatus.Offline); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        { return new RootRef(Guid.Empty, full, null, RootStatus.NeedsRelink); }
    }

    internal static RootRef Refresh(RootRef saved)
    {
        var now = Inspect(saved.FullPath);
        if (now.Status != RootStatus.Available) return saved with { Status = now.Status };
        return saved with { Status = now.PhysicalKey == saved.PhysicalKey ? RootStatus.Available : RootStatus.NeedsRelink };
    }

    public static string Child(RootRef root, string relativePath)
    {
        if (Refresh(root).Status != RootStatus.Available) throw new IOException($"目录失联或身份已变：{root.FullPath}");
        if (relativePath.Length == 0) { using var checkedRoot = Pin(root.FullPath); return root.FullPath; }
        ValidateSegments(relativePath);
        var path = Path.Combine(root.FullPath, relativePath);
        using var pins = Pin(path, allowMissing: true);
        return path;
    }

    /// <summary>Keep existing ancestors from being renamed for the duration of a commit. A missing suffix is reserved by RootLease.</summary>
    public static IDisposable PinChild(RootRef root, string relativePath, bool allowMissing = false)
    {
        var path = Child(root, relativePath);
        var pins = Pin(path, allowMissing);
        if (Refresh(root).Status == RootStatus.Available) return pins;
        pins.Dispose();
        throw new IOException("提交前物理根已更换。");
    }

    public static unsafe IDisposable PinWriteTarget(RootRef root, string relativePath)
    {
        var path = Child(root, relativePath);
        var pins = Pin(path, allowMissing: true);
        try
        {
            if (File.Exists(path))
            {
                byte* standard = stackalloc byte[24]; // FILE_STANDARD_INFO.NumberOfLinks follows the two LARGE_INTEGER fields.
                if (!GetFileInformationByHandleEx(pins.Handles[^1], 1, standard, 24)) throw new Win32Exception(Marshal.GetLastWin32Error());
                if (*(uint*)(standard + 16) != 1) throw new IOException($"文件包含其他硬链接，不能原地写入：{path}");
            }
            return pins;
        }
        catch { pins.Dispose(); throw; }
    }

    internal static unsafe void MoveDirectory(string source, string destination, string expectedKey)
    {
        source = Normalize(source);
        destination = Normalize(destination);
        using var parents = Pin(Path.GetDirectoryName(source)!);
        using var targetParents = Pin(Path.GetDirectoryName(destination)!);
        using var sourceHandle = OpenNormalized(source, FileShare.ReadWrite, DeleteAccess);
        if (Identity(sourceHandle) != expectedKey || Attributes(sourceHandle).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"待移动目录已更换：{source}");
        // FILE_RENAME_INFO, ReplaceIfExists=false, RootDirectory=NULL, absolute Unicode destination.
        var name = Encoding.Unicode.GetBytes(NativePath(destination));
        int lengthOffset = 2 * IntPtr.Size, nameOffset = lengthOffset + sizeof(uint);
        var bytes = new byte[Math.Max(nameOffset + name.Length, nameOffset + 2 * IntPtr.Size)];
        BitConverter.TryWriteBytes(bytes.AsSpan(lengthOffset), (uint)name.Length);
        name.CopyTo(bytes, nameOffset);
        fixed (byte* ptr = bytes)
            if (!SetFileInformationByHandle(sourceHandle, 3, ptr, (uint)bytes.Length))
                throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
