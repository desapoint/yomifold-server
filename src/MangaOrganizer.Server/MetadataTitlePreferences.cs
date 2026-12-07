using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record MetadataTitleVariant(string Title, string? Language, bool Romanized = false, bool Original = false);

internal static class MetadataTitlePreferences
{
    internal static readonly string[] DefaultOrder = ["en", "romanized", "original"];
    internal static readonly (string Value, string Label)[] Options =
    [
        ("en", "English"), ("romanized", "Romanized"), ("original", "Original language"),
        ("ja", "Japanese"), ("zh", "Chinese"), ("ko", "Korean"), ("fr", "French"),
        ("es", "Spanish"), ("pt", "Portuguese"), ("de", "German"), ("it", "Italian"),
        ("ar", "Arabic"), ("id", "Indonesian"), ("pl", "Polish"), ("ru", "Russian"),
        ("th", "Thai"), ("tr", "Turkish"), ("uk", "Ukrainian"), ("vi", "Vietnamese"),
    ];

    internal static bool IsValid(string[] order) => order.Length > 0 && order.Length <= Options.Length &&
        order.Distinct(StringComparer.Ordinal).Count() == order.Length &&
        order.All(value => Options.Any(option => option.Value == value));

    internal static MetadataTitleVariant? Variant(string? title, string? language = null, bool romanized = false, bool original = false)
    {
        if (title is null) return null;
        var parts = language?.ToLowerInvariant().Split('-') ?? [];
        var code = parts.FirstOrDefault();
        romanized |= parts.Skip(1).Any(part => part is "ro" or "latn");
        return new(title, code is { Length: 2 or 3 } && code.All(char.IsAsciiLetterLower) ? code : null, romanized, original);
    }

    internal static MetadataTitleVariant[] FromLocalized(JsonElement values, string? original)
    {
        if (values.ValueKind != JsonValueKind.Object) return [];
        return values.EnumerateObject().Take(40).Select(entry =>
            Variant(entry.Value.TextValue(300), entry.Name, original: entry.Name.Equals(original, StringComparison.OrdinalIgnoreCase)))
            .OfType<MetadataTitleVariant>().ToArray();
    }

    internal static SeriesMetadata Attach(SeriesMetadata metadata, IEnumerable<MetadataTitleVariant?> variants) =>
        Apply(metadata with { ProviderTitle = metadata.Title, TitleVariants = variants.OfType<MetadataTitleVariant>()
            .Where(item => item.Language is not null || item.Romanized || item.Original).Distinct().Take(64).ToArray() }, DefaultOrder);

    internal static CatalogMetadataMatch Apply(CatalogMetadataMatch match, string[] order) =>
        match with { Metadata = Apply(match.Metadata, order) };

    internal static MetadataTitleVariant[] Combine(params MetadataTitleVariant[]?[] variants) =>
        variants.OfType<MetadataTitleVariant[]>().SelectMany(items => items).Distinct().ToArray();

    internal static int Rank(SeriesMetadata metadata, string[] order)
    {
        if (metadata.TitleVariants is not { Length: > 0 } variants) return int.MaxValue;
        for (var index = 0; index < order.Length; index++)
            if (variants.Any(item => item.Title == metadata.Title && Matches(item, order[index]))) return index;
        return int.MaxValue;
    }

    internal static SeriesMetadata Apply(SeriesMetadata metadata, string[] order)
    {
        if (metadata.ProviderTitle is not { } fallback || metadata.TitleVariants is not { Length: > 0 } variants) return metadata;
        var preferred = order.Select(preference => variants.FirstOrDefault(item => Matches(item, preference)))
            .OfType<MetadataTitleVariant>().FirstOrDefault()?.Title ?? fallback;
        var aliases = MetadataRefreshPlan.FilterAlternateTitles(preferred,
            metadata.AlternateTitles.Append(metadata.Title).Append(fallback).Concat(variants.Select(item => item.Title))).Take(32).ToArray();
        return metadata with { Title = preferred, AlternateTitles = aliases, AlternateTitle = aliases.FirstOrDefault() };
    }

    private static bool Matches(MetadataTitleVariant item, string preference) => preference switch
    {
        "romanized" => item.Romanized,
        "original" => item.Original && !item.Romanized,
        _ => item.Language == preference && !item.Romanized,
    };

    internal static MetadataTitleVariant[]? Visible(SeriesMetadata metadata)
    {
        if (metadata.TitleVariants is null) return null;
        var titles = metadata.AlternateTitles.Prepend(metadata.Title).Select(MetadataRefreshPlan.ValueKey).ToHashSet();
        return metadata.TitleVariants.Where(item => titles.Contains(MetadataRefreshPlan.ValueKey(item.Title))).Distinct().Take(64).ToArray();
    }
}
