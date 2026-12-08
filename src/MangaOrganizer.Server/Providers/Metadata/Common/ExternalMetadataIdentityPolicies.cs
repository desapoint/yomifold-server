namespace MangaOrganizer.Server;

// Link-only identities may be returned by metadata providers without having an
// active provider module of their own. Preserve their existing canonical rules.
internal static class ExternalMetadataIdentityPolicies
{
    internal static readonly IReadOnlyDictionary<string, Func<string, string?>> Normalizers =
        new Dictionary<string, Func<string, string?>>(StringComparer.Ordinal)
        {
            ["myanimelist"] = id => ProviderIdentityRules.PositiveNumber(id),
        };
}
