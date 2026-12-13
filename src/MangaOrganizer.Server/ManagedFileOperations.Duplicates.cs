namespace MangaOrganizer.Server;

internal sealed record DuplicateFileView(Guid RootId, string FileId, string RelativePath, string FullPath, string Format,
    long Size, string Sha256, string? Volume, bool VolumeArchive, IReadOnlyList<SeriesChapter> Chapters, bool HasCover, string? SeriesCoverKey, string? QuarantineBlock, string SeriesKey);
internal sealed record DuplicateComparison(DuplicateFileView Candidate, string Kind, bool CanQuarantine, string Reason,
    IReadOnlyList<SeriesChapter> Shared, IReadOnlyList<SeriesChapter> SourceOnly, IReadOnlyList<SeriesChapter> CandidateOnly,
    bool CanQuarantineCandidate, string CandidateQuarantineReason);
internal sealed record DuplicateReview(DuplicateFileView Source, IReadOnlyList<DuplicateComparison> Comparisons, bool CanReviewQuarantine);
internal sealed record QuarantineRequest(Guid RootId, string? SourceFile, string? KeepFile, Guid? KeepRootId = null, int? TrashRetentionDays = null);
internal sealed record QuarantineBatchRequest(QuarantineRequest[]? Items);
internal sealed record QuarantineImpact(string RetainedPath, string? Volume, IReadOnlyList<SeriesChapter> Chapters,
    string? Language, string? Edition, DuplicatePageCoverage? Archive);
internal sealed record DuplicatePageCoverage(int PageCount, int UnmappedPages, ChapterSpan[] Ranges);
internal sealed record QuarantineBatchItem(int Index, FileOperationView? Plan, QuarantineImpact? Impact, string? Error);

internal sealed partial class ManagedFileOperations
{
    internal const string QuarantineDirectory = ".manga-organizer-quarantine";

    public DuplicateReview? ReviewDuplicates(Guid root, string file)
    {
        var source = store.ReadDuplicateFile(root, file);
        if (source is null) return null;
        var identity = Identity(source);
        var alignments = store.ReadChapterAlignments(source.ContentId)
            .Where(item => item.FirstPage == 0 && item.ChapterPages == item.ReleasePages).ToArray();
        var comparisons = store.ReadDuplicateCandidates(source).Select(candidate => Compare(source, candidate, identity,
            SameArchivePages(source, candidate, alignments)))
            .Where(item => item.Kind != "unrelated").ToArray();
        return new(FileView(source), comparisons, source.Format != LooseImagePages.Format && source.Managed && source.State == "complete");
    }

    public FileOperationView PreviewQuarantine(QuarantineRequest request)
    {
        var (operation, _) = BuildQuarantinePlan(request);
        store.RecordFileOperation(operation);
        return View(operation);
    }

    public IReadOnlyList<QuarantineBatchItem> PreviewQuarantineBatch(IReadOnlyList<QuarantineRequest> requests)
    {
        var removed = requests.Select(request => request.SourceFile).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string?>(StringComparer.OrdinalIgnoreCase);
        var result = new List<QuarantineBatchItem>(requests.Count);
        for (var index = 0; index < requests.Count; index++)
        {
            var request = requests[index];
            if (!seen.Add(request.SourceFile) || removed.Contains(request.KeepFile))
            {
                result.Add(new(index, null, null, "Choose a retained copy outside the selected files and select each source once."));
                continue;
            }
            try
            {
                var (operation, keep) = BuildQuarantinePlan(request);
                var tags = store.ReadStoredRelease(keep.RootId, keep.FileId)?.Tags;
                var impact = new QuarantineImpact(Path.Combine(keep.RootPath, keep.RelativePath), keep.VolumeHint, keep.Coverage,
                    tags?.Language, tags?.Edition, ReadDuplicatePageCoverage(keep));
                store.RecordFileOperation(operation);
                result.Add(new(index, View(operation), impact, null));
            }
            catch (Exception error) when (error is FileOperationException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                result.Add(new(index, null, null, error is FileOperationException ? error.Message : "The source or retained file could not be verified."));
            }
        }
        return result;
    }

    private (FileOperation Operation, DuplicateFile Keep) BuildQuarantinePlan(QuarantineRequest request)
    {
        var root = request.RootId;
        var (source, keep) = QuarantineFiles(root, request.SourceFile!.ToLowerInvariant(), request.KeepRootId ?? root, request.KeepFile!.ToLowerInvariant());
        VerifyExactCopy(source, keep);
        var id = Guid.NewGuid();
        var targetPath = QuarantineDirectory + "/" + id.ToString("N") + ".recovery";
        var operation = new FileOperation(id, "planned", root, root, source.RootPath, source.RootPath,
            source.RelativePath, targetPath, source.FileId, source.ContentId, source.Size, source.Sha256, source.SeriesKey,
            source.SeriesTitle, source.VolumeHint, source.ChapterHint, null, [], keep.FileId, keep.RelativePath,
            QuarantineKeepRoot: keep.RootId, QuarantineKeepBase: keep.RootPath, TrashRetentionDays: request.TrashRetentionDays);
        ValidateRoots(operation);
        ValidateTargetParents(Target(operation), operation.TargetBase);
        return (operation, keep);
    }

