using MangaOrganizer.Server;

if (args.Contains("--audit-only", StringComparer.Ordinal)) { AuditRegression.Run(); return; }
if (args.Contains("--scan-reuse", StringComparer.Ordinal)) { ScanReuseRegression.Run(); return; }

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static NumberingClaim Claim(string stem, NumberingKind kind = NumberingKind.Chapter)
{
    var parsed = ReleaseNameParser.ParseStem(stem);
    var claim = parsed.Claims.Single(item => item.Kind == kind);
    Check(stem.Substring(claim.Offset, claim.Length) == claim.RawText, "Raw offset: " + stem);
    return claim;
}

static void Hints(string path, string? volume, string? chapter, bool sort = false)
{
    var actual = ReleaseNameParser.CompatibilityHints(path, sort);
    Check(actual == (volume, chapter), $"Hints for {path}: expected ({volume}, {chapter}), got {actual}");
}

static void Invalid(string stem, ParseDiagnosticCode code)
{
    var parsed = ReleaseNameParser.ParseStem(stem);
    Check(parsed.Diagnostics.Any(item => item.Code == code), $"Missing {code}: {stem}");
    Check(parsed.Claims.All(item => item.Confidence == NumberingConfidence.Unresolved), "Unsafe claim: " + stem);
    Hints(stem + ".cbz", null, null);
    Hints(stem + ".cbz", null, null, sort: true);
    Check(ReleaseNameParser.ExplicitChapterRange(stem) is null, "Unsafe range: " + stem);
}

// P01/P02: equality and ordering are exact, with separate raw spelling.
var label = Claim("Series Ch.006.50");
Check(label.RawLabel == "006.50" && label.Label?.Value == "6.5", "Raw/normalized label");
Check(label.Label == NumericPublicationLabel.Parse("6.5"), "Equivalent zero spelling");
Check(label.Label != NumericPublicationLabel.Parse("6.05"), "Distinct decimal identity");
var sorted = new[] { "7", "6.5", "6.05", "6.1", "6", "6.005" }
    .Select(value => NumericPublicationLabel.Parse(value)!).Order().Select(value => value.Value);
Check(sorted.SequenceEqual(new[] { "6", "6.005", "6.05", "6.1", "6.5", "7" }), "Exact ordering");
Check(Claim("Vol.0", NumberingKind.Volume).Namespace == NumberingNamespace.Edition, "Volume scope");
Hints("Series/Ch.0.cbz", null, "0");
Hints("Series/Vol.0.cbz", "0", null);
Hints("Series/Vol.2.5.cbz", "2.5", null);
Hints("Series/000.cbz", null, "0");

// P03/P06: declared interval claims, not single chapters or page boundaries.
var range = Claim("Series ch36-40 [Group]").Interval!;
Check(range.RawFirst == "36" && range.RawLast == "40", "Raw range endpoints");
Check(range.DeclaredMembers().Select(item => item.Value).SequenceEqual(new[] { "36", "37", "38", "39", "40" }), "Declared members");
foreach (var extension in new[] { ".cbz", ".rar" })
{
    Hints("Series ch36-40 [Group]" + extension, null, null);
    Hints("Series ch36-40 [Group]" + extension, null, "36", sort: true);
}
foreach (var separator in new[] { "-", " - ", "–", "—" })
{
    var stem = "Vol.02 Ch.5" + separator + "10";
    Hints(stem + ".cbz", "2", null);
    Hints(stem + ".cbz", "2", "5", sort: true);
    Check(ReleaseNameParser.ExplicitChapterRange(stem)!.SequenceEqual(
        new[] { "5", "6", "7", "8", "9", "10" }), "Existing archive filename range");
}
Hints("Vol.2/Ch.5-10 - Reunion.cbz", "2", null);
Check(ReleaseNameParser.ExplicitChapterRange("Ch.5-10 - Reunion")?.Length == 6, "Bundle title");
Check(ReleaseNameParser.ExplicitChapterRange("Ch.1-500")?.Length == 500, "Expansion bound");

// P07: retain decimal interval endpoints without inventing members.
foreach (var stem in new[] { "Ch.5.5-10", "Ch.6.05-6.5", "Ch.5-6.5" })
{
    var interval = Claim(stem).Interval!;
    Check(!interval.HasWholeNumberSyntax && interval.DeclaredMembers().Length == 2, "Decimal endpoints");
    Hints(stem + ".cbz", null, null);
    Hints(stem + ".cbz", null, interval.First.Value, sort: true);
    Check(ReleaseNameParser.ExplicitChapterRange(stem) is null, "No legacy integer expansion");
}

// P12: invalid expressions do not produce a range start or a single hint.
Invalid("Ch.5-2", ParseDiagnosticCode.ReversedOrEmptyRange);
Invalid("Ch.1-1", ParseDiagnosticCode.ReversedOrEmptyRange);
Invalid("Ch.1-501", ParseDiagnosticCode.RangeTooLarge);
Invalid("Ch.1-99999999", ParseDiagnosticCode.InvalidLabel);
Invalid("Ch.1-3-5", ParseDiagnosticCode.ChainedRange);
Invalid("Ch.1.2.3", ParseDiagnosticCode.InvalidLabel);
Invalid("Ch.1..2", ParseDiagnosticCode.InvalidLabel);
Invalid("Ch.1.1234567", ParseDiagnosticCode.InvalidLabel);
Invalid("Ch.5-10 Years Later", ParseDiagnosticCode.AmbiguousNumericSuffix);
Invalid("Ch.1 & unknown", ParseDiagnosticCode.CompoundExpression);
Invalid("Ch.1-10,", ParseDiagnosticCode.CompoundExpression);
Hints("Vol.1 Ch.1 Ch.2.cbz", "1", null);
Hints("Vol.1 Vol.2 Ch.3.cbz", null, "3");
Hints("Series/Vol.1-3/Ch.4.cbz", null, "4");
Hints("Series/Vol.9/Vol.1-3 Ch.4.cbz", null, "4");
Hints("Vol.1-3 Ch.1-30.cbz", null, null);
Hints("Vol.1-3 Ch.1-30.cbz", "1", "1", sort: true);

// P13 / E19-E23: preserve T02A numeric subtitle behavior.
foreach (var (stem, expected, title) in new[]
{
    ("Chapter 154 - 15-Year Lie", "154", "15-Year Lie"),
    ("Ch.5 - 10 Years Later", "5", "10 Years Later"),
    ("Ch.6.5 - 2 Years Later", "6.5", "2 Years Later"),
    ("Ch.12 - 2020 Vision", "12", "2020 Vision"),
    ("Ch.7 — 3 Étoiles", "7", "3 Étoiles"),
})
{
    var parsed = ReleaseNameParser.ParseStem(stem);
    Check(parsed.ChapterTitleCandidate == title, "Numeric subtitle: " + stem);
    Hints("Series/Volume 16/" + stem + ".cbz", "16", expected);
    Check(ReleaseNameParser.ExplicitChapterRange(stem) is null, "Subtitle is not coverage");
}
Hints("Series Ch.006.50 (2021) [Group].cbz", null, "6.5");
Hints("Series Ch.7 (v2).cbz", null, "7");
Hints("Kaiju No. 8.cbz", null, null);
Hints("12 Years Apart.cbz", null, null);
Hints("T1.1920px.cbz", null, null);
Hints("Series/Vol.3/Ch.10-5.cbz", "3", null);

// P25: raw Unicode, component-relative offsets and a hard input limit.
var unicode = Claim("日本語 Chapitre\u202f006.50 — 3 Étoiles");
Check(unicode.RawText == "Chapitre\u202f006.50" && unicode.Label?.Value == "6.5", "Unicode observation");
var ancestor = ReleaseNameParser.ParseStem("Tome 002", NumberingBasis.AncestorFolder);
Check(ancestor.Claims.Single().Basis == NumberingBasis.AncestorFolder, "Ancestor provenance");
var oversized = new string('0', 5000);
Check(ReleaseNameParser.ParseStem("Ch." + oversized).Diagnostics.Single().Code == ParseDiagnosticCode.InputTooLong, "Bounded input");
Hints("Vol.2/Ch." + oversized + ".cbz", null, null);
Console.WriteLine("T02 first-slice typed parser and compatibility smoke assertions passed.");

