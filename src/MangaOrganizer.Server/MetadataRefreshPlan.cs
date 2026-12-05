using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record MetadataFieldOrigin(string Source, DateTimeOffset? ObservedAt = null, string? Reference = null);
internal sealed record MetadataArtwork(string Thumbnail, string? Large, int? Width = null, int? Height = null);
internal sealed record MetadataFieldValue(string? Text, MetadataFieldOrigin Origin, MetadataArtwork? Artwork = null,
    SeriesStaffCredit[]? Staff = null);
internal sealed record MetadataRefreshField(string Key, string Label, MetadataFieldValue Current,
    Dictionary<string, MetadataFieldValue> Candidates, string Recommended, bool NeedsReview);
internal sealed record MetadataSourceReading(SeriesMetadata Metadata, MetadataFieldOrigin Origin);
internal sealed record MetadataCoverSnapshot(string? PreferenceRevision, string? Label, string? ProviderUrl,
    string? LocalKey, string? LocalRevision, EncodedCoverFingerprint? Image, string? SourceSha256)
{
    public bool HasCover => Label is not null || LocalKey is not null;
    public bool Matches(ProviderCoverDownload cover, EncodedCoverFingerprint fingerprint) =>
        Matches(Convert.ToHexStringLower(cover.SourceSha256), fingerprint);
    public bool Matches(string sourceSha256, EncodedCoverFingerprint fingerprint) =>
        SourceSha256 == sourceSha256 || Image?.Sha256 == fingerprint.Sha256;
}

internal static class MetadataRefreshPlan
{
    private sealed record Synopsis(string Text, string? Markup);
    private sealed record Field(string Key, string Label, Func<SeriesMetadata, object?> Read,
        Func<SeriesMetadata, SeriesMetadata, SeriesMetadata> Set);

    private static readonly Field[] Fields =
    [
        new("title", "Title", m => Blank(m.Title), (m, p) => m with { Title = p.Title }),
        new("alternateTitles", "Alternate titles", m => Nonempty(m.AlternateTitles), (m, p) => m with
            { AlternateTitles = p.AlternateTitles, AlternateTitle = p.AlternateTitles.FirstOrDefault() }),
        new("kind", "Publication type", m => Blank(m.Kind), (m, p) => m with { Kind = p.Kind }),
        new("summary", "Synopsis", m => m.Summary is { Length: > 0 } summary ? new Synopsis(summary, m.SummaryMarkup) : null,
            (m, p) => m with { Summary = p.Summary, SummaryMarkup = p.SummaryMarkup }),
        new("status", "Status", m => Blank(m.Status), (m, p) => m with { Status = p.Status }),
        new("chapters", "Chapters", m => m.TotalChapters, (m, p) => m with { TotalChapters = p.TotalChapters }),
        new("volumes", "Volumes", m => m.TotalVolumes, (m, p) => m with { TotalVolumes = p.TotalVolumes }),
        new("author", "Writing credits", m => Credits(m, StaffGroup.Author), (m, _) => m),
        new("artist", "Art credits", m => Credits(m, StaffGroup.Artist), (m, _) => m),
        new("format", "Format", m => Blank(m.ProviderDetails?.Format), (m, p) => Details(m, d => d with { Format = p.ProviderDetails?.Format })),
        new("country", "Country of origin", m => Blank(m.ProviderDetails?.CountryOfOrigin),
            (m, p) => Details(m, d => d with { CountryOfOrigin = p.ProviderDetails?.CountryOfOrigin })),
        new("startYear", "Start year", m => m.ProviderDetails?.StartYear, (m, p) => Details(m, d => d with { StartYear = p.ProviderDetails?.StartYear })),
        new("endYear", "End year", m => m.ProviderDetails?.EndYear, (m, p) => Details(m, d => d with { EndYear = p.ProviderDetails?.EndYear })),
        new("genres", "Genres", m => Nonempty(m.ProviderDetails?.Genres), (m, p) => Details(m, d => d with { Genres = p.ProviderDetails?.Genres ?? [] })),
        new("tags", "Tags", m => Nonempty(m.Tags), (m, p) => Details(m, d => d with { Tags = p.Tags }) with { ManualTags = null }),
        new("credits", "Other credits", m => Credits(m, StaffGroup.Other), (m, _) => m),
        new("cover", "Cover image", m => MetadataAgent.CoverUrl(m.ProviderDetails?.CoverUrl) is { } thumbnail
            ? new MetadataArtwork(thumbnail, MetadataAgent.CoverUrl(m.ProviderDetails?.CoverLargeUrl)) : null,
            (m, p) => Details(m, d => d with { CoverUrl = p.ProviderDetails?.CoverUrl, CoverLargeUrl = p.ProviderDetails?.CoverLargeUrl,
                CoverIntermediateUrl = p.ProviderDetails?.CoverIntermediateUrl })),
    ];