    private (DuplicateFile Source, DuplicateFile Keep) QuarantineFiles(Guid root, string sourceId, Guid keepRoot, string keepId)
    {
        var source = store.ReadDuplicateFile(root, sourceId);
        var keep = store.ReadDuplicateFile(keepRoot, keepId);
        if (source is null || keep is null || source.FileId == keep.FileId)
            throw new FileOperationException("The original and retained files must both be present at their indexed locations.");
        return (source, keep);
    }

    private void VerifyQuarantine(FileOperation operation)
    {
        if (operation.QuarantineKeepFile is not { } keepFile) return;
        var (source, keep) = QuarantineFiles(operation.SourceRoot, operation.FileId, operation.QuarantineKeepRoot ?? operation.SourceRoot, keepFile);
        if (source.ContentId != operation.ContentId || source.RelativePath != operation.SourcePath ||
            keep.RelativePath != operation.QuarantineKeepPath || keep.RootPath != (operation.QuarantineKeepBase ?? operation.SourceBase))
            throw new FileOperationException("The selected files changed since preview. Review the pair again.");
        VerifyExactCopy(source, keep);
    }

    private static void VerifyExactCopy(DuplicateFile source, DuplicateFile keep)
    {
        LibraryScanner.RequireRoot(keep.RootPath);
        var comparison = Compare(source, keep, Identity(source));
        if (!comparison.CanQuarantine) throw new FileOperationException(comparison.Reason);
        var retained = MediaFiles.Resolve(keep.RootPath, keep.RelativePath);
        var original = MediaFiles.Resolve(source.RootPath, source.RelativePath);
        if (retained is null || original is null || !Matches(retained, keep.Size, keep.Sha256) ||
            !Matches(original, source.Size, source.Sha256))
            throw new FileOperationException("A file no longer matches its indexed hash. Rescan the folder and review the pair again.");
    }

    private static PhysicalFile? Identity(DuplicateFile item) => MediaFiles.Resolve(item.RootPath, item.RelativePath) is { } file
        ? RegularFile.Identity(file, item.Size, item.ModifiedAt.UtcDateTime) : null;

    private static DuplicateComparison Compare(DuplicateFile source, DuplicateFile candidate, PhysicalFile? sourceIdentity,
        bool samePages = false)
    {
        var exact = source.Size == candidate.Size && source.Sha256.AsSpan().SequenceEqual(candidate.Sha256);
        (string?, string?, string?) Key(SeriesChapter item) => !exact && item.CanonicalId is { } id
            ? (id, null, null) : (null, item.Volume, item.Chapter);
        var sourceKeys = source.Coverage.Select(Key).ToHashSet();
        var candidateKeys = candidate.Coverage.Select(Key).ToHashSet();
        var sourceOnly = source.Coverage.Where(item => !candidateKeys.Contains(Key(item))).ToArray();
        var candidateOnly = candidate.Coverage.Where(item => !sourceKeys.Contains(Key(item))).ToArray();
        var shared = source.Coverage.Where(item => candidateKeys.Contains(Key(item))).ToArray();
        var possible = !exact && source.Coverage.Any(item => candidate.Coverage.Any(other =>
            item.Chapter == other.Chapter && (item.CanonicalId is null || other.CanonicalId is null) &&
            (item.Volume == other.Volume || item.Volume is null || other.Volume is null)));
        var sameVolume = source.VolumeHint is not null && source.VolumeHint == candidate.VolumeHint &&
            source.ChapterHint is null && candidate.ChapterHint is null;
        var kind = exact ? "exact" : samePages ? "same-pages" : shared.Length > 0 ? (sourceOnly.Length == 0 && candidateOnly.Length == 0 ? "alternate" : "overlap")
            : possible ? "possible-overlap" : sameVolume ? "same-volume" : "unrelated";
        var reason = kind switch
        {
            "possible-overlap" => "The chapter label matches, but its volume or edition is unresolved. Keep both files.",
            "same-volume" => "The indexed volume number matches. Compare the archive details to distinguish the releases.",
            "same-pages" => "Verified page alignment covers both archives. Keep both copies for review because their packaging differs.",
            "overlap" => "The archives cover different chapter sets and may contain unique pages. Keep both files.",
            _ => "Different bytes can contain different pages, chapters, or translations. Keep both files.",
        };
        if (!exact) return new(FileView(candidate), kind, false, reason, shared, sourceOnly, candidateOnly, false, reason);

        if (source.Format == LooseImagePages.Format || candidate.Format == LooseImagePages.Format)
        {
            const string readOnly = "Loose image folders are read-only.";
            return new(FileView(candidate), kind, false, readOnly, shared, sourceOnly, candidateOnly, false, readOnly);
        }

        var candidateIdentity = Identity(candidate);
        if (sourceIdentity is null || candidateIdentity is null)
        {
            const string unavailable = "Physical file identity is unavailable. Rescan and verify both paths before removal.";
            return new(FileView(candidate), "identity-unknown", false, unavailable, shared, sourceOnly, candidateOnly, false, unavailable);
        }
        if (sourceIdentity.Device == candidateIdentity.Device && sourceIdentity.Index == candidateIdentity.Index)
        {
            const string hardlink = "These paths link to the same physical file. Both paths are protected.";
            return new(FileView(candidate), "hardlink", false, hardlink, shared, sourceOnly, candidateOnly, false, hardlink);
        }

        var matchingAssignments = source.VolumeHint == candidate.VolumeHint && source.ChapterHint == candidate.ChapterHint &&
            ArchiveFormat(source.Format) == ArchiveFormat(candidate.Format) && sourceOnly.Length == 0 && candidateOnly.Length == 0;
        var sourceBlock = QuarantineBlock(source, candidate, sourceIdentity, matchingAssignments);
        var candidateBlock = QuarantineBlock(candidate, source, candidateIdentity, matchingAssignments);
        const string verified = "Both files have equal indexed hashes and the same chapter coverage. Quarantine preview checks both files again.";
        return new(FileView(candidate), kind, sourceBlock is null, sourceBlock ?? verified, shared, sourceOnly, candidateOnly,
            candidateBlock is null, candidateBlock ?? verified);
    }

