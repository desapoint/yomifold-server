using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

// Pure filename/component parsing: no catalog, archive or filesystem access.
internal static partial class ReleaseNameParser
{
    internal const string VolumeMarker = "volume|vol|v|tome|t";
    internal const string ChapterMarker = "chapters?|chapitres?|chap|ch|c|capítulo|capitulo|cap|kapitel|episode|ep";
    private const string NumericToken = @"[0-9]+(?:\.[0-9]+)*";
    private const string EditionMarker = @"omnibus(?:\s+edition)?|deluxe(?:\s+edition)?|collector['’]s\s+edition|compilation(?:\s+edition)?";
    private const string Markers = "(?:(?<edition>" + EditionMarker + ")|(?<volume>" + VolumeMarker + ")|(?<chapter>" + ChapterMarker + "))";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const int MatchTimeoutMs = 100;
    internal const string ConventionEventPattern = @"^\((?<event>C\d{2,4}|CR[\s-]*\d{1,4}|SC[\s-]*\d{1,4}(?:\s+[^()]+)?|Doujinshi|[^()]*\b(?:Comiket|Comitia|Doujinsai|COMIC1|Reitaisai|Sunshine Creation|Anime Expo|Puniket)(?:[\s-]*\d{1,4})?\b[^()]*)\)\s*";

    public static ParsedReleaseName ParseStem(string stem, NumberingBasis basis = NumberingBasis.Filename) =>
        ParseCore(stem, basis, 0, null);

