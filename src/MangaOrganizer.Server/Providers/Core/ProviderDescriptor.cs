namespace MangaOrganizer.Server;

internal sealed record ProviderDescriptor(string Id, string Label, string Website, string? Terms = null);
internal sealed record ProviderCapabilityInfo(string Id, string[] Features);
internal sealed record ProviderRegistration(ProviderDescriptor Descriptor, ProviderCapabilityInfo[] Capabilities);

// The typed contract defines mandatory and permitted optional features.
// A provider advertises only the optional features it actually implements.
internal sealed record ProviderCapabilityContract<TCapability>(string Id, string[] Features, string[] OptionalFeatures)
    where TCapability : class, IProviderCapability;
