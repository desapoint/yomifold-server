using MangaOrganizer.Server;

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
Invalid("Ch.1 & 2", ParseDiagnosticCode.CompoundExpression);
Invalid("Ch.1-10, 13", ParseDiagnosticCode.CompoundExpression);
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
