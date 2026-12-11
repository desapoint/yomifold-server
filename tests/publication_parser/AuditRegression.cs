using MangaOrganizer.Server;

internal static class AuditRegression
{
    public static void Run()
    {
        var failed = 0;
        var total = 0;
        void Case(string id, string input, string expected, Func<bool> assertion, Func<string>? observe = null)
        {
            total++;
            try
            {
                if (!assertion()) throw new InvalidOperationException("Assertion returned false");
                Console.WriteLine($"PASS {id} | {input} | {expected}");
            }
            catch (Exception error)
            {
                failed++;
                Console.WriteLine($"FAIL {id} | {input} | {expected} | {error.Message}");
            }
            // Reporting only: never change the assertion outcome or expected result.
            try
            {
                Console.WriteLine($"ACTUAL {id} | {observe?.Invoke() ?? Describe(id, input)}");
            }
            catch (Exception error)
            {
                Console.WriteLine($"ACTUAL {id} | observation unavailable: {error.Message}");
            }
        }

        void Hints(string id, string path, string? volume, string? chapter, bool sorting = false) =>
            Case(id, path, $"volume={volume ?? "unknown"}; chapter={chapter ?? "unknown"}; sort={sorting}",
                () => ReleaseNameParser.CompatibilityHints(path, sorting) == (volume, chapter));

        // F01: convention prefix, not chapter marker; genuine explicit forms survive.
        Hints("F01.01", "(C101) [Fixture Creator] Harbor Tale.cbz", null, null);
        Hints("F01.02", "(C101) [Fixture Creator] Harbor Tale Ch.5.cbz", null, "5");
        Hints("F01.03", "[Ch.101].cbz", null, "101");
        Hints("F01.04", "[C101].cbz", null, "101");
        Hints("F01.05", "(Ch.101).cbz", null, "101");
        Hints("F01.06", "Harbor Tale C101.cbz", null, "101");
        Case("F01.07", "(C101) [Fixture Creator] Harbor Tale", "no chapter or volume claim; raw stem retained",
            () => ReleaseNameParser.ParseStem("(C101) [Fixture Creator] Harbor Tale") is
                { Claims.Length: 0, OriginalStem: "(C101) [Fixture Creator] Harbor Tale" });

        // F02: run the production naming implementation with its inert tag DTO.
        // The full foundation also exercises the real API, storage and tags.
        const string title = "Harbor Tale";
        var tags = new ReleaseTags(null, "unknown", "unknown", null, null, 0);
        void Name(string id, string stem, string? volume, string? chapter, string pattern, string expected,
            string[][]? reviewed = null, string? manualVolume = null)
        {
            var original = title + "/" + stem + ".cbz";
            string Destination() => IntakeNaming.PathFor(original, title, null, volume, chapter, reviewed ?? [], false,
                IntakeNaming.ReadBlocks(pattern), tags, manualVolume: manualVolume);
            Case(id, original + " | " + pattern, expected,
                () => Destination() == expected,
                () => System.Text.Json.JsonSerializer.Serialize(new { destination = Destination() }));
        }
        const string defaultPattern = IntakeNaming.DefaultPattern;
        string Original(string stem) => title + "/" + stem + ".cbz";
        Name("F02.01", "Vol.1-3", null, null, defaultPattern, Original("Vol.1-3"));
        Name("F02.02", "Vol.1+Vol.3", null, null, defaultPattern, Original("Vol.1+Vol.3"));
        Name("F02.03", "Omnibus 01", null, null, defaultPattern, Original("Omnibus 01"));
        Name("F02.04", "[Season 2] Ep.3", null, null, defaultPattern, Original("[Season 2] Ep.3"));
        Name("F02.05", "Ch.8 - [Season 2] Ep.3", null, "8", defaultPattern, Original("Ch.8 - [Season 2] Ep.3"));
        Name("F02.06", "C37v2", null, "37", defaultPattern, Original("C37v2"));
        Name("F02.07", "Ch.7 (v2)", null, "7", defaultPattern, Original("Ch.7 (v2)"));
        Name("F02.08", "Ch.7 Part 2", null, "7 Part 2", "{title}", Original("Ch.7 Part 2"));
        Name("F02.09", "Extra - Afterword", null, "Extra: Afterword", "{title}", Original("Extra - Afterword"));
        Name("F02.10", "Ch.7 Part 2", null, "7 Part 2", defaultPattern, Original("Harbor Tale - Ch.7 Part 2"));
        Name("F02.11", "Ch.5-10", null, null, defaultPattern, Original("Harbor Tale - Ch.5-10"));
        Name("F02.12", "Vol.2 Ch.7", "2", "7", "{title}", Original("Harbor Tale"));
        Name("F02.13", "Ch.8 - [Season 2] Ep.3", null, "8", defaultPattern, Original("Harbor Tale - Ch.9"),
            reviewed: [["", "9"]]);
        Name("F02.14", "Vol.1-3", null, null, defaultPattern, Original("Harbor Tale - Vol.4"), manualVolume: "4");
        Name("F02.15", "Vol.1-3 Ch.1-30", null, null, defaultPattern, Original("Vol.1-3 Ch.1-30"));
        Name("F02.16", "Ch.7#1", null, "7#1", "{title}", Original("Ch.7#1"));

        // F03: independent tokens do not imply membership.
        foreach (var (id, stem, chapter) in new[] {
            ("F03.01", "Ch.1+Vol.2", (string?)"1"),
            ("F03.02", "Ch.1 + Vol.2 Ch.3", (string?)null),
            ("F03.03", "Ch.1-3 + Vol.2", (string?)null)
        })
        {
            Case(id, stem, "raw claims retained; no volume membership, volume hint or exact coverage",
                () => {
                    var parsed = ReleaseNameParser.ParseStem(stem);
                    return parsed.Claims.Any(c => c.Kind == NumberingKind.Volume) &&
                        parsed.Claims.Any(c => c.Kind == NumberingKind.Chapter) &&
                        parsed.Claims.Where(c => c.Kind == NumberingKind.Chapter)
                            .All(c => c.VolumeScope is null && c.VolumeClaimOffset is null) &&
                        ReleaseNameParser.CompatibilityHints(stem + ".cbz", false) == (null, chapter) &&
                        ReleaseNameParser.CompatibilityHints(stem + ".cbz", true).Volume is null &&
                        ReleaseNameParser.DeclaredCoverageForPath(stem + ".cbz") is null &&
                        ReleaseNameParser.ExplicitChapterRange(stem) is null &&
                        ReleaseNameParser.ParseCoverageExpression(stem) is null;
                });
        }
        Hints("F03.04", "Vol.9/Ch.1+Vol.2.cbz", null, "1");
        Hints("F03.05", "Ch.7 (v02).cbz", "2", "7");
        Hints("F03.06", "Vol_02-Ch_0000.cbz", "2", "0");
        Case("F03.07", "Vol.1 Ch.1-3 + Vol.2 Ch.4", "chapters 1..3 in volume 1; chapter 4 in volume 2",
            () => ReleaseNameParser.ParseCoverageExpression("Vol.1 Ch.1-3 + Vol.2 Ch.4")?.SequenceEqual(
                new[] { new PublicationCoverageMember("1", "1"), new("1", "2"), new("1", "3"), new("2", "4") }) == true);

        // F04: clear lexical subtitles end numbering; keep genuine explicit ranges/scopes.
        void Subtitle(string id, string stem, string? volume, string? chapter, string subtitle, bool volumeTitle = false)
        {
            Case(id, stem, $"volume={volume ?? "unknown"}; chapter={chapter ?? "unknown"}; subtitle={subtitle}",
                () => {
                    var parsed = ReleaseNameParser.ParseStem(stem);
                    return ReleaseNameParser.CompatibilityHints(stem + ".cbz", false) == (volume, chapter) &&
                        (volumeTitle ? parsed.VolumeTitleCandidate : parsed.ChapterTitleCandidate) == subtitle &&
                        parsed.Claims.Count(c => c.Kind == NumberingKind.Volume) == (volume is null ? 0 : 1) &&
                        parsed.Claims.Count(c => c.Kind == NumberingKind.Chapter) == (chapter is null ? 0 : 1);
                });
        }
        Subtitle("F04.01", "Chapter 5 - Return to Volume 2", null, "5", "Return to Volume 2");
        Subtitle("F04.02", "Ch.5 Return to Volume 2", null, "5", "Return to Volume 2");
        Subtitle("F04.03", "Vol.1 Ch.5 - Return to Volume 2", "1", "5", "Return to Volume 2");
        Subtitle("F04.04", "Vol.2 - Return to Chapter 1", "2", null, "Return to Chapter 1", volumeTitle: true);
        Subtitle("F04.05", "Ch.5 - 10 Years Later", null, "5", "10 Years Later");
        Subtitle("F04.06", "Ch.7 - Blood #74", null, "7", "Blood #74");
        Hints("F04.07", "Ch.5 - Volume 2.cbz", null, null);

        // F05: an invalid explicit part must not silently become the base chapter.
        foreach (var (id, stem) in new[] {
            ("F05.01", "Ch.7#10000"), ("F05.02", "Ch.7 Part 10000"),
            ("F05.03", "Ch.7#invalid"), ("F05.04", "Ch.7#"),
            ("F05.05", "Ch.7#1.5"), ("F05.06", "Ch.7 Part 2.5")
        })
            Case(id, stem, "unresolved, diagnostic, no chapter hint (even for ordering), no coverage",
                () => {
                    var parsed = ReleaseNameParser.ParseStem(stem);
                    return parsed.Diagnostics.Length > 0 && parsed.Claims.Length > 0 &&
                        parsed.Claims.All(c => c.Confidence == NumberingConfidence.Unresolved) &&
                        ReleaseNameParser.CompatibilityHints(stem + ".cbz", false) == (null, null) &&
                        ReleaseNameParser.CompatibilityHints(stem + ".cbz", true) == (null, null) &&
                        ReleaseNameParser.DeclaredCoverageForPath(stem + ".cbz") is null;
                });
        Hints("F05.07", "Ch.7#9999.cbz", null, "7#9999");
        Hints("F05.08", "Ch.7 Part 9999.cbz", null, "7 Part 9999");
        Subtitle("F05.09", "Ch.7 - Part 10000", null, "7", "Part 10000");
        Subtitle("F05.10", "Ch.7 Part of the Story", null, "7", "Part of the Story");
        Hints("F05.11", "Harbor Tale/Harbor Tale 7#10000.cbz", null, null);

        // F06: a bundle title is not an individual chapter title.
        foreach (var (id, stem, expectedTitle, expectedWork) in new[] {
            ("F06.01", "Ch.5-10 - Reunion", "Reunion", ""),
            ("F06.02", "Harbor Tale Ch.5-10 - Reunion [Fixture]", "Reunion", "Harbor Tale"),
            ("F06.03", "Ch.5-10 - Reunion in Volume 2", "Reunion in Volume 2", "")
        })
            Case(id, stem, $"declared chapters 5..10; bundle title={expectedTitle}; work={expectedWork}; no single chapter or volume",
                () => {
                    var parsed = ReleaseNameParser.ParseStem(stem);
                    return parsed.BundleTitleCandidate == expectedTitle && parsed.ChapterTitleCandidate is null &&
                        parsed.VolumeTitleCandidate is null && parsed.SeriesTitleCandidate == expectedWork &&
                        ReleaseNameParser.CompatibilityHints(stem + ".cbz", false) == (null, null) &&
                        ReleaseNameParser.ExplicitChapterRange(stem)?.SequenceEqual(new[] { "5", "6", "7", "8", "9", "10" }) == true;
                });

        // F07: component observations only; no newly eligible physical slices.
        foreach (var (id, component, label) in new[] {
            ("F07.01", "Chapter Oneshot", "Oneshot"),
            ("F07.02", "Extra - Author Notes", "Extra: Author Notes"),
            ("F07.03", "Omake", "Omake"),
            ("F07.04", "Chapter One Shot", "Oneshot")
        })
            Case(id, component + "/", $"archive-folder named extra={label}; no integer or legacy physical member",
                () => {
                    var parsed = ReleaseNameParser.ParseArchiveFolder(component);
                    return parsed.Claims is [var claim] && claim.Extra?.CanonicalLabel == label &&
                        claim.Basis == NumberingBasis.ArchiveFolder && claim.Label is null && claim.Interval is null &&
                        claim.Confidence == NumberingConfidence.Explicit &&
                        component.Substring(claim.Offset, claim.Length) == claim.RawText &&
                        ReleaseNameParser.LegacyArchiveFolderMember(component) is null;
                });
        foreach (var (id, component) in new[] { ("F07.05", "Ch. Extra"), ("F07.06", "Extra"),
            ("F07.07", "001"), ("F07.08", "pages") })
            Case(id, component + "/", "unknown category/partition; no claim or physical member",
                () => ReleaseNameParser.ParseArchiveFolder(component).Claims.Length == 0 &&
                    ReleaseNameParser.LegacyArchiveFolderMember(component) is null);
        Case("F07.10", "Harbor Tale/Chapter Oneshot/Chapter Oneshot.cbz", "parent series and named chapter",
            () => SeriesSuggestions.ScanName("Harbor Tale/Chapter Oneshot/Chapter Oneshot.cbz", "intake") is
                { Title: "Harbor Tale", Chapter: "Oneshot" });
        Case("F07.11", "Chapter Oneshot.cbz", "named chapter without an inferred series in flat intake",
            () => SeriesSuggestions.ScanName("Chapter Oneshot.cbz", "intake") is { Title: null, Chapter: "Oneshot" });
        Case("F07.12", "Harbor Tale/A New Chapter Oneshot.cbz", "preserve a filename with independent title words",
            () => SeriesSuggestions.ScanName("Harbor Tale/A New Chapter Oneshot.cbz", "intake").Title == "A New Chapter Oneshot");

        // Explicitly accepted ambiguity / no-association cases; never treat
        // null compatibility hints as failures when evidence is insufficient.
        Hints("A01", "Kaiju No. 8.cbz", null, null);
        Hints("A02", "12 Years Apart.cbz", null, null);
        Hints("A03", "2.5 Dimensional Seduction.cbz", null, null);
        Hints("A04", "Harbor Tale (2021-2022) [1920x1080].cbz", null, null);
        Hints("A05", "[Season 2] Ep.3.cbz", null, null);
        Hints("A06", "Omnibus 01.cbz", null, null);
        Hints("A07", "Vol.1-3 Ch.1-30.cbz", null, null);
        Hints("A08", "Vol.1-3/Ch.4.cbz", null, "4");
        Case("A09", "Vol.3/Ch.7 (v02).cbz", "volume=3 provisional; chapter=7; retain competing volume=2; no resolved membership",
            () => {
                const string path = "Vol.3/Ch.7 (v02).cbz";
                var parsed = ReleaseNameParser.ParsePathStem(path);
                return ReleaseNameParser.CompatibilityHints(path, false) == ("3", "7") &&
                    ReleaseNameParser.CompatibilityHints(path, true) == ("3", "7") &&
                    parsed.VolumeContextConflict is { Ancestor.Label.Value: "3", Filename.Label.Value: "2" } &&
                    parsed.AmbiguousVolumeTags.Single().RawText == "(v02)" &&
                    parsed.Diagnostics.Any(d => d.Code == ParseDiagnosticCode.ConflictingVolumeContext) &&
                    parsed.Claims is [{ Kind: NumberingKind.Chapter, Namespace: NumberingNamespace.Unknown, VolumeScope: null }] &&
                    ReleaseNameParser.DeclaredCoverageForPath(path) is null;
            });
        Hints("A10", "Ch.7 (v2).cbz", null, "7");
        Hints("A11", "Ch.10-5.cbz", null, null);
        Hints("A12", "Ch.5-10-12.cbz", null, null);
        Hints("A13", "Ch.5-10 Years Later.cbz", null, null);
        Hints("A14", "Ch.1+Ch.3.cbz", null, null);
        Hints("A15", "Ch.6.05-6.5.cbz", null, null);
        Hints("A16", "Harbor Tale 05.cbz", null, null);
        Hints("A17", "Harbor Tale/Harbor Tale 05.cbz", null, "5");
        Hints("A18", "Vol.3/Ch.10-5.cbz", "3", null);
        Hints("A19", "Vol.1 Vol.2 Ch.3.cbz", null, "3");
        Hints("A20", "Ch.1, 2021.cbz", null, null);
        Case("A21", "[Season 2] Ep.3", "season=2, episode=3, no absolute chapter",
            () => ReleaseNameParser.ParseStem("[Season 2] Ep.3") is { Claims.Length: 0, SeasonAliases: [var alias] } &&
                alias.Season?.Value == "2" && alias.Episode?.Value == "3" && alias.AbsoluteChapterClaimOffset is null);
        Case("A22", "Omnibus 01", "edition unit=1; no original-volume or chapter claim",
            () => ReleaseNameParser.ParseStem("Omnibus 01").Claims is
                [{ Kind: NumberingKind.EditionUnit, Label.Value: "1", VolumeScope: null }]);
        Case("A23", "Ch.7 (v2)", "chapter=7; ambiguous volume/revision tag retained",
            () => ReleaseNameParser.ParseStem("Ch.7 (v2)") is { AmbiguousVolumeTags.Length: 1, Claims: [var claim] } &&
                claim.Label?.Value == "7" && claim.VolumeScope is null);
        Case("A24", "Vol.1-3 Ch.1-30", "two independent intervals; no chapter membership",
            () => ReleaseNameParser.ParseStem("Vol.1-3 Ch.1-30").Claims is [var volume, var chapter] &&
                volume.Interval?.DeclaredMembers().Length == 3 && chapter.Interval?.DeclaredMembers().Length == 30 &&
                chapter.VolumeScope is null && ReleaseNameParser.DeclaredCoverageForPath("Vol.1-3 Ch.1-30.cbz") is null);
        Case("A25", "Ch.6.05-6.5", "exact decimal endpoints only; no exact coverage",
            () => ReleaseNameParser.ParseStem("Ch.6.05-6.5").Claims is [var claim] &&
                claim.Interval?.DeclaredMembers().Select(x => x.Value).SequenceEqual(new[] { "6.05", "6.5" }) == true &&
                ReleaseNameParser.DeclaredCoverageForPath("Ch.6.05-6.5.cbz") is null);
        Case("A26", "Ch.1+Ch.3", "explicit sparse members 1 and 3; never fill hole 2",
            () => ReleaseNameParser.DeclaredCoverageForPath("Ch.1+Ch.3.cbz")?.SequenceEqual(
                new[] { new PublicationCoverageMember(null, "1"), new(null, "3") }) == true);

        // Keep observed labels separate from the numbering scheme. The
        // owner's reset/continuation heuristic requires later archive and
        // sibling evidence and manual validation (T04–T06).
        foreach (var (id, stem, v, label) in new[] {
            ("N01", "Vol.1 Ch.1", "1", "1"),
            ("N02", "Vol.2 Ch.1", "2", "1"),
            ("N03", "Vol.2 Ch.12", "2", "12"),
            ("N04", "Vol.3 Ch.1", "3", "1"),
            ("N05", "Vol.3 Ch.25", "3", "25")
        })
            Case(id, stem, $"volume={v}; observed chapter={label}; no inferred absolute/local namespace",
                () => ReleaseNameParser.ParseStem(stem).Claims.Single(c => c.Kind == NumberingKind.Chapter) is
                    { Namespace: NumberingNamespace.Unknown } claim && claim.Label?.Value == label && claim.VolumeScope?.Value == v);
        Case("N06", "Vol.2/Ch.1.cbz", "parent volume=2, observed chapter=1, scheme unresolved",
            () => ReleaseNameParser.CompatibilityHints("Vol.2/Ch.1.cbz", false) == ("2", "1") &&
                ReleaseNameParser.ParsePathStem("Vol.2/Ch.1.cbz").Claims.Single().Namespace == NumberingNamespace.Unknown);
        Case("N07", "Vol.2 Ch.1 - [Season 2] Ep.0", "explicit absolute alias remains distinct from ordinary volume scope",
            () => ReleaseNameParser.ParseStem("Vol.2 Ch.1 - [Season 2] Ep.0").Claims.Single(c => c.Kind == NumberingKind.Chapter).Namespace == NumberingNamespace.Absolute);
        Hints("F01.08", "12. (C101) [Fixture Creator] Harbor Tale Ch.5.cbz", null, "5");
        Name("F02.17", "Vol.1-3", null, null, "{title} - {original}", Original("Harbor Tale - Vol.1-3"));
        Name("F02.18", "C37v2", null, "37", "{title} - {original}", Original("Harbor Tale - C37v2"));
        Name("F02.19", "Vol.1 Ch.1+Ch.2 + Vol.2 Ch.3", null, null, defaultPattern,
            Original("Harbor Tale - Vol.1 Ch.1-2 + Vol.2 Ch.3"));
        Name("F02.20", "Vol.1 Ch.1+Ch.2 + Vol.2 Ch.3", null, null, "{title}",
            Original("Vol.1 Ch.1+Ch.2 + Vol.2 Ch.3"));
        Case("F07.09", "Chapter Oneshot/", "named extra raw observation and no legacy physical member",
            () => ReleaseNameParser.ParseArchiveFolder("Chapter Oneshot").Claims is [{ RawText: "Chapter Oneshot", Offset: 0, Length: 15 }] &&
                ReleaseNameParser.LegacyArchiveFolderMember("Chapter Oneshot") is null);

        Console.WriteLine($"T02 audit regression: {total - failed}/{total} passed, {failed} failed.");
        if (failed != 0) throw new InvalidOperationException($"{failed} audit regression cases failed");
    }

