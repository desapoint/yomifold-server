using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MangaOrganizer.Server;

internal sealed record YomiSpan(string Content, string Canonical, string Manifest, int First, int Count, string? Sequence = null)
{
    public string LegacyId => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        FormattableString.Invariant($"yomi-chapter:{Content}:{Canonical}:{BookReader.PageRevision}:{First}:{First + Count - 1}"))).AsSpan(0, 16));
}

internal sealed record YomiVirtualChapter(string Id, string Work, string Series, YomiSpan Span,
    int PagePolicy, int Revision, bool LegacyUnversioned, bool Active)
{
    public bool Accepts(string? revision) => revision == Revision.ToString(CultureInfo.InvariantCulture) ||
        string.IsNullOrEmpty(revision) && LegacyUnversioned;
}

internal sealed record YomiCatalogRow(string ContentId, string Title, string? Volume, string? Chapter, string? FirstChapter,
    YomiSpan? Span = null, bool Listed = true, string? LayoutEntryId = null, string? ArchiveName = null);
internal sealed record YomiCatalogSnapshot(long Generation, MihonReleaseEntry[]? Chapters, long? MappingRevision);
internal sealed record YomiRegistryAudit(string Id, string ContentId, string State);
