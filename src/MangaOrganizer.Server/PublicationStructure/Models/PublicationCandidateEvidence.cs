using System.Text.Json;

namespace MangaOrganizer.Server;

internal enum PublicationCandidateKind { Work, Volume, Chapter, NumberingScheme }
internal enum PublicationCandidateBasis { Filename, AncestorFolder, ArchiveFolder, ReviewedCoverage, Edition, Alias, ImportDraft, Reconciliation }

internal sealed record PublicationCandidateKey(PublicationCandidateKind Kind, NumberingNamespace Namespace, string Label,
    string? WorkKey = null, string? Edition = null, string? Volume = null)
{
    internal string? IndexKey()
    {
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(Namespace) || !ValidText(Label, 300) ||
            !ValidOptional(WorkKey, 512) || !ValidOptional(Edition, 160) || !ValidOptional(Volume, 100)) return null;
        var label = Kind switch
        {
            PublicationCandidateKind.Work => SeriesSuggestions.Normalize(Label),
            PublicationCandidateKind.Volume => NumericPublicationLabel.Parse(Label.Trim())?.Value ?? Label.Trim(),
            PublicationCandidateKind.NumberingScheme => Label.Trim(),
            _ => PublicationChapterOrdering.CanonicalLabel(Label),
        };
        var volume = Volume is null ? null : NumericPublicationLabel.Parse(Volume.Trim())?.Value ?? Volume.Trim();
        return label.Length == 0 ? null : JsonSerializer.Serialize(this with { Label = label, Volume = volume });
    }

    internal static bool ValidText(string? value, int max) =>
        value is { Length: > 0 } && value.Length <= max && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool ValidOptional(string? value, int max) => value is null || ValidText(value, max);
}

internal sealed record PublicationArchiveDependency(int ExtractorRevision, int PageRevision);
internal sealed record PublicationCandidateDependency(string LocationId, PublicationSourceRevision Source,
    string? LegacyRevision = null, PublicationArchiveDependency? Archive = null);

internal sealed record PublicationCandidate(string Id, PublicationCandidateKey Key, PublicationCandidateBasis Basis,
    string EvidenceLocationId, string RawObservation);
internal sealed record PublicationCandidateProposal(PublicationSourceRevision Source, PublicationCandidate[] Candidates,
    PublicationCandidateDependency[] Dependencies);

internal sealed record PublicationCandidateGeneration(string Id, string LocationId, string Key, long Revision,
    DateTimeOffset ObservedAt, PublicationCandidateProposal Proposal);
internal sealed record PublicationCandidateGroup(PublicationCandidateGeneration Generation, bool Current,
    PublicationCandidateReview? Review, PublicationCandidateReview? PreviousReview);
internal sealed record PublicationCandidateMatch(PublicationCandidateGeneration Generation, PublicationCandidate[] Matches, bool Current);
internal sealed record PublicationCandidatePage(PublicationCandidateMatch[] Groups, string? NextCursor);

internal enum PublicationReviewAction { Select, Lock, Unlock, Clear, Undo }
internal enum PublicationReviewDisposition { Unreviewed, Selected, Locked, Cleared }
internal sealed record PublicationCandidateReview(string GenerationId, long Version, Guid OperationId, Guid ActorId,
    DateTimeOffset DecidedAt, PublicationReviewAction Action, PublicationReviewDisposition Disposition, string? CandidateId,
    long? UndoVersion);
internal sealed record PublicationCandidateReviewChange(Guid OperationId, long ExpectedVersion, PublicationReviewAction Action, string? CandidateId = null);
