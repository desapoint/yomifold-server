using MangaOrganizer.Server;

if (args is [] or ["--reader-policy"] or ["--dex-probe"])
{
    ReaderPolicySmoke.Controls().GetAwaiter().GetResult();
    if (args.Length != 0 && args[0] == "--reader-policy") return;
}

if (args is ["--generated-artwork-review"])
{
    SourceWorkerSmoke.GeneratedArtworkReview().GetAwaiter().GetResult();
    return;
}

if (args is [] or ["--source-artwork"])
{
    SourceWorkerSmoke.ArtworkControls().GetAwaiter().GetResult();
    Console.WriteLine("Passed source artwork consent, identity, path and generated image checks.");
    if (args.Length != 0) return;
}

if (args is ["--windows-intake"])
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    var pinnedFolder = Directory.CreateTempSubdirectory("pinned-test-");
    try
    {
        byte[] bytes = new byte[130000];
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        PinnedIntakeSmoke.Run(pinnedFolder, new(bytes, digest, []), Guid.NewGuid(), default);
    }
    finally { pinnedFolder.Delete(true); }
    return;
}

if (args is [] or ["--projection"])
{
    FactoryMetadataSmoke.ProjectionControls();
    if (args.Length != 0) return;
}

if (args is ["--appcontainer-probe", var probeRoot] && OperatingSystem.IsWindows())
{
    AppContainerSmoke.Run(probeRoot).GetAwaiter().GetResult();
    return;
}

if (args is ["--linked-intake"])
{
    LinkedIntakeSmoke.Run(Console.OpenStandardInput()).GetAwaiter().GetResult();
    return;
}

if (args is ["--factory-metadata"])
{
    FactoryMetadataSmoke.Fetch().GetAwaiter().GetResult();
    return;
}

if (args is ["--factory-live"])
{
    SourceWorkerSmoke.RunDex(factory: true).GetAwaiter().GetResult();
    return;
}

if (args is ["--stock-metadata"])
{
    StockMetadataSmoke.Fetch().GetAwaiter().GetResult();
    return;
}

if (args is ["--stock-live"])
{
    SourceWorkerSmoke.RunDex(live: true).GetAwaiter().GetResult();
    return;
}

if (args is ["--dex-probe"])
{
    SourceWorkerSmoke.RunDex().GetAwaiter().GetResult();
    SourceWorkerSmoke.GeneratedArtworkReview().GetAwaiter().GetResult();
    return;
}

if (args is ["--source-request-probe"])
{
    DiscoveryBrokerSmoke.Run().GetAwaiter().GetResult();
    return;
}

MangaDexDiscoverySmoke.Run();
if (args is ["--metadata-adapter-probe"]) return;
DiscoverySmoke.Run().GetAwaiter().GetResult();
DiscoveryBrokerSmoke.Run().GetAwaiter().GetResult();

// Direct public address policy coverage without making external connections.
foreach (var denied in new[] {
    "0.0.0.0", "10.3.2.1", "100.64.1.1", "127.0.0.1", "169.254.169.254", "172.16.1.1",
    "192.0.0.1", "192.0.2.1", "192.168.0.1", "198.18.0.1", "198.51.100.1", "203.0.113.1",
    "224.0.0.1", "255.255.255.255", "::", "::1", "::ffff:127.0.0.1", "::ffff:10.0.0.1",
    "fc00::1", "fe80::1", "ff00::1", "2001::1", "2001:db8::1", "2002::1", "3fff::1"
})
    if (NativeExtensionTransport.IsPublicAddress(System.Net.IPAddress.Parse(denied)))
        throw new Exception("Native repository SSRF address allowed: " + denied);
foreach (var allowed in new[] { "8.8.8.8", "1.1.1.1", "2606:4700:4700::1111", "::ffff:8.8.8.8" })
    if (!NativeExtensionTransport.IsPublicAddress(System.Net.IPAddress.Parse(allowed)))
        throw new Exception("Native repository public address rejected: " + allowed);
Console.WriteLine("Native repository public destination address matrix passed (no network contact).");

