using System.Buffers.Binary;
using SharpCompress.Compressors.LZMA;

namespace MangaOrganizer.Server;

// Preflight ordinary Copy, LZMA, and LZMA2 archives before SharpCompress loads the
// directory or allocates any decoding dictionaries.
internal static class SevenZipBounds
{
    private const int SignatureSize = 32;
    private const int MaxDictionary = 128 * 1024 * 1024;
    private const long MaxDecodedBytes = 2L * 1024 * 1024 * 1024;

    public static bool CanOpen(Stream stream)
    {
        stream.Position = 0;
        Span<byte> signature = stackalloc byte[SignatureSize];
        stream.ReadExactly(signature);
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(signature[12..]);
        var size = BinaryPrimitives.ReadUInt64LittleEndian(signature[20..]);
        var payload = (ulong)(stream.Length - SignatureSize);
        if (size is 0 or > ArchivePages.MaxCentralDirectory || offset > payload || size > payload - offset) return false;

        var header = new byte[(int)size];
        stream.Position = SignatureSize + (long)offset;
        stream.ReadExactly(header);
        var reader = new Header(header);
        var kind = reader.Next();
        if (kind == 0x17) // Encoded header
        {
            var packed = ReadStreams(ref reader, (long)offset, ArchivePages.MaxCentralDirectory);
            if (packed.Folders.Length != 1 || packed.PackedBytes > ArchivePages.MaxCentralDirectory) return false;
            var folder = packed.Folders[0];
            var compressed = new byte[(int)packed.PackedBytes];
            stream.Position = SignatureSize + packed.Offset;
            stream.ReadExactly(compressed);
            if (folder.Properties.Length == 0)
            {
                if (folder.Length != compressed.Length) return false;
                header = compressed;
            }
            else
            {
                using var source = new MemoryStream(compressed, writable: false);
                using var decoder = new LzmaStream(folder.Properties, source, compressed.Length, folder.Length);
                header = new byte[(int)folder.Length];
                decoder.ReadExactly(header);
            }
            reader = new Header(header);
            kind = reader.Next();
        }

        if (kind != 0x01) return false;
        var section = reader.Next();
        if (section == 0x02) // Archive properties
        {
            while (reader.Next() != 0) reader.Skip(reader.Number(ArchivePages.MaxCentralDirectory));
            section = reader.Next();
        }
        if (section == 0x04) // Main streams
        {
            ReadStreams(ref reader, (long)offset, MaxDecodedBytes);
            section = reader.Next();
        }
        if (section != 0x05) return false; // Files
        reader.Number(ArchivePages.MaxEntryCount);
        while (reader.Next() != 0) reader.Skip(reader.Number(ArchivePages.MaxCentralDirectory));
        return reader.Next() == 0;
    }

    private sealed class Folder(byte[] properties)
    {
        public byte[] Properties { get; } = properties;
        public long Length { get; set; }
        public int SubStreams { get; set; } = 1;
    }

    private static (long Offset, long PackedBytes, Folder[] Folders) ReadStreams(ref Header reader, long payloadLength, long decodedLimit)
    {
        reader.Expect(0x06); // Pack info
        var offset = reader.Number(payloadLength);
        var count = (int)reader.Number(ArchivePages.MaxEntryCount);
        reader.Expect(0x09);
        long packedBytes = 0;
        for (var index = 0; index < count; index++)
            packedBytes += reader.Number(payloadLength - offset - packedBytes);
        if (reader.Peek == 0x0A) ReadDigests(ref reader, count);
        reader.Expect(0);

        reader.Expect(0x07); // Unpack info
        reader.Expect(0x0B);
        reader.Expect(count);
        reader.Expect(0); // Internal folders
        var folders = new Folder[count];
        for (var index = 0; index < count; index++) folders[index] = ReadFolder(ref reader);
        reader.Expect(0x0C);
        long decoded = 0;
        foreach (var folder in folders)
        {
            folder.Length = reader.Number(decodedLimit - decoded);
            decoded += folder.Length;
        }
        var hasCrc = reader.Peek == 0x0A ? ReadDigests(ref reader, count) : new bool[count];
        reader.Expect(0);

        if (reader.Peek == 0x08) ReadSubStreams(ref reader, folders, hasCrc);
        reader.Expect(0);
        return (offset, packedBytes, folders);
    }

