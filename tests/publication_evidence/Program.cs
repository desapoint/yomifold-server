using MangaOrganizer.Server;
using Microsoft.Data.Sqlite;

var directory = Directory.CreateTempSubdirectory("publication-evidence-");
try
{
    var root = Guid.NewGuid();
    var otherRoot = Guid.NewGuid();
    var digest = new byte[32];
    digest[0] = 0x7f;
    DatabaseMigrations.Apply(directory.FullName);
    using var db = new SqliteConnection($"Data Source={Path.Combine(directory.FullName, "organizer.sqlite")};Foreign Keys=True");
    db.Open();
    Execute("""
        DROP TABLE structure_archive_extraction;
        DROP VIEW structure_current_path_snapshot;
        DROP TABLE structure_path_snapshot;
        DROP TABLE structure_folder_context;
        DELETE FROM schema_migration WHERE version >= 85;
        INSERT INTO library_root(id, path_key, state) VALUES ($root, 'offline-root-a', 'complete'), ($other, 'offline-root-b', 'complete');
        INSERT INTO library_folder(root_id, path, kind) VALUES ($root, 'offline-root-a', 'both'), ($other, 'offline-root-b', 'both');
        INSERT INTO library_content(id, sha256, manual_volume) VALUES ('content', $digest, '2');
        INSERT INTO library_file(id, root_id, relative_path, extension, size, modified_at, content_id, series_key, chapter_hint)
        VALUES ('file', $root, 'Work A/Vol.2.cbz', 'cbz', 30, '2026-01-01', 'content', 'work-a', '7'),
            ('copy', $other, 'Work B/Copy.cbz', 'cbz', 30, '2026-01-01', 'content', 'work-b', '13'),
            ('unlinked', $root, 'Unassigned.cbz', 'cbz', 30, '2026-01-01', NULL, NULL, NULL);
        INSERT INTO series_metadata (id, series_key, title, kind, updated_at)
        VALUES ('a-id', 'work-a', 'Work A', 'manga', '2026-01-01'), ('b-id', 'work-b', 'Work B', 'manga', '2026-01-01');
        INSERT INTO series_metadata_binding VALUES ($root, 'work-a', 'a-id'), ($other, 'work-b', 'b-id');
        INSERT INTO content_chapter VALUES ('content', '2', '7');
        INSERT INTO inferred_volume_chapters VALUES ('content', '2', '["8"]', 'archive');
        INSERT INTO edition_volume_manifest(id, work_key, edition, volume, chapters, absolute_numbering)
        VALUES ('edition-a', 'a-id', 'local edition', '2', '["7","8"]', 1),
            ('edition-b', 'b-id', 'another edition', '9', '["13"]', 0);
        INSERT INTO edition_volume_release VALUES ('edition-a', 'content'), ('edition-b', 'content');
        INSERT INTO chapter_volume_link VALUES ($root, 'work-a', '7', '2'), ($other, 'work-b', '13', '9');
        INSERT INTO canonical_chapter(id, work_key, source, volume, label, kind)
        VALUES ('ref-a', 'a-id', '', '2', '7', 'chapter'), ('target-a', 'a-id', '', '', '7', 'chapter'),
            ('ref-b', 'b-id', '', '2', '7', 'chapter'), ('target-b', 'b-id', '', '', '13', 'chapter');
        INSERT INTO canonical_chapter_mapping VALUES ('ref-a', 'target-a', '2026-01-01');
        INSERT INTO chapter_automatic_mapping VALUES ('ref-b', 'target-b', 'legacy alias');
        INSERT INTO import_file_coverage VALUES ('file', 'content', '3', '["10","11"]', 1);
        INSERT INTO import_series_draft VALUES ($root, 'work-a', 'draft-revision', '{}');
        """);
    DatabaseMigrations.Apply(directory.FullName);

    var store = new LibraryStore(directory.FullName, () => []);
    var source = store.ReadPublicationSourceEvidence(root, "file")!;
    var copy = store.ReadPublicationSourceEvidence(otherRoot, "copy")!;
    var unlinked = store.ReadPublicationSourceEvidence(root, "unlinked")!;
    Require(source.Path == "Work A/Vol.2.cbz" && source.Folder == "Work A" && source.Source == "legacy-index",
        "Original indexed path and folder");
    Require(source.Revision.Sha256 == Convert.ToHexStringLower(digest) && source.Legacy.ManualVolume == "2", "Exact content evidence");
    Require(source.Legacy.Reviewed is [{ Volume: "2", Chapter: "7" }] && source.Legacy.Inferred is { Source: "archive", Chapters: ["8"] },
        "Reviewed and competing archive evidence are independently retained");
    Require(source.Legacy.EditionMatches("edition-a", true) && copy.Legacy.EditionMatches("edition-b", false), "Edition work scope");
    Require(source.Legacy.Aliases is [{ SourceId: "ref-a", TargetId: "target-a", Basis: "reviewed" }] &&
        copy.Legacy.Aliases is [{ SourceId: "ref-b", TargetId: "target-b", Basis: "legacy alias" }], "Reviewed and automatic aliases");
    Require(source.Legacy.VolumeLinks is [{ Volume: "2", Chapter: "7" }] && copy.Legacy.VolumeLinks is [{ Volume: "9", Chapter: "13" }],
        "Volume links stay in their own root and series");
    Require(source.Legacy.DraftCoverage is { Volume: "3", Chapters: ["10", "11"], WholeVolume: true } &&
        source.Legacy.SeriesDraftRevision == "draft-revision" && copy.Legacy.DraftCoverage is null &&
        copy.Legacy.SeriesDraftRevision is null, "Draft evidence is not copied to another location");
    Require(unlinked.Revision.ContentId is null && unlinked.Legacy.WorkKey is null && unlinked.Legacy.Reviewed.Length == 0, "Unassigned path");
    Require(store.ReadPublicationSourceEvidence(otherRoot, "file") is null, "Wrong root cannot read a location");

    var folder = new ArchiveFolderObservation("Vol.2/Ch.7.50", ReleaseNameParser.ParseArchiveFolder("Ch.7.50"), 0, 5);
    var evidence = new ArchiveExtractionEvidence(ArchiveExtractionState.Partial, 12, [folder]);
    var observedDigest = Convert.ToHexStringLower(digest);
    Require(!store.SaveArchiveExtraction(otherRoot, "file", source.Revision, 1, 1, observedDigest, evidence), "Wrong root cannot write");
    Require(!store.SaveArchiveExtraction(root, "unlinked", unlinked.Revision, 1, 1, observedDigest, evidence), "Unverified content cannot publish");
    Require(!store.SaveArchiveExtraction(root, "file", source.Revision, 1, 1, new string('0', 64), evidence), "Different inspected bytes are rejected");
    Require(!store.SaveArchiveExtraction(root, "file", source.Revision, 1, 1, observedDigest, evidence with { Folders = [folder with { LastPage = 12 }] }),
        "Invalid page bounds are rejected");
    Require(!store.SaveArchiveExtraction(root, "file", source.Revision, 1, 1, observedDigest, evidence with { Folders = [folder with { Path = "../Ch.7.50" }] }),
        "Unsafe paths are rejected");
    var invalidNumbering = folder.Numbering with { Claims = [folder.Numbering.Claims[0] with { Offset = 40 }] };
    Require(!store.SaveArchiveExtraction(root, "file", source.Revision, 1, 1, observedDigest, evidence with { Folders = [folder with { Numbering = invalidNumbering }] }),
        "A claim must reference the observed component");
    Require(store.SaveArchiveExtraction(root, "file", source.Revision, 1, 1, observedDigest, evidence), "Store the typed observations");
    var first = store.ReadArchiveExtraction(root, "file", source.Revision, 1, 1)!;
    var shared = store.ReadArchiveExtraction(otherRoot, "copy", copy.Revision, 1, 1)!;
    Require(shared.Evidence is { State: ArchiveExtractionState.Partial, PageCount: 12 } &&
        shared.Evidence.Folders is [{ FirstPage: 0, LastPage: 5 }] &&
        shared.Evidence.Folders[0].Numbering.Claims is [{ RawLabel: "7.50", Label.Value: "7.5" }],
        "Round-trip typed evidence and reuse exact shared content");
    Require(store.SaveArchiveExtraction(otherRoot, "copy", copy.Revision, 1, 1, observedDigest, evidence) &&
        store.ReadArchiveExtraction(root, "file", source.Revision, 1, 1)!.ObservedAt == first.ObservedAt, "Identical retry preserves timestamp");
    Require(!store.SaveArchiveExtraction(root, "file", source.Revision, 1, 1, observedDigest, evidence with { PageCount = 13 }), "Conflicting retry is rejected");
    Require(store.ReadArchiveExtraction(root, "file", source.Revision, 1, 2) is null, "Page revision is part of cache identity");
    Execute("UPDATE library_root SET state = 'unavailable' WHERE id = $root;");
    Require(store.ReadArchiveExtraction(root, "file", source.Revision, 1, 1) is not null &&
        !store.SaveArchiveExtraction(root, "file", source.Revision, 2, 1, observedDigest, evidence), "Offline roots can read cached evidence");
    Execute("UPDATE library_file SET relative_path = 'Moved.cbz' WHERE id = 'file';");
    Require(store.ReadArchiveExtraction(root, "file", source.Revision, 1, 1) is null &&
        !store.SaveArchiveExtraction(root, "file", source.Revision, 2, 1, observedDigest, evidence) &&
        store.ReadArchiveExtraction(otherRoot, "copy", copy.Revision, 1, 1) is not null, "Stale location cannot read or publish shared evidence");
    Console.WriteLine("Passed scoped source evidence upgrade, provenance, extraction validation, revision checks, retry and shared-content reuse.");

    void Execute(string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$other", otherRoot);
        command.Parameters.AddWithValue("$digest", digest);
        command.ExecuteNonQuery();
    }
}
finally { directory.Delete(recursive: true); }

static void Require(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
}

internal static class EditionAssertions
{
    internal static bool EditionMatches(this LegacyPublicationEvidence evidence, string id, bool absolute) =>
        evidence.Editions is [var edition] && edition.Id == id && edition.Absolute == absolute;
}