var githubIndex = new Uri("https://raw.githubusercontent.com/team/repository/branch/index.pb");
var releaseUrl = "https://github.com/team/repository/releases/download/tag/package.apk";
const string launcher = "https://cdn.jsdelivr.net/gh/team/repository-source@main/src/all/example/res/mipmap-xxxhdpi/ic_launcher.png";
if (NativeExtensionIcons.Allowed(githubIndex, launcher.Replace("src/all/example", "core/src/main")) == null ||
    NativeExtensionIcons.Allowed(githubIndex, launcher.Replace("src/all", "lib-multisrc")) == null ||
    NativeExtensionIcons.Allowed(githubIndex, launcher) == null) throw new Exception("Launcher rejected");
foreach (var unsafeIcon in new[] { launcher.Replace("/team/", "/other/"), launcher.Replace("-source", "-unexpected"),
    launcher.Replace("https:", "http:"), launcher.Replace(".net/", ".net.example/"), launcher.Replace(".png", ".svg"),
    launcher.Replace("/src/", "/other/"), launcher.Replace("cdn.", "user@cdn."), "https://localhost/image.png" })
    if (NativeExtensionIcons.Allowed(githubIndex, unsafeIcon) != null) throw new Exception("Unsafe icon accepted");
if (NativeExtensionIcons.Normalize("<svg/>"u8.ToArray()) != null || NativeExtensionIcons.Normalize(new byte[262145]) != null)
    throw new Exception("Invalid image accepted");
if (!NativeExtensionTransport.GitHubRelease(githubIndex, new Uri(releaseUrl))) throw new Exception("GitHub release rejected");
foreach (var other in new[] { "https://github.com.evil.test/team/repository/releases/download/tag/package.apk",
    releaseUrl.Replace("team", "different"), releaseUrl.Replace("repository", "other"),
    releaseUrl.Replace("https:", "http:"), releaseUrl.Replace("github.com", "github.com:8080"),
    releaseUrl.Replace("releases/download", "assets/download"), releaseUrl + "?extra=1" })
    if (NativeExtensionTransport.GitHubRelease(githubIndex, new Uri(other))) throw new Exception("Unexpected APK URL accepted");
var redirect = "https://release-assets.githubusercontent.com/github-production-release-asset/123/abc-def?token=test";
NativeExtensionTransport.ReleaseRedirect(new Uri(redirect));
foreach (var bad in new[] { redirect.Replace("https:", "http:"), redirect.Replace(".com/", ".com.test/"),
    redirect.Replace("release-assets", "raw"), redirect.Replace(".com/", ".com:9443/"), releaseUrl })
{
    try { NativeExtensionTransport.ReleaseRedirect(new Uri(bad)); }
    catch (NativeExtensionFailure) { continue; }
    throw new Exception("Unexpected asset redirect accepted");
}
ArchiveExtractionQualification.Run(args.SingleOrDefault());

