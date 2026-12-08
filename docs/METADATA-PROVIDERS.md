# Provider modules and capability adapters

Provider implementation files live under `src/MangaOrganizer.Server/Providers/`.
The owner-approved hybrid architecture puts service identity, registration,
authentication and shared clients at the provider root. Capability-specific
contracts, adapters, orchestration, preferences and endpoints live in their
capability directory. New capabilities are added only when their implementation
is approved; a provider can implement several capabilities without duplicating
its upstream connection.

## Current source layout

```text
Providers/
  AniList/
    AniListArtworkUrls.cs
    AniListClient.cs
    AniListProvider.cs
  ComicInfo/
    ComicInfoProvider.cs
  Common/
    MetadataLookupException.cs
    ProviderHttpClient.cs
    ProviderIdentityRules.cs
    ProviderJson.cs
  Core/
    IProviderCapability.cs
    IProviderModule.cs
    ProviderBuilder.cs
    ProviderDescriptor.cs
    ProviderEndpoints.cs
    ProviderRegistry.cs
  EHentai/
    EHentaiClient.cs
    EHentaiProvider.cs
  MangaBaka/
    MangaBakaClient.cs
    MangaBakaPolicies.cs
    MangaBakaProvider.cs
  MangaDex/
    MangaDexClient.cs
    MangaDexPersonalClient.cs
    MangaDexPolicies.cs
    MangaDexProvider.cs
  MangaUpdates/
    MangaUpdatesClient.cs
    MangaUpdatesPolicies.cs
    MangaUpdatesProvider.cs
  Metadata/
    AniList/
      Legacy/
        LegacyImportProviderDraftMigration.cs
        LegacyProviderSuggestionMigration.cs
      AniListCatalogProvider.cs
      AniListMetadataAgent.cs
      AniListMetadataMatch.cs
    ComicInfo/
      LibraryComicInfoMetadata.cs
    Common/
      CatalogMetadataMatch.cs
      ExternalMetadataIdentityPolicies.cs
      IEmbeddedMetadataProvider.cs
      IGalleryMetadataProvider.cs
      ILibraryMetadataSource.cs
      IMetadataProviderModule.cs
      IRemoteMetadataProvider.cs
      MetadataCandidateFactory.cs
      MetadataDescriptions.cs
      MetadataDetails.cs
      MetadataProviderCapabilities.cs
      ProviderArtworkService.cs
      ProviderArtworkUrls.cs
    EHentai/
      GalleryMetadataProvider.cs
    MangaBaka/
      MangaBakaMetadataProvider.cs
    MangaDex/
      MangaDexMetadataProvider.cs
    MangaUpdates/
      MangaUpdatesMetadataProvider.cs
    LibraryMetadataSources.cs
    MetadataProviderEndpoints.cs
    MetadataProviderRegistration.cs
    MetadataProviderSettings.cs
    ProviderCoverEndpoints.cs
    RankedMetadataCatalog.cs
  ProviderModules.cs
```

## Responsibilities and registration

- `Core/IProviderModule` describes a service and registers dependencies and
  capability adapters through `ProviderBuilder`. Each service has one stable
  descriptor (ID, label, website, terms).
- `Core/IProviderCapability` identifies the owning service. Each capability
  defines its own typed operation contracts. `ProviderCapabilityContract<T>`
  defines mandatory and permitted optional features; the registry derives
  discovery from actual registrations. Duplicate module/contract registration
  and mismatched adapter IDs are rejected.
- `ProviderModules.All` is the explicit startup composition list. Add a new
  module here once; `Program.cs` calls `AddProviderModules` and the metadata
  composition helper rather than registering individual provider classes.
- Provider-specific clients own network communication and service
  authentication. `Common/ProviderHttpClient` provides existing bounded
  requests, origin validation, rate limits and caching for REST services.
  `AniListClient` preserves its GraphQL transport and interactive/queued request
  priority. Shared clients are singletons; adapters map responses without
  owning or disposing their shared connections.
- `Metadata/Common/IRemoteMetadataProvider` is the remote series lookup
  contract. `IEmbeddedMetadataProvider` reads local archive evidence;
  `IGalleryMetadataProvider` handles gallery link lookup. Neither local nor
  gallery sources claim unsupported remote series lookup operations.
- `IMetadataProviderModule.MetadataPolicy` supplies metadata defaults,
  link-only policy and upstream identity presentation. Settings derive the
  existing provider list and order from these modules. The linked-library
  refresh sources are derived from the registered ID-lookup capability.
- `Metadata/RankedMetadataCatalog` coordinates remote and embedded lookup;
  composition and combined metadata use the registered contracts. The
  shared metadata candidate factory preserves normalized data and provenance.
- `Metadata/Common/ProviderArtworkService` owns shared bounded artwork
  downloads, validation, cache, and processing independently of AniList's
  GraphQL connection. `ProviderArtworkUrls` dispatches validation through
  provider module policies. The optional `MANGA_ORGANIZER_ARTWORK_SERVICE_URL`
  loopback override falls back to the existing metadata service override.
  This is shared cover processing, not independent artwork discovery.
- `MetadataDescriptions` provides provider-neutral synopsis normalization.
  Provider-specific ID and artwork URL rules live with each service, exposed
  through metadata module policies. Link-only identity normalization is kept
  separately; unknown external links retain existing normalization behavior.
