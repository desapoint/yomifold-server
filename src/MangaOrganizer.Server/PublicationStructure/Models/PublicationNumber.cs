using System.Globalization;

namespace MangaOrganizer.Server;

// Equality is on the normalized number; raw spelling belongs to each claim.
internal sealed record NumericPublicationLabel : IComparable<NumericPublicationLabel>
{
    internal const int MaxInputLength = 4096;
    internal const int MaxDeclaredMembers = 500;
    internal const string WholeNumber = "0*[0-9]{1,6}";
    internal const string Number = WholeNumber + @"(?:\.[0-9]{1,6})?";

    private NumericPublicationLabel(string value) => Value = value;

    public string Value { get; }

    public static NumericPublicationLabel? Parse(string raw)
    {
        if (raw.Length is 0 or > MaxInputLength) return null;
        var dot = raw.IndexOf('.');
        var whole = dot < 0 ? raw.AsSpan() : raw.AsSpan(0, dot);
        var fraction = dot < 0 ? ReadOnlySpan<char>.Empty : raw.AsSpan(dot + 1);
        if (whole.IsEmpty || (dot >= 0 && (fraction.Length is 0 or > 6))) return null;
        foreach (var ch in whole)
            if (!char.IsAsciiDigit(ch)) return null;
        foreach (var ch in fraction)
            if (!char.IsAsciiDigit(ch)) return null;
        var first = 0;
        while (first < whole.Length && whole[first] == '0') first++;
        if (whole.Length - first > 6) return null;
        return new(NormalizeUnchecked(raw));
    }

    // Keep the original BookNumbers normalization for validated legacy callers.
    internal static string NormalizeUnchecked(string value)
    {
        var parts = value.Split('.', 2);
        var whole = parts[0].TrimStart('0');
        if (whole.Length == 0) whole = "0";
        var fraction = parts.Length == 2 ? parts[1].TrimEnd('0') : "";
        return fraction.Length == 0 ? whole : whole + "." + fraction;
    }

    internal int WholePart => int.Parse(Value.Split('.', 2)[0], CultureInfo.InvariantCulture);

    public int CompareTo(NumericPublicationLabel? other)
    {
        if (other is null) return 1;
        var left = Value.Split('.', 2);
        var right = other.Value.Split('.', 2);
        var length = left[0].Length.CompareTo(right[0].Length);
        if (length != 0) return length;
        var whole = string.CompareOrdinal(left[0], right[0]);
        if (whole != 0) return whole;
        return string.CompareOrdinal(
            (left.Length == 2 ? left[1] : "").PadRight(6, '0'),
            (right.Length == 2 ? right[1] : "").PadRight(6, '0'));
    }
}

internal enum NumberingKind { Chapter, Volume }
internal enum NumberingNamespace { Unknown, Edition }
internal enum NumberingBasis { Filename, AncestorFolder, ArchiveFolder }
internal enum NumberingConfidence { Explicit, Declared, Unresolved }
internal enum ParseDiagnosticCode
{
    InputTooLong, TimedOut, InvalidLabel, AmbiguousNumericSuffix,
    ReversedOrEmptyRange, RangeTooLarge, ChainedRange, CompoundExpression, MultipleClaims
}

internal sealed record PublicationNumberInterval(
    string RawFirst, NumericPublicationLabel First, string RawLast, NumericPublicationLabel Last)
{
    public bool HasWholeNumberSyntax => !RawFirst.Contains('.') && !RawLast.Contains('.');

    // Declared interval evidence is not a verified publication list or pages.
    // Fractional intervals identify only their endpoints, never a decimal step.
    public NumericPublicationLabel[] DeclaredMembers()
    {
        var count = Last.WholePart - First.WholePart + 1;
        if (Last.CompareTo(First) <= 0 || count > NumericPublicationLabel.MaxDeclaredMembers) return [];
        return !HasWholeNumberSyntax ? [First, Last] :
            Enumerable.Range(First.WholePart, count)
                .Select(number => NumericPublicationLabel.Parse(number.ToString(CultureInfo.InvariantCulture))!)
                .ToArray();
    }
}

internal sealed record NumberingClaim(
    NumberingKind Kind,
    NumberingNamespace Namespace,
    NumberingBasis Basis,
    NumberingConfidence Confidence,
    string RawText,
    int Offset,
    int Length,
    string RawLabel,
    NumericPublicationLabel? Label,
    PublicationNumberInterval? Interval);

internal sealed record ParseDiagnostic(ParseDiagnosticCode Code, int Offset, int Length);

internal sealed record ParsedReleaseName(
    string OriginalStem,
    NumberingClaim[] Claims,
    string? ChapterTitleCandidate,
    ParseDiagnostic[] Diagnostics);
