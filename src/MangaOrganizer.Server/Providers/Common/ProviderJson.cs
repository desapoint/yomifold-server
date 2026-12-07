using System.Globalization;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal static class ProviderJson
{
    internal static JsonElement Get(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) ? field : default;

    internal static IEnumerable<JsonElement> Items(this JsonElement value, string key) =>
        value.Get(key) is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray().Take(100) : [];

    internal static JsonElement RequiredArray(this JsonElement value, string key, string provider) =>
        value.Get(key) is { ValueKind: JsonValueKind.Array } items ? items :
            throw new MetadataLookupException($"{provider} returned an unexpected result.");

    internal static string? Text(this JsonElement value, string key, int limit) => value.Get(key).TextValue(limit);

    internal static string? TextValue(this JsonElement value, int limit) =>
        value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text
            ? text[..Math.Min(limit, text.Length)] : null;

    internal static int? Number(this JsonElement value, string key, int limit = 100_000)
    {
        var raw = value.Get(key);
        var number = raw.ValueKind == JsonValueKind.Number ? raw.GetRawText() : raw.TextValue(20);
        return int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 && parsed <= limit ? parsed : null;
    }

    internal static string? Identifier(this JsonElement value, string key)
    {
        var raw = value.Get(key);
        var id = raw.ValueKind == JsonValueKind.Number ? raw.GetRawText() : raw.TextValue(32);
        return long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed.ToString(CultureInfo.InvariantCulture) : null;
    }

    internal static string[] Names(this IEnumerable<string?> values, string? except = null) =>
        values.OfType<string>().Where(value => !value.Equals(except, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToArray();

    internal static string? Link(this JsonElement value, string key) =>
        value.Text(key, 2048) is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme == "https" && uri.UserInfo.Length == 0 ? url : null;
}
