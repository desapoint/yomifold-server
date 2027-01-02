using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace MangaOrganizer.Server;

// An isolated discovery response describes a source. Only a trusted host plan can grant operations.
internal sealed record CatalogueProjection(string Schema, NativeExtensionSource Source, bool Latest, BrowseFilter[] Filters)
{
    // Intersect discovered method support with the operations reviewed by the host.
    // A projection cannot grant execution, arbitrary filter values or library writes.
    internal InstalledBrowsePlan Bind(DiscoverySource key, DiscoveryCapabilities allowed, int pages, string notice,
        Func<InstalledSourceWorker, DiscoverySource, DiscoveryQuery, CancellationToken, Task<DiscoveryPage>> run)
    {
        if (key.SourceId != Source.Id || pages is < 1 or > 2 || string.IsNullOrWhiteSpace(notice))
            throw new InvalidDataException();
        var modes = new DiscoveryCapabilities(allowed.Popular, allowed.Latest && Latest, allowed.Search,
            allowed.Search && allowed.Filters && Filters.Length > 0);
        var option = new BrowseOption(key, Source.Name, Source.Language, modes, Isolated: true, Preview: true,
            ExecutionNotice: notice) { ProjectedFilters = modes.Filters ? Filters : [] };
        return new(option, pages, run);
    }

    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static string Decode(string encoded)
    {
        var text = Utf8.GetString(Convert.FromBase64String(encoded));
        if (text.Length is < 1 or > 256 || text.Trim() != text || text.Any(char.IsControl) || text == "*")
            throw new InvalidDataException();
        return text;
    }

    private static BrowseFilter Filter(string encoded, int index)
    {
        var parts = encoded.Split(':');
        if (parts.Length is < 4 or > 19 || parts[0] is not ("check" or "tri" or "select"))
            throw new InvalidDataException();
        var choices = parts.Skip(3).Select(Decode).ToArray();
        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var initial) ||
            initial < 0 || initial >= choices.Length || choices.Distinct().Count() != choices.Length ||
            parts[0] == "check" && choices is not ["No", "Yes"] ||
            parts[0] == "tri" && choices is not ["Ignore", "Include", "Exclude"])
            throw new InvalidDataException();
        return new("filter" + index, Decode(parts[1]), "Default (" + choices[initial] + ")", choices, parts[0]);
    }

    internal static CatalogueProjection[] Parse(string schema)
    {
        if (schema.Length is < 1 or > 3072) throw new InvalidDataException();
        var lines = schema.TrimEnd('\n').Split('\n');
        if (lines.Length is < 1 or > 8) throw new InvalidDataException();
        HashSet<string> ids = [];
        return lines.Select(line =>
        {
            var fields = line.Split(' ');
            if (fields.Length is < 5 or > 13 || fields[0] != "S" || fields[4] is not ("0" or "1") ||
                !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                id <= 0 || id.ToString(CultureInfo.InvariantCulture) != fields[1] || !ids.Add(fields[1]))
                throw new InvalidDataException();
            var filters = fields.Skip(5).Select(Filter).ToArray();
            var language = Decode(fields[3]);
            if (filters.Select(f => f.Label).Distinct().Count() != filters.Length ||
                language.Length > 16 || language.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                throw new InvalidDataException();
            return new CatalogueProjection(schema.TrimEnd('\n'), new(fields[1], Decode(fields[2]), language),
                fields[4] == "1", filters);
        }).ToArray();
    }

    internal void Write(Stream frame, DiscoveryQuery query, bool broker = false, bool batch = false)
    {
        if (query.Page is < 1 or > 2 || query.Mode == DiscoveryMode.Latest && !Latest)
            throw new InvalidDataException();
        frame.WriteByte(query.Mode switch { DiscoveryMode.Popular => batch ? (byte)5 : broker ? (byte)4 : (byte)1, DiscoveryMode.Latest => 2,
            DiscoveryMode.Search => 3, _ => throw new InvalidDataException() });
        Span<byte> id = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(id, long.Parse(Source.Id, CultureInfo.InvariantCulture));
        frame.Write(id);
        frame.WriteByte((byte)query.Page);
        if (query.Mode != DiscoveryMode.Search)
        {
            if (query.Text.Length != 0 || query.Filters?.Count > 0) throw new InvalidDataException();
            return;
        }
        if (query.Text.Length is < 1 or > 256 || query.Text.Any(char.IsControl) ||
            query.Filters?.Keys.Any(k => Filters.All(f => f.Key != k)) == true) throw new InvalidDataException();
        var bytes = Utf8.GetBytes(query.Text);
        frame.WriteByte((byte)(bytes.Length >> 8));
        frame.WriteByte((byte)bytes.Length);
        frame.Write(bytes);
        foreach (var filter in Filters)
        {
            var value = query.Filters?.GetValueOrDefault(filter.Key);
            int choice = value == null ? 255 : Array.IndexOf(filter.Values, value);
            if (choice < 0) throw new InvalidDataException();
            frame.WriteByte((byte)choice);
        }
    }

    internal DiscoveryPage Read(string response, int page)
    {
        var prefix = Schema + "\nP ";
        if (response.Length > 8000 || !response.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException();
        var fields = response[prefix.Length..].Split(' ');
        if (fields.Length > 21 || fields[0] is not ("0" or "1") ||
            fields[0] == "1" && (fields.Length == 1 || page >= 2)) throw new InvalidDataException();
        HashSet<string> ids = [];
        var items = fields.Skip(1).Select(row =>
        {
            if (row.Split(':') is not [var key, var title]) throw new InvalidDataException();
            var id = Decode(key);
            if (!ids.Add(id)) throw new InvalidDataException();
            return new DiscoveryItem(id, Decode(title));
        }).ToArray();
        return new(items, fields[0] == "1");
    }
}