    private static Folder ReadFolder(ref Header reader)
    {
        reader.Expect(1); // One coder per folder, with one input and one output.
        var flags = reader.Byte();
        var id = reader.Take(flags & 15);
        if ((flags & 0xD0) != 0) throw new InvalidDataException("Unsupported 7z coder.");
        var properties = (flags & 0x20) == 0 ? [] : reader.Take((int)reader.Number(5)).ToArray();
        if (id.SequenceEqual(new byte[] { 0 }) && properties.Length == 0 ||
            id.SequenceEqual(new byte[] { 0x21 }) && properties.Length == 1 && properties[0] <= 30 ||
            id.SequenceEqual(new byte[] { 3, 1, 1 }) && properties.Length == 5 && properties[0] < 225 &&
                BinaryPrimitives.ReadUInt32LittleEndian(properties.AsSpan(1)) <= MaxDictionary)
            return new Folder(properties);

        throw new InvalidDataException("Unsupported 7z compression or dictionary.");
    }

    private static void ReadSubStreams(ref Header reader, Folder[] folders, bool[] hasCrc)
    {
        reader.Expect(0x08);
        if (reader.Peek == 0x0D)
        {
            reader.Expect(0x0D);
            var total = 0;
            foreach (var folder in folders)
            {
                folder.SubStreams = (int)reader.Number(ArchivePages.MaxEntryCount - total);
                total += folder.SubStreams;
            }
        }
        if (reader.Peek == 0x09)
        {
            reader.Expect(0x09);
            foreach (var folder in folders)
            {
                var remaining = folder.Length;
                for (var index = 1; index < folder.SubStreams; index++) remaining -= reader.Number(remaining);
            }
        }
        else if (folders.Any(folder => folder.SubStreams > 1))
            throw new InvalidDataException("7z substream sizes are missing.");

        if (reader.Peek == 0x0A)
        {
            var count = folders.Select((folder, index) => folder.SubStreams == 1 && hasCrc[index] ? 0 : folder.SubStreams).Sum();
            ReadDigests(ref reader, count);
        }
        reader.Expect(0);
    }

    private static bool[] ReadDigests(ref Header reader, int count)
    {
        reader.Expect(0x0A);
        var all = reader.Byte() != 0;
        var mask = all ? ReadOnlySpan<byte>.Empty : reader.Take((count + 7) / 8);
        var present = new bool[count];
        for (var index = 0; index < count; index++)
        {
            present[index] = all || (mask[index / 8] & (128 >> (index % 8))) != 0;
            if (present[index]) reader.Skip(4);
        }
        return present;
    }

    private ref struct Header(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> remaining = bytes;
        public byte Peek => remaining.IsEmpty ? throw new InvalidDataException("Truncated 7z header.") : remaining[0];

        public byte Byte() => Take(1)[0];
        public long Next() => Number(byte.MaxValue);
        public void Expect(long value)
        {
            if (Number(value) != value) throw new InvalidDataException("Unsupported 7z header.");
        }

        public ReadOnlySpan<byte> Take(int count)
        {
            if (count > remaining.Length) throw new InvalidDataException("Truncated 7z header.");
            var result = remaining[..count];
            remaining = remaining[count..];
            return result;
        }

        public void Skip(long count) => Take((int)count);

        public long Number(long maximum)
        {
            var first = Byte();
            uint marker = 128;
            ulong value = 0;
            for (var index = 0; index < 8; index++)
            {
                if ((first & marker) == 0)
                {
                    value |= (ulong)(first & (marker - 1)) << (8 * index);
                    break;
                }
                value |= (ulong)Byte() << (8 * index);
                marker >>= 1;
            }
            return value <= (ulong)maximum ? (long)value : throw new InvalidDataException("7z header exceeds reader limits.");
        }
    }
}
