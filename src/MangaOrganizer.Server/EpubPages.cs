using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace MangaOrganizer.Server;

internal static class EpubPages
{
    private const int MaxMarkupBytes = 1024 * 1024;
    private const int MaxSpineMarkupBytes = 32 * MaxMarkupBytes;

    public static bool IsEpub(ZipArchive archive)
    {
        if (archive.GetEntry("META-INF/container.xml") is not null) return true;
        ReadOnlySpan<byte> expected = "application/epub+zip"u8;
        if (archive.GetEntry("mimetype") is not { } type || type.Length != expected.Length) return false;
        Span<byte> actual = stackalloc byte[expected.Length];
        using var content = type.Open();
        content.ReadExactly(actual);
        return actual.SequenceEqual(expected);
    }

    public static ComicArchive? Open(ZipArchive archive, ComicEntry[] entries)
    {
        var manifest = entries.GroupBy(entry => entry.FullName, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        if (manifest.ContainsKey("META-INF/encryption.xml")) return null;
        var container = ReadXml(manifest.GetValueOrDefault("META-INF/container.xml"));
        var packagePath = container?.Descendants().FirstOrDefault(item => item.Name.LocalName == "rootfile")?.Attribute("full-path")?.Value;
        if (packagePath is null || ReadXml(manifest.GetValueOrDefault(packagePath)) is not { Root: { } package }) return null;
        var children = package.Elements().ToArray();
        var isFixed = children.Where(item => item.Name.LocalName == "metadata").SelectMany(item => item.Elements())
            .Any(item => item.Name.LocalName == "meta" && ((string?)item.Attribute("property") == "rendition:layout" &&
                item.Value.Trim() == "pre-paginated" || (string?)item.Attribute("name") == "fixed-layout" &&
                (string?)item.Attribute("content") == "true"));
        var items = children.FirstOrDefault(item => item.Name.LocalName == "manifest")?.Elements()
            .Where(item => item.Attribute("id") is not null)
            .GroupBy(item => (string)item.Attribute("id")!, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var spine = children.FirstOrDefault(item => item.Name.LocalName == "spine");
        if (items is null || spine is null) return null;

        var pages = new List<ComicEntry>();
        var resolvedImages = new Dictionary<string, string?>(StringComparer.Ordinal);
        long markupBytes = 0;
        foreach (var reference in spine.Elements().Where(item => item.Name.LocalName == "itemref" && (string?)item.Attribute("linear") != "no"))
        {
            var id = (string?)reference.Attribute("idref");
            if (id is null || !items.TryGetValue(id, out var item) ||
                Resolve(packagePath, (string?)item.Attribute("href")) is not { } itemPath) return null;
            var path = itemPath;
            if (!RasterImage.IsPageName(path))
            {
                var fixedPage = isFixed || ((string?)reference.Attribute("properties"))?.Split(' ').Contains("rendition:layout-pre-paginated") == true;
                if (!fixedPage) return null;
                if (!resolvedImages.TryGetValue(itemPath, out path))
                {
                    var source = manifest.GetValueOrDefault(itemPath);
                    if (source is null || (markupBytes += source.Length) > MaxSpineMarkupBytes ||
                        ReadXml(source) is not { } markup) return null;
                    var images = markup.Descendants().Where(element => element.Name.LocalName is "img" or "image").Take(2).ToArray();
                    if (images.Length != 1 || markup.Descendants().Any(element => element.Name.LocalName is "script" or "iframe" or "object"))
                        return null;
                    var href = images[0].Attributes().FirstOrDefault(attribute => attribute.Name.LocalName is "src" or "href")?.Value;
                    resolvedImages[itemPath] = path = Resolve(itemPath, href);
                }
            }
            if (path is null || !RasterImage.IsPageName(path) || !manifest.TryGetValue(path, out var entry)) return null;
            // Give each spine position its own identity even when an image is used twice.
            pages.Add(entry with { FullName = $"{pages.Count + 1:D4}/{entry.Name}" });
            if (pages.Count > ArchivePages.MaxEntryCount) return null;
        }
        return pages.Count == 0 ? null : new ComicArchive(archive, pages, preservePageOrder: true);
    }

    private static XDocument? ReadXml(ComicEntry? entry)
    {
        if (entry is null || entry.Length is < 1 or > MaxMarkupBytes) return null;
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = MaxMarkupBytes,
        });
        return XDocument.Load(reader);
    }

    private static string? Resolve(string document, string? href)
    {
        if (string.IsNullOrWhiteSpace(href)) return null;
        var relative = Uri.UnescapeDataString(href.Split('#')[0]);
        if (relative.Length == 0 || relative.StartsWith('/') || relative.Contains(':') || relative.Contains('\\') ||
            relative.Contains('?') || relative.Contains('\0')) return null;
        var parts = document.Split('/').SkipLast(1).ToList();
        foreach (var part in relative.Split('/'))
        {
            if (part == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
            }
            else if (part.Length > 0 && part != ".") parts.Add(part);
        }
        return string.Join('/', parts);
    }
}
