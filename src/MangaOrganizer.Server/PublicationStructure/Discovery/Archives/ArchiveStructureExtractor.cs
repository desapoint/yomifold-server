using System.Xml.Linq;

namespace MangaOrganizer.Server;

internal static class ArchiveStructureExtractor
{
    // Persist together with BookReader.PageRevision.
    internal const int Revision = 1;
    internal const int MaxObservations = 512;
    internal const int MaxPathLength = 4096;
    private const int MaxFolderDepth = 24;
    private const int MaxFolderText = 32 * 1024;
    private const int MaxPageLabelText = 16 * 1024;
    private const long MaxSequentialBytes = 512L * 1024 * 1024;

    public static ArchiveExtractionEvidence Read(Stream source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var archive = ArchivePages.Open(source, inspectStructure: true);
        return Read(archive, cancellationToken);
    }

    // Loose images use the ComicArchive returned by LooseImagePages.Open so the
    // ordinary loose-release validation and page ordering still apply.
    public static ArchiveExtractionEvidence Read(ComicArchive? archive, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (archive is null) return new(ArchiveExtractionState.Unreadable, null, []);
        if (archive.PreservePageOrder) return new(ArchiveExtractionState.Unsupported, null, []);
        if (archive.Entries.Count > ArchivePages.MaxEntryCount)
            return new(ArchiveExtractionState.Partial, null, []) { Structure = new(ArchiveStructureIssue.InspectionLimit, [], [], null) };

        var issues = archive.HasRejectedPages ? ArchiveStructureIssue.RejectedPagePath : ArchiveStructureIssue.None;
        var entries = ArchivePages.Entries(archive).ToArray();
        var rawPages = archive.Entries.Where(entry => RasterImage.IsPageName(entry.FullName)).ToArray();
        if (rawPages.Length != entries.Length) issues |= ArchiveStructureIssue.DuplicatePageName;

        // Random entry opens can replay the entire preceding solid block, including
        // non-image members. Allow small solid archives without unbounded replays.
        var inspect = archive.SequentialDecodedBytes is not { } decoded || decoded <= MaxSequentialBytes / (entries.Length + 1);
        IReadOnlyList<ArchivePage> pages = [];
        var metadataPath = "";
        XElement? comicInfo = null;
        int? designatedCover = null;
        if (inspect)
        {
            comicInfo = ArchiveComicInfoEvidence.ReadXml(archive, out metadataPath, ref issues);
            designatedCover = CoverArt.ComicInfoCover(comicInfo);
            pages = BookReader.BuildManifest(entries, CoverArt.ArchiveCoverCandidates(entries, comicInfo), cancellationToken) ?? [];
            if (pages.Count != entries.Length || entries.Length == 0) issues |= ArchiveStructureIssue.UnreadablePage;
        }
        else issues |= ArchiveStructureIssue.InspectionLimit;

        var pageIndices = pages.Select((page, index) => (page.Name, index))
            .ToDictionary(item => item.Name, item => item.index, StringComparer.Ordinal);
        var frontCover = pages.Count > 0 &&
            (CoverArt.IsNamedCover(Path.GetFileName(pages[0].Name)) ||
                designatedCover is >= 0 && designatedCover < entries.Length && entries[designatedCover.Value].FullName == pages[0].Name);
        var folders = ObserveFolders(rawPages, pageIndices, frontCover ? pages[0].Name : null, cancellationToken, ref issues);
        var assigned = new bool[pages.Count];
        var chapters = new HashSet<(string? Volume, string Chapter)>();
        var observations = FolderSpans(folders, assigned, chapters, ref issues);
        var labels = ObservePageLabels(pages, folders, frontCover, assigned, chapters, cancellationToken, ref issues);
        var metadata = comicInfo is null || issues.HasFlag(ArchiveStructureIssue.AmbiguousComicInfo) ? null :
            ArchiveComicInfoEvidence.Describe(metadataPath, comicInfo, entries, pageIndices, cancellationToken, ref issues);
        var state = issues == ArchiveStructureIssue.None ? ArchiveExtractionState.Complete : ArchiveExtractionState.Partial;
        if (pages.Count == 0 && observations.Length == 0 && metadata is null &&
            issues == ArchiveStructureIssue.UnreadablePage)
            return new(ArchiveExtractionState.Unreadable, null, []);
        return new(state, pages.Count == 0 ? null : pages.Count, observations)
        {
            Structure = new(issues, UnassignedSpans(assigned), labels, metadata),
            PageManifest = pages.Count == 0 ? null : ReaderManifest.Create(pages),
        };
    }

    // Only a caller with independently corroborated chapter identity may add a
    // bare label. Return contextual numbering separately from intrinsic evidence.
    internal static ParsedReleaseName? CorroborateBareFolder(ArchiveFolderObservation folder, NumericPublicationLabel chapter) =>
        folder.FirstPage is { } first && folder.LastPage > first &&
            folder.Numbering.Claims.Length == 0 && NumericPublicationLabel.Parse(folder.Numbering.OriginalStem) == chapter
            ? ReleaseNameParser.ParseArchiveFolder(folder.Numbering.OriginalStem, corroboratedBareChapter: true) : null;