    // A supplied series title protects that prefix from the lexer. The
    // caller must establish its context independently of the candidate number.
    private static ParsedReleaseName ParseCore(string stem, NumberingBasis basis, int start, string? seriesTitle)
    {
        if (stem.Length > NumericPublicationLabel.MaxInputLength)
            return new(stem, [], null, [new(ParseDiagnosticCode.InputTooLong, 0, stem.Length)]);
        try
        {
            var claims = new List<NumberingClaim>();
            var diagnostics = new List<ParseDiagnostic>();
            var ambiguousTags = new List<AmbiguousVolumeTag>();
            var tags = Tag().Matches(stem, start).Cast<Match>().ToArray();
            var seasonAliases = ReadSeasonAliases(stem, basis, tags, diagnostics, start);
            var editionContexts = new List<EditionContext>();
            var annotations = new List<ReleaseAnnotation>();
            string? join = null;
            var cursor = start;
            var leadingOrdinal = ReadLeadingOrdinal(stem, start);
            if (leadingOrdinal is not null)
                cursor = leadingOrdinal.Offset + leadingOrdinal.Length;

            // Leading convention events are not chapter numbers. Reuse the
            // doujin grammar; a standalone bracketed chapter stays valid.
            if (start == 0)
            {
                var eventStart = ConventionReleaseOrder().Match(stem).Length;
                var convention = ConventionEvent().Match(stem[eventStart..]);
                if (convention.Success && eventStart + convention.Length < stem.Length)
                    cursor = Math.Max(cursor, eventStart + convention.Length);
            }

            while (cursor < stem.Length)
            {
                // Named extras may start an explicitly contextual expression or
                // follow a single volume token, as well as a list delimiter.
                // Never reinterpret arbitrary title prose as an extra.
                var extraOffset = cursor;
                var afterVolume = join is null && claims.LastOrDefault() is
                    { Kind: NumberingKind.Volume, Label: not null, Confidence: not NumberingConfidence.Unresolved };
                if (afterVolume)
                    while (extraOffset < stem.Length && char.IsWhiteSpace(stem[extraOffset])) extraOffset++;
                if ((join is not null || seriesTitle is not null && claims.Count == 0 && cursor == start ||
                        afterVolume && extraOffset > cursor) &&
                    TryReadNamedExtra(stem, extraOffset, basis, join, allowListJoin: true, out var extraClaim, out var extraEnd))
                {
                    claims.Add(extraClaim);
                    cursor = extraEnd;
                    join = null;
                    var extraSeparator = ListJoin().Match(stem, cursor);
                    if (extraSeparator.Success)
                    {
                        join = extraSeparator.Value;
                        cursor += extraSeparator.Length;
                        if (cursor == stem.Length)
                            RejectContinuation(claims, diagnostics, cursor - join.Length, join.Length);
                    }
                    continue;
                }

                var match = MarkedNumber().Match(stem, cursor);
                var bareMatch = seriesTitle is not null && leadingOrdinal is null &&
                    claims.Count == 0 && cursor == start && join is null ? BareNumber().Match(stem, cursor) : null;
                var bareInitial = bareMatch is { Success: true };
                if (bareMatch is { Success: true }) match = bareMatch;
                var tag = match.Success ? tags.FirstOrDefault(item =>
                    item.Index < match.Index && match.Index < item.Index + item.Length) : null;

                // A continuation must start exactly after the delimiter. It
                // may repeat its marker or inherit the preceding member kind.
                var kind = match.Groups["edition"].Success ? NumberingKind.EditionUnit :
                    match.Groups["volume"].Success ? NumberingKind.Volume : NumberingKind.Chapter;
                var bareContinuation = false;
                if (join is not null && (!match.Success ||
                    (match.Index != cursor && tag?.Index != cursor)))
                {
                    match = BareNumber().Match(stem, cursor);
                    bareContinuation = true;
                    tag = null;
                    kind = claims[^1].Kind;
                }
                if (!match.Success || (join is not null && match.Index != cursor && tag?.Index != cursor))
                {
                    if (join is not null)
                        RejectContinuation(claims, diagnostics, cursor - join.Length, join.Length);
                    break;
                }

                var token = match.Groups["number"];
                var alias = seasonAliases.FirstOrDefault(item =>
                    item.Offset <= match.Index && match.Index < item.Offset + item.Length);
                // A lexical subtitle ends the number expression, even if
                // its prose contains a later chapter or volume marker.
                var nextOffset = alias?.Offset ?? tag?.Index ?? match.Index;
                if (join is null && claims.LastOrDefault() is { Confidence: not NumberingConfidence.Unresolved } &&
                    nextOffset > cursor && ReadSubtitle(stem, cursor, nextOffset) is not null)
                    break;
                if (alias is not null || (seasonAliases.Count > 0 && !bareContinuation &&
                    IsEpisodeMarker(match.Groups["chapter"].Value)))
                {
                    // An episode in season syntax must not become a second,
                    // unscoped chapter claim. Other episode markers in this
                    // same expression have no safe absolute projection either.
                    if (join is not null)
                    {
                        RejectContinuation(claims, diagnostics, cursor - join.Length, join.Length);
                        join = null;
                    }
                    if (alias is null)
                        diagnostics.Add(new(ParseDiagnosticCode.AmbiguousSeasonEpisode, match.Index, match.Length));
                    cursor = alias is not null ? alias.Offset + alias.Length : token.Index + token.Length;
                    continue;
                }
                var limit = tag is null ? stem.Length : tag.Index + tag.Length - 1;
                var part = kind == NumberingKind.Chapter
                    ? ReadChapterPart(stem, token.Index + token.Length, limit) : null;
                var revision = kind == NumberingKind.Chapter && !bareContinuation && part is null
                    ? AdjacentRevision().Match(stem[(token.Index + token.Length)..limit]) : null;
                if ((!IsBoundary(stem.AsSpan(token.Index + token.Length)) && part is null && revision is not { Success: true }) ||
                    (tag is not null && !stem.AsSpan(tag.Index + 1, match.Index - tag.Index - 1).Trim().IsEmpty))
                {
                    if (join is not null)
                    {
                        RejectContinuation(claims, diagnostics, cursor - join.Length, join.Length);
                        break;
                    }
                    cursor = tag is null ? token.Index + token.Length : tag.Index + tag.Length;
                    continue;
                }

                var claim = ReadClaim(stem, match.Index, token, kind, basis, diagnostics, limit, out _);
                var end = claim.Offset + claim.Length;
                var tokenEnd = token.Index + token.Length;
                if (kind == NumberingKind.Chapter && claim.Confidence != NumberingConfidence.Unresolved &&
                    claim.Interval is null &&
                    (part is null && LooksLikeExplicitPart(stem[tokenEnd..limit]) ||
                     part is { } parsedPart && MalformedDecimalTail(stem.AsSpan(parsedPart.End, limit - parsedPart.End))))
                {
                    diagnostics.Add(new(ParseDiagnosticCode.AmbiguousNumericSuffix, match.Index, limit - match.Index));
                    claim = claim with { Confidence = NumberingConfidence.Unresolved, Label = null,
                        RawText = stem[match.Index..limit], Length = limit - match.Index };
                    end = limit;
                }
                if (part is { } partMatch && claim.Interval is null &&
                    claim.Confidence != NumberingConfidence.Unresolved)
                {
                    if (HasDashNumericTail(stem, partMatch.End, limit))
                    {
                        diagnostics.Add(new(ParseDiagnosticCode.AmbiguousNumericSuffix, match.Index, limit - match.Index));
                        claim = claim with
                        {
                            Confidence = NumberingConfidence.Unresolved,
                            RawText = stem[match.Index..limit],
                            Length = limit - match.Index
                        };
                        end = limit;
                    }
                    else
                    {
                        claim = claim with
                        {
                            Part = partMatch.Part,
                            RawText = stem[match.Index..partMatch.End],
                            Length = partMatch.End - match.Index
                        };
                        end = partMatch.End;
                    }
                }
                if (revision is { Success: true } suffixRevision &&
                    claim.Label is not null && claim.Interval is null && claim.Confidence != NumberingConfidence.Unresolved)
                {
                    end = token.Index + token.Length + suffixRevision.Length;
                    if (HasDashNumericTail(stem, end, limit) || RangeTail().IsMatch(stem[end..limit]))
                    {
                        diagnostics.Add(new(ParseDiagnosticCode.AmbiguousNumericSuffix, match.Index, limit - match.Index));
                        claim = claim with { Confidence = NumberingConfidence.Unresolved };
                        end = limit;
                    }
                    claim = claim with { RawText = stem[match.Index..end], Length = end - match.Index };
                }

                // Bare members need stronger boundaries than explicitly
                // marked members. Do not turn a year or lexical title tail
                // into a claimed chapter just because it follows a comma.
                if (bareInitial)
                {
                    claim = claim with { IsContextualBare = true };
                    if (claim.Confidence != NumberingConfidence.Unresolved &&
                        !ValidContextualBare(stem, claim, end))
                    {
                        diagnostics.Add(new(ParseDiagnosticCode.AmbiguousNumericSuffix, claim.Offset, stem.Length - claim.Offset));
                        claim = claim with { Confidence = NumberingConfidence.Unresolved,
                            RawText = stem[claim.Offset..], Length = stem.Length - claim.Offset };
                        end = stem.Length;
                    }
                }

                if (bareContinuation && claim.Confidence != NumberingConfidence.Unresolved &&
                    (ReleaseYear().IsMatch(claim.RawLabel) || !ValidBareContinuationTail(stem, end)))
                {
                    var joinLength = join!.Length;
                    RejectContinuation(claims, diagnostics, cursor - joinLength, stem.Length - cursor + joinLength);
                    break;
                }
                if (tag is not null)
                {
                    // Only exact enclosed numbering tokens, never number-like
                    // substrings of a group name, title, or release annotation.
                    if (!stem.AsSpan(end, limit - end).Trim().IsEmpty)
                    {
                        if (join is not null)
                        {
                            RejectContinuation(claims, diagnostics, cursor - join.Length, join.Length);
                            break;
                        }
                        cursor = tag.Index + tag.Length;
                        continue;
                    }

                    if (kind == NumberingKind.Volume && match.Groups["volume"].Value.Equals("v", StringComparison.OrdinalIgnoreCase))
                    {
                        var previous = claims.LastOrDefault();
                        var raw = token.Value;
                        var padded = raw.Length > 1 && raw[0] == '0' && !raw.Contains('.');
                        var contextual = tag.Value[0] == '(' && padded && claim.Label is not null &&
                            previous is { Kind: NumberingKind.Chapter, Confidence: not NumberingConfidence.Unresolved } &&
                            !claims.Any(item => item.Kind == NumberingKind.Volume) &&
                            stem.AsSpan(previous.Offset + previous.Length, tag.Index - previous.Offset - previous.Length).Trim().IsEmpty;
                        if (!contextual)
                        {
                            ambiguousTags.Add(new(tag.Value, tag.Index, tag.Length, raw));
                            diagnostics.Add(new(ParseDiagnosticCode.AmbiguousVolumeOrRevision, tag.Index, tag.Length));
                            if (join is not null)
                            {
                                RejectContinuation(claims, diagnostics, cursor - join.Length, join.Length);
                                break;
                            }
                            cursor = tag.Index + tag.Length;
                            continue;
                        }
                        claim = claim with { IsContextualVolumeTag = true };
                    }

                    claim = claim with { RawText = tag.Value, Offset = tag.Index, Length = tag.Length };
                    end = tag.Index + tag.Length;
                }

                if (kind == NumberingKind.EditionUnit && match.Groups["edition"] is { Success: true } edition)
                {
                    var editionKind = ReadEditionKind(edition.Value);
                    editionContexts.Add(new(editionKind, edition.Value, edition.Index, edition.Length));
                    claim = claim with { EditionKind = editionKind };
                }
                if (revision is { Success: true } revisionMatch && claim.Confidence != NumberingConfidence.Unresolved)
                {
                    var revisionOffset = token.Index + token.Length;
                    annotations.Add(new(ReleaseAnnotationKind.Revision, revisionMatch.Value, revisionOffset,
                        revisionMatch.Length, NumericPublicationLabel.NormalizeUnchecked(revisionMatch.Groups["revision"].Value), claim.Offset));
                }
                claims.Add(claim with { RawJoinBefore = join });
                cursor = end;
                join = null;
                if (claim.Confidence == NumberingConfidence.Unresolved)
                {
                    if (claim.RawJoinBefore is not null) RejectKind(claims, claim.Kind);
                    continue;
                }

                var separator = ListJoin().Match(stem, cursor);
                if (separator.Success)
                {
                    join = separator.Value;
                    cursor += separator.Length;
                    if (cursor == stem.Length)
                        RejectContinuation(claims, diagnostics, cursor - join.Length, join.Length);
                }
            }

            if (claims.Count == 0 && seriesTitle is null && basis == NumberingBasis.Filename &&
                NumericPublicationLabel.Parse(stem) is { } bare)
                claims.Add(new(NumberingKind.Chapter, NumberingNamespace.Unknown, basis,
                    NumberingConfidence.Explicit, stem, 0, stem.Length, stem, bare, null));
            if (claims.Count == 0 && seriesTitle is null &&
                basis is NumberingBasis.Filename or NumberingBasis.ArchiveFolder or NumberingBasis.AncestorFolder)
            {
                // A named chapter can be a standalone release or an observation inside an archive.
                var extraStart = NamedChapterPrefix().Match(stem).Length;
                if (TryReadNamedExtra(stem, extraStart, basis, null, allowListJoin: false, out var standaloneExtra, out var extraEnd))
                    claims.Add(standaloneExtra with { Offset = 0, Length = extraEnd, RawText = stem[..extraEnd] });
            }

            var trailingTags = TrailingAnnotations(stem, tags);
            ClassifyEditionContext(stem, tags, trailingTags, claims, editionContexts);
            LinkSeasonAliases(stem, claims, seasonAliases, diagnostics);

            foreach (var kind in new[] { NumberingKind.Volume, NumberingKind.Chapter, NumberingKind.EditionUnit })
            {
                var members = claims.Where(item => item.Kind == kind).ToArray();
                if (members.Length == 0) continue;
                var first = members[0];
                var last = members[^1];
                var length = Math.Max(first.Length, last.Offset + last.Length - first.Offset);
                if (members.Sum(MemberCount) > NumericPublicationLabel.MaxDeclaredMembers)
                {
                    diagnostics.Add(new(ParseDiagnosticCode.CompoundTooLarge, first.Offset, length));
                    RejectKind(claims, kind);
                }
                else if (members.Length > 1 && members.Skip(1).Any(item => item.RawJoinBefore is null) &&
                    !claims.Any(item => item.Kind != kind && item.RawJoinBefore?.Trim() == "+"))
                    diagnostics.Add(new(ParseDiagnosticCode.MultipleClaims, first.Offset, length));

            }

            // Edition numbering is not original-volume membership.
            if (editionContexts.Count == 0 && !claims.Any(item => item.Kind == NumberingKind.EditionUnit))
                AssignScopes(stem, claims);
            if (HasUnscopedLeadingChapter(claims))
                diagnostics.Add(new(ParseDiagnosticCode.AmbiguousVolumeMembership, claims[0].Offset,
                    claims[^1].Offset + claims[^1].Length - claims[0].Offset));
            ReadTrailingAnnotations(trailingTags, claims, seasonAliases, editionContexts, ambiguousTags, annotations);
            var titleEnd = trailingTags.Length == 0 ? stem.Length : trailingTags[0].Index;
            var chapterTitle = ChapterSubtitle(stem, titleEnd, claims, seasonAliases);
            chapterTitle = ReadSubtitlePartAnnotations(stem, trailingTags, claims, annotations, chapterTitle);
            var volumeTitle = VolumeSubtitle(stem, titleEnd, claims, seasonAliases);
            var parsed = new ParsedReleaseName(stem, claims.ToArray(), chapterTitle, diagnostics.ToArray())
            {
                AmbiguousVolumeTags = ambiguousTags.ToArray(),
                SeasonAliases = seasonAliases.ToArray(),
                EditionContexts = editionContexts.OrderBy(item => item.Offset).ToArray(),
                ReleaseAnnotations = annotations.OrderBy(item => item.Offset).ToArray(),
                VolumeTitleCandidate = volumeTitle,
                BundleTitleCandidate = BundleSubtitle(stem, titleEnd, claims, seasonAliases),
                SeriesTitleCandidate = seriesTitle,
                LeadingOrdinal = leadingOrdinal
            };
            return parsed with { SeriesTitleCandidate = seriesTitle ?? WorkPrefix(stem, parsed) };
        }
        catch (RegexMatchTimeoutException)
        {
            // Never return partially parsed input as a safe single hint.
            return new(stem, [], null, [new(ParseDiagnosticCode.TimedOut, 0, stem.Length)]);
        }
    }