// P04/P05: a complete, padded parenthesized volume token is contextual;
// short revision tags are not silently promoted to edition volumes.
foreach (var (stem, volume, chapter) in new[]
{
    ("c001-011 (v01)", "1", (string?)null),
    ("c001-008 (v01)", "1", (string?)null),
    ("c007 (v02)", "2", "7"),
    ("Ch.5 [Volume 3]", "3", "5"),
    ("[Ch.4]", (string?)null, "4"),
})
{
    Hints("Series/" + stem + ".cbz", volume, chapter);
    var result = ReleaseNameParser.ParseStem(stem);
    foreach (var item in result.Claims)
        Check(stem.Substring(item.Offset, item.Length) == item.RawText, "Enclosed raw offset: " + stem);
    if (volume is not null)
    {
        var scoped = result.Claims.Single(item => item.Kind == NumberingKind.Chapter);
        Check(scoped.VolumeScope?.Value == volume && scoped.VolumeClaimOffset.HasValue, "Contextual volume scope");
    }
}
Check(ReleaseNameParser.ExplicitChapterRange("c001-011 (v01)")?.Length == 11, "P04 legacy range");
foreach (var stem in new[] { "Ch.7 (v2)", "Ch.7 [v2]", "Ch.7 [v02]", "Vol.3 Ch.7 (v02)" })
{
    var result = ReleaseNameParser.ParseStem(stem);
    Check(result.AmbiguousVolumeTags.Length == 1 &&
        result.Diagnostics.Any(item => item.Code == ParseDiagnosticCode.AmbiguousVolumeOrRevision), "Revision ambiguity");
}
Hints("Series/Vol.4/Ch.7 (v2).cbz", "4", "7");
Hints("Vol.3 Ch.7 (v02).cbz", "3", "7");
// Owner-approved A09: explicit parent is a provisional hint, not a verified mapping.
Hints("Series/Vol.3/Ch.7 (v02).cbz", "3", "7");
Hints("Series/Vol.2/Ch.7 (v02).cbz", "2", "7");
Hints("Series [Group Ch.9].cbz", null, null);
Hints("Series [Vol.2 Digital].cbz", null, null);

// P08: retain each compound member and its exact delimiter, without
// expanding missing labels or exposing a first/last-only compatibility hint.
foreach (var (stem, expected, separators) in new[]
{
    ("Ch.1-10, 13", new[] { "1","2","3","4","5","6","7","8","9","10","13" }, new[] { ", " }),
    ("Ch.1+Ch.3+Ch.3.5", new[] { "1","3","3.5" }, new[] { "+","+" }),
    ("Ch.1 & 2", new[] { "1","2" }, new[] { " & " }),
    ("Ch.1, 3-5", new[] { "1","3","4","5" }, new[] { ", " }),
})
{
    var result = ReleaseNameParser.ParseStem(stem);
    Check(result.Diagnostics.Length == 0, "Valid list diagnostic: " + stem);
    var labels = result.Claims.SelectMany(item => item.Interval?.DeclaredMembers() ??
        (item.Label is { } value ? new[] { value } : [])).Select(item => item.Value);
    Check(labels.SequenceEqual(expected), "Compound members: " + stem);
    Check(result.Claims.Skip(1).Select(item => item.RawJoinBefore).SequenceEqual(separators), "Raw list joins: " + stem);
    foreach (var item in result.Claims)
        Check(stem.Substring(item.Offset, item.Length) == item.RawText, "Member raw offset: " + stem);
    Hints(stem + ".cbz", null, null);
    Hints(stem + ".cbz", null, null, sort: true);
    Check(ReleaseNameParser.ExplicitChapterRange(stem) is null, "Compound is not one legacy interval");
    Check(ReleaseNameParser.BlocksBareChapter("Series " + stem + ".cbz"), "No bare fallback");
    Check(ReleaseNameParser.CompoundTitle("Series " + stem + " [Group]") == "Series", "Compound grouping prefix");
}

foreach (var stem in new[] { "Vol.1-3", "v01-v03", "T01 à T03", "T01 to T03" })
{
    var interval = Claim(stem, NumberingKind.Volume).Interval!;
    Check(interval.First.Value == "1" && interval.Last.Value == "3", "Repeated/localized range: " + stem);
    Hints(stem + ".cbz", null, null);
    Hints(stem + ".cbz", "1", null, sort: true);
    Hints(stem + "/Ch.5.cbz", null, "5");
    Check(ReleaseNameParser.CompoundTitle(stem) == "", "Collection folder, not title");
}
var volumeList = ReleaseNameParser.ParseStem("Vol.1+Vol.3");
Check(volumeList.Claims.Select(item => item.Label?.Value).SequenceEqual(new[] { "1", "3" }), "Independent volumes");
Hints("Vol.1+Vol.3.cbz", null, null);
Hints("Vol.1+Vol.3/Ch.4.cbz", null, "4");
foreach (var stem in new[] { "Vol.1-3 Ch.1-30", "Vol.1+Vol.3 Ch.1-30", "Vol.1 Ch.1 Vol.2 Ch.3" })
{
    var parsed = ReleaseNameParser.ParseStem(stem);
    Check(parsed.Claims.Where(item => item.Kind == NumberingKind.Chapter).All(item => item.VolumeScope is null),
        "Aggregate claims are not scoped: " + stem);
    Check(ReleaseNameParser.ExplicitChapterRange(stem) is null, "No aggregate filename expansion");
}
var qualified = ReleaseNameParser.ParseStem("Vol.1 Ch.1-6 + Vol.2 Ch.7-12");
var scopedChapters = qualified.Claims.Where(item => item.Kind == NumberingKind.Chapter).ToArray();
Check(scopedChapters.Length == 2 && scopedChapters[0].VolumeScope?.Value == "1" &&
    scopedChapters[1].VolumeScope?.Value == "2", "P11 distinct scopes");
foreach (var item in scopedChapters)
    Check(qualified.Claims.Any(volume => volume.Kind == NumberingKind.Volume && volume.Offset == item.VolumeClaimOffset),
        "Scope links to original volume observation");
Hints(qualified.OriginalStem + ".cbz", null, null);
Hints(qualified.OriginalStem + ".cbz", null, null, sort: true);
Check(ReleaseNameParser.ExplicitChapterRange(qualified.OriginalStem) is null, "No flattened multivolume map");
Check(ReleaseNameParser.CompoundTitle("Series " + qualified.OriginalStem) == "Series", "Qualified grouping prefix");
var bounded = ReleaseNameParser.ParseStem("Ch.1-500, 501");
Check(bounded.Diagnostics.Any(item => item.Code == ParseDiagnosticCode.CompoundTooLarge), "Total list expansion bound");
Check(bounded.Claims.All(item => item.Confidence == NumberingConfidence.Unresolved), "No partial over-limit claim");
Hints("Ch.1-500, 501.cbz", null, null);
Hints("Ch.1+Ch.3-2.cbz", null, null);
Invalid("Ch.1 - 3 to 5", ParseDiagnosticCode.ChainedRange);
Invalid("Ch.1 & 2 Years Later", ParseDiagnosticCode.CompoundExpression);
Invalid("Ch.1, 2021", ParseDiagnosticCode.CompoundExpression);
Hints("Ch.1, 3.2px.cbz", null, null);
Hints("Ch.1-Vol.3.cbz", null, null);
Console.WriteLine("T02 compound numbering and qualified scope smoke assertions passed.");


