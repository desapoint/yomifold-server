# Provider source organization

Provider implementation files live under `src/MangaOrganizer.Server/Providers/`.
Organize by capability first, then by the individual service. A service may
eventually implement more than one capability, but those adapters must remain
independent. Create a new capability directory only when its first actual
implementation is approved.

```text
Providers/
  Common/
    MetadataProviderClient.cs
    MetadataLookupException.cs
    ProviderJson.cs
  Metadata/
    Common/
      CatalogMetadataMatch.cs
      ILibraryMetadataSource.cs
      IRemoteMetadataProvider.cs
      MetadataAgent.Covers.cs
      MetadataDetails.cs
      RemoteMetadataProvider.cs
    AniList/
      AniListCatalogProvider.cs
      MetadataAgent.cs
      MetadataMatch.cs
    MangaUpdates/
      MangaUpdatesMetadataProvider.cs
    MangaBaka/
      MangaBakaMetadataProvider.cs
    MangaDex/
      MangaDexMetadataProvider.cs
      MangaDexPersonalClient.cs
    ComicInfo/
      LibraryComicInfoMetadata.cs
    EHentai/
      GalleryMetadataProvider.cs
    LibraryMetadataSources.cs
    MetadataProviderEndpoints.cs
    MetadataProviderSettings.cs
    ProviderCoverEndpoints.cs
    RankedMetadataCatalog.cs
```

## Responsibilities

- `Common/`: existing shared provider transport, response parsing and lookup
  failure types. The current transport also contains a series metadata
  candidate helper. Retain its behavior; generalize shared abstractions only
  when another capability needs them.
- `Metadata/Common/`: contracts and data types shared by series metadata
  providers, plus the existing remote base class and shared cover handling.
  `MetadataAgent.Covers.cs` remains a partial of the existing
  `MetadataAgent` type, because extracting an independent artwork service
  would change service lifetimes and is outside this structural refactor.
- Each provider folder contains its own adapter and service-specific
  implementation details. Use one main provider adapter; add supporting files
  where there is an actual separate responsibility. Simple adapters do not
  need empty client, model or authentication files.
- Metadata settings, ranked lookup, combined/linked source orchestration and
  provider-specific HTTP endpoints sit at the metadata capability root.
- Catalog persistence, import/refresh workflows, series-facing API operations,
  embedded archive XML parsing and registration in `Program.cs` remain in
  their current locations. Provider organization is not a general server
  reorganization.

All existing C# namespaces, class names, registrations, provider IDs, HTTP
contracts, configuration keys, database schema and request/matching behavior
are unchanged. The SDK project discovers nested C# source files recursively.

## Future capabilities

Possible future siblings of `Metadata/` include `PublicationStructure/`,
`Tracking/`, `Artwork/`, `Content/` and `Identification/`. These are
organizational candidates, not implemented or newly approved features.
A capability-specific contract and settings should be introduced only with
an approved implementation. Share service-specific transport/authentication
in `Common/<Service>/` if multiple capabilities actually require it.

MangaDex remains a series-level metadata source. No chapter or volume
provider implementation is added. See
[MangaDex publication structure notes](MANGADEX-PUBLICATION-STRUCTURE.md)
for the separate future integration.
