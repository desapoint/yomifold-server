# Provider source organization

Provider implementation files live under `src/MangaOrganizer.Server/Providers/`.
Organize service identity, registration and shared clients at the provider root;
place capability-specific adapters under the corresponding capability directory.
A service may implement multiple capabilities without duplicating its connection.
Create new capability directories only for approved implementations. The tree
below shows the current transitional layout after the MangaUpdates pilot.

```text
Providers/
  Core/
    IProviderModule.cs
    IProviderCapability.cs
    ProviderDescriptor.cs
    ProviderBuilder.cs
    ProviderRegistry.cs
    ProviderEndpoints.cs
  MangaUpdates/
    MangaUpdatesProvider.cs
    MangaUpdatesClient.cs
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
      MetadataCandidateFactory.cs
      MetadataProviderCapabilities.cs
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
  failure types. The legacy transport delegates candidate mapping to the shared metadata
  candidate factory; that wrapper stays until the remaining adapters migrate.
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

Existing C# namespaces, provider IDs, metadata HTTP contracts,
configuration keys, database schema and request/matching behavior are preserved.
The pilot's registration now belongs to its root module; other providers retain
their legacy registrations until their own migration gate passes. The SDK project discovers nested C# source files recursively.

## Future capabilities

Possible future siblings of `Metadata/` include `PublicationStructure/`,
`Tracking/`, `Artwork/`, `Content/` and `Identification/`. These are
organizational candidates, not implemented or newly approved features.
A capability-specific contract and settings should be introduced only with
an approved implementation. Share service-specific transport/authentication
in `Providers/<Service>/` where it can serve all of that service's adapters.

MangaDex remains a series-level metadata source. No chapter or volume
provider implementation is added. See
[MangaDex publication structure notes](MANGADEX-PUBLICATION-STRUCTURE.md)
for the separate future integration.

## Incremental provider-module migration

The owner approved the hybrid structure: root provider modules and shared
service clients, with separate typed capability adapters. Migrate one provider
at a time and require a passing build and regression checks before moving on.
The existing metadata APIs, preferences, authentication, cache behavior,
series identities and database schema remain compatible during migration.

The initial contracts live in `Providers/Core/`:
- `IProviderModule` describes a service and registers its shared dependencies
  and capability implementations.
- `IProviderCapability` identifies the owning service; operation interfaces
  belong to individual capabilities.
- `ProviderBuilder` registers singleton clients and adapters, rejects duplicate
  capability contracts and checks that adapter IDs match the module.
- `ProviderRegistry` exposes descriptors and features derived from actual
  registrations, not separate provider feature lists.
- `ProviderCapabilityContract<T>` defines mandatory and permitted optional
  features of a typed operation contract.
- Authenticated GET /api/providers and GET /api/providers/{providerId} expose
  registered modules only. During migration the registry is intentionally
  incomplete; the existing /api/metadata/providers endpoint still lists all
  active metadata sources and controls their preferences. Discovery is
  read-only, independent of enablement, and never exposes credentials.

MangaUpdates is the first pilot: `Providers/MangaUpdates/MangaUpdatesProvider.cs`
registers the shared `MangaUpdatesClient` and the existing metadata adapter
under `Providers/Metadata/MangaUpdates/`. The adapter maps the raw listing
through the shared metadata candidate factory. The client retains the
existing HTTP safety, rate limiting, caching and local fixture override
behavior. Cover URL return values are a metadata feature, not a separately
registered artwork capability.

Migration sequence (each requires its own validation gate):
1. Core contracts and registry, then MangaUpdates.
2. MangaBaka.
3. MangaDex (retain personal authentication and series-only scope).
4. AniList (retain GraphQL, queuing and progress lookup).
5. ComicInfo (embedded metadata) and E-Hentai (gallery URL lookup), separately.
6. Consolidate legacy provider definitions and settings/discovery dispatch
   once all active providers are registered.
7. Extract the existing artwork service into an actual typed capability,
   sharing service clients and preserving current artwork workflows.
8. Add capability-specific settings and endpoint coverage; verify all
   compatibility contracts before declaring the migration complete.

No publication-structure, tracking, content or identification implementation
is introduced by these initial steps. Do not migrate subsequent providers
before the pilot's build and fixture tests pass.

## Docker build context qualification

The first MangaUpdates pilot passed native Windows and Linux CI, including the
fixture-backed metadata provider smoke tests. Docker builds failed before runtime
because the root .dockerignore allowlisted only top-level server C# files and
excluded the nested provider source tree (CS0246 missing provider types). The
Docker context now explicitly allows C# source files recursively under Providers/.
Keep this narrow allowlist when adding capability and service folders; do not add
secrets, local configuration or build outputs to the context. Require successful
Docker builds and the non-root Docker smoke test before the next provider migration.
