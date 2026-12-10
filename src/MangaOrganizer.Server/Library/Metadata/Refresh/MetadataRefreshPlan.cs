using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record MetadataOriginLink(string Source, string? Reference);
internal sealed record MetadataItemOrigin(string Value, MetadataOriginLink[] Sources);
internal sealed record MetadataFieldOrigin(string Source, DateTimeOffset? ObservedAt = null, string? Reference = null,
    MetadataOriginLink[]? Sources = null, MetadataItemOrigin[]? Items = null);
internal sealed record MetadataArtwork(string Thumbnail, string? Large, int? Width = null, int? Height = null, string? LocalFile = null, string? Selection = null);
internal sealed record MetadataFieldValue(string? Text, MetadataFieldOrigin Origin, MetadataArtwork? Artwork = null,
    SeriesStaffCredit[]? Staff = null);
internal sealed record MetadataRefreshField(string Key, string Label, MetadataFieldValue Current,
    Dictionary<string, MetadataFieldValue> Candidates, string Recommended, bool NeedsReview);
internal sealed record MetadataSourceReading(SeriesMetadata Metadata, MetadataFieldOrigin Origin, ReviewedProviderCover? Cover = null)
{
    // Only review-time evidence; do not persist nested snapshots in the provider cache.
    [System.Text.Json.Serialization.JsonIgnore]
    internal MetadataSourceReading[] EmbeddedReadings { get; init; } = [];
}
internal sealed record MetadataArtworkProposal(ReviewedProviderCover Cover, EncodedCoverFingerprint Fingerprint);
internal sealed record MetadataCoverSnapshot(string? PreferenceRevision, string? Label, string? ProviderUrl,
    string? LocalKey, string? LocalRevision, EncodedCoverFingerprint? Image, string? SourceSha256, string? LocalFile = null)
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
        new("cover", "Cover image", m => ProviderArtworkUrls.Resolve(m.ProviderDetails?.CoverUrl)?.Url is { } thumbnail
            ? new MetadataArtwork(thumbnail, ProviderArtworkUrls.Resolve(m.ProviderDetails?.CoverLargeUrl)?.Url) : null,
            (m, p) => Details(m, d => d with { CoverUrl = p.ProviderDetails?.CoverUrl, CoverLargeUrl = p.ProviderDetails?.CoverLargeUrl,
                CoverIntermediateUrl = p.ProviderDetails?.CoverIntermediateUrl })),
    ];

    public static Dictionary<string, MetadataFieldOrigin> TrackWrite(SeriesMetadata? before, SeriesMetadata after)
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
            if (before is not null && Same(field.Read(before), value) && !HasManualOverride(before, field.Key)) continue;
            if (value is null && before is null) continue;
            origins[field.Key] = Manual;
        }
        return origins;
    }

    public static MetadataRefreshField[] Compare(LinkedMetadata original, IReadOnlyList<MetadataSourceReading> sources, bool fill,
        string currentCoverUrl, IReadOnlyDictionary<string, MetadataArtworkProposal> proposedArtwork, bool publicationOnly = false)
    {
        var current = original.Metadata;
        var changes = new List<MetadataRefreshField>();
        foreach (var field in Fields)
        {
            if (publicationOnly && field.Key is not ("status" or "chapters" or "volumes")) continue;
            if (field.Key == "cover" && proposedArtwork.Count == 0) continue;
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
                    not null => current.FieldOrigins?.GetValueOrDefault(field.Key) ?? Manual,
                    _ => original.Cover?.LocalFile is not null ? new("local") : new("automatic"),
                };
                before = replacesArtwork ? original.Cover?.Label ?? "Automatic cover" : null;
            }
            var candidates = field.Key == "cover"
                ? proposedArtwork.Select(item => (Source: item.Key, Origin: item.Value.Cover.Origin,
                    Value: (object?)new MetadataArtwork(item.Value.Cover.Thumbnail, item.Value.Cover.Large,
                        item.Value.Fingerprint.Width, item.Value.Fingerprint.Height))).ToArray()
                : sources.Select(source => (Source: source.Origin.Source,
                    Origin: source.Metadata.FieldOrigins?.GetValueOrDefault(field.Key) ?? source.Origin, Value: field.Read(source.Metadata)))
                    .Where(item => item.Value is not null).ToArray();
            if (!candidates.Any(item => !Same(before, item.Value))) continue;
            var combined = candidates.FirstOrDefault(item => item.Source == "combined");
            var disagreement = combined.Source is null && candidates.Skip(1).Any(item => !Same(candidates[0].Value, item.Value));
            var currentOrigins = staffOrigins.Length == 0 ? [origin] : staffOrigins;
            var differentSource = before is not null && currentOrigins.Any(saved => saved.Source is not ("manual" or "legacy" or "automatic") &&
                !candidates.Any(item => item.Origin.Source == saved.Source &&
                    (saved.Reference?.StartsWith("https://", StringComparison.Ordinal) != true || item.Origin.Reference == saved.Reference)));
            var protectedValue = currentOrigins.Any(saved => saved.Source == "manual" || before is not null && saved.Source == "legacy");
            var recommended = "current";
            if (!replacesArtwork && !protectedValue && !disagreement && !differentSource && (before is null || !fill))
            {
                // Prefer the source of the saved value when the selected sources agree.
                recommended = combined.Source ?? candidates.FirstOrDefault(item => item.Origin.Source == origin.Source).Source
                    ?? candidates[0].Source;
            }
            var display = field.Key == "cover"
                ? new MetadataFieldValue((string?)before, origin, replacesArtwork
                    ? new(currentCoverUrl, currentCoverUrl + "?highResolution=true", original.Cover?.Image?.Width, original.Cover?.Image?.Height, original.Cover?.LocalFile,
                        original.Cover?.LocalFile is not null ? original.Cover.Label is null ? "Automatically selected" : "Manually selected" : null) : null)
                : Display(before, origin) with { Staff = currentStaff };
            changes.Add(new(field.Key, field.Label, display,
                candidates.ToDictionary(item => item.Source, item => Display(item.Value, item.Origin)),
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
                staff.AddRange(SeriesStaff.Select(source.Key.Metadata.Staff, groups)
                    .Select(credit => source.Key.Origin.Source == "combined" ? credit : credit with { Origin = source.Key.Origin }));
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
            if (field.Key == "cover" && value.Cover is { } cover)
            {
                current = Details(current, details => details with
                    { CoverUrl = cover.Thumbnail, CoverLargeUrl = cover.Large, CoverIntermediateUrl = cover.Intermediate });
                origins[field.Key] = cover.Origin;
                continue;
            }
            current = field.Set(current, value.Metadata);
            origins[field.Key] = value.Metadata.FieldOrigins?.GetValueOrDefault(field.Key) ?? value.Origin;
        }
        var titles = MetadataTitlePreferences.Combine(current.TitleVariants, choices.GetValueOrDefault("title")?.Metadata.TitleVariants,
            choices.GetValueOrDefault("alternateTitles")?.Metadata.TitleVariants);
        return NormalizeAlternateTitles(current with { FieldOrigins = origins,
            TitleVariants = titles.Length > 0 ? titles : current.TitleVariants });
    }

    public static SeriesMetadata Compose(MetadataSourceReading[] sources, bool combineLists, string[]? titleOrder = null)
    {
        var choices = new Dictionary<string, MetadataSourceReading>();
        foreach (var field in Fields)
        {
            var available = sources.Where(source => field.Read(source.Metadata) is not null).ToArray();
            if (available.Length > 0) choices[field.Key] = available[0];
            if (!combineLists || available.Length < 2) continue;
            var origin = CombinedOrigin(available.Select(item => item.Origin), available
                .SelectMany(item => ItemNames(field.Read(item.Metadata)).Select(name => (name, item.Origin))));
            var primary = available[0].Metadata;
            switch (field.Key)
            {
                case "alternateTitles":
                    choices[field.Key] = new(primary with { TitleVariants = MetadataTitlePreferences.Combine(available.Select(item => item.Metadata.TitleVariants).ToArray()),
                        AlternateTitles = available.SelectMany(item => item.Metadata.AlternateTitles)
                        .Where(value => !value.Equals(sources[0].Metadata.Title, StringComparison.OrdinalIgnoreCase))
                        .DistinctBy(ValueKey).Take(32).ToArray() }, origin);
                    break;
                case "tags":
                    var tags = available.SelectMany(item => item.Metadata.Tags).GroupBy(tag => ValueKey(tag.Name))
                        .Select(group => new SeriesTag(group.First().Name, group.Any(tag => tag.Spoiler))).Take(100).ToArray();
                    choices[field.Key] = new(Details(primary, details => details with { Tags = tags }) with { ManualTags = null }, origin);
                    break;
                case "genres":
                    choices[field.Key] = new(Details(primary, details => details with { Genres = available
                        .SelectMany(item => item.Metadata.ProviderDetails?.Genres ?? []).DistinctBy(ValueKey).Take(100).ToArray() }), origin);
                    break;
            }
        }
        var empty = new SeriesMetadata("", "manga", null, null, null, null, null, null);
        var cover = sources.FirstOrDefault(source => source.Metadata.ProviderDetails?.CoverUrl is not null);
        choices.Remove("cover");
        var metadata = Apply(empty, choices);
        if (combineLists)
        {
            var staff = sources.SelectMany(item => item.Metadata.Staff.Select(credit => credit with
                { Origin = item.Origin.Source == "combined" || item.Origin.Source == "saved" ? credit.Origin : item.Origin }))
                .GroupBy(credit => (ValueKey(credit.Name), ValueKey(credit.Role ?? "")))
                .Select(group => group.First() with { Origin = CombinedOrigin(group.Select(credit => credit.Origin)) }).Take(200).ToArray();
            var origins = metadata.FieldOrigins!;
            foreach (var field in SeriesStaff.Fields)
            {
                var credits = SeriesStaff.Select(staff, field.Value).ToArray();
                if (credits.Length > 0) origins[field.Key] = CombinedOrigin(credits.Select(credit => credit.Origin),
                    credits.Select(credit => ($"{credit.Name} · {credit.Role}", credit.Origin)));
            }
            metadata = metadata with { SavedStaff = staff };
        }
        if (titleOrder is not null && sources.Where(source => source.Metadata.Title.Length > 0)
            .OrderBy(source => MetadataTitlePreferences.Rank(source.Metadata, titleOrder)).FirstOrDefault() is { } preferred)
        {
            var previousTitle = metadata.Title;
            var labels = MetadataTitlePreferences.Combine(preferred.Metadata.TitleVariants, metadata.TitleVariants);
            if (preferred.Metadata.Title != previousTitle)
            {
                var origins = metadata.FieldOrigins!;
                var existingOrigin = origins.GetValueOrDefault("alternateTitles");
                var previousOrigin = origins.GetValueOrDefault("title");
                var preferredOrigin = preferred.Metadata.FieldOrigins?.GetValueOrDefault("alternateTitles") ?? preferred.Origin;
                var aliases = FilterAlternateTitles(preferred.Metadata.Title,
                    preferred.Metadata.AlternateTitles.Concat(metadata.AlternateTitles).Append(previousTitle))
                    .Where(value => value.Length > 0).Take(32).ToArray();
                var attributed = aliases.Select(alias =>
                {
                    var item = existingOrigin?.Items?.FirstOrDefault(entry => ValueKey(entry.Value) == ValueKey(alias));
                    var origin = alias == previousTitle ? previousOrigin :
                        preferred.Metadata.AlternateTitles.Contains(alias) ? preferredOrigin : existingOrigin;
                    return (alias, item is not null ? new MetadataFieldOrigin("combined", Sources: item.Sources) : origin ?? preferred.Origin);
                }).ToArray();
                if (attributed.Length > 0)
                    origins["alternateTitles"] = CombinedOrigin(attributed.Select(item => item.Item2), attributed);
                metadata = metadata with { Title = preferred.Metadata.Title, AlternateTitles = aliases };
                origins["title"] = preferred.Metadata.FieldOrigins?.GetValueOrDefault("title") ?? preferred.Origin;
            }
            metadata = NormalizeAlternateTitles(metadata with { TitleVariants = labels.Length == 0 ? null : labels });
        }
        if (cover is null) return metadata;
        metadata.FieldOrigins!["cover"] = cover.Origin;
        return Details(metadata, details => details with
        {
            CoverUrl = cover.Metadata.ProviderDetails?.CoverUrl,
            CoverLargeUrl = cover.Metadata.ProviderDetails?.CoverLargeUrl,
            CoverIntermediateUrl = cover.Metadata.ProviderDetails?.CoverIntermediateUrl,
        });
    }

    internal static string[] FilterAlternateTitles(string title, IEnumerable<string> alternates)
    {
        var primary = ValueKey(title);
        return alternates.Where(value => ValueKey(value) != primary).DistinctBy(ValueKey).ToArray();
    }

    internal static SeriesMetadata NormalizeAlternateTitles(SeriesMetadata metadata)
    {
        var alternates = FilterAlternateTitles(metadata.Title, metadata.AlternateTitles).Where(value => value.Length > 0).Take(32).ToArray();
        if (alternates.SequenceEqual(metadata.AlternateTitles))
            return metadata with { AlternateTitle = alternates.FirstOrDefault(), TitleVariants = MetadataTitlePreferences.Visible(metadata) };
        var origins = metadata.FieldOrigins;
        if (origins?.GetValueOrDefault("alternateTitles") is { Items: { } items } origin)
        {
            var keys = alternates.Select(ValueKey).ToHashSet();
            origins = new(origins) { ["alternateTitles"] = origin with
                { Items = items.Where(item => keys.Contains(ValueKey(item.Value))).ToArray() } };
        }
        var normalized = metadata with { AlternateTitles = alternates, AlternateTitle = alternates.FirstOrDefault(), FieldOrigins = origins };
        return normalized with { TitleVariants = MetadataTitlePreferences.Visible(normalized) };
    }

    internal static string ValueKey(string value) =>
        string.Join(' ', value.Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static IEnumerable<string> ItemNames(object? value) => value switch
    {
        string[] names => names,
        SeriesTag[] tags => tags.Select(tag => tag.Name),
        MetadataCredit[] credits => credits.Select(credit => $"{credit.Name} · {credit.Role}"),
        _ => [],
    };

    private static IEnumerable<MetadataOriginLink> Links(MetadataFieldOrigin origin) =>
        origin.Sources ?? [new(origin.Source, origin.Reference)];

    private static MetadataFieldOrigin CombinedOrigin(IEnumerable<MetadataFieldOrigin> origins,
        IEnumerable<(string Name, MetadataFieldOrigin Origin)>? items = null)
    {
        var values = origins.ToArray();
        var links = values.SelectMany(Links).Distinct().ToArray();
        var itemSources = items?.GroupBy(item => ValueKey(item.Name)).Select(group =>
            new MetadataItemOrigin(group.First().Name, group.SelectMany(item => Links(item.Origin)).Distinct().ToArray())).ToArray();
        if (links.Length == 1 && values.Length > 0)
            return new(links[0].Source, values[0].ObservedAt, links[0].Reference, null, itemSources);
        return new("combined", Reference: string.Join(", ", links.Select(item => item.Source).Distinct()),
            Sources: links, Items: itemSources);
    }

    internal static SeriesMetadata WithEditableDetails(SeriesMetadata metadata, string[]? genres,
        EditablePublicationFacts? publication)
    {
        var updated = Details(metadata, detail => detail with
        {
            Genres = genres ?? detail.Genres,
            Format = publication is null ? detail.Format : Blank(publication.Format?.Trim()),
            CountryOfOrigin = publication is null ? detail.CountryOfOrigin : Blank(publication.Country?.Trim()),
            StartYear = publication is null ? detail.StartYear : publication.StartYear,
            EndYear = publication is null ? detail.EndYear : publication.EndYear,
        });
        if (metadata.FieldOrigins is not { } reviewed) return updated;
        var origins = new Dictionary<string, MetadataFieldOrigin>(reviewed);
        foreach (var field in Fields.Where(field => field.Key is "genres" or "format" or "country" or "startYear" or "endYear"))
            if (!Same(field.Read(metadata), field.Read(updated))) origins[field.Key] = Manual;
        return updated with { FieldOrigins = origins };
    }

    internal static SeriesMetadata ClearEditable(SeriesMetadata metadata) => metadata with
    {
        ManualTags = [], SavedStaff = [], ManualAuthor = null, ManualArtist = null, FieldOrigins = [],
        ProviderDetails = metadata.ProviderDetails is { } detail
            ? new(detail.CoverUrl, null, null, null, null, [], [], [], detail.CoverLargeUrl, detail.CoverIntermediateUrl)
            : null
    };

    internal static SeriesMetadata AttributeReviewedFields(SeriesMetadata saved, SeriesMetadata? previous,
        IReadOnlyDictionary<string, SeriesMetadata[]> verified)
    {
        var origins = new Dictionary<string, MetadataFieldOrigin>(saved.FieldOrigins ?? TrackWrite(previous, saved));
        var staff = saved.Staff;
        foreach (var field in Fields.Where(field => verified.ContainsKey(field.Key)))
        {
            var actual = field.Read(saved);
            if (actual is null || field.Key == "cover") continue;
            var sources = verified[field.Key].Concat(previous is null ? [] : [previous]).ToArray();
            var choices = sources.Select(source => (Metadata: source, Value: field.Read(source),
                Origin: source.FieldOrigins?.GetValueOrDefault(field.Key))).Where(item => item.Origin is not null).ToArray();
            if (SeriesStaff.Fields.TryGetValue(field.Key, out var role))
            {
                var selected = SeriesStaff.Select(staff, role).ToArray();
                var supplied = choices.SelectMany(item => SeriesStaff.Select(item.Metadata.Staff, role)).ToArray();
                var replacements = selected.Select(credit =>
                {
                    var found = supplied.Where(item => ValueKey(item.Name) == ValueKey(credit.Name) &&
                        ValueKey(item.Role ?? "") == ValueKey(credit.Role ?? "")).Select(item => item.Origin).ToArray();
                    return found.Length == 0 ? credit : credit with { Origin = CombinedOrigin(found) };
                }).ToArray();
                staff = replacements.Concat(SeriesStaff.Select(staff, StaffGroup.All & ~role))
                    .GroupBy(credit => (ValueKey(credit.Name), ValueKey(credit.Role ?? "")))
                    .Select(group => group.First() with { Origin = CombinedOrigin(group.Select(credit => credit.Origin)) }).ToArray();
                if (replacements.Length > 0) origins[field.Key] = CombinedOrigin(replacements.Select(credit => credit.Origin));
                continue;
            }
            var names = ItemNames(actual).ToArray();
            if (names.Length == 0)
            {
                var match = choices.FirstOrDefault(choice => Same(choice.Value, actual));
                if (match.Origin is not null) origins[field.Key] = match.Origin;
                continue;
            }
            var matched = names.SelectMany(name =>
            {
                var sources = choices.Where(choice => ItemNames(choice.Value).Any(value => ValueKey(value) == ValueKey(name)))
                    .Select(choice =>
                    {
                        var origin = choice.Origin!;
                        var item = origin.Items?.FirstOrDefault(entry => ValueKey(entry.Value) == ValueKey(name));
                        return item is null ? origin : origin with { Sources = item.Sources, Items = null };
                    }).ToArray();
                return (sources.Length == 0 ? [Manual] : sources).Select(origin => (name, origin));
            }).ToArray();
            origins[field.Key] = CombinedOrigin(matched.Select(item => item.origin), matched);
        }
        return saved with { FieldOrigins = origins, SavedStaff = staff, StaffEdits = null };
    }

    public static SeriesMetadata EditComposition(SeriesMetadata planned, SeriesMetadata edited, SeriesTag[]? tags)
    {
        var staff = edited.StaffEdits?.Select(edit => planned.Staff.FirstOrDefault(credit =>
            credit.Name == edit.Name && credit.Role == edit.Role) ?? new(edit.Name, edit.Role, Manual)).ToArray();
        var value = planned with
        {
            Title = edited.Title, Kind = edited.Kind, AlternateTitle = edited.AlternateTitle, AlternateTitles = edited.AlternateTitles,
            TitleVariants = edited.TitleVariants ?? planned.TitleVariants,
            Summary = edited.Summary, SummaryMarkup = edited.SummaryMarkup, Status = edited.Status,
            TotalChapters = edited.TotalChapters, TotalVolumes = edited.TotalVolumes,
            SavedStaff = staff ?? planned.Staff, ManualAuthor = edited.ManualAuthor, ManualArtist = edited.ManualArtist,
            ManualTags = tags,
        };
        return value with { FieldOrigins = TrackWrite(planned, value) };
    }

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

    private static SeriesMetadata Details(SeriesMetadata m, Func<MetadataDetails, MetadataDetails> update) => m with
    {
        ProviderDetails = update(m.ProviderDetails ?? new(null, null, null, null, null, [], [], [])),
    };

    private static MetadataCredit[]? Credits(SeriesMetadata metadata, StaffGroup group) => Nonempty(SeriesStaff.Select(metadata.Staff, group)
        .Select(credit => new MetadataCredit(credit.Name, credit.Role)).OrderBy(credit => credit.Name, StringComparer.OrdinalIgnoreCase)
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
        MetadataCredit[] credits => new(string.Join(", ", credits.Select(credit => credit.Role is { } role ? $"{credit.Name} ({role})" : credit.Name)), origin),
        _ => new(value?.ToString(), origin),
    };
}