// P16/P27: a part is a separate typed identity, never a decimal suffix.
foreach (var (stem, baseLabel, partKind, canonical, rawPart) in new[]
{
    ("Ch.7a", "7", ChapterPartKind.Letter, "a", "a"),
    ("Ch.7b", "7", ChapterPartKind.Letter, "b", "b"),
    ("Ch.7 Part 02", "7", ChapterPartKind.Ordinal, " Part 2", " Part 02"),
    ("Ch.7 Part 10", "7", ChapterPartKind.Ordinal, " Part 10", " Part 10"),
    ("Ch.020#1", "20", ChapterPartKind.HashOrdinal, "#1", "#1"),
    ("Ch.7.1 Part 2", "7.1", ChapterPartKind.Ordinal, " Part 2", " Part 2"),
})
{
    var claim = Claim(stem);
    Check(claim.Label?.Value == baseLabel && claim.Part?.Kind == partKind, "Separate part identity: " + stem);
    var part = claim.Part ?? throw new InvalidOperationException("Missing part: " + stem);
    Check(part.CanonicalSuffix == canonical && part.RawText == rawPart, "Part spelling: " + stem);
    Check(stem.Substring(claim.Offset, claim.Length) == claim.RawText, "Part raw offset: " + stem);
    Hints(stem + ".cbz", null, baseLabel + canonical);
    Check(ReleaseNameParser.BlocksBareChapter(stem + ".cbz"), "Part blocks bare chapter fallback");
    Check(ReleaseNameParser.CompoundTitle("Series " + stem) == "Series", "Part title extraction");
}
var partOrder = new[] { "7 Part 10", "7.1 Part 10", "7b", "7.1", "7 Part 2", "7a", "7", "7#1", "7.1 Part 2" }
    .OrderBy(PublicationChapterOrdering.SortKey, StringComparer.Ordinal).ToArray();
Check(partOrder.SequenceEqual(new[] { "7", "7#1", "7a", "7b", "7 Part 2", "7 Part 10", "7.1", "7.1 Part 2", "7.1 Part 10" }),
    "Exact decimal and natural part order");
Check(string.CompareOrdinal(PublicationChapterOrdering.SortKey("7 Part 2"),
    PublicationChapterOrdering.SortKey("7 Part 10")) < 0, "Ordinal part order");
foreach (var (raw, canonical) in new[]
{
    ("007.50 Part 02", "7.5 Part 2"),
    ("020#01", "20#1"),
    ("007.50A", "7.5a"),
    ("SideStory", "Side Story"),
    ("One Shot", "Oneshot"),
    ("Extra: Afterword", "Extra: Afterword"),
})
    Check(PublicationChapterOrdering.CanonicalLabel(raw) == canonical, "Canonical chapter label: " + raw);
Invalid("Ch.7a-8", ParseDiagnosticCode.AmbiguousNumericSuffix);
Invalid("Ch.7 Part 2-8", ParseDiagnosticCode.AmbiguousNumericSuffix);
foreach (var stem in new[] { "Ch.7a+Ch.7b", "Ch.7 Part 2+Ch.7 Part 10" })
{
    var parsed = ReleaseNameParser.ParseStem(stem);
    Check(parsed.Diagnostics.Length == 0 && parsed.Claims.Length == 2, "Compound parts: " + stem);
    Check(parsed.Claims.All(item => item.Part is not null), "Each list member retains its own part: " + stem);
    Check(parsed.Claims[1].RawJoinBefore == "+", "Compound part delimiter: " + stem);
    Check(ReleaseNameParser.CompoundTitle("Series " + stem) == "Series", "Compound part title: " + stem);
}


// P17/P27: named extras are typed, stable labels, not fabricated numbers.
foreach (var (stem, kind, canonical) in new[]
{
    ("Special", NamedExtraKind.Special, "Special"),
    ("SideStory", NamedExtraKind.SideStory, "Side Story"),
    ("Side Story", NamedExtraKind.SideStory, "Side Story"),
    ("Extra: Afterword", NamedExtraKind.Extra, "Extra: Afterword"),
    ("Extra - Afterword", NamedExtraKind.Extra, "Extra: Afterword"),
    ("Extra - Afterword", NamedExtraKind.Extra, "Extra: Afterword"),
    ("Prologue", NamedExtraKind.Prologue, "Prologue"),
    ("Epilogue", NamedExtraKind.Epilogue, "Epilogue"),
    ("Bonus", NamedExtraKind.Bonus, "Bonus"),
    ("Omake", NamedExtraKind.Omake, "Omake"),
    ("Oneshot", NamedExtraKind.Oneshot, "Oneshot"),
    ("Interlude", NamedExtraKind.Interlude, "Interlude"),
    ("Afterword", NamedExtraKind.Afterword, "Afterword"),
})
{
    var parsed = ReleaseNameParser.ParseStem(stem);
    var claim = parsed.Claims.Single();
    var extraLabel = claim.Extra ?? throw new InvalidOperationException("Missing named extra: " + stem);
    Check(extraLabel.Kind == kind && extraLabel.CanonicalLabel == canonical, "Named extra: " + stem);
    Check(claim.Label is null && claim.Interval is null, "Extra is not a numeric chapter");
    Check(stem.Substring(claim.Offset, claim.Length) == claim.RawText, "Extra raw offset: " + stem);
    Hints(stem + ".cbz", null, canonical);
    Check(ReleaseNameParser.BlocksBareChapter(stem + ".cbz"), "Extra blocks guessed chapter one");
    Check(ReleaseNameParser.CompoundTitle(stem) == "", "Standalone extra is not a work title");
}
foreach (var (stem, expectedCount) in new[]
{
    ("Ghost Sweeper Mikami v01 c01-08 + Special", 8),
    ("Ghost Sweeper Mikami v39 c383-389 + SideStory", 7),
})
{
    var parsed = ReleaseNameParser.ParseStem(stem);
    var extra = parsed.Claims.Single(item => item.Extra is not null);
    var chapter = parsed.Claims.Single(item => item.Interval is not null);
    Check(extra.RawJoinBefore == " + " && extra.VolumeScope?.Value == parsed.Claims.First(item => item.Kind == NumberingKind.Volume).Label?.Value,
        "Extra follows and inherits the explicit volume scope: " + stem);
    Check(chapter.Interval!.DeclaredMembers().Length == expectedCount, "Bundle range remains intact: " + stem);
    Check(ReleaseNameParser.ExplicitChapterRange(stem)?.Length == expectedCount, "Named extra does not suppress numeric range: " + stem);
    Check(ReleaseNameParser.CompoundTitle(stem) == "Ghost Sweeper Mikami", "Bundle title prefix: " + stem);
    Hints(stem + ".cbz", parsed.Claims.First(item => item.Kind == NumberingKind.Volume).Label?.Value, null);
}
var ordinary = ReleaseNameParser.ParseStem("Series Special Edition");
Check(ordinary.Claims.Length == 0, "Named extra words in prose are not parsed");
var multipleExtras = ReleaseNameParser.ParseStem("Ghost Sweeper Mikami v01 c01-08 + Special+SideStory");
Check(multipleExtras.Claims.Count(item => item.Extra is not null) == 2 &&
    multipleExtras.Claims.Where(item => item.Extra is not null).All(item => item.VolumeScope?.Value == "1"),
    "Multiple named extras retain separate claims and volume scope");
Check(ReleaseNameParser.ExplicitChapterRange(multipleExtras.OriginalStem)?.Length == 8,
    "Multiple extras preserve the numeric range");
var extraOrder = new[] { "Special", "Extra: Afterword", "Prologue", "Afterword" }
    .OrderBy(PublicationChapterOrdering.SortKey, StringComparer.Ordinal).ToArray();
Check(extraOrder.SequenceEqual(new[] { "Afterword", "Extra: Afterword", "Prologue", "Special" }),
    "Named extras have deterministic fallback order");
var malformedExtra = ReleaseNameParser.ParseStem("Ch.1-8 + Special Edition");
Check(malformedExtra.Claims.All(item => item.Confidence == NumberingConfidence.Unresolved),
    "Unrecognized prose after a compound delimiter remains unresolved");
