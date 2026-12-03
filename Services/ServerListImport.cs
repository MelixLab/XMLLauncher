using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace LinxLauncher.Services;

internal sealed record ImportServer(string Name, string Address);
internal static class ServerListImport
{
    internal static Dictionary<string, (ImportServer Server, InstanceTarget Target)> Discover(CancellationToken ct, List<string> issues)
    {
        var found = new Dictionary<string, (ImportServer, InstanceTarget)>(StringComparer.Ordinal);
        IReadOnlyList<InstanceTarget> targets;
        try { targets = AppState.Instances.List(); }
        catch (Exception ex) when (InstanceCatalog.IsStorageError(ex))
        {
            issues.Add(InstanceCatalog.DescribeReadIssue(ex));
            return found;
        }

        // Prefer the instance that actually launches from this root, even when another
        // registration also references it as a library or version directory.
        var roots = targets.Select(t => (Root: t.GameRoot, Target: t))
            .Concat(targets.Select(t => (t.LibraryRoot, t)))
            .Concat(targets.Select(t => (t.VersionRoot, t)));
        var visited = new HashSet<Guid>();
        foreach (var (root, target) in roots)
        {
            ct.ThrowIfCancellationRequested();
            if (root.Status != RootStatus.Available || !visited.Add(root.RootId)) continue;
            try
            {
                using var pin = RootAccess.PinChild(root, "servers.dat");
                using var file = File.Open(Path.Combine(root.FullPath, "servers.dat"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                foreach (var server in Read(file))
                {
                    ct.ThrowIfCancellationRequested();
                    try { found.TryAdd(ServerAddress.Parse(server.Address).Canonical, (server, target)); }
                    catch (FormatException) { continue; }
                }
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 2 or 3) { }
            catch (Exception ex) when (InstanceCatalog.IsStorageError(ex) || ex is System.ComponentModel.Win32Exception)
            {
                issues.Add($"{Path.Combine(root.FullPath, "servers.dat")}：{ex.Message}");
            }
        }
        return found;
    }
    internal static List<ImportServer> Read(Stream file)
    {
        const int limit = 16 * 1024 * 1024;
        if (file.Length > limit) throw new InvalidDataException("servers.dat 过大。");
        bool compressed = file.ReadByte() == 31 && file.ReadByte() == 139; file.Position = 0;
        using var gzip = compressed ? new GZipStream(file, CompressionMode.Decompress, true) : null;
        using var buffer = new MemoryStream();
        Stream source = (Stream?)gzip ?? file;
        byte[] chunk = new byte[8192];
        for (int size; (size = source.Read(chunk)) != 0;)
        {
            if (buffer.Length + size > limit) throw new InvalidDataException("servers.dat 解压后过大。");
            buffer.Write(chunk, 0, size);
        }
        return new Reader(buffer.ToArray()).Parse();
    }
    private sealed class Reader(byte[] bytes)
    {
        private int _at;
        private readonly List<ImportServer> _servers = [];
        private ReadOnlySpan<byte> Take(long count)
        {
            if (count < 0 || count > bytes.Length - _at) throw new InvalidDataException("servers.dat 已损坏。");
            var span = bytes.AsSpan(_at, (int)count); _at += (int)count; return span;
        }
        private byte Byte() => Take(1)[0];
        private int Int() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
        private string Text()
        {
            var data = Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2)));
            // Java DataInput modified UTF-8 encodes UTF-16 surrogate code units separately.
            var chars = new StringBuilder();
            for (int i = 0; i < data.Length;)
            {
                int b = data[i++];
                if (b < 128) chars.Append((char)b);
                else if ((b & 224) == 192 && i < data.Length && (data[i] & 192) == 128)
                    chars.Append((char)(((b & 31) << 6) | (data[i++] & 63)));
                else if ((b & 240) == 224 && i + 1 < data.Length && (data[i] & 192) == 128 && (data[i+1] & 192) == 128)
                    chars.Append((char)(((b & 15) << 12) | ((data[i++] & 63) << 6) | (data[i++] & 63)));
                else throw new InvalidDataException("服务器名称编码无效。");
            }
            return chars.ToString();
        }
        internal List<ImportServer> Parse()
        {
            if (Byte() != 10) throw new InvalidDataException("服务器列表缺少根节点。");
            Text(); Compound(0, false);
            if (_at != bytes.Length) throw new InvalidDataException("服务器列表尾部无效。");
            return _servers;
        }
        private void Compound(int depth, bool server)
        {
            string name = ""; string address = ""; bool hidden = false;
            for (byte type; (type = Byte()) != 0;)
            {
                var key = Text();
                if (server && type == 8 && key == "ip") address = Text();
                else if (server && type == 8 && key == "name") name = Text();
                else if (server && type == 1 && key == "hidden") hidden = Byte() != 0;
                else Payload(type, depth + 1, depth == 0 && key == "servers");
            }
            if (server && !hidden && address.Length > 0) _servers.Add(new(name, address));
        }
        private void Payload(byte type, int depth, bool list)
        {
            if (depth > 48) throw new InvalidDataException("NBT 嵌套过深。");
            switch (type)
            {
                case 1: Take(1); break;
                case 2: Take(2); break;
                case 3: case 5: Take(4); break;
                case 4: case 6: Take(8); break;
                case 7: Take(Int()); break;
                case 8: Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2))); break;
                case 9:
                    byte item = Byte(); int count = Int();
                    if (count < 0 || count > bytes.Length - _at || list && (count > 4096 || count > 0 && item != 10)) throw new InvalidDataException("NBT 列表无效。");
                    for (int i = 0; i < count; i++)
                        if (list) Compound(depth, true); else Payload(item, depth + 1, false);
                    break;
                case 10: Compound(depth, false); break;
                case 11: Take(4L * Int()); break;
                case 12: Take(8L * Int()); break;
                default: throw new InvalidDataException("未知 NBT 类型。");
            }
        }
    }
}
