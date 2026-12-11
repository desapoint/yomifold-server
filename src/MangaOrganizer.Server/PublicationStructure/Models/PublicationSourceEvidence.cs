using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record PublicationSourceRevision(string SnapshotId, long Revision, string? ContentId, string? Sha256);
internal sealed record PublicationSourceEvidence(PublicationSourceRevision Revision, string Path, string Extension, string? Folder,
    string RootState, string Source, string PathState, string? SeriesKey, string? SeriesTitle, string? VolumeHint, string? ChapterHint,
    bool AssociationReviewed, LegacyPublicationEvidence Legacy, string LegacyRevision);

internal sealed record LegacyPublicationEvidence(string? WorkKey, string? ManualVolume, LegacyChapter[] Reviewed,
    LegacyInferredVolume? Inferred, LegacyEditionVolume[] Editions, LegacyChapter[] VolumeLinks,
    LegacyChapterAlias[] Aliases, LegacyImportCoverage? DraftCoverage, string? SeriesDraftRevision);
internal sealed record LegacyChapter(string Volume, string Chapter);
internal sealed record LegacyInferredVolume(string Volume, string[] Chapters, string Source, bool Active);
internal sealed record LegacyEditionVolume(string Id, string Edition, string Volume, string[] Chapters, bool Absolute);
internal sealed record LegacyChapterAlias(string SourceId, string? TargetId, string NumberingSource, string Volume, string Chapter,
    string Basis, string? ReviewedAt);
internal sealed record LegacyImportCoverage(string Volume, string[] Chapters, bool WholeVolume);

internal enum ArchiveExtractionState { Complete, Partial, Unreadable, Unsupported }
internal sealed record ArchiveFolderObservation(string Path, ParsedReleaseName Numbering, int? FirstPage = null, int? LastPage = null);
internal sealed record ArchiveExtractionEvidence(ArchiveExtractionState State, int? PageCount, ArchiveFolderObservation[] Folders)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArchiveStructureDetails? Structure { get; init; }

    [JsonIgnore]
    public ReaderManifest? PageManifest { get; init; }
}

[Flags]
internal enum ArchiveStructureIssue
{
    None = 0,
    RejectedPagePath = 1 << 0,
    DuplicatePageName = 1 << 1,
    UnreadablePage = 1 << 2,
    InspectionLimit = 1 << 3,
    InvalidComicInfo = 1 << 4,
    AmbiguousComicInfo = 1 << 5,
    ConflictingVolume = 1 << 6,
    CompetingChapters = 1 << 7,
    DiscontinuousFolder = 1 << 8,
}

internal sealed record ArchivePageSpan(int FirstPage, int LastPage);
internal sealed record ArchivePageLabelObservation(string Path, ParsedReleaseName Numbering, ArchivePageSpan Span);
internal sealed record ArchiveComicInfo(string Path, string? Series, string? Title, string? Volume, string? Number,
    string? Count, string? PageCount, ArchiveComicInfoPage[] Pages);
internal sealed record ArchiveComicInfoPage(int Image, int ReaderPage, string? Type, string? Bookmark);
internal sealed record ArchiveStructureDetails(ArchiveStructureIssue Issues, ArchivePageSpan[] Unassigned,
    ArchivePageLabelObservation[] PageLabels, ArchiveComicInfo? ComicInfo);
internal sealed record SavedArchiveExtraction(DateTimeOffset ObservedAt, ArchiveExtractionEvidence Evidence);