    private static int MemberCount(NumberingClaim claim) =>
        claim.Interval is { } interval
            ? interval.HasWholeNumberSyntax ? interval.Last.WholePart - interval.First.WholePart + 1 : 2
            : 1;

    private static void RejectKind(List<NumberingClaim> claims, NumberingKind kind)
    {
        for (var index = 0; index < claims.Count; index++)
            if (claims[index].Kind == kind)
                claims[index] = claims[index] with { Confidence = NumberingConfidence.Unresolved };
    }

    private static void RejectContinuation(List<NumberingClaim> claims, List<ParseDiagnostic> diagnostics, int offset, int length)
    {
        diagnostics.Add(new(ParseDiagnosticCode.CompoundExpression, offset, length));
        RejectKind(claims, claims[^1].Kind);
    }

    private static bool HasUnscopedLeadingChapter(IReadOnlyList<NumberingClaim> claims)
    {
        var volumes = claims.Where(item => item.Kind == NumberingKind.Volume).ToArray();
        return volumes is [var only] && only.RawJoinBefore is not null &&
            claims.Any(item => item.Kind == NumberingKind.Chapter && item.Offset < only.Offset);
    }

    private static void AssignScopes(string stem, List<NumberingClaim> claims)
    {
        if (claims.Any(item => item.Confidence == NumberingConfidence.Unresolved) || HasUnscopedLeadingChapter(claims)) return;
        var volumes = claims.Where(item => item.Kind == NumberingKind.Volume).ToArray();

        void Scope(int index, NumberingClaim volume) => claims[index] = claims[index] with
            { VolumeScope = volume.Label, VolumeClaimOffset = volume.Offset };

        if (volumes is [var only] && only.Label is not null)
        {
            for (var index = 0; index < claims.Count; index++)
                if (claims[index].Kind == NumberingKind.Chapter) Scope(index, only);
            return;
        }
        if (volumes.Length < 2 || volumes.Any(item => item.Label is null)) return;

        // A multivolume expression is qualified only if every group starts
        // with a single volume and is followed by chapters, and every new
        // group is explicitly joined with +. Otherwise it is aggregate.
        var assignments = new List<(int Chapter, NumberingClaim Volume)>();
        NumberingClaim? current = null;
        var hasChapters = false;
        for (var index = 0; index < claims.Count; index++)
        {
            var item = claims[index];
            if (item.Kind == NumberingKind.Volume)
            {
                if (index > 0 && (!hasChapters || item.RawJoinBefore?.Trim() != "+")) return;
                current = item;
                hasChapters = false;
                continue;
            }
            if (current is null || index == 0) return;
            var previous = claims[index - 1];
            if (!hasChapters)
            {
                var gap = stem.AsSpan(previous.Offset + previous.Length, item.Offset - previous.Offset - previous.Length);
                if (!gap.Trim().IsEmpty) return;
            }
            else if (item.RawJoinBefore is null) return;
            hasChapters = true;
            assignments.Add((index, current));
        }
        if (!hasChapters) return;
        foreach (var (chapter, volume) in assignments) Scope(chapter, volume);
    }

