namespace MangaOrganizer.Server;

internal sealed record NativeReleaseEntry(string Title, string? Chapter, string Path);
internal sealed record NativeReleaseSegment(ReleaseSequenceKey Key, int First, int Count, long PageRevision);

internal sealed partial class BookReader
{
    public IReadOnlyList<NativeReleaseEntry> ReadNativeReleaseCatalog(Guid root, string series, string release, CancellationToken cancellationToken)
    {
        if (ReadReaderLayoutPlan(root, series, release) is not { } plan) return [];
        var assets = store.ReadReleaseAssets(root, series, plan.Pages.Select(page => page.Physical.ContentId));
        var manifests = assets.Where(group => group.Any(source => SourcePresent(source, group.Key, cancellationToken)))
            .ToDictionary(group => group.Key, group => IndexedManifest(group.Key), StringComparer.Ordinal);
        var results = new List<NativeReleaseEntry>();
        // Native clients receive the existing newest-first wire order while preserving the saved reading sequence.
        for (var index = plan.Segments.Length - 1; index >= 0; index--)
        {
            var segment = plan.Segments[index];
            var valid = true;
            foreach (var page in plan.Pages.AsSpan(segment.First, segment.Count))
            {
                var physical = page.Physical;
                if (manifests.GetValueOrDefault(physical.ContentId) is { } manifest &&
                    manifest.Fingerprint == physical.Manifest && physical.Index < manifest.Pages.Count) continue;
                valid = false;
                break;
            }
            if (valid) results.Add(new(segment.Label, (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                $"layouts/{root:D}/{series}/{release}/{segment.Id}"));
        }
        return results;
    }

    public NativeReleaseSegment? ReadNativeReleaseSegment(Guid root, string series, string release, string node)
    {
        if (ReadReaderLayoutPlan(root, series, release) is not { } plan || plan.Edition.Revision > (long.MaxValue - PageRevision) / 1000 ||
            plan.Segments.FirstOrDefault(segment => segment.Id == node) is not { } segment) return null;
        var key = new ReleaseSequenceKey(root, series, release, plan.Edition.Revision, null, false);
        return new(key, segment.First, segment.Count, plan.Edition.Revision * 1000 + PageRevision);
    }
}
