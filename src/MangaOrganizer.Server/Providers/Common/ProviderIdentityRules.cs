using System.Globalization;

namespace MangaOrganizer.Server;

internal static class ProviderIdentityRules
{
    internal static string CanonicalKey(string provider) =>
        provider.ToLowerInvariant().Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal);

    internal static string? PositiveNumber(string id, long maximum = long.MaxValue) =>
        long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) && numeric > 0 && numeric <= maximum
            ? numeric.ToString(CultureInfo.InvariantCulture) : null;
}