    private static NumberingClaim ReadClaim(string stem, int offset, Group token, NumberingKind kind,
        NumberingBasis basis, List<ParseDiagnostic> diagnostics, int limit, out string? title)
    {
        title = null;
        var tokenEnd = token.Index + token.Length;
        var suffix = stem[tokenEnd..limit];
        var ns = kind == NumberingKind.Chapter ? NumberingNamespace.Unknown : NumberingNamespace.Edition;
        NumberingClaim Claim(NumberingConfidence confidence, int end, NumericPublicationLabel? label = null,
            PublicationNumberInterval? interval = null) =>
            new(kind, ns, basis, confidence, stem[offset..end], offset, end - offset, token.Value, label, interval);
        NumberingClaim Unresolved(ParseDiagnosticCode code, int end)
        {
            diagnostics.Add(new(code, offset, end - offset));
            return Claim(NumberingConfidence.Unresolved, end);
        }
        var first = NumericPublicationLabel.Parse(token.Value);
        if (first is null || MalformedDecimalTail(suffix.AsSpan()))
            return Unresolved(ParseDiagnosticCode.InvalidLabel, limit);

        var trimmed = suffix.AsSpan().TrimStart();
        var endpoint = RangeTail().Match(suffix);
        // Preserve the existing archive-folder separator form Vol_02-Ch_0000.
        // A volume followed by a dash and an explicit chapter marker is a
        // new scoped chapter expression, not a mixed-kind range endpoint.
        // The reverse order (Ch.1-Vol.3) remains ambiguous, as do localized
        // range words connecting different kinds.
        if (kind == NumberingKind.Volume && endpoint.Success &&
            endpoint.Groups["chapter"].Success &&
            !trimmed.IsEmpty && trimmed[0] is '-' or '–' or '—')
            return Claim(NumberingConfidence.Explicit, tokenEnd, first);
        // A complete chained numeric expression must never be misclassified
        // as a numeric-start subtitle merely because the connector is a word.
        if (endpoint.Success && RangeTail().IsMatch(suffix[endpoint.Length..]))
            return Unresolved(ParseDiagnosticCode.ChainedRange, limit);
        // Preserve T02A's fully-spaced numeric-subtitle distinction. The
        // localized range words and repeated markers are not subtitle dashes.
        if (kind == NumberingKind.Chapter && NumericTitleTail().Match(suffix) is { Success: true } text)
        {
            var body = text.Groups["text"].Value;
            if (!MarkedNumber().Matches(body).Cast<Match>().Any(marker =>
                    IsBoundary(body.AsSpan(marker.Index + marker.Length))) &&
                text.Groups["before"].Success && text.Groups["after"].Success)
            {
                title = trimmed[1..].TrimStart().ToString();
                return Claim(NumberingConfidence.Explicit, tokenEnd, first);
            }
            return Unresolved(ParseDiagnosticCode.AmbiguousNumericSuffix, limit);
        }

        if (!endpoint.Success) return Claim(NumberingConfidence.Explicit, tokenEnd, first);
        if ((endpoint.Groups["volume"].Success && kind != NumberingKind.Volume) ||
            (endpoint.Groups["edition"].Success && kind != NumberingKind.EditionUnit) ||
            (endpoint.Groups["chapter"].Success && kind != NumberingKind.Chapter))
            return Unresolved(ParseDiagnosticCode.AmbiguousNumericSuffix, limit);

        var endToken = endpoint.Groups["last"];
        var rangeEnd = tokenEnd + endpoint.Length;
        var tail = stem.AsSpan(rangeEnd, limit - rangeEnd);
        if (MalformedDecimalTail(tail)) return Unresolved(ParseDiagnosticCode.InvalidLabel, limit);
        if (!IsBoundary(tail)) return Unresolved(ParseDiagnosticCode.AmbiguousNumericSuffix, limit);
        if (RangeTail().IsMatch(tail.ToString()))
            return Unresolved(ParseDiagnosticCode.ChainedRange, limit);
        var last = NumericPublicationLabel.Parse(endToken.Value);
        if (last is null) return Unresolved(ParseDiagnosticCode.InvalidLabel, rangeEnd);
        if (last.CompareTo(first) <= 0) return Unresolved(ParseDiagnosticCode.ReversedOrEmptyRange, rangeEnd);
        if (last.WholePart - first.WholePart + 1 > NumericPublicationLabel.MaxDeclaredMembers)
            return Unresolved(ParseDiagnosticCode.RangeTooLarge, rangeEnd);
        return Claim(NumberingConfidence.Declared, rangeEnd, interval: new(token.Value, first, endToken.Value, last));
    }

