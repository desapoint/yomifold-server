namespace MangaOrganizer.Server;

internal interface IProviderModule
{
    ProviderDescriptor Descriptor { get; }
    void Register(ProviderBuilder builder);
}
