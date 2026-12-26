using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SharpCompress.Crypto;

namespace MangaOrganizer.Server;

// Inline Mihon NetworkExtensionStore, field numbers pinned in docs/EXTENSIONS.md.
// Project only catalog fields into the existing JSON validation path. No reflection,
// recursive message discovery, remote lists, icon loads or APK requests.
internal static class NativeProtobufIndex
{
    private const int Limit = 16 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static NativeExtensionFailure Invalid() => new(400, "Malformed or unsupported protobuf repository index.");

    internal static byte[] Decode(byte[] bytes)
    {
        try
        {
            if (bytes is [0x1f, 0x8b, ..])
            {
                if (bytes.Length < 18) throw Invalid();
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(^4));
                if (size is 0 or > Limit) throw Invalid();
                using var compressed = new MemoryStream(bytes, writable: false);
                using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
                var plain = new byte[size];
                gzip.ReadExactly(plain);
                if (gzip.ReadByte() != -1 ||
                    Crc32Stream.Compute(plain) != BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(^8)))
                    throw Invalid();
                bytes = plain;
            }
            if (bytes.Length is 0 or > Limit) throw Invalid();
            var root = new Message(bytes);
            ReadOnlySpan<byte> list = default;
            using var output = new MemoryStream();
            using var writer = new Utf8JsonWriter(output);
            writer.WriteStartObject();
            while (root.Next(out int field))
            {
                switch (field)
                {
                    case 1: writer.WriteString("name", root.Text()); break;
                    case 3: writer.WriteString("signingKey", root.Text()); break;
                    case 101: list = root.Bytes(); break;
                    case 102: throw new NativeExtensionFailure(400, "Only embedded protobuf catalogs are supported.");
                    default: root.Skip(); break;
                }
            }
            if (list.IsEmpty) throw Invalid();
            writer.WriteStartObject("extensionList");
            writer.WriteStartArray("extensions");
            var catalog = new Message(list, repeated: 1);
            int entries = 0, sources = 0;
            while (catalog.Next(out int field))
            {
                if (field != 1) { catalog.Skip(); continue; }
                if (++entries > 5000) throw Invalid();
                WriteEntry(writer, catalog.Bytes(), ref sources);
                if (writer.BytesCommitted + writer.BytesPending > Limit) throw Invalid();
            }
            if (entries == 0) throw Invalid();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
            return output.ToArray();
        }
        catch (Exception e) when (e is InvalidDataException or IOException or DecoderFallbackException)
        {
            throw Invalid();
        }
    }

    private static void WriteEntry(Utf8JsonWriter writer, ReadOnlySpan<byte> data, ref int total)
    {
        var entry = new Message(data, repeated: 8);
        writer.WriteStartObject();
        // Sources may be interleaved with scalar fields in any order.
        string? name = null, package = null, library = null, version = null, apk = null, icon = null;
        long code = 0;
        int count = 0;
        writer.WriteStartArray("sources");
        while (entry.Next(out int field))
        {
            switch (field)
            {
                case 1: name = entry.Text(); break;
                case 2: package = entry.Text(); break;
                case 3:
                    var resources = new Message(entry.Bytes());
                    while (resources.Next(out int key))
                        if (key == 1) apk = resources.Text();
                        else if (key == 2)
                        {
                            var raw = resources.Bytes();
                            if (raw.Length <= 1024) icon = System.Text.Encoding.UTF8.GetString(raw);
                        }
                        else resources.Skip();
                    break;
                case 4: library = entry.Text(); break;
                case 5: code = entry.Number(); break;
                case 6: version = entry.Text(); break;
                case 8:
                    if (++count > 128 || ++total > 40000) throw Invalid();
                    var source = new Message(entry.Bytes(), repeated: 5);
                    writer.WriteStartObject();
                    while (source.Next(out int key))
                    {
                        switch (key)
                        {
                            case 1: writer.WriteNumber("id", source.Number()); break;
                            case 2: writer.WriteString("name", source.Text()); break;
                            case 3: writer.WriteString("language", source.Text()); break;
                            default: source.Skip(); break;
                        }
                    }
                    writer.WriteEndObject();
                    break;
                default: entry.Skip(); break;
            }
        }
        writer.WriteEndArray();
        writer.WriteString("name", name);
        writer.WriteString("packageName", package);
        writer.WriteString("extensionLib", library);
        writer.WriteNumber("versionCode", code);
        writer.WriteString("versionName", version);
        writer.WriteStartObject("resources");
        writer.WriteString("apkUrl", apk);
        if (icon != null) writer.WriteString("iconUrl", icon);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private ref struct Message(ReadOnlySpan<byte> data, int repeated = 0)
    {
        private ReadOnlySpan<byte> remaining = data;
        private int wire;
        private UInt128 seen;

        public bool Next(out int field)
        {
            field = 0;
            if (remaining.IsEmpty) return false;
            ulong tag = Varint();
            if (tag is < 8 or > uint.MaxValue) throw Invalid();
            field = (int)(tag >> 3);
            wire = (int)(tag & 7);
            if (field < 128 && field != repeated)
            {
                var mask = UInt128.One << field;
                if ((seen & mask) != 0) throw Invalid();
                seen |= mask;
            }
            return true;
        }

        private ulong Varint()
        {
            ulong value = 0;
            for (int shift = 0; shift <= 63; shift += 7)
            {
                if (remaining.IsEmpty) throw Invalid();
                byte b = remaining[0];
                remaining = remaining[1..];
                if (shift == 63 && b > 1) throw Invalid();
                value |= (ulong)(b & 127) << shift;
                if (b < 128) return value;
            }
            throw Invalid();
        }

        private ReadOnlySpan<byte> Take(ulong size)
        {
            if (size > (ulong)remaining.Length) throw Invalid();
            var result = remaining[..(int)size];
            remaining = remaining[(int)size..];
            return result;
        }

        public ReadOnlySpan<byte> Bytes() => wire == 2 ? Take(Varint()) : throw Invalid();
        public long Number() => wire == 0 ? unchecked((long)Varint()) : throw Invalid();
        public string Text()
        {
            var bytes = Bytes();
            return bytes.Length <= 8192 ? Utf8.GetString(bytes) : throw Invalid();
        }
        public void Skip()
        {
            switch (wire)
            {
                case 0: Varint(); break;
                case 1: Take(8); break;
                case 2: Bytes(); break;
                case 5: Take(4); break;
                default: throw Invalid();
            }
        }
    }
}