Console.WriteLine("T02 chapter parts, named extras and ordering smoke assertions passed.");


// P18: preserve the explicit absolute label and the independent season alias.
foreach (var (stem, absolute, season, episode, subtitle) in new[]
{
    ("Tower of God Ch. 001 - [Season 1] Ep. 0", "1", "1", "0", (string?)null),
    ("Tower of God Ch. 002 - [Season 1] Ep. 1 - 1F.Headon's Floor", "2", "1", "1", "1F.Headon's Floor"),
    ("Series Ch.10 - Season 2 Episode 3 - Blood #74 [Fixed]", "10", "2", "3", "Blood #74"),
})
{
    var parsed = ReleaseNameParser.ParseStem(stem);
    var chapter = parsed.Claims.Single();
    var alias = parsed.SeasonAliases.Single();
    Check(chapter.Kind == NumberingKind.Chapter && chapter.Label?.Value == absolute &&
        chapter.Namespace == NumberingNamespace.Absolute, "Absolute chapter: " + stem);
    Check(alias.Season?.Value == season && alias.Episode?.Value == episode &&
        alias.Namespace == NumberingNamespace.Season && alias.AbsoluteChapterClaimOffset == chapter.Offset,
        "Season-relative alias and explicit link: " + stem);
    Check(stem.Substring(alias.Offset, alias.Length) == alias.RawText, "Alias raw offset: " + stem);
    Check(parsed.ChapterTitleCandidate == subtitle, "Season subtitle: " + stem);
    Check(parsed.Diagnostics.Length == 0, "Valid season alias diagnostic: " + stem);
    Hints(stem + ".cbz", null, absolute);
    Check(ReleaseNameParser.CompoundTitle(stem) == (stem.StartsWith("Tower") ? "Tower of God" : "Series"),
        "Season alias grouping: " + stem);
}
foreach (var stem in new[] { "[Season 2] Ep.0", "Season 02 Episode 000", "[Season 2 Ep.0]" })
{
    var parsed = ReleaseNameParser.ParseStem(stem);
    var alias = parsed.SeasonAliases.Single();
    Check(parsed.Claims.Length == 0 && alias.Season?.Value == "2" && alias.Episode?.Value == "0" &&
        alias.AbsoluteChapterClaimOffset is null && alias.Confidence == NumberingConfidence.Explicit, "Season-only reference: " + stem);
    Hints(stem + ".cbz", null, null);
    Hints(stem + ".cbz", null, null, sort: true);
    Check(ReleaseNameParser.BlocksBareChapter(stem + ".cbz"), "No season-to-absolute fallback");
    Check(ReleaseNameParser.CompoundTitle(stem) == "", "Season-only label is not a work");
}
Hints("Series Ep.3.cbz", null, "3"); // Existing unscoped episode marker.
var conflictingAliases = ReleaseNameParser.ParseStem("Ch.8 - [Season 1] Ep.0 - [Season 2] Ep.0");
Check(conflictingAliases.SeasonAliases.Length == 2 &&
    conflictingAliases.SeasonAliases.All(item => item.AbsoluteChapterClaimOffset is null) &&
    conflictingAliases.Diagnostics.Any(item => item.Code == ParseDiagnosticCode.AmbiguousSeasonEpisode),
    "Conflicting aliases remain unlinked");
Hints(conflictingAliases.OriginalStem + ".cbz", null, "8");
foreach (var stem in new[] { "Season 1 Ep.1a", "Season 1 Ep.1-3", "Season 1 Ep.999999999", "Season 1 Ep.1-Ep.3", "[Season 1.5] Ep.0", "Season 1 Ep.1 + 2", "Season 1 Ep.1-1F.Headon's Floor", "Season 1 Ep.1 - 3a" })
{
    var parsed = ReleaseNameParser.ParseStem(stem);
    Check(parsed.SeasonAliases.Single().Confidence == NumberingConfidence.Unresolved, "Invalid alias: " + stem);
    Hints(stem + ".cbz", null, null);
    Hints(stem + ".cbz", null, null, sort: true);
}

// P19/P20: edition numbering and volume titles are not chapters.
const string volumeTitleStem = "A Chinese Fantasy v01 - The Dragon King's Daughter (2022) (Digital) (1r0n)";
var volumeTitleResult = ReleaseNameParser.ParseStem(volumeTitleStem);
Check(volumeTitleResult.VolumeTitleCandidate == "The Dragon King's Daughter" &&
    volumeTitleResult.ChapterTitleCandidate is null, "Volume subtitle");
Hints(volumeTitleStem + ".cbz", "1", null);
foreach (var (stem, editionKind) in new[]
{
    ("Elfen Lied v01 (2019) (Omnibus Edition) (Digital) (danke-Empire)", EditionKind.Omnibus),
    ("Series Omnibus 01", EditionKind.Omnibus),
    ("Series v01 [Deluxe Edition]", EditionKind.Deluxe),
    ("Series Vol.1 (Collector’s Edition)", EditionKind.Collector),
    ("Series Compilation 01", EditionKind.Compilation),
    ("Series [Omnibus Edition] v01", EditionKind.Omnibus),
    ("Maison Ikkoku Collector's Edition v01 (2020) (Digital) (1r0n)", EditionKind.Collector),
    ("Arachnid v01 (Digital-Compilation) (Square Enix)", EditionKind.Compilation),
})
{
    var result = ReleaseNameParser.ParseStem(stem);
    var unit = result.Claims.Single();
    Check(unit.Kind == NumberingKind.EditionUnit && unit.Namespace == NumberingNamespace.Edition &&
        unit.Label?.Value == "1" && unit.EditionKind == editionKind && unit.VolumeScope is null, "Edition unit: " + stem);
    var context = result.EditionContexts.Single();
    Check(context.Kind == editionKind && stem.Substring(context.Offset, context.Length) == context.RawText,
        "Edition annotation offset: " + stem);
    Hints(stem + ".cbz", null, null);
    Hints(stem + ".cbz", null, null, sort: true);
    Check(ReleaseNameParser.BlocksBareChapter(stem + ".cbz"), "No edition-to-chapter fallback");
}
Check(ReleaseNameParser.CompoundTitle("Series Omnibus 01") == "Series", "Edition grouping");
Check(ReleaseNameParser.CompoundTitle("Omnibus 01") == "", "Edition unit is not work");
Check(ReleaseNameParser.CompoundTitle("[Omnibus Edition] v01") == "", "Edition annotation alone is not work");
Check(ReleaseNameParser.EditionUnitForOrdering("Series v02 (Omnibus Edition).cbz") == "2",
    "Edition unit retains independent cover order");
Check(ReleaseNameParser.EditionUnitForOrdering("Omnibus 01-03.cbz") is null,
    "Aggregate edition interval is not a single ordering unit");
Check(ReleaseNameParser.ExplicitChapterRange("Omnibus 01-03 Ch.1-30") is null,
    "No flattening across multiple edition units");
Hints("Series/Vol.9/Omnibus 01/Ch.3.cbz", null, "3");
Hints("Series/Vol.9/v01 (Omnibus Edition).cbz", null, null);
var editionWithChapter = ReleaseNameParser.ParseStem("Series v01 Ch.3 (Omnibus Edition)");
Check(editionWithChapter.Claims.Single(item => item.Kind == NumberingKind.Chapter).VolumeScope is null,
    "Edition unit cannot establish original volume membership");
Hints(editionWithChapter.OriginalStem + ".cbz", null, "3");
Hints("The Deluxe Life.cbz", null, null);

