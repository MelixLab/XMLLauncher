using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace LinxLauncher.Services;

/// <summary>读取 Java 世界的根 Data 复合标签，完整遍历 NBT 以识别截断文件。</summary>
public static class LevelDatReader
{
    public sealed class Info
    {
        public string Name { get; internal set; } = "";
        public string Version { get; internal set; } = "";
        public int? DataVersion { get; internal set; }
        public DateTime LastPlayedUtc { get; internal set; }
    }

    public static Info? Read(string levelDatPath)
    {
        try
        {
            using var file = File.OpenRead(levelDatPath);
            return Read(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static Info? Read(Stream file)
    {
        try
        {
            if (file.Length < 18) return null;
            file.Seek(-4, SeekOrigin.End);
            Span<byte> trailer = stackalloc byte[4];
            file.ReadExactly(trailer);
            uint expectedSize = BinaryPrimitives.ReadUInt32LittleEndian(trailer);
            file.Position = 0;
            using var gzip = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
            return new Parser(gzip).Read(expectedSize);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private enum Scope { Other, Root, Data, Version }

    private sealed class Parser(Stream input)
    {
        private readonly Info _info = new();
        private readonly byte[] _scratch = new byte[8192];
        private int _remaining = 64 * 1024 * 1024;
        private bool _hasData;

        public Info Read(uint expectedSize)
        {
            if (Byte() != 10) throw new InvalidDataException();
            StringValue();
            Compound(Scope.Root, 0);
            if (!_hasData || input.ReadByte() != -1 || expectedSize != 64 * 1024 * 1024 - _remaining) throw new InvalidDataException();
            return _info;
        }

        private void ReadBytes(Span<byte> bytes)
        {
            if (bytes.Length > _remaining) throw new InvalidDataException();
            _remaining -= bytes.Length;
            input.ReadExactly(bytes);
        }

        private byte Byte() { ReadBytes(_scratch.AsSpan(0, 1)); return _scratch[0]; }
        private int Int() { ReadBytes(_scratch.AsSpan(0, 4)); return BinaryPrimitives.ReadInt32BigEndian(_scratch); }
        private string StringValue()
        {
            ReadBytes(_scratch.AsSpan(0, 2));
            var bytes = new byte[BinaryPrimitives.ReadUInt16BigEndian(_scratch)];
            ReadBytes(bytes);
            // Java 的 modified UTF-8 将补充平面字符写成两个 surrogate。
            return Encoding.UTF8.GetString(ConvertModifiedUtf8(bytes));
        }

        private static byte[] ConvertModifiedUtf8(byte[] bytes)
        {
            if (!bytes.Contains((byte)0xed) && !bytes.Contains((byte)0xc0)) return bytes;
            var chars = new StringBuilder();
            for (int i = 0; i < bytes.Length;)
            {
                int b = bytes[i++];
                if (b < 128) chars.Append((char)b);
                else if ((b & 0xe0) == 0xc0 && i < bytes.Length)
                    chars.Append((char)(((b & 31) << 6) | (bytes[i++] & 63)));
                else if ((b & 0xf0) == 0xe0 && i + 1 < bytes.Length)
                    chars.Append((char)(((b & 15) << 12) | ((bytes[i++] & 63) << 6) | (bytes[i++] & 63)));
                else return bytes;
            }
            return Encoding.UTF8.GetBytes(chars.ToString());
        }

        private void Skip(long count)
        {
            if (count < 0 || count > _remaining) throw new InvalidDataException();
            while (count > 0)
            {
                int size = (int)Math.Min(_scratch.Length, count);
                ReadBytes(_scratch.AsSpan(0, size));
                count -= size;
            }
        }

        private void Compound(Scope scope, int depth)
        {
            while (true)
            {
                byte type = Byte();
                if (type == 0) return;
                Payload(type, StringValue(), scope, depth + 1);
            }
        }

        private void Payload(byte type, string name, Scope scope, int depth)
        {
            if (depth > 128) throw new InvalidDataException();
            switch (type)
            {
                case 1: Skip(1); break;
                case 2: Skip(2); break;
                case 3 when scope == Scope.Data && name == "DataVersion": _info.DataVersion = Int(); break;
                case 3 or 5: Skip(4); break;
                case 4 when scope == Scope.Data && name == "LastPlayed":
                    ReadBytes(_scratch.AsSpan(0, 8));
                    long time = BinaryPrimitives.ReadInt64BigEndian(_scratch);
                    if (time > 0 && time <= 253402300799999) _info.LastPlayedUtc = DateTimeOffset.FromUnixTimeMilliseconds(time).UtcDateTime;
                    break;
                case 4 or 6: Skip(8); break;
                case 7 or 11 or 12: Skip((long)Int() * (type == 7 ? 1 : type == 11 ? 4 : 8)); break;
                case 8:
                    string text = StringValue();
                    if (scope == Scope.Data && name == "LevelName") _info.Name = text;
                    if (scope == Scope.Version && name == "Name") _info.Version = text;
                    break;
                case 9:
                    byte item = Byte();
                    int count = Int();
                    if (count < 0 || count > _remaining || (count > 0 && item is 0 or > 12)) throw new InvalidDataException();
                    for (int i = 0; i < count; i++) Payload(item, "", Scope.Other, depth + 1);
                    break;
                case 10:
                    var nested = (scope, name) switch
                    {
                        (Scope.Root, "Data") => Scope.Data,
                        (Scope.Data, "Version") => Scope.Version,
                        _ => Scope.Other
                    };
                    if (nested == Scope.Data) _hasData = true;
                    Compound(nested, depth);
                    break;
                default: throw new InvalidDataException();
            }
        }
    }
}