    private static string ArchiveFormat(string extension) => extension switch { "cbz" => "zip", "cbr" => "rar", "cb7" => "7z", _ => extension };

    private static string? QuarantineBlock(DuplicateFile source, DuplicateFile keep, PhysicalFile identity, bool matchingAssignments)
    {
        if (source.LayoutSource) return "This file is assigned to a saved release layout.";
        if (identity.Links != 1) return "The file selected for quarantine has hardlink aliases and is protected.";
        if (!source.Managed) return "Enable managed file operations for the copy’s folder to quarantine it.";
        if (source.State != "complete" || keep.State != "complete") return "Complete a scan of both folders before quarantining a copy.";
        if (source.SeriesKey != keep.SeriesKey) return "Both files must be associated with the same series before quarantine.";
        return matchingAssignments ? null : "The files have different volume, chapter, or format assignments. Review both paths and keep their coverage.";
    }

    internal static DuplicateFileView FileView(DuplicateFile file) => new(file.RootId, file.FileId, file.RelativePath,
        Path.Combine(file.RootPath, file.RelativePath), file.Format, file.Size, Convert.ToHexStringLower(file.Sha256),
        file.VolumeHint, file.VolumeHint is not null && file.ChapterHint is null, file.Coverage, file.HasCover, file.SeriesCoverKey,
        file.LayoutSource ? "This file is assigned to a saved release layout."
            : file.Format == LooseImagePages.Format ? "Loose image folders are read-only."
            : !file.Managed ? "Enable managed file operations for this folder to quarantine the copy."
            : file.State != "complete" ? "Complete a scan of this folder before quarantining a copy." : null, file.SeriesKey);

    private bool SameArchivePages(DuplicateFile source, DuplicateFile candidate, ChapterAlignment[] alignments)
    {
        var matches = alignments.Where(item => item.ChapterContentId == candidate.ContentId || item.ReleaseContentId == candidate.ContentId).ToArray();
        return matches.Length > 0 && store.ReadPageManifest(source.ContentId) is { } original &&
            store.ReadPageManifest(candidate.ContentId) is { } copy &&
            matches.Any(item => item.Matches(source.ContentId, original) && item.Matches(candidate.ContentId, copy));
    }

    private DuplicatePageCoverage? ReadDuplicatePageCoverage(DuplicateFile file, CancellationToken cancellation = default)
    {
        if (books.ReadIndexedBook(file.ContentId, file.FileId, file.RootId) is not { } book) return null;
        var ranges = books.ReadLayoutSourceSpans(book, file.ContentId, cancellation)
            .Where(span => span.FirstPage >= 0 && span.LastPage >= span.FirstPage && span.LastPage < book.Pages.Count)
            .OrderBy(span => span.FirstPage).ToArray();
        var covered = 0;
        var next = 0;
        foreach (var range in ranges)
        {
            if (next <= range.LastPage) covered += range.LastPage - Math.Max(next, range.FirstPage) + 1;
            next = Math.Max(next, range.LastPage + 1);
        }
        return new(book.Pages.Count, book.Pages.Count - covered, ranges);
    }
}
