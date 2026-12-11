using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using MangaOrganizer.Server;
using Microsoft.Extensions.Caching.Memory;

internal static class ArchiveExtractionQualification
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAwAAAASCAIAAADgy6hbAAAAFUlEQVR4nGMQkdMgiBhGFY0qorciAL6oS/F3VggQAAAAAElFTkSuQmCC");

    internal static void Run(string? fixtures)
    {
        VerifyChapterFolders();
        VerifyBareAndFlat();
        VerifyComicInfo();
        VerifyFailures();
        VerifyLooseImages();
        if (fixtures is not null) VerifyDecoderParity(fixtures);
        Console.WriteLine("Passed T04 intrinsic chapter spans, unassigned pages, ComicInfo, archive limits and reader order.");
    }

    private static void VerifyChapterFolders()
    {
        const string chapterZero = "Vol.01 Ch.0000 - Prologue (en) [Fixture Group]";
        const string partA = "C007.50A Shopping Special [Fixture Group]";
        const string partB = "C07.5b Omake";
        const string ordinal = "11 - Vol. 1 Ch. 10 - Title";
        using var zip = Zip(new[] { "ZZ-Credits/1.png", "Vol.1/cover.png", $"Vol.1/{ordinal}/1.png", $"Vol.1/{partB}/2.png",
            $"Vol.1/{partA}/10.png", $"Vol.1/{partA}/2.png", $"Vol.1/{chapterZero}/1.png", $"Vol.1/{chapterZero}/2.png" });
        var evidence = ArchiveStructureExtractor.Read(zip, default);
        Require(evidence is { State: ArchiveExtractionState.Complete, PageCount: 8, Structure.Unassigned: [{ FirstPage: 0, LastPage: 0 }, { FirstPage: 7, LastPage: 7 }] },
            "Cover and credits remain unassigned");
        Require(Folder(evidence, "Vol.1") is { FirstPage: null, Numbering.Claims: [{ Kind: NumberingKind.Volume, Label.Value: "1" }] },
            "A volume wrapper is independent declaration evidence");
        var zero = Folder(evidence, chapterZero);
        var first = Folder(evidence, partA);
        var second = Folder(evidence, partB);
        Require(zero.Numbering is { ChapterTitleCandidate: "Prologue" } &&
            zero.Numbering.Claims.Any(claim => claim is { Kind: NumberingKind.Chapter, Label.Value: "0" }) &&
            zero.LastPage - zero.FirstPage == 1, "Chapter zero and prologue title survive the wrapper");
        Require(first.Numbering is { ChapterTitleCandidate: "Shopping Special", Claims: [{ Part.RawText: "A", Label.Value: "7.5" }] } &&
            first.LastPage - first.FirstPage == 1 && second.Numbering.Claims is [{ Part.RawText: "b", Label.Value: "7.5" }] &&
            second.FirstPage is not null, "Decimals, raw suffix case and distinct parts survive physical extraction");
        Require(Folder(evidence, ordinal).Numbering is { LeadingOrdinal.Label.Value: "11", ChapterTitleCandidate: "Title" } numbered &&
            numbered.Claims.Any(claim => claim is { Kind: NumberingKind.Chapter, Label.Value: "10" }), "A wrapper ordinal is not a chapter label");

        using var conflict = Zip(["Vol.09/Vol.08 Ch.0031 (en)/1.png", "Vol.09/Vol.08 Ch.0031 (en)/2.png",
            "Vol.09/Ch.32/Ch.33/1.png", "Vol.09/Ch.32/Ch.33/2.png"]);
        var mixed = ArchiveStructureExtractor.Read(conflict, default);
        Require(mixed.State == ArchiveExtractionState.Partial && mixed.Structure!.Issues.HasFlag(ArchiveStructureIssue.ConflictingVolume) &&
            mixed.Structure.Issues.HasFlag(ArchiveStructureIssue.CompetingChapters) &&
            Folder(mixed, "Vol.08 Ch.0031 (en)") is { FirstPage: not null, Numbering.Claims: [_, { VolumeScope.Value: "8" }] } &&
            Folder(mixed, "Vol.09").Numbering.Claims is [{ Label.Value: "9" }], "Conflicting nested claims keep physical evidence without selecting a winner");

        using var localized = Zip(["Ch. Extra/#/001/Ch. 1.5/1.png", "Ch. Extra/#/001/Ch. 3.5/1.png",
            "Chapitre 002 Étape 2 — 日本語/1.png"]);
        var extras = ArchiveStructureExtractor.Read(localized, default);
        Require(Folder(extras, "001") is { Numbering.Claims: [], FirstPage: null } &&
            Folder(extras, "Ch. 1.5") is { FirstPage: not null } && Folder(extras, "Ch. 3.5") is { FirstPage: not null } &&
            Folder(extras, "Chapitre 002 Étape 2 — 日本語").Numbering.ChapterTitleCandidate == "Étape 2 — 日本語",
            "Categories and numeric wrappers do not override leaves, including localized titles");

        using var repeated = Zip(["Ch.1/Chapter 01/1.png", "Ch.1/Chapter 01/2.png"]);
        var same = ArchiveStructureExtractor.Read(repeated, default);
        Require(same.State == ArchiveExtractionState.Complete && Folder(same, "Ch.1") is { FirstPage: 0, LastPage: 1 } &&
            Folder(same, "Chapter 01") is { FirstPage: null, Numbering.Claims: [{ RawLabel: "01" }] },
            "Repeated ancestor labels keep both observations with one physical span");
    }

    private static void VerifyBareAndFlat()
    {
        using var zip = Zip(["Vol.2/015/1.png", "Vol.2/015/2.png", "Ch.16/1.png", "Ch.16/001/2.png", "Ch.16/001/3.png",
            "Chapter 17 - Scene 001.png", "Chapter 17 - Scene 002.png", "Chapter 19.png", "Other/01.png"]);
        var evidence = ArchiveStructureExtractor.Read(zip, default);
        var bare = Folder(evidence, "015");
        Require(bare is { Numbering.Claims: [], FirstPage: not null } &&
            ArchiveStructureExtractor.CorroborateBareFolder(bare, NumericPublicationLabel.Parse("15")!)?.Claims is
                [{ Label.Value: "15", Confidence: NumberingConfidence.Declared, IsContextualBare: true }] &&
            ArchiveStructureExtractor.CorroborateBareFolder(bare, NumericPublicationLabel.Parse("16")!) is null &&
            Folder(evidence, "001").FirstPage is null, "Bare partitions retain no chapter label without independent corroboration");
        Require(evidence.Structure?.PageLabels is [{ Numbering.Claims: [{ Label.Value: "17" }], Span: var span }] &&
            span.LastPage - span.FirstPage == 1, "Repeated explicit page labels can establish a physical span, a single filename cannot");
        Require(Folder(evidence, "Ch.16") is { Numbering.Claims: [{ Namespace: NumberingNamespace.Unknown }] },
            "Archive observations do not infer an absolute or volume-local numbering scheme");

        using var flat = Zip(Enumerable.Range(1, 239).Select(index => $"Chapters 1-11/{index}.png"));
        var declared = ArchiveStructureExtractor.Read(flat, default);
        Require(declared is { PageCount: 239, Folders: [{ FirstPage: null, Numbering.Claims: [{ Interval.Last.Value: "11" }] }],
            Structure.Unassigned: [{ FirstPage: 0, LastPage: 238 }] }, "Flat ranges never imply page boundaries");
    }

    private static void VerifyComicInfo()
    {
        const string comicInfo = """
            <ComicInfo><Series>Harbor Tale</Series><Title>Harbor Volume</Title><Volume>2</Volume><Number>7-8</Number>
            <Count>99</Count><PageCount>999</PageCount><Pages><Page Image="1" Type="Story" Bookmark="Chapter 7"/>
            <Page Image="4" Type="FrontCover"/><Page Image="9" Type="Story"/></Pages></ComicInfo>
            """;
        using var zip = Zip(["Ch.7/2.png", "Ch.7/10.png", "Ch.8/01.png", "Ch.8/02.png", "Ch.8/03.png"], ("ComicInfo.xml", comicInfo));
        var evidence = ArchiveStructureExtractor.Read(zip, default);
        Require(evidence is { PageCount: 5, State: ArchiveExtractionState.Partial, Structure.ComicInfo: { Volume: "2", Number: "7-8",
            Count: "99", PageCount: "999", Pages: [{ Image: 1, ReaderPage: 2, Bookmark: "Chapter 7" }, { Image: 4, ReaderPage: 0, Type: "FrontCover" }] } } &&
            evidence.Structure!.Issues.HasFlag(ArchiveStructureIssue.InvalidComicInfo), "ComicInfo indices resolve through actual reader order, invalid references stay diagnostic");
        Require(Folder(evidence, "Ch.7") is { FirstPage: 1, LastPage: 2 } && Folder(evidence, "Ch.8") is { FirstPage: 3, LastPage: 4 } &&
            evidence.Structure!.Unassigned is [{ FirstPage: 0, LastPage: 0 }], "A promoted cover inside a later chapter does not break its physical span");
        VerifyPersistence(zip, evidence);

        using var ambiguous = Zip(["1.png", "2.png"], ("ComicInfo.xml", "<ComicInfo/>"), ("Nested/ComicInfo.xml", "<ComicInfo/>"));
        var duplicated = ArchiveStructureExtractor.Read(ambiguous, default);
        Require(duplicated.Structure is { ComicInfo: null } details && details.Issues.HasFlag(ArchiveStructureIssue.AmbiguousComicInfo),
            "Multiple ComicInfo entries are not authoritative");

        using var xml = Zip(["Ch.1/1.png"], ("ComicInfo.xml", "<!DOCTYPE ComicInfo [<!ENTITY rejected SYSTEM 'file:///missing'>]><ComicInfo>&rejected;</ComicInfo>"));
        var dtd = ArchiveStructureExtractor.Read(xml, default);
        Require(dtd.Structure is { ComicInfo: null } && dtd.Structure.Issues.HasFlag(ArchiveStructureIssue.InvalidComicInfo), "DTD references are prohibited");

        using var duplicatePages = Zip(["1.png", "2.png"], ("ComicInfo.xml",
            "<ComicInfo><Pages><Page Image='0' Type='Story'/><Page Image='0' Type='FrontCover'/><Page Image='1' Type='BackCover'/></Pages></ComicInfo>"));
        var duplicate = ArchiveStructureExtractor.Read(duplicatePages, default);
        Require(duplicate.Structure is { ComicInfo.Pages: [{ Image: 1 }] } && duplicate.Structure.Issues.HasFlag(ArchiveStructureIssue.InvalidComicInfo),
            "Conflicting roles for the same source image are not retained");
    }

    private static void VerifyFailures()
    {
        using var zip = Zip(["../escape.png", "C:/absolute.png", "Ch.1/2.png", "Ch.1\\2.png", "Ch.1/3.png", "Ch.2/1.png"],
            ("Ch.2/2.png", "unreadable image"));
        var partial = ArchiveStructureExtractor.Read(zip, default);
        Require(partial is { PageCount: 2, State: ArchiveExtractionState.Partial, Structure.Issues: var issues } &&
            issues.HasFlag(ArchiveStructureIssue.RejectedPagePath) && issues.HasFlag(ArchiveStructureIssue.DuplicatePageName) &&
            issues.HasFlag(ArchiveStructureIssue.UnreadablePage) && partial.Folders.All(folder => folder.FirstPage is null),
            "Invalid paths and ambiguous or unreadable pages do not establish spans");

        using var discontinuous = Zip(["Ch.1/1.png", "Ch.1/2.png", "Ch.2/000.png", "Ch.2/2.png"]);
        var split = ArchiveStructureExtractor.Read(discontinuous, default);
        Require(split.Structure!.Issues.HasFlag(ArchiveStructureIssue.DiscontinuousFolder) &&
            Folder(split, "Ch.2").FirstPage is null, "Unmarked zero page promotion can split a folder and cannot invent a contiguous span");

        using var invalid = new MemoryStream("not an archive"u8.ToArray());
        Require(ArchiveStructureExtractor.Read(invalid, default) is { State: ArchiveExtractionState.Unreadable, PageCount: null }, "Unreadable input");
        using var pageOrder = new ComicArchive(Stream.Null, [], preservePageOrder: true);
        Require(ArchiveStructureExtractor.Read(pageOrder, default).State == ArchiveExtractionState.Unsupported, "Digital navigation is separately qualified");
        using var solid = new ComicArchive(Stream.Null, [new("Ch.1/1.png", Png.Length, () => throw new InvalidOperationException("Unexpected decode"), null)])
            { SequentialDecodedBytes = long.MaxValue };
        Require(ArchiveStructureExtractor.Read(solid, default) is { State: ArchiveExtractionState.Partial, PageCount: null,
            Structure.Issues: ArchiveStructureIssue.InspectionLimit }, "Work bounds precede solid archive decoding");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try { ArchiveStructureExtractor.Read(zip, canceled.Token); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Extraction observes cancellation");
    }

    private static void VerifyLooseImages()
    {
        var directory = Directory.CreateTempSubdirectory("t04-loose-");
        try
        {
            foreach (var page in new[] { "Chapter 6 - Scene 02.png", "Chapter 6 - Scene 01.png", "Cover.png" })
                File.WriteAllBytes(Path.Combine(directory.FullName, page), Png);
            var path = new FileInfo(directory.FullName);
            var facts = LooseImagePages.Describe(path, directory.Name)!;
            using var archive = LooseImagePages.Open(path, facts.Size, facts.ModifiedAt, default, out var hash)!;
            var evidence = ArchiveStructureExtractor.Read(archive, default);
            Require(hash is { Length: 32 } && evidence is { State: ArchiveExtractionState.Complete, PageCount: 3,
                Structure: { Unassigned: [{ FirstPage: 0, LastPage: 0 }], PageLabels: [{ Span: { FirstPage: 1, LastPage: 2 } }] } },
                "Loose release uses the existing content identity and physical page rules");

            using var digests = new MemoryCache(new MemoryCacheOptions { SizeLimit = 16 });
            var bytesRead = 0;
            using var firstPass = LooseImagePages.Open(path, facts.Size, facts.ModifiedAt, default, out var indexed,
                read => bytesRead += read, pageDigests: digests);
            Require(firstPass is not null && bytesRead == facts.Size && indexed.AsSpan().SequenceEqual(hash), "Indexing hashes every loose page");

            bytesRead = 0;
            using var secondPass = LooseImagePages.Open(path, facts.Size, facts.ModifiedAt, default, out var verified,
                read => bytesRead += read, pageDigests: digests);
            Require(secondPass is not null && verified.AsSpan().SequenceEqual(hash) &&
                bytesRead == facts.Size - digests.Count * Png.Length, "Verification reuses trusted page digests and hashes pages without a trusted stamp");

            var pagePath = Path.Combine(directory.FullName, "Chapter 6 - Scene 01.png");
            var modified = File.GetLastWriteTimeUtc(pagePath);
            var changed = Png.ToArray();
            changed[^1] ^= 1;
            File.WriteAllBytes(pagePath, changed);
            File.SetLastWriteTimeUtc(pagePath, modified);
            using var changedPass = LooseImagePages.Open(path, facts.Size, facts.ModifiedAt, default, out var current, pageDigests: digests);
            Require(changedPass is not null && !current.AsSpan().SequenceEqual(indexed), "Verification detects changed page bytes with the same size and timestamp");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void VerifyDecoderParity(string fixtures)
    {
        foreach (var file in new[] { "bundle.cbz", "bundle-rar4.cbr", "bundle-rar5.cbr", "solid-rar4.cbr", "solid-rar5.cbr" })
        {
            using var source = File.OpenRead(Path.Combine(fixtures, file));
            var evidence = ArchiveStructureExtractor.Read(source, default);
            Require(evidence is { State: ArchiveExtractionState.Complete, PageCount: 139, Structure.Unassigned: [{ FirstPage: 0, LastPage: 0 }] },
                $"{file}: same readable page count and cover position");
            var chapters = evidence.Folders.Where(folder => folder.FirstPage.HasValue).ToArray();
            Require(chapters.Select(folder => folder.LastPage - folder.FirstPage + 1).SequenceEqual(new int?[] { 27, 28, 37, 19, 27 }) &&
                chapters.Select(folder => folder.Numbering.Claims.Single().Label!.Value).SequenceEqual(new[] { "36", "37", "38", "39", "40" }) &&
                chapters[1].Numbering.ReleaseAnnotations.Any(item => item is { Kind: ReleaseAnnotationKind.Revision, Value: "2" }),
                $"{file}: identical spans and retained revision ({string.Join(", ", chapters.Select(folder => $"{folder.FirstPage}-{folder.LastPage} {folder.Numbering.OriginalStem}"))})");
        }
        Console.WriteLine("Passed equivalent CBZ, RAR4, RAR5 and small solid RAR bundles with 139 pages.");
    }

    private static void VerifyPersistence(MemoryStream source, ArchiveExtractionEvidence evidence)
    {
        var directory = Directory.CreateTempSubdirectory("t04-evidence-");
        try
        {
            var root = Guid.NewGuid();
            var hash = SHA256.HashData(source.ToArray());
            DatabaseMigrations.Apply(directory.FullName);
            using (var db = ServerStore.CreateConnection(directory.FullName))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    INSERT INTO library_root(id, path_key, state) VALUES ($root, 'archive-structure-test', 'complete');
                    INSERT INTO library_folder(root_id, path, kind) VALUES ($root, 'archive-structure-test', 'both');
                    INSERT INTO library_content(id, sha256) VALUES ('asset', $hash);
                    INSERT INTO library_file(id, root_id, relative_path, extension, size, modified_at, content_id)
                        VALUES ('file', $root, 'Vol.2.cbz', 'cbz', $size, '2026-01-01', 'asset');
                    INSERT INTO structure_folder_context(id, root_id, relative_path, parent_path, raw_component, source, completeness)
                        VALUES ('folder', $root, '', NULL, '', 'legacy-index', 'unknown');
                    INSERT INTO structure_path_snapshot(root_id, location_id, live_file_id, observed_content_id, observed_sha256,
                        folder_id, revision, relative_path, extension, size, modified_at, source, path_state, observed_at, legacy_file_review)
                        VALUES ($root, 'file', 'file', 'asset', $hash, 'folder', 1, 'Vol.2.cbz', 'cbz', $size, '2026-01-01',
                            'legacy-index', 'indexed', '2026-01-01', 0);
                    """;
                command.Parameters.AddWithValue("$root", root);
                command.Parameters.AddWithValue("$hash", hash);
                command.Parameters.AddWithValue("$size", source.Length);
                command.ExecuteNonQuery();
            }
            var store = new LibraryStore(directory.FullName, () => []);
            var indexed = store.ReadPublicationSourceEvidence(root, "file") ??
                throw new InvalidOperationException("Archive test location needs current indexed evidence");
            var current = indexed.Revision;
            Require(store.SaveArchiveExtraction(root, "file", current, ArchiveStructureExtractor.Revision, BookReader.PageRevision,
                Convert.ToHexStringLower(hash), evidence), "T04 output fits T03 storage and binds to the inspected bytes");
            var read = store.ReadArchiveExtraction(root, "file", current, ArchiveStructureExtractor.Revision, BookReader.PageRevision);
            Require(read?.Evidence.Structure?.ComicInfo?.Pages is [{ ReaderPage: 2 }, { ReaderPage: 0 }] &&
                read.Evidence.Folders is [{ FirstPage: 1 }, { FirstPage: 3 }], "T04 evidence round-trips without changing the database schema");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static MemoryStream Zip(IEnumerable<string> images, params (string Path, string Text)[] other)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var path in images)
            {
                using var entry = archive.CreateEntry(path).Open();
                entry.Write(Png);
            }
            foreach (var (path, text) in other)
            {
                using var entry = archive.CreateEntry(path).Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        return stream;
    }

    private static ArchiveFolderObservation Folder(ArchiveExtractionEvidence evidence, string name) =>
        evidence.Folders.Single(folder => folder.Numbering.OriginalStem == name);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