    public static Dictionary<string, MetadataFieldOrigin> TrackWrite(SeriesMetadata? before, SeriesMetadata after,
        SeriesMetadata? provider, DateTimeOffset? observedAt)
    {
        var origins = new Dictionary<string, MetadataFieldOrigin>(before?.FieldOrigins ?? []);
        foreach (var field in Fields)
        {
            // Cover selection has its own revision and ownership, separate from the provider artwork saved here.
            if (field.Key == "cover") continue;
            var value = field.Read(after);
            if (HasManualOverride(after, field.Key))
            {
                origins[field.Key] = Manual;
                continue;
            }
            if (before is not null && origins.GetValueOrDefault(field.Key)?.Source == Manual.Source
                && Same(field.Read(before), value) && !HasManualOverride(before, field.Key)) continue;
            if (value is not null && provider?.ProviderId is { } id && Same(value, field.Read(provider)))
            {
                origins[field.Key] = AniList(id, observedAt);
                continue;
            }
            if (before is not null && Same(field.Read(before), value) && !HasManualOverride(before, field.Key)) continue;
            if (value is null && before is null) continue;
            origins[field.Key] = value is not null && before is not null && HasManualOverride(before, field.Key) && after.ProviderId is { } linked
                ? AniList(linked, null) : Manual;
        }
        return origins;
    }

    public static MetadataRefreshField[] Compare(LinkedMetadata original, IReadOnlyList<MetadataSourceReading> sources, bool fill,
        string currentCoverUrl, EncodedCoverFingerprint? proposedArtwork)
    {
        var current = original.Metadata;
        var changes = new List<MetadataRefreshField>();
        foreach (var field in Fields)
        {
            if (field.Key == "cover" && proposedArtwork is null) continue;
            var before = field.Read(current);
            var currentStaff = SeriesStaff.Fields.TryGetValue(field.Key, out var staffGroup) ?
                SeriesStaff.Select(current.Staff, staffGroup).ToArray() : null;
            var staffOrigins = currentStaff?.Select(credit => credit.Origin).Distinct().ToArray() ?? [];
            var origin = staffOrigins.Length switch
            {
                0 => Origin(current, field.Key),
                1 => staffOrigins[0],
                _ => new("mixed"),
            };
            var replacesArtwork = field.Key == "cover" && original.Cover?.HasCover == true;
            if (field.Key == "cover")
            {
                origin = original.Cover?.Label switch
                {
                    "AniList cover" when current.ProviderId is { } id => current.FieldOrigins?.GetValueOrDefault(field.Key) ?? AniList(id, null),
                    not null => Manual,
                    _ => new("automatic"),
                };
                before = replacesArtwork ? original.Cover?.Label ?? "Automatic cover" : null;
            }
            var candidates = sources.Select(source => (source.Origin, Value: field.Read(source.Metadata)))
                .Where(item => item.Value is not null).ToArray();
            if (!candidates.Any(item => !Same(before, item.Value))) continue;
            var disagreement = candidates.Skip(1).Any(item => !Same(candidates[0].Value, item.Value));
            var currentOrigins = staffOrigins.Length == 0 ? [origin] : staffOrigins;
            var differentSource = before is not null && currentOrigins.Any(saved => saved.Source is not ("manual" or "legacy" or "automatic") &&
                !candidates.Any(item => item.Origin.Source == saved.Source &&
                    (saved.Reference?.StartsWith("https://", StringComparison.Ordinal) != true || item.Origin.Reference == saved.Reference)));
            var protectedValue = currentOrigins.Any(saved => saved.Source == "manual" || before is not null && saved.Source == "legacy");
            var recommended = "current";
            if (!replacesArtwork && !protectedValue && !disagreement && !differentSource && (before is null || !fill))
            {
                // Prefer the source of the saved value when the selected sources agree.
                recommended = candidates.FirstOrDefault(item => item.Origin.Source == origin.Source).Origin?.Source
                    ?? candidates[0].Origin.Source;
            }
            var display = field.Key == "cover"
                ? new MetadataFieldValue((string?)before, origin, replacesArtwork
                    ? new(currentCoverUrl, currentCoverUrl + "?highResolution=true", original.Cover?.Image?.Width, original.Cover?.Image?.Height) : null)
                : Display(before, origin) with { Staff = currentStaff };
            changes.Add(new(field.Key, field.Label, display,
                candidates.ToDictionary(item => item.Origin.Source, item => Display(
                    item.Value is MetadataArtwork artwork && proposedArtwork is not null
                        ? artwork with { Width = proposedArtwork.Width, Height = proposedArtwork.Height } : item.Value, item.Origin)),
                recommended, replacesArtwork || disagreement || differentSource || (protectedValue && (!fill || before is null))));
        }
        return changes.ToArray();
    }