    private static bool ValidBareContinuationTail(string stem, int end)
    {
        var tail = stem.AsSpan(end).TrimStart();
        if (tail.IsEmpty || tail[0] is ',' or '+' or '&' or '(' or '[' or '-' or '–' or '—') return true;
        // A bare member can be followed by a new explicitly marked scope,
        // but arbitrary prose or a resolution token is not a list member.
        var next = MarkedNumber().Match(stem, end);
        return next.Success && stem.AsSpan(end, next.Index - end).Trim().IsEmpty;
    }

    private readonly record struct PartMatch(ChapterPart Part, int End);

    private static bool HasDashNumericTail(string stem, int end, int limit)
    {
        var tail = stem.AsSpan(end, limit - end).TrimStart();
        if (tail.IsEmpty || tail[0] is not ('-' or '–' or '—')) return false;
        var remainder = tail[1..].TrimStart();
        return !remainder.IsEmpty && char.IsAsciiDigit(remainder[0]);
    }

    private static bool LooksLikeExplicitPart(string tail) => tail.StartsWith('#') || NumericPartPrefix().IsMatch(tail);

    private static PartMatch? ReadChapterPart(string stem, int start, int limit)
    {
        if (start >= limit) return null;
        var suffix = stem[start..limit];
        var letter = LetterPart().Match(suffix);
        if (letter.Success)
            return new(new(ChapterPartKind.Letter, letter.Groups["raw"].Value,
                letter.Groups["letter"].Value.ToLowerInvariant(), null), start + letter.Length);

        var ordinal = PartOrdinal().Match(suffix);
        if (ordinal.Success && int.TryParse(ordinal.Groups["ordinal"].Value,
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var part))
            return new(new(ChapterPartKind.Ordinal, ordinal.Groups["raw"].Value,
                part.ToString(System.Globalization.CultureInfo.InvariantCulture), part), start + ordinal.Length);

        var hash = HashOrdinal().Match(suffix);
        if (hash.Success && int.TryParse(hash.Groups["ordinal"].Value,
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ordinalPart))
            return new(new(ChapterPartKind.HashOrdinal, hash.Groups["raw"].Value,
                ordinalPart.ToString(System.Globalization.CultureInfo.InvariantCulture), ordinalPart), start + hash.Length);
        return null;
    }

