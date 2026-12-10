using System.Globalization;
using System.Xml.Linq;

namespace MangaOrganizer.Server;

internal static class ArchiveComicInfoEvidence
{
    internal const int MaxFieldLength = 512;
    private const int MaxPageText = 16 * 1024;

    internal static XElement? ReadXml(ComicArchive archive, out string path, ref ArchiveStructureIssue issues)
    {
        var sources = archive.Entries.Where(entry => entry.Name.Equals("ComicInfo.xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.FullName.Contains('/')).Take(2).ToArray();
        path = sources.FirstOrDefault()?.FullName ?? "";
        if (sources.Length == 0) return null;
        if (sources.Length > 1) issues |= ArchiveStructureIssue.AmbiguousComicInfo;
        var root = ComicInfoXml.Read(sources[0]);
        if (root is null || !ArchiveStructureExtractor.SafePath(path)) issues |= ArchiveStructureIssue.InvalidComicInfo;
        // Use the same XML as the existing reader for cover order even if the
        // declarations themselves are ambiguous and cannot be retained.
        return root;
    }

    internal static ArchiveComicInfo? Describe(string path, XElement root, IReadOnlyList<ComicEntry> entries,
        IReadOnlyDictionary<string, int> pageIndices, CancellationToken cancellationToken, ref ArchiveStructureIssue issues)
    {
        if (!ArchiveStructureExtractor.SafePath(path)) return null;
        var ns = root.Name.Namespace;
        var invalid = false;
        string? Field(string name)
        {
            var fields = root.Elements(ns + name).Take(2).ToArray();
            if (fields.Length == 0) return null;
            if (fields.Length == 1 && !fields[0].HasElements && SafeField(fields[0].Value))
                return fields[0].Value.Trim() is { Length: > 0 } value ? value : null;
            invalid = true;
            return null;
        }

        var pages = new SortedDictionary<int, ArchiveComicInfoPage>();
        var seen = new HashSet<int>();
        var text = 0;
        foreach (var page in root.Elements(ns + "Pages").Elements(ns + "Page"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!int.TryParse((string?)page.Attribute("Image"), NumberStyles.None, CultureInfo.InvariantCulture, out var image) ||
                image < 0 || image >= entries.Count || !pageIndices.TryGetValue(entries[image].FullName, out var readerPage))
            {
                invalid = true;
                continue;
            }
            if (!seen.Add(image))
            {
                invalid = true;
                pages.Remove(image);
                continue;
            }
            var type = (string?)page.Attribute("Type");
            var bookmark = (string?)page.Attribute("Bookmark");
            if (!SafeField(type) || !SafeField(bookmark))
            {
                invalid = true;
                continue;
            }
            if (string.IsNullOrWhiteSpace(type) && string.IsNullOrWhiteSpace(bookmark)) continue;
            text += (type?.Length ?? 0) + (bookmark?.Length ?? 0);
            if (pages.Count == ArchiveStructureExtractor.MaxObservations || text > MaxPageText)
            {
                issues |= ArchiveStructureIssue.InspectionLimit;
                // Keep checking later duplicate indices. They can invalidate an earlier retained row.
                continue;
            }
            pages.Add(image, new(image, readerPage, type, bookmark));
        }

        var details = new ArchiveComicInfo(path, Field("Series"), Field("Title"), Field("Volume"), Field("Number"),
            Field("Count"), Field("PageCount"), pages.Values.ToArray());
        if (invalid || root.Elements(ns + "Pages").Skip(1).Any()) issues |= ArchiveStructureIssue.InvalidComicInfo;
        return details;
    }

    internal static bool SafeField(string? value) => value is null || value.Length <= MaxFieldLength &&
        value.All(character => !char.IsControl(character) || character is '\r' or '\n' or '\t');
}