    private static string Describe(string id, string input)
    {
        var archive = id.StartsWith("F07.", StringComparison.Ordinal);
        var path = input.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase) ? input : input + ".cbz";
        var component = archive ? input.TrimEnd('/') : Path.GetFileNameWithoutExtension(path);
        var parsed = archive ? ReleaseNameParser.ParseArchiveFolder(component) : ReleaseNameParser.ParsePathStem(path);
        var hints = archive ? default : ReleaseNameParser.CompatibilityHints(path, false);
        var sorting = archive ? default : ReleaseNameParser.CompatibilityHints(path, true);
        var bundleProperty = typeof(ParsedReleaseName).GetProperty("BundleTitleCandidate");
        var snapshot = new
        {
            source = archive ? "archive-folder" : "filename/path",
            hints = archive ? null : new { volume = hints.Volume, chapter = hints.Chapter },
            sorting = archive ? null : new { volume = sorting.Volume, chapter = sorting.Chapter },
            claims = parsed.Claims.Select(c => new
            {
                kind = c.Kind.ToString(),
                label = c.Label?.Value,
                range = c.Interval is { } interval ? interval.First.Value + ".." + interval.Last.Value : null,
                part = c.Part?.CanonicalSuffix,
                extra = c.Extra?.CanonicalLabel,
                edition = c.EditionKind?.ToString(),
                scope = c.VolumeScope?.Value,
                confidence = c.Confidence.ToString(),
                basis = c.Basis.ToString(),
                raw = c.RawText
            }),
            titles = new
            {
                work = parsed.SeriesTitleCandidate,
                chapter = parsed.ChapterTitleCandidate,
                volume = parsed.VolumeTitleCandidate,
                bundle = bundleProperty?.GetValue(parsed) as string,
                bundleSupported = bundleProperty is not null
            },
            diagnostics = parsed.Diagnostics.Select(d => d.Code.ToString()),
            ambiguous = parsed.AmbiguousVolumeTags.Select(t => t.RawText),
            volumeConflict = parsed.VolumeContextConflict is { } conflict ? new { parent = conflict.Ancestor.RawText,
                suffix = conflict.Filename.RawText } : null,
            aliases = parsed.SeasonAliases.Select(a => new { season = a.Season?.Value, episode = a.Episode?.Value, absoluteOffset = a.AbsoluteChapterClaimOffset }),
            annotations = parsed.ReleaseAnnotations.Select(a => new { kind = a.Kind.ToString(), raw = a.RawText, value = a.Value }),
            declaredCoverage = archive ? null : ReleaseNameParser.DeclaredCoverageForPath(path),
            explicitRange = archive ? null : ReleaseNameParser.ExplicitChapterRange(component),
            reviewedCoverage = id.StartsWith("F03.", StringComparison.Ordinal) ? ReleaseNameParser.ParseCoverageExpression(component) : null,
            legacyPhysical = archive ? ReleaseNameParser.LegacyArchiveFolderMember(component) : null
        };
        return System.Text.Json.JsonSerializer.Serialize(snapshot);
    }
}