    private static bool TryReadNamedExtra(string stem, int offset, NumberingBasis basis, string? join,
        bool allowListJoin, out NumberingClaim claim, out int end)
    {
        claim = null!;
        end = offset;
        var match = NamedExtraStart().Match(stem, offset);
        if (!match.Success) return false;
        var raw = match.Groups["label"].Value.TrimEnd();
        if (raw.Length == 0) return false;
        end = offset + raw.Length;
        if (!AnnotationsOnly().IsMatch(stem[end..]) &&
            !(allowListJoin && ListJoin().Match(stem, end).Success)) return false;

        NamedExtra extra;
        if (ExtraPrefix().Match(raw) is { Success: true } extraPrefix)
        {
            var title = extraPrefix.Groups["title"].Value.Trim();
            if (title.Length == 0) return false;
            extra = new(NamedExtraKind.Extra, raw, "Extra: " + title, title);
        }
        else
        {
            var compact = new string(raw.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            var kind = compact switch
            {
                "special" => NamedExtraKind.Special,
                "prologue" => NamedExtraKind.Prologue,
                "epilogue" => NamedExtraKind.Epilogue,
                "bonus" => NamedExtraKind.Bonus,
                "omake" => NamedExtraKind.Omake,
                "sidestory" => NamedExtraKind.SideStory,
                "oneshot" => NamedExtraKind.Oneshot,
                "interlude" => NamedExtraKind.Interlude,
                "afterword" => NamedExtraKind.Afterword,
                _ => (NamedExtraKind?)null
            };
            if (kind is null) return false;
            var canonical = kind.Value switch
            {
                NamedExtraKind.SideStory => "Side Story",
                NamedExtraKind.Oneshot => "Oneshot",
                _ => kind.Value.ToString()
            };
            extra = new(kind.Value, raw, canonical, null);
        }

        claim = new(NumberingKind.Chapter, NumberingNamespace.Unknown, basis,
            NumberingConfidence.Explicit, raw, offset, raw.Length, raw, null, null)
            { RawJoinBefore = join, Extra = extra };
        return true;
    }

    private static bool MalformedDecimalTail(ReadOnlySpan<char> value) =>
        value.Length > 1 && value[0] == '.' && (value[1] == '.' || char.IsAsciiDigit(value[1]));

    private static bool IsBoundary(ReadOnlySpan<char> value) => value.IsEmpty ||
        char.IsWhiteSpace(value[0]) || value[0] is '.' or '[' or ']' or '(' or ')' or '_' or '-' or '–' or '—' or ',' or '+' or '&' or '#';

    private static bool CannotProject(ParsedReleaseName result) => result.Diagnostics.Any(diagnostic =>
        diagnostic.Code is ParseDiagnosticCode.InputTooLong or ParseDiagnosticCode.TimedOut);

    private static NumberingClaim[] OfKind(ParsedReleaseName result, NumberingKind kind) =>
        result.Claims.Where(claim => claim.Kind == kind).ToArray();

    private static string? Hint(NumberingClaim[] claims, bool useRangeStart)
    {
        if (claims.Length != 1 || claims[0].Confidence == NumberingConfidence.Unresolved) return null;
        var claim = claims[0];
        if (claim.Extra is { } extra) return extra.CanonicalLabel;
        if (claim.Label is { } label) return label.Value + (claim.Part?.CanonicalSuffix ?? "");
        return useRangeStart ? claim.Interval?.First.Value : null;
    }

    private static bool IsComplex(ParsedReleaseName result) => CannotProject(result) ||
        result.SeasonAliases.Length > 0 || result.EditionContexts.Length > 0 ||
        result.ReleaseAnnotations.Any(item => item.Kind == ReleaseAnnotationKind.Revision && item.ChapterClaimOffset.HasValue) ||
        result.Claims.Any(claim => claim.Interval is not null || claim.Part is not null || claim.Extra is not null ||
            claim.RawJoinBefore is not null || claim.Confidence == NumberingConfidence.Unresolved) ||
        result.Claims.GroupBy(claim => claim.Kind).Any(group => group.Count() > 1);

    internal static bool BlocksBareChapter(string path) =>
        BlocksBareChapter(ParsePathStem(path));

    internal static bool BlocksBareChapter(ParsedReleaseName parsed) => IsComplex(parsed);

    // Only a complete, contiguous typed numbering suffix may remove a
    // compound expression from a work title. Ordinary title heuristics remain.
    internal static string? CompoundTitle(string stem)
    {
        var parsed = ParseStem(stem);
        if (!IsComplex(parsed) && parsed.ChapterTitleCandidate is null && parsed.VolumeTitleCandidate is null &&
                parsed.BundleTitleCandidate is null && parsed.LeadingOrdinal is null) return null;
        return parsed.SeriesTitleCandidate;
    }

    private static string? WorkPrefix(string stem, ParsedReleaseName parsed)
    {
        var claims = parsed.Claims;
        if (CannotProject(parsed) || claims.Any(item => item.Confidence == NumberingConfidence.Unresolved)) return null;
        if (parsed.SeasonAliases.Length > 0)
            return SeasonAliasTitle(stem, parsed);
        if (claims.Length == 0) return null;
        for (var index = 1; index < claims.Length; index++)
        {
            var previous = claims[index - 1];
            var item = claims[index];
            var gap = stem[(previous.Offset + previous.Length)..item.Offset];
            if (item.RawJoinBefore is { } separator ? gap != separator : !string.IsNullOrWhiteSpace(gap))
                return null;
        }
        var end = claims[^1].Offset + claims[^1].Length;
        if (!AnnotationsOnly().IsMatch(stem[end..]) &&
            parsed.VolumeTitleCandidate is null && parsed.ChapterTitleCandidate is null && parsed.BundleTitleCandidate is null)
            return null;
        var prefix = parsed.LeadingOrdinal is { } ordinal
            ? stem[(ordinal.Offset + ordinal.Length)..claims[0].Offset] : stem[..claims[0].Offset];
        // An edition tag alone is not a work title. Do not discard a
        // meaningful work prefix or its edition-specific title wording.
        if (parsed.EditionContexts.Any(item => item.Offset == 0 && item.Length <= prefix.Length &&
            string.IsNullOrWhiteSpace(prefix[item.Length..])))
            return "";
        if (prefix.Length > 0 && !(char.IsWhiteSpace(prefix[^1]) || prefix[^1] is '.' or '_' or '-' or '–' or '—'))
            return null;
        return prefix.TrimEnd().TrimEnd('.', '_', '-', '–', '—').TrimEnd();
    }

    // BookNumbers delegates scan/cover/legacy consumers here. Compound claims
    // never collapse to one chapter or a single volume.
    internal static (string? Volume, string? Chapter) CompatibilityHints(string path, bool useRangeStart, string? knownSeriesTitle = null) =>
        CompatibilityHints(path, useRangeStart, knownSeriesTitle, out _);

    internal static (string? Volume, string? Chapter) CompatibilityHints(string path, bool useRangeStart,
        string? knownSeriesTitle, out ParsedReleaseName parsed)
    {
        parsed = ParsePathStem(path, knownSeriesTitle);
        if (CannotProject(parsed)) return (null, null);
        var parts = path.Split('/');
        var volumeClaims = OfKind(parsed, NumberingKind.Volume);
        var volume = Hint(volumeClaims, useRangeStart);
        var chapter = Hint(OfKind(parsed, NumberingKind.Chapter), useRangeStart);
        if (HasUnscopedLeadingChapter(parsed.Claims)) return (null, chapter);
        if (parsed.EditionContexts.Length == 0 && !parsed.Claims.Any(item => item.Kind == NumberingKind.EditionUnit) &&
            (volumeClaims.Length == 0 || volumeClaims is [{ IsContextualVolumeTag: true }]))
        {
            var inherited = Hint(NearestAncestorVolumeClaims(parts), useRangeStart: false);
            if (volumeClaims.Length == 0) volume = inherited;
            // Conflicting contextual tags have already been demoted in ParsePathStem.
        }
        return (volume, chapter);
    }

    // Sorting an edition does not imply original-volume membership.
    internal static string? EditionUnitForOrdering(string path, string? knownSeriesTitle = null) =>
        EditionUnitForOrdering(ParsePathStem(path, knownSeriesTitle));

    internal static string? EditionUnitForOrdering(ParsedReleaseName parsed) =>
        CannotProject(parsed) ? null : Hint(OfKind(parsed, NumberingKind.EditionUnit), useRangeStart: false);

    internal static string[]? ExplicitChapterRange(string stem) => DeclaredChapterRange(ParseStem(stem));

    internal static string[]? ExplicitChapterRangeForPath(string path, string? knownSeriesTitle = null) =>
        DeclaredChapterRange(ParsePathStem(path, knownSeriesTitle));

    private static string[]? DeclaredChapterRange(ParsedReleaseName parsed)
    {
        var chapters = OfKind(parsed, NumberingKind.Chapter);
        var volumes = OfKind(parsed, NumberingKind.Volume);
        var numbered = chapters.Where(chapter => chapter.Label is not null || chapter.Interval is not null).ToArray();
        var editionUnits = OfKind(parsed, NumberingKind.EditionUnit);
        if (HasUnscopedLeadingChapter(parsed.Claims) || parsed.VolumeContextConflict is not null ||
            parsed.SeasonAliases.Length > 0 || editionUnits.Length > 1 ||
            editionUnits.Any(unit => unit.Label is null || unit.Confidence == NumberingConfidence.Unresolved)) return null;
        // Named extras may accompany a numeric bundle but never become
        // fabricated integer members. Keep the existing single-range projection.
        if (chapters.Any(chapter => chapter.Extra is null && chapter.Label is null && chapter.Interval is null) ||
            volumes.Length > 1 || volumes.Any(volume => volume.Label is null || volume.Confidence == NumberingConfidence.Unresolved) ||
            numbered.Length != 1 || numbered[0].Part is not null ||
            numbered[0].Confidence == NumberingConfidence.Unresolved ||
            numbered[0].Interval is not { HasWholeNumberSyntax: true } range)
            return null;
        return range.DeclaredMembers().Select(label => label.Value).ToArray();
    }

    [GeneratedRegex(@"(?<![^\s._–—\[(,+&-])" + Markers + @"[\s._-]*(?<number>" + NumericToken + ")", Options, MatchTimeoutMs)]
    private static partial Regex MarkedNumber();

    [GeneratedRegex(@"\G(?<number>" + NumericToken + ")", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex BareNumber();

    [GeneratedRegex(@"\G\s*[,+&]\s*", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ListJoin();

    [GeneratedRegex(ConventionEventPattern, Options, MatchTimeoutMs)]
    private static partial Regex ConventionEvent();

    [GeneratedRegex(@"^\d{1,3}[.)]\s*(?=[\[(])", Options, MatchTimeoutMs)]
    private static partial Regex ConventionReleaseOrder();

    [GeneratedRegex(@"^\s+part\s+[0-9]", Options, MatchTimeoutMs)]
    private static partial Regex NumericPartPrefix();

    [GeneratedRegex(@"^(?:chapter|chapitre|chap|ch)\.?\s+", Options, MatchTimeoutMs)]
    private static partial Regex NamedChapterPrefix();

    [GeneratedRegex(@"^(?<raw>(?<letter>[a-z]))(?=$|[\s._\-\[\](),+&])", Options, MatchTimeoutMs)]
    private static partial Regex LetterPart();

    [GeneratedRegex(@"^(?<raw>\s+part\s+(?<ordinal>[0-9]{1,4}))(?=$|[\s._\-\[\](),+&])", Options, MatchTimeoutMs)]
    private static partial Regex PartOrdinal();

    [GeneratedRegex(@"^(?<raw>#(?<ordinal>[0-9]{1,4}))(?=$|[\s._\-\[\](),+&])", Options, MatchTimeoutMs)]
    private static partial Regex HashOrdinal();

    [GeneratedRegex(@"\G(?<label>extra(?:\s*:\s*|\s+-\s+|\s+)[\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N} .’'&:-]{0,79}|special|prologue|epilogue|bonus|omake|side[\s._-]*story|one[\s._-]*shot|interlude|afterword)(?=$|[\s._\[(,+&])", Options, MatchTimeoutMs)]
    private static partial Regex NamedExtraStart();

    [GeneratedRegex(@"^(?:extra\s*:\s*|extra\s+-\s+|extra\s+)(?<title>[\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N} .’'&:-]{0,79})$", Options, MatchTimeoutMs)]
    private static partial Regex ExtraPrefix();

    [GeneratedRegex(@"^(?:18|19|20|21)[0-9]{2}$", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ReleaseYear();

    [GeneratedRegex(@"^(?<before>\s+)?[-–—](?<after>\s+)?[0-9]+(?:\.[0-9]+)?(?:\s+|[-–—])(?<text>\p{L}.*)$",
        RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex NumericTitleTail();

    [GeneratedRegex(@"^\s*(?:[-–—]|(?:à|to)\s+)\s*(?:" + Markers +
        @"[\s._-]*)?(?<last>" + NumericToken + ")", Options, MatchTimeoutMs)]
    private static partial Regex RangeTail();

    [GeneratedRegex(@"\([^()\[\]]*\)|\[[^()\[\]]*\]", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex Tag();

    [GeneratedRegex(@"^(?:\s*(?:\([^()]*\)|\[[^\[\]]*\]))*\s*$", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex AnnotationsOnly();
}
