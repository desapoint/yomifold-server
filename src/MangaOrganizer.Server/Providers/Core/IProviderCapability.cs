namespace MangaOrganizer.Server;

// Every capability adapter identifies its owning provider. Operation contracts
// remain specific to each capability; there is no catch-all provider interface.
internal interface IProviderCapability
{
    string Id { get; }
}
