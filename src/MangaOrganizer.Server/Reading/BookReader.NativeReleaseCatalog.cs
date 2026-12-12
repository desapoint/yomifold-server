namespace MangaOrganizer.Server;

internal sealed record NativeReleaseEntry(string Title, string? Chapter, string Path, long PageRevision);
internal sealed record NativeReleaseSegment(ReleaseSequenceKey Key, int First, int Count, long PageRevision);
internal sealed record NativeReleaseSwitch(string Node, int? PageIndex, long PageRevision);

internal sealed partial class BookReader
{
    public IReadOnlyList<NativeReleaseEntry> ReadNativeReleaseCatalog(Guid root, string series, string release, CancellationToken cancellationToken)
    {
        if (ReadReaderLayoutPlan(root, series, release) is not { } plan || LayoutPageRevision(plan.Edition.Revision) is not { } revision) return [];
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
                $"layouts/{root:D}/{series}/{release}/{segment.Id}", revision));
        }
        return results;
    }

    public NativeReleaseSegment? ReadNativeReleaseSegment(Guid root, string series, string release, string node)
    {
        if (ReadReaderLayoutPlan(root, series, release) is not { } plan || LayoutPageRevision(plan.Edition.Revision) is not { } revision ||
            plan.Segments.FirstOrDefault(segment => segment.Id == node) is not { } segment) return null;
        var key = new ReleaseSequenceKey(root, series, release, plan.Edition.Revision, null, false);
        return new(key, segment.First, segment.Count, revision);
    }

    public NativeReleaseSwitch? ReadNativeReleaseSwitch(NativeReleaseSegment segment, string node, string target, int index,
        CancellationToken cancellationToken)
    {
        var key = segment.Key;
        if (index < 0 || index >= segment.Count || store.ReadReleasePosition(key, segment.First + index)?.Page is not { } position ||
            ReadReaderLayoutPlan(key.Root, key.Series, target) is not { } targetPlan ||
            LayoutPageRevision(targetPlan.Edition.Revision) is not { } revision)
            return null;
        var source = store.ReadReleaseAssets(key.Root, key.Series, [position.ContentId])[position.ContentId]
            .FirstOrDefault(candidate => SourcePresent(candidate, position.ContentId, cancellationToken));
        if (source is null || ReadMappedAnchor(key.Root, key.Series, position.ContentId, source.FileId) is not { } anchor ||
            FindReleaseMatch(anchor, position.ContentId, new(null, null, key.Release, node), position, target, cancellationToken) is not { } match ||
            match.Window.Route.Node is not { } targetNode || match.Window.Sequence?.Revision != targetPlan.Edition.Revision ||
            ReadReaderLayoutPlan(key.Root, key.Series, key.Release)?.Edition.Revision != key.Revision)
            return null;
        return new(targetNode, match.ExactIndex, revision);
    }

    private static long? LayoutPageRevision(long revision) => revision <= (long.MaxValue - PageRevision) / 1000
        ? revision * 1000 + PageRevision : null;
}