- AniList's metadata agent, DTO, adapter and historical data conversion code
  live under `Metadata/AniList/`. Legacy migrations retain their existing
  entry points and database behavior. The generic composition, metadata
  lookup, refresh and cover workflows do not depend on AniList's agent.
- Existing catalog persistence, import and refresh workflows, series-facing
  endpoints, embedded XML parsing and local artwork extraction remain outside
  the provider module structure.

## Metadata API

All discovery and metadata routes require authentication. Mutations and gallery
POST requests retain antiforgery and size checks. The registry lists implemented
capabilities regardless of enablement; metadata settings control usage and
priority independently and continue to preserve saved values. Registry
responses do not expose credentials.

| Method | Route | Purpose |
| --- | --- | --- |
| GET | /api/providers | All registered modules and supported capabilities |
| GET | /api/providers/{providerId} | One provider's descriptor and features |
| GET | /api/providers/metadata/settings | Metadata preferences, usage and priority |
| PUT | /api/providers/metadata/settings | Update metadata preferences |
| GET | /api/providers/metadata/search | Ranked search or qualified ID lookup |
| GET | /api/providers/metadata/{providerId}/{id} | Exact remote series lookup |
| GET | /api/providers/metadata/cover-preview | Existing validated cover URL relay |
| POST | /api/providers/metadata/{providerId}/gallery | Gallery URL lookup when supported |

The previous /api/metadata/providers routes are retired, not aliases. The
WebUI shares its route builders in `client/src/api.ts`. Existing series-owned
metadata, provider-links, review, refresh and cover operations retain their
series/library resource routes because those operate on local series, not
external provider discovery. Provider IDs, JSON contracts, preferences, database
schema and existing environment configuration keys are unchanged.

## Supported metadata features

| Module | Metadata features |
| --- | --- |
| AniList | Title search, ID lookup, refresh, series cover URLs, publication-summary refresh |
| MangaUpdates | Title search, ID lookup, refresh, series cover URLs, publication-summary refresh |
| MangaBaka | Title search, ID lookup, refresh, series cover URLs, publication-summary refresh |
| MangaDex | Title search, ID lookup, refresh, series cover URLs, publication-summary refresh, existing personal-client authentication |
| ComicInfo | Embedded metadata |
| E-Hentai | Gallery URL lookup |

Publication-summary refresh (`publication-summary-refresh`) is available for all
four remote providers. The existing series-owned refresh operation updates only
nonempty status and reported chapter/volume totals; it neither imports chapter
or volume membership nor changes reader progress. AniList uses a narrow GraphQL
query; other adapters reuse the normal series listing and its existing cache
policy. Current mapped fields:

| Provider | Status | Chapter total | Volume total |
| --- | --- | --- | --- |
| AniList | Yes | Yes | Yes |
| MangaBaka | Yes | Reported total_chapters | Existing final_volume mapping (a final number is not necessarily a count) |
| MangaDex | Yes | Not supplied | Not supplied |
| MangaUpdates | Completed only (FINISHED) | Not supplied | Not supplied |

MangaDex's lastChapter and lastVolume are intentionally not interpreted as counts.
Missing values do not clear existing totals. Queued search prioritization is
internal transport scheduling, not a capability advertised to API consumers.

The four remote providers return cover URLs as metadata; that is not independent
artwork discovery. MangaDex remains series-only; see
[MangaDex publication structure notes](MANGADEX-PUBLICATION-STRUCTURE.md)
for future work. Future capabilities such as Artwork, PublicationStructure,
Tracking, Content and Identification have no placeholder adapters.

## Adding a provider or capability

1. Define a typed capability interface and supported operations if not already
   present.
2. Implement/reuse the root service client and capability-specific adapter.
3. Register the adapter and real optional features in its provider module.
4. Add the module to `ProviderModules.All` if it is new.
5. Add fixture-backed contract, validation, cancellation and error tests.
6. Keep secrets out of descriptors, source code, API responses and the Docker
   build context. Keep capability preferences separate from shared credentials.

## Migration and validation

MangaUpdates was the pilot; native Windows/Linux smoke and packaging, database
migrations and WebUI checks passed. Docker initially excluded nested provider C#
sources through .dockerignore. The recursive Providers C# allowlist correction
passed all 12 executed CI checks at
[b53f25ef](https://github.com/desapoint/yomifold-server/commit/b53f25ef3ae8fd7cc680e565a9bea832432a092e).
The owner then approved migrating the remaining five providers in separate
commits without waiting for CI between each commit. The batch includes all
provider module, API, WebUI and registry test changes. Follow-up commits standardize publication-summary feature discovery, preserve
queued request scheduling internally, and isolate provider-specific mapping,
cover validation and identity rules. The final head requires full native and
Docker build, packaging, migration and fixture regression validation before
merge. Runtime verification of the final head is pending.
No new database migration is required.

The fixture-backed provider smoke test checks authentication, all six registry
entries and actual feature sets, unchanged defaults and priority, disabled
provider behavior, lookup/refresh, gallery and local metadata, cover workflows,
cross-provider identities, and retirement of the old provider API routes.