    internal static bool SafePath(string path) => path.Length is > 0 and <= MaxPathLength &&
        !path.Any(char.IsControl) && !path.Contains('\\') && !path.Contains(':') &&
        path.Split('/').All(part => part.Length > 0 && !part.StartsWith('.') &&
            !part.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, Folder> ObserveFolders(IReadOnlyList<ComicEntry> rawPages, Dictionary<string, int> pageIndices,
        string? frontCover, CancellationToken cancellationToken, ref ArchiveStructureIssue issues)
    {
        var folders = new Dictionary<string, Folder>(StringComparer.Ordinal);
        var text = 0;
        var tokens = 0;
        foreach (var page in rawPages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = page.FullName;
            if (name == frontCover) continue;
            if (!SafePath(name))
            {
                issues |= name.Length > MaxPathLength ? ArchiveStructureIssue.InspectionLimit : ArchiveStructureIssue.RejectedPagePath;
                continue;
            }

            var componentStart = 0;
            var depth = 0;
            Folder? parent = null;
            for (var slash = name.IndexOf('/'); slash >= 0; slash = name.IndexOf('/', componentStart))
            {
                if (++depth > MaxFolderDepth)
                {
                    issues |= ArchiveStructureIssue.InspectionLimit;
                    break;
                }
                var path = name[..slash];
                if (!folders.TryGetValue(path, out var folder))
                {
                    if (folders.Count == MaxObservations || text + path.Length > MaxFolderText)
                    {
                        issues |= ArchiveStructureIssue.InspectionLimit;
                        break;
                    }
                    var parsed = ReleaseNameParser.ParseArchiveFolder(name[componentStart..slash]);
                    tokens += parsed.Claims.Length + parsed.Diagnostics.Length + parsed.ReleaseAnnotations.Length;
                    if (tokens > MaxObservations)
                    {
                        issues |= ArchiveStructureIssue.InspectionLimit;
                        break;
                    }
                    text += path.Length;
                    folders.Add(path, folder = new Folder(path, parsed, parent));
                }
                if (pageIndices.TryGetValue(name, out var index)) folder.Add(index, name.IndexOf('/', slash + 1) < 0);
                else folder.HasMissingPages = true;
                parent = folder;
                componentStart = slash + 1;
            }
        }
        return folders;
    }

    private static ArchiveFolderObservation[] FolderSpans(Dictionary<string, Folder> folders, bool[] assigned,
        HashSet<(string?, string)> chapters, ref ArchiveStructureIssue issues)
    {
        var result = new List<ArchiveFolderObservation>();
        var previousEnd = -1;
        foreach (var folder in folders.Values.OrderBy(item => item.First).ThenBy(item => item.Path, StringComparer.Ordinal))
        {
            var parsed = folder.Numbering;
            var chapter = folder.RepeatsAncestorChapter ? null : SingleChapter(parsed);
            var bare = NumericPublicationLabel.Parse(parsed.OriginalStem) is not null;
            if (!bare && parsed.Claims.Length == 0 && parsed.Diagnostics.Length == 0 && parsed.SeasonAliases.Length == 0 &&
                parsed.EditionContexts.Length == 0) continue;
            if (folder.ConflictingVolume) issues |= ArchiveStructureIssue.ConflictingVolume;
            int? first = null;
            int? last = null;
            if ((bare && folder.Chapter is null && !folder.ConflictingVolume && folder.DirectCount == folder.Count || chapter is not null) &&
                folder.Count > 0 && !folder.HasMissingPages)
            {
                if (folder.Last - folder.First + 1 == folder.Count)
                {
                    first = folder.First;
                    last = folder.Last;
                    if (chapter is not null)
                    {
                        if (!chapters.Add((folder.Volume, chapter)) || folder.First <= previousEnd)
                            issues |= ArchiveStructureIssue.CompetingChapters;
                        previousEnd = Math.Max(previousEnd, folder.Last);
                        Array.Fill(assigned, true, folder.First, folder.Count);
                    }
                }
                else issues |= ArchiveStructureIssue.DiscontinuousFolder;
            }
            result.Add(new(folder.Path, parsed, first, last));
        }
        return result.ToArray();
    }

    private static ArchivePageLabelObservation[] ObservePageLabels(IReadOnlyList<ArchivePage> pages, Dictionary<string, Folder> folders,
        bool frontCover, bool[] assigned, HashSet<(string?, string)> chapters, CancellationToken cancellationToken,
        ref ArchiveStructureIssue issues)
    {
        var observations = new List<ArchivePageLabelObservation>();
        var text = 0;
        var parsedText = 0;
        var start = -1;
        (string Parent, string? Volume, string Chapter)? previous = null;
        ParsedReleaseName? first = null;
        var distinctStem = false;
        for (var index = frontCover ? 1 : 0; index <= pages.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = index == pages.Count ? "" : pages[index].Name;
            var slash = name.LastIndexOf('/');
            var parent = slash < 0 ? "" : name[..slash];
            var stem = Path.GetFileNameWithoutExtension(name[(slash + 1)..]);
            ParsedReleaseName? parsed = null;
            if (SafePath(name) && ReleaseNameParser.MayContainMarkedChapter(stem))
            {
                parsedText += stem.Length;
                if (parsedText > MaxPageLabelText)
                {
                    issues |= ArchiveStructureIssue.InspectionLimit;
                    break;
                }
                parsed = ReleaseNameParser.ParseStem(stem);
            }
            var chapter = parsed is null ? null : SingleChapter(parsed);
            var volume = parsed?.Claims.FirstOrDefault(claim => claim.Kind == NumberingKind.Volume)?.Label?.Value;
            if (folders.TryGetValue(parent, out var folder))
            {
                var containing = folder.Chapter;
                if (volume is not null && folder.Volume is not null && volume != folder.Volume)
                    issues |= ArchiveStructureIssue.ConflictingVolume;
                if (chapter is not null && containing is not null && chapter != containing)
                    issues |= ArchiveStructureIssue.CompetingChapters;
                else if (chapter == containing) chapter = null;
                volume ??= folder.Volume;
            }
            (string, string?, string)? current = chapter is null ? null : (parent, volume, chapter);
            if (current == previous)
            {
                distinctStem |= current is not null && first!.OriginalStem != stem;
                continue;
            }

            if (previous is { } run && distinctStem)
            {
                var path = pages[start].Name;
                text += path.Length;
                if (observations.Count == MaxObservations || text > MaxPageLabelText)
                {
                    issues |= ArchiveStructureIssue.InspectionLimit;
                    break;
                }
                observations.Add(new(path, first!, new(start, index - 1)));
                if (!chapters.Add((run.Volume, run.Chapter))) issues |= ArchiveStructureIssue.CompetingChapters;
                Array.Fill(assigned, true, start, index - start);
            }
            start = index;
            first = parsed;
            previous = current;
            distinctStem = false;
        }
        return observations.ToArray();
    }

    internal static string? SingleChapter(ParsedReleaseName parsed)
    {
        if (parsed.Diagnostics.Length != 0 || parsed.Claims.Length is < 1 or > 2 ||
            parsed.Claims[^1] is not { Kind: NumberingKind.Chapter, Confidence: NumberingConfidence.Explicit, Interval: null } claim ||
            parsed.Claims.Length == 2 && parsed.Claims[0] is not { Kind: NumberingKind.Volume, Label: not null, Interval: null } ||
            claim.RawText.StartsWith("chapters", StringComparison.OrdinalIgnoreCase) ||
            claim.RawText.StartsWith("chapitres", StringComparison.OrdinalIgnoreCase)) return null;
        return claim.Label is not null ? claim.Label.Value + claim.Part?.CanonicalSuffix :
            claim.Extra is { } extra && (extra.Kind is not (NamedExtraKind.Extra or NamedExtraKind.Special) || extra.Title is not null)
                ? extra.CanonicalLabel : null;
    }

    private static ArchivePageSpan[] UnassignedSpans(bool[] assigned)
    {
        var spans = new List<ArchivePageSpan>();
        var start = -1;
        for (var index = 0; index <= assigned.Length; index++)
            if (index < assigned.Length && !assigned[index])
            {
                if (start < 0) start = index;
            }
            else if (start >= 0)
            {
                spans.Add(new(start, index - 1));
                start = -1;
            }
        return spans.ToArray();
    }

    private sealed class Folder
    {
        public Folder(string path, ParsedReleaseName numbering, Folder? parent)
        {
            Path = path;
            Numbering = numbering;
            var volumes = numbering.Claims.Where(claim => claim.Kind == NumberingKind.Volume && claim.Confidence == NumberingConfidence.Explicit)
                .Select(claim => claim.Label?.Value).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            Volume = volumes is [var label] ? label : parent?.Volume;
            ConflictingVolume = volumes.Length > 1 || parent?.ConflictingVolume == true ||
                parent?.Volume is { } outer && Volume != outer;
            var chapter = SingleChapter(numbering);
            Chapter = chapter ?? parent?.Chapter;
            RepeatsAncestorChapter = parent is not null && chapter is not null && chapter == parent.Chapter &&
                Volume == parent.Volume && !ConflictingVolume;
        }

        public string Path { get; }
        public ParsedReleaseName Numbering { get; }
        public string? Volume { get; }
        public string? Chapter { get; }
        public bool RepeatsAncestorChapter { get; }
        public bool ConflictingVolume { get; }
        public bool HasMissingPages { get; set; }
        public int First { get; private set; } = int.MaxValue;
        public int Last { get; private set; } = -1;
        public int Count { get; private set; }
        public int DirectCount { get; private set; }

        public void Add(int index, bool direct)
        {
            First = Math.Min(First, index);
            Last = Math.Max(Last, index);
            Count++;
            if (direct) DirectCount++;
        }
    }
}