    public static SeriesMetadata Apply(SeriesMetadata current, IReadOnlyDictionary<string, MetadataSourceReading> choices)
    {
        var origins = new Dictionary<string, MetadataFieldOrigin>(current.FieldOrigins ?? []);
        var staffChoices = SeriesStaff.Fields.Where(field => choices.ContainsKey(field.Key)).ToArray();
        if (staffChoices.Length > 0)
        {
            var replaced = staffChoices.Aggregate((StaffGroup)0, (groups, field) => groups | field.Value);
            var staff = SeriesStaff.Select(current.Staff, StaffGroup.All & ~replaced).ToList();
            foreach (var source in staffChoices.GroupBy(field => choices[field.Key]))
            {
                var groups = source.Aggregate((StaffGroup)0, (selected, field) => selected | field.Value);
                staff.AddRange(SeriesStaff.Select(source.Key.Metadata.Staff, groups).Select(credit => credit with { Origin = source.Key.Origin }));
            }
            current = current with
            {
                SavedStaff = staff.Distinct().ToArray(),
                ManualAuthor = replaced.HasFlag(StaffGroup.Author) ? "" : current.ManualAuthor,
                ManualArtist = replaced.HasFlag(StaffGroup.Artist) ? "" : current.ManualArtist,
            };
        }
        foreach (var field in Fields)
        {
            if (!choices.TryGetValue(field.Key, out var value)) continue;
            current = field.Set(current, value.Metadata);
            origins[field.Key] = value.Origin;
        }
        return current with { FieldOrigins = origins };
    }

    public static SeriesMetadata KeepOtherSourceDetails(SeriesMetadata original, SeriesMetadata edited)
    {
        foreach (var field in Fields)
        {
            if (field.Key is not ("format" or "country" or "startYear" or "endYear" or "genres")) continue;
            if (original.FieldOrigins?.GetValueOrDefault(field.Key)?.Source is null or "anilist" or "manual" or "legacy") continue;
            if (field.Read(original) is not null) edited = field.Set(edited, original);
        }
        return edited;
    }

    public static MetadataFieldOrigin AniList(int id, DateTimeOffset? date) => new("anilist", date, MetadataAgent.ListingUrl(id));
    public static bool SameReading(SeriesMetadata original, SeriesMetadata current) =>
        Fields.All(field => Same(field.Read(original), field.Read(current)));
    private static readonly MetadataFieldOrigin Manual = new("manual");
    private static MetadataFieldOrigin Origin(SeriesMetadata current, string key) => current.FieldOrigins?.GetValueOrDefault(key)
        ?? (HasManualOverride(current, key) ? Manual : new("legacy"));
    private static bool HasManualOverride(SeriesMetadata value, string field) => field switch
    {
        "author" => value.ManualAuthor is not null,
        "artist" => value.ManualArtist is not null,
        "tags" => value.ManualTags is not null,
        _ => false,
    };

    private static SeriesMetadata Details(SeriesMetadata m, Func<AniListDetails, AniListDetails> update) => m with
    {
        ProviderDetails = update(m.ProviderDetails ?? new(null, null, null, null, null, [], [], [])),
    };

    private static AniListCredit[]? Credits(SeriesMetadata metadata, StaffGroup group) => Nonempty(SeriesStaff.Select(metadata.Staff, group)
        .Select(credit => new AniListCredit(credit.Name, credit.Role)).OrderBy(credit => credit.Name, StringComparer.OrdinalIgnoreCase)
        .ThenBy(credit => credit.Role, StringComparer.OrdinalIgnoreCase).ToArray());

    private static T[]? Nonempty<T>(T[]? items) => items is { Length: > 0 } ? items : null;
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static bool Same(object? old, object? fresh) => Equals(old, fresh) ||
        old is Array && fresh is Array && JsonSerializer.Serialize(old) == JsonSerializer.Serialize(fresh);
    private static MetadataFieldValue Display(object? value, MetadataFieldOrigin origin) => value switch
    {
        MetadataArtwork artwork => new("Provider cover", origin, artwork),
        Synopsis synopsis => new(synopsis.Text, origin),
        string[] names => new(string.Join(", ", names), origin),
        SeriesTag[] tags => new(string.Join(", ", tags.Select(tag => tag.Spoiler ? tag.Name + " (spoiler)" : tag.Name)), origin),
        AniListCredit[] credits => new(string.Join(", ", credits.Select(credit => credit.Role is { } role ? $"{credit.Name} ({role})" : credit.Name)), origin),
        _ => new(value?.ToString(), origin),
    };
}
