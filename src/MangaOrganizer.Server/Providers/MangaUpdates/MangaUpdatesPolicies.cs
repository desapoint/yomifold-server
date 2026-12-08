using System.Globalization;

namespace MangaOrganizer.Server;

internal static class MangaUpdatesPolicies
{
    // Convert the public base36 listing key to the stable numeric API identity.
    internal static string? NormalizeIdentity(string id)
    {
        if (!id.All(char.IsAsciiDigit))
        {
            if (id.Length > 13 || !id.All(char.IsAsciiLetterOrDigit)) return null;
            long numeric = 0;
            foreach (var value in id.ToLowerInvariant())
            {
                var digit = value is >= '0' and <= '9' ? value - '0' : value - 'a' + 10;
                if (numeric > (long.MaxValue - digit) / 36) return null;
                numeric = numeric * 36 + digit;
            }
            id = numeric.ToString(CultureInfo.InvariantCulture);
        }
        return ProviderIdentityRules.PositiveNumber(id);
    }

    internal static string? ValidateCover(string? value) =>
        ProviderArtworkUrls.HttpsUrl(value) is { Host: "cdn.mangaupdates.com" } url ? url.AbsoluteUri : null;
}
