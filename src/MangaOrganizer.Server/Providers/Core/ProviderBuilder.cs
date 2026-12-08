namespace MangaOrganizer.Server;

internal sealed class ProviderBuilder(IServiceCollection services, ProviderDescriptor descriptor)
{
    private readonly Dictionary<Type, ProviderCapabilityInfo> capabilities = new();

    internal void AddShared<TService>(Func<IServiceProvider, TService> factory) where TService : class =>
        services.AddSingleton<TService>(factory);

    internal void AddCapability<TCapability>(ProviderCapabilityContract<TCapability> contract,
        Func<IServiceProvider, TCapability> factory, params string[] optionalFeatures)
        where TCapability : class, IProviderCapability
    {
        if (string.IsNullOrWhiteSpace(contract.Id) ||
            optionalFeatures.Any(feature => !contract.OptionalFeatures.Contains(feature, StringComparer.Ordinal)))
            throw new InvalidOperationException($"Invalid capability registration for {descriptor.Id}.");

        var features = contract.Features.Concat(optionalFeatures).Distinct(StringComparer.Ordinal).ToArray();
        if (!capabilities.TryAdd(typeof(TCapability), new(contract.Id, features)))
            throw new InvalidOperationException($"Duplicate capability contract for {descriptor.Id}: {typeof(TCapability).Name}.");

        // Register once under its actual contract. Shared disposable clients have
        // their own singleton lifetime; do not register them twice as aliases.
        services.AddSingleton<TCapability>(provider =>
        {
            var adapter = factory(provider);
            if (!string.Equals(adapter.Id, descriptor.Id, StringComparison.Ordinal))
                throw new InvalidOperationException($"Capability provider ID does not match module {descriptor.Id}.");
            return adapter;
        });
    }

    internal ProviderRegistration Complete()
    {
        if (capabilities.Count == 0)
            throw new InvalidOperationException($"Provider {descriptor.Id} has no registered capabilities.");

        return new(descriptor, capabilities.Values.GroupBy(capability => capability.Id, StringComparer.Ordinal)
            .Select(group => new ProviderCapabilityInfo(group.Key,
                group.SelectMany(capability => capability.Features).Distinct(StringComparer.Ordinal).ToArray()))
            .ToArray());
    }
}
