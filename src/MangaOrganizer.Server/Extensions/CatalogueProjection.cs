using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace MangaOrganizer.Server;

// An isolated discovery response describes a source. Only a trusted host plan can grant operations.
internal sealed record CatalogueProjection(string Schema, NativeExtensionSource Source, bool Latest, BrowseFilter[] Filters, int[] Defaults)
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

    private static (BrowseFilter Control, int Initial) Filter(string encoded, int index)
    {
        var parts = encoded.Split(':');
        if (parts.Length == 2 && parts[0] is "b0" or "b1" or "t0" or "t1" or "t2")
        {
            bool check = parts[0][0] == 'b';
            int state = parts[0][1] - '0';
            string[] values = check ? ["No", "Yes"] : ["Ignore", "Include", "Exclude"];
            return (new("filter" + index, Decode(parts[1]), "Default (" + values[state] + ")",
                values, check ? "check" : "tri"), state);
        }
        if (parts.Length is < 4 or > 19 || parts[0] is not ("check" or "tri" or "select"))
            throw new InvalidDataException();
        var choices = parts.Skip(3).Select(Decode).ToArray();
        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var initial) ||
            initial < 0 || initial >= choices.Length || choices.Distinct().Count() != choices.Length ||
            parts[0] == "check" && choices is not ["No", "Yes"] ||
            parts[0] == "tri" && choices is not ["Ignore", "Include", "Exclude"])
            throw new InvalidDataException();
        return (new("filter" + index, Decode(parts[1]), "Default (" + choices[initial] + ")", choices, parts[0]), initial);
    }

    internal static CatalogueProjection[] Parse(string schema)
    {
        if (schema.Length is < 1 or > 3072) throw new InvalidDataException();
        var lines = schema.TrimEnd('\n').Split('\n');
        if (lines.Length is < 1 or > 8) throw new InvalidDataException();
        HashSet<string> ids = [];
        string[]? previous = null;
        return lines.Select(line =>
        {
            var fields = line.Split(' ');
            if (fields.Length is < 5 or > 133 || fields[0] != "S" || fields[4] is not ("0" or "1") ||
                !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                id <= 0 || id.ToString(CultureInfo.InvariantCulture) != fields[1] || !ids.Add(fields[1]))
                throw new InvalidDataException();
            var definition = fields[5..];
            if (definition is ["="])
            {
                if (previous is not { Length: > 8 }) throw new InvalidDataException();
                definition = previous;
            }
            previous = definition;
            var controls = definition.Select(Filter).ToArray();
            var filters = controls.Select(c => c.Control).ToArray();
            var language = Decode(fields[3]);
            if (filters.Select(f => f.Label).Distinct().Count() != filters.Length ||
                language.Length > 16 || language.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                throw new InvalidDataException();
            return new CatalogueProjection(schema.TrimEnd('\n'), new(fields[1], Decode(fields[2]), language),
                fields[4] == "1", filters, controls.Select(c => c.Initial).ToArray());
        }).ToArray();
    }

    internal int Choice(DiscoveryQuery query, int index)
    {
        var filter = Filters[index];
        var value = query.Filters?.GetValueOrDefault(filter.Key);
        int choice = value == null ? Defaults[index] : Array.IndexOf(filter.Values, value);
        return choice >= 0 ? choice : throw new InvalidDataException();
    }

    internal Uri? Write(Stream frame, DiscoveryQuery query, CatalogueRoute? route, bool batch)
    {
        if (query.Page is < 1 or > 2 || query.Mode == DiscoveryMode.Latest && !Latest ||
            batch && (route != null || query.Mode != DiscoveryMode.Popular || query.Page != 1))
            throw new InvalidDataException();
        if (query.Mode == DiscoveryMode.Search)
        {
            if (query.Text.Length is < 1 or > 256 || query.Text.Any(char.IsControl) ||
                query.Filters?.Keys.Any(k => Filters.All(f => f.Key != k)) == true) throw new InvalidDataException();
        }
        else if (query.Text.Length != 0 || query.Filters?.Count > 0) throw new InvalidDataException();
        var target = route?.ForRequest(this, query);
        frame.WriteByte((byte)(query.Mode switch
        {
            DiscoveryMode.Popular => batch ? 5 : target != null ? 4 : 1,
            DiscoveryMode.Latest => target != null ? 6 : 2,
            DiscoveryMode.Search => target != null ? 7 : 3,
            _ => throw new InvalidDataException()
        }));
        Span<byte> id = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(id, long.Parse(Source.Id, CultureInfo.InvariantCulture));
        frame.Write(id);
        frame.WriteByte((byte)query.Page);
        void Field(string text)
        {
            var bytes = Utf8.GetBytes(text);
            frame.WriteByte((byte)(bytes.Length >> 8));
            frame.WriteByte((byte)bytes.Length);
            frame.Write(bytes);
        }
        if (target != null) Field(target.AbsoluteUri);
        if (query.Mode == DiscoveryMode.Search)
        {
            Field(query.Text);
            for (int i = 0; i < Filters.Length; i++)
                frame.WriteByte(query.Filters?.GetValueOrDefault(Filters[i].Key) == null ? (byte)255 : (byte)Choice(query, i));
        }
        return target;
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
