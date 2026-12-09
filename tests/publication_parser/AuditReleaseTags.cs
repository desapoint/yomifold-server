// Test-only inert DTO matching the production ReleaseTags constructor in
// LibraryStore.Versions.cs. The production naming code is linked unchanged;
// the foundation integration suite verifies the real DTO and API.
namespace MangaOrganizer.Server;
internal sealed record ReleaseTags(string? Language, string Color, string Censorship, string? Edition, string? Group, int Revision,
    string SourceType = "unknown");