// A03/P22: a glued revision suffix is not a chapter part or volume.
foreach (var stem in new[] { "C37v2", "[C37v2]", "[EHScans] - Dungeon Meshi C37v2", "Ch.6.5v02 [Digital]" })
{
    var result = ReleaseNameParser.ParseStem(stem, NumberingBasis.ArchiveFolder);
    var claim = result.Claims.Single();
    var revision = result.ReleaseAnnotations.Single(item => item.Kind == ReleaseAnnotationKind.Revision);
    Check(claim.Label?.Value == (stem.StartsWith("Ch.") ? "6.5" : "37") && claim.Part is null &&
        claim.VolumeScope is null && claim.Basis == NumberingBasis.ArchiveFolder, "Revision identity: " + stem);
    Check(revision.Value == "2" && revision.ChapterClaimOffset == claim.Offset &&
        stem.Substring(revision.Offset, revision.Length) == revision.RawText, "Revision raw observation: " + stem);
    Hints(stem + ".cbz", null, claim.Label?.Value);
}
Check(ReleaseNameParser.CompoundTitle("Series C37v2") == "Series", "Revision grouping");
Invalid("C37v2-40", ParseDiagnosticCode.AmbiguousNumericSuffix);
var ambiguous = ReleaseNameParser.ParseStem("Ch.7 (v2)");
Check(ambiguous.AmbiguousVolumeTags.Length == 1 &&
    ambiguous.ReleaseAnnotations.Single().Kind == ReleaseAnnotationKind.AmbiguousVolumeOrRevision,
    "Unresolved volume/revision tag remains ambiguous");
Hints("c001-011 (v01).cbz", "1", null);

// P24: classify trailing annotations separately; leave narrative text intact.
const string annotated = "Manga Ch.6.5 - After the Battle [Fixed] (2024) [Group]";
var annotatedResult = ReleaseNameParser.ParseStem(annotated);
Check(annotatedResult.ChapterTitleCandidate == "After the Battle", "Subtitle without annotation suffix");
Check(annotatedResult.ReleaseAnnotations.Select(item => item.Kind).SequenceEqual(
    new[] { ReleaseAnnotationKind.Revision, ReleaseAnnotationKind.Year, ReleaseAnnotationKind.Unclassified }),
    "Typed annotation classes");
foreach (var tag in annotatedResult.ReleaseAnnotations)
    Check(annotated.Substring(tag.Offset, tag.Length) == tag.RawText, "Annotation raw offsets");
var releaseTags = ReleaseNameParser.ParseStem("Ch.5 - Happy End [End] (en) (Digital) [1920x1080]");
Check(releaseTags.ChapterTitleCandidate == "Happy End" && releaseTags.ReleaseAnnotations.Select(item => item.Kind).SequenceEqual(
    new[] { ReleaseAnnotationKind.Status, ReleaseAnnotationKind.Language, ReleaseAnnotationKind.Source, ReleaseAnnotationKind.Resolution }),
    "Narrative words and status remain separate");
Hints(annotated + ".cbz", null, "6.5");
Hints("Series (2021-2022) [1920x1080].cbz", null, null);
Check(ReleaseNameParser.ParseStem("Ch.1-10 - Collection Title").ChapterTitleCandidate is null, "No per-chapter bundle title");
Console.WriteLine("T02 edition, revision and season alias smoke assertions passed.");


// Fifth T02 slice: one shared lexer for independently supplied work context.
const string zeroStem = "Harbor Epic - 000 - Prologue (Digital) (Fixture)";
var zero = ReleaseNameParser.ParseForTitle(zeroStem, "Harbor Epic")!;
var zeroClaim = zero.Claims.Single();
Check(zero.SeriesTitleCandidate == "Harbor Epic" && zero.ChapterTitleCandidate == "Prologue" &&
    zeroClaim.IsContextualBare && zeroClaim.RawLabel == "000" && zeroClaim.Label?.Value == "0" &&
    zeroStem.Substring(zeroClaim.Offset, zeroClaim.Length) == "000", "P14 contextual chapter zero and raw title");
Check(ReleaseNameParser.ParseStem(zeroStem).Claims.Length == 0, "No uncorroborated bare zero");
Hints("Harbor Epic (Digital)/" + zeroStem + ".cbz", null, "0");

const string rangeStem = "Harbor Epic 01-04 [Fixture Group]";
var bareRange = ReleaseNameParser.ParseForTitle(rangeStem, "Harbor Epic")!;
var intervalClaim = bareRange.Claims.Single();
Check(intervalClaim.IsContextualBare && intervalClaim.Confidence == NumberingConfidence.Declared &&
    intervalClaim.Interval?.DeclaredMembers().Select(label => label.Value).SequenceEqual(new[] { "1", "2", "3", "4" }) == true &&
    rangeStem.Substring(intervalClaim.Offset, intervalClaim.Length) == "01-04" &&
    bareRange.ChapterTitleCandidate is null, "P15 bare range declaration, not a single chapter");
Hints("Harbor Epic/" + rangeStem + ".rar", null, null);
Hints("Harbor Epic/" + rangeStem + ".rar", null, "1", sort: true);
Check(ReleaseNameParser.ExplicitChapterRangeForPath("Harbor Epic/Vol.2/" + rangeStem + ".rar")!
    .SequenceEqual(new[] { "1", "2", "3", "4" }), "Contextual range reused by filename coverage");
Check(ReleaseNameParser.ExplicitChapterRange(rangeStem) is null, "No context-free bare range");
Hints("Harbor Epic/Harbor Epic 5.5 [Fixture Group].rar", null, "5.5");
Hints("Harbor Epic/Harbor Epic 006.050 [Fixture Group].rar", null, "6.05");

var hashPart = ReleaseNameParser.ParseForTitle("Harbor Epic 020#1 (2021) (Digital) [Fixture]", "Harbor Epic")!;
Check(hashPart.Claims.Single().Label?.Value == "20" &&
    hashPart.Claims.Single().Part is { Kind: ChapterPartKind.HashOrdinal, RawText: "#1", Ordinal: 1 } &&
    hashPart.Claims.Single().RawText == "020#1", "P16 unmarked part, never decimal");
Hints("Harbor Epic/Harbor Epic 020#1 (2021) (Digital).cbz", null, "20#1");
Hints("Harbor Epic 020#1 (2021) (Digital).cbz", null, null);
Check(ReleaseNameParser.ContextualChapter("Harbor Epic 020#1", "Harbor Epic") == "20#1", "Selected title uses typed part");
foreach (var (stem, expectedChapterLabel, subtitle) in new[]
{
    ("Chapter 001 Step 1 Komura-San", "1", "Step 1 Komura-San"),
    ("C07.5a Shopping Special [Fixture]", "7.5a", "Shopping Special"),
    ("C07.5b Omake [Fixture]", "7.5b", "Omake"),
    ("Vol.01 Ch.0000 - Prologue (en) [Fixture]", "0", "Prologue"),
    ("Chapter 074 - Blood #74 [Fixture]", "74", "Blood #74"),
    ("Chapter 154 - 15-Year Lie", "154", "15-Year Lie"),
    ("Ch.2 — 日本語 Étoiles [Fixture]", "2", "日本語 Étoiles"),
})
{
    var parsed = ReleaseNameParser.ParseStem(stem, NumberingBasis.ArchiveFolder);
    var claim = parsed.Claims.Single(item => item.Kind == NumberingKind.Chapter);
    Check(claim.Label?.Value + (claim.Part?.CanonicalSuffix ?? "") == expectedChapterLabel &&
        parsed.ChapterTitleCandidate == subtitle && parsed.SeriesTitleCandidate == "",
        "EA01/EA05/EA08 lexical subtitle: " + stem);
}
Check(ReleaseNameParser.ParseStem("Ch.7 (en) [Fixture]").ChapterTitleCandidate is null, "No title from tags alone");
Check(ReleaseNameParser.ParseStem("Ch.7 Fixed").ChapterTitleCandidate is null, "Naked revision not a title");
Check(ReleaseNameParser.ParseStem("Ch.7 - Happy End [End]").ChapterTitleCandidate == "Happy End", "Narrative words survive");
Check(ReleaseNameParser.ParseStem("Vol.2 - The King's Daughter (Digital)").VolumeTitleCandidate == "The King's Daughter", "Volume subtitle separate");
var ordinalFolder = ReleaseNameParser.ParseStem("11 - Vol. 2 Ch. 10 - Title", NumberingBasis.ArchiveFolder);
Check(ordinalFolder.LeadingOrdinal is { Label.Value: "11", Offset: 0 } &&
    ordinalFolder.Claims.Single(item => item.Kind == NumberingKind.Chapter).Label?.Value == "10" &&
    ordinalFolder.Claims.Single(item => item.Kind == NumberingKind.Chapter).VolumeScope?.Value == "2" &&
    ordinalFolder.ChapterTitleCandidate == "Title", "EA09 ordering ordinal is not the chapter");
