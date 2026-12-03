using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LinxLauncher.Services;

/// <summary>Hold parent directories against rename during opens and moves. Open the leaf itself without following links.</summary>
internal sealed partial class ImportDirectoryGuard : IDisposable
{
    private readonly Stack<SafeFileHandle> _handles = new();

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int CreateDirectory(string path, IntPtr security);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int GetDiskFreeSpace(string path, out ulong available, IntPtr total, IntPtr free);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint FinalPath(SafeFileHandle handle, char* buffer, uint length, uint flags);

    public unsafe string PhysicalPath()
    {
        // VOLUME_NAME_NT also resolves drive substitutions and short directory names.
        const uint volumeNameNt = 2;
        var handle = _handles.Peek();
        uint length = FinalPath(handle, null, 0, volumeNameNt);
        if (length == 0) throw new IOException("不能解析物理目录：" + new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        var buffer = new char[length + 1];
        fixed (char* pointer = buffer)
        {
            uint written = FinalPath(handle, pointer, (uint)buffer.Length, volumeNameNt);
            if (written == 0 || written >= buffer.Length) throw new IOException("不能确认物理目录。");
            return new string(pointer, 0, (int)written).TrimEnd(Path.DirectorySeparatorChar);
        }
    }

    public static void CreateStage(string path)
    {
        if (CreateDirectory(path, IntPtr.Zero) == 0) throw new IOException($"不能创建独占暂存目录 {path}（{new Win32Exception(Marshal.GetLastPInvokeError()).Message}）");
    }

    public static long AvailableSpace(string path)
    {
        if (GetDiskFreeSpace(path, out var available, IntPtr.Zero, IntPtr.Zero) == 0)
            throw new IOException($"不能读取目标可用空间 {path}（{new Win32Exception(Marshal.GetLastPInvokeError()).Message}）");
        return (long)Math.Min(available, (ulong)long.MaxValue);
    }

    private static SafeFileHandle Open(string path, bool directory)
    {
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        string extended = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        var handle = CreateFile(extended, directory ? 0x80u : 0x80000000u,
            directory ? FileShare.ReadWrite : FileShare.Read, IntPtr.Zero, 3, openReparsePoint | (directory ? backupSemantics : 0), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"无法访问 {path}（{new Win32Exception(error).Message}）");
        }
        try
        {
            var attributes = File.GetAttributes(handle);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
                throw new IOException("文件类型或重解析路径已变化：" + path);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    public static ImportDirectoryGuard Pin(string path)
    {
        var parents = new Stack<string>();
        for (string? p = path; p != null; p = Path.GetDirectoryName(p)) parents.Push(p);
        var guard = new ImportDirectoryGuard();
        try
        {
            foreach (var parent in parents) guard._handles.Push(Open(parent, true));
            return guard;
        }
        catch { guard.Dispose(); throw; }
    }

    public static FileStream Read(string path) => new(Open(path, false), FileAccess.Read);

    public void Dispose()
    {
        while (_handles.TryPop(out var handle)) handle.Dispose();
    }
}
