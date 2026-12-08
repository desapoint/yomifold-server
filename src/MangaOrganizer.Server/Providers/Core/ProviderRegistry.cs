namespace MangaOrganizer.Server;

// Discovery describes registered implementations, not whether the owner has
// enabled them or configured credentials. Settings stay capability-specific.
internal sealed class ProviderRegistry(IEnumerable<ProviderRegistration> registrations)
{
    private readonly Dictionary<string, ProviderRegistration> byId =
        registrations.ToDictionary(provider => provider.Descriptor.Id, StringComparer.Ordinal);

    internal ProviderRegistration[] Providers => byId.Values.OrderBy(provider => provider.Descriptor.Id, StringComparer.Ordinal).ToArray();

    internal ProviderRegistration? Find(string id) => byId.GetValueOrDefault(id);
}

internal static class ProviderModuleRegistration
{
    internal static IServiceCollection AddProviderModule(this IServiceCollection services, IProviderModule module)
    {
        var descriptor = module.Descriptor;
        if (descriptor.Id.Length == 0 || descriptor.Id.Any(character =>
                !(char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-')) ||
            string.IsNullOrWhiteSpace(descriptor.Label))
            throw new InvalidOperationException("A provider requires a stable lowercase ID and display label.");

        if (services.Any(service => service.ServiceType == typeof(ProviderRegistration) &&
                service.ImplementationInstance is ProviderRegistration registration && registration.Descriptor.Id == descriptor.Id))
            throw new InvalidOperationException($"Duplicate provider module: {descriptor.Id}.");

        var builder = new ProviderBuilder(services, descriptor);
        module.Register(builder);
        services.AddSingleton(builder.Complete());
        return services;
    }
}