var directory = Directory.CreateTempSubdirectory("publication-evidence-");
try
{
    var root = Guid.NewGuid();
    var otherRoot = Guid.NewGuid();
    var digest = new byte[32];
    digest[0] = 0x7f;
    DatabaseMigrations.Apply(directory.FullName);
    using var db = ServerStore.CreateConnection(directory.FullName);
    db.Open();
    using (var drop = db.CreateCommand())
    {
        drop.CommandText = """
            SELECT name FROM sqlite_schema WHERE type = 'trigger'
                AND (name GLOB 'published_cover_*' OR name GLOB 'yomi_catalog_epoch_*' OR name GLOB 'simple_chapter_mapping_*'
                    OR name GLOB 'import_draft_poll_*' OR name GLOB 'metadata_queue_poll_*');
            """;
        var triggers = new List<string>();
        using (var rows = drop.ExecuteReader())
            while (rows.Read()) triggers.Add(rows.GetString(0));
        foreach (var trigger in triggers) Execute($"DROP TRIGGER {trigger};");
    }
    Execute("""
        PRAGMA foreign_keys = ON;
        DROP TRIGGER extension_episode_folder_changed;
        DROP TRIGGER catalogue_consent_replace;
        DROP TRIGGER stock_binding_install;
        DROP TRIGGER stock_binding_link;
        DROP TABLE extension_catalogue_consent;
        DROP TABLE extension_transfer_review;
        DROP TABLE extension_archive_intent;
        DROP TABLE extension_stock_binding;
        DROP TABLE extension_episode_destination;
        DROP TABLE extension_chapter_match;
        DROP TABLE extension_chapter_snapshot;
        DROP TABLE extension_work_link;
        DROP TABLE native_extension_catalog;
        DROP TABLE native_extension_repository;
        DROP TABLE native_extension_installed;
        DROP TABLE native_extension_settings;
        DROP TABLE native_extension_history;
        DROP INDEX library_file_path_order;
        DROP TABLE metadata_queue_revision;
        ALTER TABLE library_folder DROP COLUMN import_draft_revision;
        DROP TABLE simple_chapter_mapping;
        DROP VIEW active_reader_review_chapters;
        DROP VIEW active_reader_review_projection;
        DROP TABLE reader_review_chapter_count;
        DROP TABLE reader_review_hidden_range;
        DROP TABLE reader_review_projection;
        ALTER TABLE series_cover_preference DROP COLUMN thumbnail_etag;
        ALTER TABLE series_cover_preference DROP COLUMN thumbnail_data;
        DROP VIEW reader_review_chapter_ranges;
        DROP VIEW active_reader_page_review;
        DROP TABLE reader_page_review;
        DROP TABLE volume_file_preference;
        DROP TABLE provisional_chapter_read;
        DROP TABLE provisional_chapter_number;
        DROP TABLE reader_release_policy;
        DROP TABLE publication_release_assignment;
        DROP TABLE import_publication_release_draft;
        DROP INDEX library_file_mobile_source;
        DROP TRIGGER yomi_catalog_projection_delete;
        DROP TABLE yomi_catalog_projection_content;
        DROP TABLE yomi_catalog_projection;
        DROP TABLE yomi_virtual_chapter;
        DROP TABLE yomi_catalog_epoch;
        DROP TABLE reader_mapped_progress_event;
        DROP TABLE reader_mapped_progress;
        DROP TABLE mihon_release_entry;
        DROP TABLE mihon_release_export;
        DROP TABLE publication_release_page;
        DROP TABLE publication_release_source;
        DROP TABLE publication_release_revision;
        DROP TABLE publication_release;
        DROP INDEX yomi_chapter_slice_content;
        DROP TABLE reader_page_manifest;
        DROP TABLE published_cover_dirty;
        DROP TABLE published_series_cover;
        ALTER TABLE series_cover_preference DROP COLUMN etag;
        ALTER TABLE reader_chapter_alignment DROP COLUMN chapter_manifest;
        ALTER TABLE reader_chapter_alignment DROP COLUMN release_manifest;
        ALTER TABLE yomi_chapter_slice DROP COLUMN manifest;
        ALTER TABLE reading_progress DROP COLUMN manifest;
        DROP TABLE canonical_chapter_title;
        DROP TABLE reader_chapter_starts;
        ALTER TABLE series_release_metadata DROP COLUMN title_source;
        DROP VIEW existing_chapter_labels;
        CREATE VIEW existing_chapter_labels AS
            SELECT work_key, '' AS source, volume, chapter AS label FROM canonical_legacy_coverage
            UNION SELECT series_id, '', volume, chapter FROM series_release_metadata WHERE chapter <> ''
            UNION SELECT edition.work_key, edition.edition, edition.volume, label.value
            FROM edition_volume_manifest edition, json_each(edition.chapters) label;
        DROP TABLE structure_candidate_review;
        DROP TABLE structure_candidate_lookup;
        DROP TABLE structure_candidate_group;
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

    WorkLinkSmoke.Run(db);
    ChapterReviewSmoke.Run(db).GetAwaiter().GetResult();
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
    VerifyCandidateReview();
    Execute("UPDATE library_root SET state = 'unavailable' WHERE id = $root;");
    Require(store.ReadArchiveExtraction(root, "file", source.Revision, 1, 1) is not null &&
        !store.SaveArchiveExtraction(root, "file", source.Revision, 2, 1, observedDigest, evidence), "Offline roots can read cached evidence");
    Execute("UPDATE library_file SET relative_path = 'Moved.cbz' WHERE id = 'file';");
    Require(store.ReadArchiveExtraction(root, "file", source.Revision, 1, 1) is null &&
        !store.SaveArchiveExtraction(root, "file", source.Revision, 2, 1, observedDigest, evidence) &&
        store.ReadArchiveExtraction(otherRoot, "copy", copy.Revision, 1, 1) is not null, "Stale location cannot read or publish shared evidence");
    PublicationLifecycleQualification.Run(directory.FullName, store, root, otherRoot, copy);
    Console.WriteLine("Passed scoped source evidence upgrade, provenance, extraction validation, revision checks, retry and shared-content reuse.");

    void VerifyCandidateReview()
    {
        const string file = "file";
        const string group = "first-chapter";
        var actor = Guid.NewGuid();
        var reviewedKey = new PublicationCandidateKey(PublicationCandidateKind.Chapter, NumberingNamespace.Absolute, "7.5");
        var folderKey = reviewedKey with { Namespace = NumberingNamespace.Edition, Edition = "alternate edition", Volume = "02" };
        var proposal = new PublicationCandidateProposal(source.Revision,
            [new("folder", folderKey, PublicationCandidateBasis.ArchiveFolder, file, "Vol.2/Ch.7.50"),
             new("draft", reviewedKey, PublicationCandidateBasis.ImportDraft, file, "Review chapter 7.5")],
            [new(file, source.Revision, source.LegacyRevision, new(1, 1)), new("unlinked", unlinked.Revision)]);
        PublicationCandidateReview? Review(long revision, long version, PublicationReviewAction action, string? candidate = null) =>
            store.ReviewPublicationCandidates(actor, root, file, group, revision, new(Guid.NewGuid(), version, action, candidate));

        Require(store.SavePublicationCandidates(otherRoot, file, group, 0, proposal) is null, "Cross-root proposal is rejected");
        Require(store.SavePublicationCandidates(root, file, group, 0, proposal with
        {
            Dependencies = [new(file, source.Revision, source.LegacyRevision)],
        }) is null, "Archive candidate cannot claim missing extraction provenance");
        Require(store.SavePublicationCandidates(root, file, group, 0, proposal with
        {
            Dependencies = [new(file, source.Revision, source.LegacyRevision, new(1, 2))],
        }) is null, "Missing archive extraction revision is rejected");
        var firstGeneration = store.SavePublicationCandidates(root, file, group, 0, proposal)!;
        var retry = store.SavePublicationCandidates(root, file, group, 0, proposal with
        {
            Candidates = proposal.Candidates.Reverse().ToArray(), Dependencies = proposal.Dependencies.Reverse().ToArray(),
        });
        Require(retry?.Id == firstGeneration.Id && firstGeneration.Revision == 1, "Stable idempotent proposal generation");
        Require(store.ReadPublicationCandidateGroup(root, file, group) is { Current: true, Review: null } initial &&
            initial.Generation.Proposal.Candidates.Length == 2, "Keep both alternatives before explicit review");
        Require(store.FindPublicationCandidates(root, reviewedKey with { Label = "007.50" }, null, 1).Groups is
            [{ Matches: [{ Id: "draft" }] }], "Exact normalized number lookup");
        Require(store.FindPublicationCandidates(root, folderKey with { Volume = "2" }, null, 1).Groups is
            [{ Matches: [{ Id: "folder" }] }], "Edition and volume scope survive lookup normalization");
        Require(store.FindPublicationCandidates(otherRoot, reviewedKey, null, 1).Groups.Length == 0, "Lookup is root-qualified");
        Require(store.FindPublicationCandidateDependants(root, "unlinked", null, 1).Groups is [{ Current: true }],
            "Unassociated dependencies can be found by location");

        var operation = new PublicationCandidateReviewChange(Guid.NewGuid(), 0, PublicationReviewAction.Select, "folder");
        var selected = store.ReviewPublicationCandidates(actor, root, file, group, 1, operation)!;
        Require(selected is { Version: 1, CandidateId: "folder" } &&
            store.ReviewPublicationCandidates(actor, root, file, group, 1, operation) == selected &&
            store.ReviewPublicationCandidates(Guid.NewGuid(), root, file, group, 1, operation) is null,
            "Review retries preserve actor, version and time");
        Require(Review(1, 0, PublicationReviewAction.Select, "draft") is null, "Stale review version is rejected");
        Require(Review(1, 1, PublicationReviewAction.Lock, "folder") is { Disposition: PublicationReviewDisposition.Locked }, "Lock a choice");
        Require(Review(1, 2, PublicationReviewAction.Select, "draft") is null, "Locked choice needs an explicit transition");
        Require(Review(1, 2, PublicationReviewAction.Clear) is { Disposition: PublicationReviewDisposition.Cleared }, "Explicit clear");
        Require(Review(1, 3, PublicationReviewAction.Undo) is { UndoVersion: 3, Disposition: PublicationReviewDisposition.Locked, CandidateId: "folder" },
            "Undo restores the prior reviewed state");
        Require(Review(1, 4, PublicationReviewAction.Unlock) is { Disposition: PublicationReviewDisposition.Selected, CandidateId: "folder" },
            "Unlock preserves the reviewed choice");
        Require(store.ReadPublicationCandidateReviews(root, file, group, 1, 5, 2).Select(item => item.Version).SequenceEqual([4L, 3L]),
            "Review history uses bounded version pages");

        Execute("UPDATE import_file_coverage SET chapters = '[\"12\"]' WHERE file_id = 'file';");
        Require(store.ReadPublicationCandidateGroup(root, file, group) is { Current: false } &&
            store.FindPublicationCandidates(root, reviewedKey, null, 1).Groups.Length == 0 &&
            store.FindPublicationCandidateDependants(root, file, null, 1).Groups is [{ Current: false }],
            "Changed legacy data invalidates lookups while retaining previous evidence");
        Require(Review(1, 5, PublicationReviewAction.Clear) is null && store.SavePublicationCandidates(root, file, group, 1, proposal) is null,
            "Stale evidence cannot be reviewed or republished");
        var refreshed = store.ReadPublicationSourceEvidence(root, file)!;
        var replacement = proposal with { Dependencies = [proposal.Dependencies[0] with { LegacyRevision = refreshed.LegacyRevision }, proposal.Dependencies[1]] };
        Require(store.SavePublicationCandidates(root, file, group, 1, replacement) is { Revision: 2 } &&
            store.ReadPublicationCandidateGroup(root, file, group) is
                { Current: true, Review: null, PreviousReview: { Version: 5, CandidateId: "folder" } },
            "New evidence retains a visible historical decision without applying it to a new proposal");
        Require(store.ReadPublicationCandidateHistory(root, file, group, 2, 1) is [{ Revision: 1 }], "Proposal history remains available");
        Require(store.SavePublicationCandidates(root, "unlinked", "work-match", 0, new(unlinked.Revision,
            [new("standalone", new(PublicationCandidateKind.Work, NumberingNamespace.Unknown, "Unknown work"),
                PublicationCandidateBasis.Filename, "unlinked", "Unknown work")], [new("unlinked", unlinked.Revision)])) is not null,
            "A candidate does not require work assignment or a content hash");
        var page = store.FindPublicationCandidateDependants(root, "unlinked", null, 1);
        var next = store.FindPublicationCandidateDependants(root, "unlinked", page.NextCursor, 1);
        Require(page.Groups is [var head] && page.NextCursor is not null && next.Groups is [var tail] && next.NextCursor is null &&
            head.Generation.Id != tail.Generation.Id, "Dependency lookup uses stable bounded group pages");
        Execute("UPDATE library_file SET relative_path = 'Moved unassigned.cbz' WHERE id = 'unlinked';");
        Require(store.ReadPublicationCandidateGroup(root, file, group) is { Current: false } &&
            Review(2, 0, PublicationReviewAction.Select, "folder") is null, "Revision fails closed when another dependent path changes");
        Console.WriteLine("Passed competing proposals, indexed lookup, revision and dependency invalidation, and review history.");
    }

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