Hints("Harbor Epic/Vol.02/11 - Vol. 2 Ch. 10 - Title.cbz", "2", "10");

foreach (var title in new[] { "Kaiju No. 8", "12 Years Apart", "2.5 Dimensional Seduction", "The 100 Girlfriends", "Series Chapter 7" })
{
    var stem = title + " (2024) (Digital)";
    var parsed = ReleaseNameParser.ParseForTitle(stem, title)!;
    Check(parsed.Claims.Length == 0, "P22 verified title digits: " + stem);
    // A folder whose spelling itself contains an explicit chapter marker
    // is not by itself a verified work title. Test that case through the
    // explicit known-title input, not by suppressing genuine folder claims.
    Check(ReleaseNameParser.CompatibilityHints(stem + ".cbz", false, title) == (null, null),
        "Verified exact title suppresses false numbering: " + title);
    if (title != "Series Chapter 7") Hints(title + "/" + stem + ".cbz", null, null);
    Check(ReleaseNameParser.ContextualChapter(title + " 001 (2024)", title) == "1", "Number after verified title: " + title);
}
Hints("12 Years Apart (2021-2022)/12 Years Apart 001 (2021) (Digital).cbz", null, "1");
Hints("Radiant T01 à T14/Radiant T05.cbz", "5", null);
Hints("Black Haze Chapitre 0-107/Ch.12.cbz", null, "12");
Hints("Harbor Epic/Volume 16/Harbor Epic 154 - 15-Year Lie.cbz", "16", "154");
Hints("Harbor Epic/Vol.1-3/Harbor Epic 5.5.cbz", null, "5.5");
Hints("Harbor Epic/Harbor Epic.cbz", null, null);
foreach (var suffix in new[] { "10-5", "1-3-5", "2021-2022", "5.1920px", "5#12345", "1.2.3", "1-99999999" })
{
    var stem = "Harbor Epic " + suffix;
    var parsed = ReleaseNameParser.ParseForTitle(stem, "Harbor Epic");
    Check(parsed is null || parsed.Claims.All(item => item.Confidence == NumberingConfidence.Unresolved),
        "Unsafe bare contextual suffix: " + stem);
    Hints("Harbor Epic/" + stem + ".cbz", null, null);
}
Check(ReleaseNameParser.BareSuffixCandidate("Harbor Epic 020#1") is { Claim.Part.Kind: ChapterPartKind.HashOrdinal },
    "Sibling candidate reuses typed part");
Check(ReleaseNameParser.BareSuffixCandidate("Harbor Epic 01-04")?.Claim.Interval is not null,
    "Sibling candidate retains interval");
Check(ReleaseNameParser.BareSuffixCandidate("Harbor Epic 2021-2022") is null, "Year range is not a sibling candidate");
Check(ReleaseNameParser.BareSuffixCandidate("Harbor Epic 12 Years Later") is null, "Unknown title boundary remains unresolved");
Check(ReleaseNameParser.ParseForTitle(new string('a', 5000), "Harbor Epic") is null, "Contextual input bound");
// A generic intake/container directory is not independently observed work context.
Hints("Incoming/Incoming 02.cbz", null, null);
Hints("Manga/Manga 02.cbz", null, null);
Check(ReleaseNameParser.ContextualChapter("Manga 02", "Manga") == "2",
    "Explicit verified title can legitimately equal a generic folder name");
Console.WriteLine("T02 contextual title and unmarked numbering smoke assertions passed.");


// Sixth T02 slice: exact review input and filename declarations share a
// typed scope/member interpretation, not a separate range-only grammar.
static void CoverageMembers(string expression, params (string? Volume, string Chapter)[] expected)
{
    var parsed = ReleaseNameParser.ParseCoverageExpression(expression);
    Check(parsed is not null && parsed.Select(member => (member.Volume, member.Chapter)).SequenceEqual(expected),
        "Reviewed member expression: " + expression);
}
CoverageMembers("1-3+5.5", (null, "1"), (null, "2"), (null, "3"), (null, "5.5"));
CoverageMembers("006.050, 6.1, 6.5", (null, "6.05"), (null, "6.1"), (null, "6.5"));
CoverageMembers("020#1", (null, "20#1"));
CoverageMembers("007.10 Part 10", (null, "7.1 Part 10"));
CoverageMembers("Ch.0+Ch.7a+Ch.7b+Ch.7 Part 2+Ch.7 Part 10+Extra - Afterword",
    (null, "0"), (null, "7a"), (null, "7b"), (null, "7 Part 2"), (null, "7 Part 10"), (null, "Extra: Afterword"));
CoverageMembers("Vol.1 Ch.1-3 + Vol.2 Ch.4, 6.05 + Extra - Afterword",
    ("1", "1"), ("1", "2"), ("1", "3"), ("2", "4"), ("2", "6.05"), ("2", "Extra: Afterword"));
CoverageMembers("Vol.2 Extra - Afterword", ("2", "Extra: Afterword"));
CoverageMembers("Extra: Afterword", (null, "Extra: Afterword"));
CoverageMembers("Vol.2 Ch.1-3+Ch.5.5+Ch.7 Part 2+Extra - Afterword",
    ("2", "1"), ("2", "2"), ("2", "3"), ("2", "5.5"), ("2", "7 Part 2"), ("2", "Extra: Afterword"));
foreach (var expression in new[] { "5-2", "1-501", "1-3-5", "2.5-5", "Ch.1-3,",
    "Ch.5 - 10 Years Later", "Ch.7 (Digital)", "Vol.1-3 Ch.1-30",
    "Vol.1 + Vol.2 Ch.1-3", "Ch.1+Vol.2", "Ch.1+Vol.2 Ch.3", "Ch.1-500+Ch.501", "1.2.3",
    "Vol.1 Ch.1 Vol.2 Ch.2", "Ch.7v2", "[Season 2] Ep.3", new string('0', 5000) })
{
    Check(ReleaseNameParser.ParseCoverageExpression(expression) is null, "Reject incomplete/ambiguous coverage: " + expression);
}
var expectedMembers = ReleaseNameParser.ParseCoverageExpression("Vol.1 Ch.1-3 + Vol.2 Ch.4+Ch.6.05+Extra - Afterword")!;
var declaredMembers = ReleaseNameParser.DeclaredCoverageForPath(
    "Harbor Epic/[Fixture Group] Harbor Epic - Vol.1 Ch.1-3 + Vol.2 Ch.4+Ch.6.05+Extra - Afterword (English).cbz", "Harbor Epic");
Check(declaredMembers is not null && declaredMembers.ToHashSet().SetEquals(expectedMembers), "P11/P26 named qualified round trip");
var namedOnly = ReleaseNameParser.DeclaredCoverageForPath(
    "Harbor Epic/[Fixture Group] Harbor Epic - Extra - Afterword (English).cbz", "Harbor Epic");
Check(namedOnly is [ { Volume: null, Chapter: "Extra: Afterword" } ], "Path-safe standalone extra");
Check(ReleaseNameParser.DeclaredCoverageForPath("Harbor Epic/Vol.2/Harbor Epic 01-04.cbz")?.Length == 4,
    "Corroborated ancestor range remains declared members");
