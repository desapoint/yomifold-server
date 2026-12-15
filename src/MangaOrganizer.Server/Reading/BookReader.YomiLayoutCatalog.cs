namespace MangaOrganizer.Server;

internal sealed partial class BookReader
{
    private void ApplyDefaultYomiLayout(Guid root, string series, Dictionary<string, YomiCatalogRow> rows,
        IReadOnlySet<string> archives, List<YomiCatalogRow> slices, IEnumerable<SimpleChapterJoin> legacyJoins,
        IReadOnlyDictionary<string, HashSet<string>> volumeChapters, CancellationToken cancellationToken)
    {
        if (store.ReadSavedDefaultRelease(root, series) is not { } edition) return;
        var items = edition.Layout.Items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var placements = edition.Layout.Items.Where(item => item.Page is not null)
            .ToLookup(item => item.Page!.ContentId, StringComparer.Ordinal);
        var byChapter = edition.Layout.Items.Where(item => item.Page is not null && !item.Extra)
            .ToLookup(item => item.ParentId, StringComparer.Ordinal);
        var chapters = items.Values.Where(item => item.Kind == "chapter" && !item.Open && byChapter[item.Id].Any()).ToArray();
        var layoutArchives = placements.Where(group => rows.ContainsKey(group.Key) && (archives.Contains(group.Key) ||
            group.Where(page => !page.Extra && page.ParentId is { } id && items[id].Kind == "chapter")
                .Select(page => page.ParentId).Distinct().Skip(1).Any())).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        if (layoutArchives.Count == 0) return;

        var sources = store.ReadReleaseAssets(root, series, placements.Select(group => group.Key));
        var manifests = sources.Where(group => group.Any(source => SourcePresent(source, group.Key, cancellationToken)))
            .ToDictionary(group => group.Key, group => IndexedManifest(group.Key), StringComparer.Ordinal);
        var mapped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var content in layoutArchives)
        {
            if (manifests.GetValueOrDefault(content) is not { } manifest) continue;
            var pages = placements[content].ToArray();
            if (volumeChapters.TryGetValue(content, out var known))
                known.UnionWith(pages.Where(item => !item.Extra && item.Page!.Manifest == manifest.Fingerprint &&
                        item.Page.Index < manifest.Pages.Count && item.ParentId is not null)
                    .Select(item => items[item.ParentId!]).DistinctBy(item => item.Id)
                    .Where(item => item.Kind == "chapter" &&
                        (!item.Open || item.Id != LayoutId(edition.Id, "opening-chapter", content)))
                    .Select(item => item.Label!));
            if (pages.Length != manifest.Pages.Count || pages.Any(item => item.Page!.Manifest != manifest.Fingerprint ||
                item.Page.Index >= manifest.Pages.Count || !item.Extra &&
                (item.ParentId is not { } parent || items[parent] is not { Kind: "chapter", Open: false }))) continue;
            mapped.Add(content);
        }

        var chapterSources = chapters.ToDictionary(chapter => chapter.Id,
            chapter => byChapter[chapter.Id].Select(item => item.Page!.ContentId).Distinct(StringComparer.Ordinal).ToArray(),
            StringComparer.Ordinal);
        // A chapter spanning files cannot be listed alongside a fallback archive that repeats some of its pages.
        RestrictCompleteArchives(mapped, chapterSources.Values);
        var legacyArchives = rows.Keys.Where(content => !layoutArchives.Contains(content)).ToHashSet(StringComparer.Ordinal);
        RestrictCompleteArchives(legacyArchives,
            legacyJoins.Select(join => join.Runs.Select(run => run.Content).Distinct(StringComparer.Ordinal).ToArray()));
        foreach (var content in rows.Keys.Where(content => !legacyArchives.Contains(content)).ToArray())
            rows[content] = rows[content] with { Listed = !mapped.Contains(content) };
        // Keep registered legacy URLs available when their bounds are still verified.
        for (var index = 0; index < slices.Count; index++)
            if (!legacyArchives.Contains(slices[index].ContentId)) slices[index] = slices[index] with { Listed = false };

        foreach (var chapter in chapters)
        {
            var pages = byChapter[chapter.Id].ToArray();
            var first = pages[0].Page!;
            if (!chapterSources[chapter.Id].All(mapped.Contains)) continue;
            var volume = chapter.ParentId is { } parent ? items[parent].Label : rows[first.ContentId].Volume;
            var label = ChapterHeading(volume, chapter.Label!, chapter.Title);

            // Keep the existing advertised chapter URL when the new layout uses exactly the same pages.
            var legacy = slices.FindIndex(entry => entry.Span is { Sequence: null } span && span.Content == first.ContentId &&
                span.Manifest == first.Manifest && span.First == first.Index && span.Count == pages.Length &&
                pages.Select((item, index) => item.Page == (first with { Index = first.Index + index })).All(matches => matches) &&
                store.ReadCurrentPageVisibility(span.Content) is null);
            if (legacy >= 0)
            {
                slices[legacy] = slices[legacy] with { Title = label, Volume = volume, FirstChapter = chapter.Label, Listed = true };
                continue;
            }
            slices.Add(new(first.ContentId, label, volume, null, chapter.Label,
                LayoutEntryId: LibraryStore.MihonLayoutId(edition.Id, chapter.Id), ArchiveName: rows[first.ContentId].ArchiveName));
        }
    }

    private static void RestrictCompleteArchives(HashSet<string> complete, IEnumerable<string[]> chapterSources)
    {
        // Connected archives share one publication decision so the catalog never drops the other half of a chapter.
        var joins = chapterSources.Where(sources => sources.Length > 1).ToArray();
        bool changed;
        do
        {
            changed = false;
            foreach (var sources in joins)
            {
                if (sources.All(complete.Contains)) continue;
                foreach (var source in sources) changed |= complete.Remove(source);
            }
        } while (changed);
    }
}
