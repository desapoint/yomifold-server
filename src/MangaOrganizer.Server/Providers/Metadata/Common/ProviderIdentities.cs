namespace MangaOrganizer.Server;

internal sealed record ProviderIdentity(string Provider, string Id);
internal sealed record ProviderLinkEdit(string Provider, string? Expected, string? Id, string? Review = null);
internal sealed record ProviderLinkConflict(string Provider, string Id);
internal sealed record ProviderLinkStatus(string Provider, string Id, string Status, string Message,
    string? CurrentId = null, string? OwnerId = null, string? OwnerTitle = null, string? OwnerLocation = null);
internal sealed record ProviderLinkResult(ProviderIdentity[] Links, ProviderLinkConflict[] Conflicts);

internal static class ProviderIdentities
{
    internal static IEnumerable<ProviderIdentity> From(IReadOnlyDictionary<string, MetadataSourceIdentity>? sources) =>
        (sources ?? new Dictionary<string, MetadataSourceIdentity>())
        .Select(entry => Normalize(entry.Key, entry.Value.Id)).OfType<ProviderIdentity>().Distinct();

    internal static ProviderIdentity? Normalize(string provider, string id)
    {
        provider = ProviderIdentityRules.CanonicalKey(provider);
        if (provider is not { Length: > 0 and <= 64 } || !provider.All(char.IsAsciiLetterOrDigit) ||
            id is not { Length: > 0 and <= 2048 } || id.Any(char.IsControl)) return null;

        var normalize = ProviderModules.All.OfType<IMetadataProviderModule>()
            .FirstOrDefault(module => ProviderIdentityRules.CanonicalKey(module.Descriptor.Id) == provider)
            ?.MetadataPolicy.NormalizeIdentity;
        normalize ??= ExternalMetadataIdentityPolicies.Normalizers.GetValueOrDefault(provider);
        if (normalize is not null)
        {
            if (normalize(id) is not { } normalized) return null;
            id = normalized;
        }
        return new(provider, id);
    }
}