Check(ReleaseNameParser.DeclaredCoverageForPath("Harbor Epic/Vol.1-3 Ch.1-30.cbz") is null,
    "No invented aggregate membership");
Check(ReleaseNameParser.DeclaredCoverageForPath("Harbor Epic/Vol.1 Ch.5.5-10.cbz") is null,
    "No invented fractional interval members");
var aliasPath = "Harbor Serial 01-04.cbz";
var verifiedAlias = ReleaseNameParser.MatchingVerifiedTitle(aliasPath, "Harbor Chronicles", ["Harbor Serial"]);
Check(verifiedAlias == "Harbor Serial" && ReleaseNameParser.DeclaredCoverageForPath(aliasPath, verifiedAlias)?.Length == 4,
    "Verified alternate title supplies bare range context");
var exactWorkPath = "Harbor Serial 8.cbz";
var exactWork = ReleaseNameParser.MatchingVerifiedTitle(exactWorkPath, "Harbor Serial 8", ["Harbor Serial"]);
Check(exactWork == "Harbor Serial 8" && ReleaseNameParser.DeclaredCoverageForPath(exactWorkPath, exactWork) is null,
    "Longer verified title protects meaningful final digits");
Console.WriteLine("T02 intake coverage and qualified naming grammar smoke assertions passed.");


// Seventh T02 slice: audit-derived component evidence, separated from
// legacy physical reader eligibility. No source media or generated offsets.
foreach (var (component, expectedLabel, expectedTitle) in new[]
{
    ("C07.5a Shopping Special [Fixture Group]", "7.5a", "Shopping Special"),
    ("C007.50A Shopping Special [Fixture Group]", "7.5a", "Shopping Special"),
    ("C07.5b Omake [Fixture Group]", "7.5b", "Omake"),
    ("C14.0", "14", (string?)null),
    ("C14.5 Omake", "14.5", "Omake"),
    ("[Fixture Group] - Harbor Epic C37v2", "37", (string?)null),
    ("Ch.013.5", "13.5", (string?)null),
    ("Vol.01 Ch.0000 - Prologue (en) [Fixture Group]", "0", "Prologue"),
    ("Vol.01 Ch.0001 (en) [Fixture Group]", "1", (string?)null),
    ("Ch.0011.2", "11.2", (string?)null),
    ("Ch.0012.5", "12.5", (string?)null),
    ("Chapter 002 Step 2 I Respect That", "2", "Step 2 I Respect That"),
    ("Chapitre 002 Étape 2 — 日本語", "2", "Étape 2 — 日本語"),
    ("11 - Vol. 2 Ch. 10 - Title", "10", "Title"),
    ("Chapter 166.5 - Bonus Chapter", "166.5", "Bonus Chapter"),
})
{
    var componentEvidence = ReleaseNameParser.ParseArchiveFolder(component);
    var componentClaim = componentEvidence.Claims.Single(item => item.Kind == NumberingKind.Chapter);
    Check(componentClaim.Basis == NumberingBasis.ArchiveFolder &&
        componentClaim.Label?.Value + (componentClaim.Part?.CanonicalSuffix ?? "") == expectedLabel &&
        componentEvidence.ChapterTitleCandidate == expectedTitle &&
        component.Substring(componentClaim.Offset, componentClaim.Length) == componentClaim.RawText,
        "EA01–EA09 raw archive component evidence: " + component);
    foreach (var annotation in componentEvidence.ReleaseAnnotations)
        Check(component.Substring(annotation.Offset, annotation.Length) == annotation.RawText,
            "Archive annotation raw offset: " + component);
}
var eaOne = ReleaseNameParser.ParseArchiveFolder("C007.50A Shopping Special [Fixture Group]");
Check(eaOne.Claims.Single().RawLabel == "007.50" && eaOne.Claims.Single().Part?.RawText == "A" &&
    eaOne.ReleaseAnnotations.Any(item => item.Kind == ReleaseAnnotationKind.Unclassified && item.Value == "Fixture Group"),
    "EA01 preserve case/raw spelling, normalized suffix and unverified group annotation");
var wrapper = ReleaseNameParser.ParseArchiveFolder("[Fixture Group] - Harbor Epic V02");
Check(wrapper.Claims.Single() is { Kind: NumberingKind.Volume, Label.Value: "2", Basis: NumberingBasis.ArchiveFolder },
    "EA02 wrapper is volume evidence, not a chapter");
var rangeWrapper = ReleaseNameParser.ParseArchiveFolder("[Fixture Group] - Harbor Epic Chapters 36-40");
Check(rangeWrapper.Claims.Single().Interval?.DeclaredMembers().Select(item => item.Value)
    .SequenceEqual(new[] { "36", "37", "38", "39", "40" }) == true &&
    ReleaseNameParser.LegacyArchiveFolderMember(rangeWrapper.OriginalStem) is null,
    "EA03 wrapper declaration does not become physical chapter");
Check(ReleaseNameParser.ParseArchiveFolder("Chapitres 0-107").Claims.Single().Interval?.Last.Value == "107" &&
    ReleaseNameParser.LegacyArchiveFolderMember("Chapters 1") is null,
    "Plural chapter markers retain wrapper declarations without widening legacy spans");
var revisedFolder = ReleaseNameParser.ParseArchiveFolder("[Fixture Group] - Harbor Epic C37v2");
Check(revisedFolder.Claims.Single().Label?.Value == "37" &&
    revisedFolder.ReleaseAnnotations.Single(item => item.Kind == ReleaseAnnotationKind.Revision).Value == "2",
    "EA03 separate revision observation");

foreach (var bareFolder in new[] { "15", "16", "17", "18", "19", "001" })
{
    Check(ReleaseNameParser.ParseArchiveFolder(bareFolder).Claims.Length == 0,
        "EA04 bare wrapper/partition lacks chapter context: " + bareFolder);
    var corroborated = ReleaseNameParser.ParseArchiveFolder(bareFolder, corroboratedBareChapter: true).Claims.Single();
    Check(corroborated.IsContextualBare && corroborated.Basis == NumberingBasis.ArchiveFolder &&
        corroborated.Confidence == NumberingConfidence.Declared &&
        corroborated.Label?.Value == NumericPublicationLabel.Parse(bareFolder)?.Value &&
        ReleaseNameParser.LegacyArchiveFolderMember(bareFolder) is null,
        "EA04 context-backed candidate, not physical slice: " + bareFolder);
}
var eaZero = ReleaseNameParser.ParseArchiveFolder("Vol.01 Ch.0000 - Prologue (en) [Fixture Group]");
Check(eaZero.ReleaseAnnotations.Any(item => item.Kind == ReleaseAnnotationKind.Language && item.Value == "en") &&
    eaZero.ReleaseAnnotations.Any(item => item.RawText == "[Fixture Group]") &&
    eaZero.ChapterTitleCandidate == "Prologue", "EA05 language/group separated from title");
var outerVolume = ReleaseNameParser.ParseStem("Vol.09", NumberingBasis.AncestorFolder).Claims.Single();
var innerVolume = ReleaseNameParser.ParseArchiveFolder("Vol.08 Ch.0031 (en) [Fixture Group]");
Check(outerVolume.Label?.Value == "9" && innerVolume.Claims.Single(item => item.Kind == NumberingKind.Volume).Label?.Value == "8" &&
    innerVolume.Claims.Single(item => item.Kind == NumberingKind.Chapter).VolumeScope?.Value == "8",
    "EA06 independent conflicting outer and inner volume claims");
