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
internal sealed record ArchiveExtractionEvidence(ArchiveExtractionState State, int? PageCount, ArchiveFolderObservation[] Folders);
internal sealed record SavedArchiveExtraction(DateTimeOffset ObservedAt, ArchiveExtractionEvidence Evidence);