foreach (var (component, expectedNumber, ordinalText) in new[]
{
    ("Vol.02 Ch.0008 - Arrival (Part 1) (en) [Fixture Group]", "8", "1"),
    ("Vol.02 Ch.0008.5 - Arrival (Part 2) (en) [Fixture Group]", "8.5", "2"),
})
{
    var titlePartEvidence = ReleaseNameParser.ParseArchiveFolder(component);
    var partClaim = titlePartEvidence.Claims.Single(item => item.Kind == NumberingKind.Chapter);
    var titlePart = titlePartEvidence.ReleaseAnnotations.Single(item => item.Kind == ReleaseAnnotationKind.SubtitlePart);
    Check(partClaim.Label?.Value == expectedNumber && partClaim.Part is null &&
        titlePart.Value == ordinalText && titlePart.ChapterClaimOffset == partClaim.Offset &&
        titlePartEvidence.ChapterTitleCandidate == "Arrival (Part " + ordinalText + ")" &&
        component.Substring(titlePart.Offset, titlePart.Length) == titlePart.RawText,
        "EA07 title part observation does not replace numeric identity");
}
var eaParts = new[] { "8.5", "8", "12.5", "11.2", "7.025", "7.1 Part 10", "7.1 Part 2" }
    .OrderBy(PublicationChapterOrdering.SortKey, StringComparer.Ordinal).ToArray();
Check(eaParts.SequenceEqual(new[] { "7.025", "7.1 Part 2", "7.1 Part 10", "8", "8.5", "11.2", "12.5" }),
    "EA07/P27 arbitrary decimal and ordinal ordering");
foreach (var category in new[] { "Ch. Extra", "#", "pages", "001" })
    Check(ReleaseNameParser.ParseArchiveFolder(category).Claims.Length == 0 &&
        ReleaseNameParser.LegacyArchiveFolderMember(category) is null,
        "EA10 unknown category/partition: " + category);
Check(ReleaseNameParser.ParseArchiveFolder("Ch. 1.5").Claims.Single().Label?.Value == "1.5" &&
    ReleaseNameParser.ParseArchiveFolder("Ch. 3.5").Claims.Single().Label?.Value == "3.5", "EA10 explicit extra leaves");
var flatMembers = ReleaseNameParser.DeclaredCoverageForPath("Harbor Epic - c001-011 (v01) [Fixture Group].cbz");
Check(flatMembers?.Length == 11 && flatMembers.All(member => member.Volume == "1") &&
    ReleaseNameParser.LegacyArchiveFolderMember("c001-011 (v01)") is null,
    "EA11 flat declared range does not establish page bounds");
Check(ReleaseNameParser.ParseArchiveFolder("Harbor Epic").Claims.Length == 0, "EA11 unnumbered collection");
Check(ReleaseNameParser.ParseArchiveFolder("Vol. 2 Ch. 10 - Title").Claims.Single(item => item.Kind == NumberingKind.Chapter).Label?.Value == "10",
    "EA09 explicit chapter remains independent from leading ordinal");
Hints("Vol_02-Ch_0000.cbz", "2", "0");
Hints("Vol.1-Ch.2-3.cbz", "1", null);
Check(ReleaseNameParser.DeclaredCoverageForPath("Vol.1-Ch.2-3.cbz")?.SequenceEqual(
    new[] { new PublicationCoverageMember("1", "2"), new PublicationCoverageMember("1", "3") }) == true,
    "Explicit dash-separated scope with chapter range");
Hints("Ch.1-Vol.3.cbz", null, null);
foreach (var (folderName, expectedVolume, expectedChapter) in new[]
{
    ("Chapter 6 - Beginnings", (string?)null, "6"),
    ("Chapter 7.5", (string?)null, "7.5"),
    ("Vol.01 Ch.006.050 - Title", "1", "6.05"),
    ("Vol_02-Ch_0000", "2", "0"),
    ("Tome 2 Chapitre 154 - 15-Year Lie", "2", "154"),
})
    Check(ReleaseNameParser.LegacyArchiveFolderMember(folderName) == new PublicationCoverageMember(expectedVolume, expectedChapter),
        "Legacy folder adapter parity: " + folderName);
foreach (var unsupportedFolder in new[] { "C07.5a Shopping Special", "Ch.7 Part 2", "Ch.1-4", "C37v2", "Ch.1 [Fixture]",
    "Chapter 001 Step 1 Komura-San", "11 - Vol. 2 Ch. 10 - Title", "Vol.1+Vol.2 Ch.3", "[Ch.1]", "1", "Ch.1.2.3",
    "Vol.1 Ch.2 (v2)", "Chapter 1 - Chapter 2", "Extra: Afterword", "[Season 1] Ep.0" })
    Check(ReleaseNameParser.LegacyArchiveFolderMember(unsupportedFolder) is null,
        "Do not widen current physical eligibility: " + unsupportedFolder);
foreach (var acceptedPart in new[] { "007.50A", "020#1", "7 Part 2", "7.1 Part 10", "999999.123456a" })
    Check(ReleaseNameParser.IsBareChapterPartLabel(acceptedPart), "Shared API part bound: " + acceptedPart);
foreach (var rejectedPart in new[] { "1000000a", "7.1234567a", "7#12345", "7 Part 12345", "7a+7a", "7a (en)", "7a - title", "Ch.7a" })
    Check(!ReleaseNameParser.IsBareChapterPartLabel(rejectedPart), "Reject invalid bare API part: " + rejectedPart);
_ = ReleaseNameParser.ParseForTitle("Harbor \ud800 001", "Harbor \ud800"); // Must not throw.
Check(ReleaseNameParser.ParseForTitle("Harbor \ud800 001", "Harbor") is null,
    "Invalid UTF-16 cannot establish contextual numbering");
Console.WriteLine("T02 P01-P27 and applicable EA component acceptance assertions passed.");

 
// T02 workload qualification: synthetic filenames only, no private listing.
const int workloadSize = 10870;
var workloadTimer = System.Diagnostics.Stopwatch.StartNew();
var allocationStart = GC.GetAllocatedBytesForCurrentThread();
for (var index = 0; index < workloadSize; index++)
{
    var title = "Fixture " + index;
    var (path, expectedVolume, expectedChapter) = (index % 10) switch
    {
        0 => (title + "/Vol.02/Ch.006.050 - 15-Year Lie.cbz", "2", "6.05"),
        1 => (title + "/Ch.7 Part 10.cbz", (string?)null, "7 Part 10"),
        2 => (title + "/c001-011 (v01).cbz", "1", (string?)null),
        3 => (title + "/" + title + " 020#1.cbz", null, "20#1"),
        4 => (title + "/Vol.1-3 Ch.1-30.cbz", null, null),
        5 => (title + "/Ch.5-2.cbz", null, null),
        6 => (title + "/Ch.0.cbz", null, "0"),
        7 => (title + "/Ch.001 - [Season 1] Ep.0.cbz", null, "1"),
        8 => (title + "/" + title + ".cbz", null, null),
        _ => (title + "/Ch.7.025.cbz", null, "7.025")
    };
    var first = ReleaseNameParser.CompatibilityHints(path, false, title);
    Check(first == (expectedVolume, expectedChapter), "T02 workload semantic projection: " + path);
    Check(ReleaseNameParser.CompatibilityHints(path, false, title) == first, "T02 deterministic projection: " + path);
}
var workloadAllocated = GC.GetAllocatedBytesForCurrentThread() - allocationStart;
workloadTimer.Stop();
Console.WriteLine($"T02 parser workload: {workloadSize} names, two passes, {workloadTimer.ElapsedMilliseconds} ms, {workloadAllocated} allocated bytes.");
// Oversized and malformed numeric expressions are diagnostic, never expanded
// without a bound. Do not impose an environment-dependent microbenchmark SLA.
for (var index = 0; index < 64; index++)
{
    var malformed = "Ch.1-" + new string('9', 5000 + index);
    var result = ReleaseNameParser.ParseStem(malformed);
    Check(result.Claims.Length == 0 && result.Diagnostics.Any(item => item.Code == ParseDiagnosticCode.InputTooLong),
        "Oversized input bound");
    Check(ReleaseNameParser.CompatibilityHints(malformed + ".cbz", false) == (null, null),
        "Oversized input cannot create hints");
}
Console.WriteLine("T02 workload and bounded input assertions passed.");

AuditRegression.Run();
ScanReuseRegression.Run();
