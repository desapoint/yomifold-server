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
    ProviderRequestFlights.cs
    ProviderRequestScheduler.cs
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
      AniListMetadataModels.cs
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
      MetadataTitlePreferences.cs
      ProviderIdentities.cs
      ProviderArtworkPipeline.cs
      ProviderArtworkService.cs
      ProviderArtworkUrls.cs
      PublicationSummary.cs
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
    MetadataProviderPresentation.cs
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
  `AniListClient` uses the same scheduler with its GraphQL transport. Shared
  clients are singletons; adapters map responses without owning or disposing
  their shared connections.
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
- Library-owned metadata workflows are grouped under `Library/Metadata/`:
  Composition, Endpoints, Links, Persistence, Publication, Queue and Refresh.
  Provider identity normalization lives in the capability common directory;
  transactional link persistence stays in the library. The local ComicInfo
  XML parser is shared file-format infrastructure under `Media/Formats/ComicInfo/`.
  The rest of the server's folder reorganization is outside this change.
- Queue target scope, library matching, embedded-evidence revalidation and
  publication-summary eligibility derive from registered features rather than
  particular provider IDs. Missing embedded titles are neutral evidence;
  contradictory nonempty titles still block preferred automatic matches.
  Combined refresh reviews retain their contributing embedded snapshots for
  apply-time validation without serializing them into persisted caches.
- AniList's GraphQL transport returns a caller-selected response type; manga
  response models belong to the metadata adapter. Explicit refreshes and
  ordinary reads use distinct single-flight keys, as in REST transports.
- The authenticated server response supplies provider presentation, including
  registered capability features and listing URL templates. The WebUI has one
  presentation helper for labels, safe HTTPS listing links and feature checks.
  Link-only identities have presentation but no advertised lookup capabilities.

## Metadata API

All discovery and metadata routes require authentication. Mutations and gallery
POST requests retain antiforgery and size checks. The registry lists implemented
capabilities regardless of enablement; metadata settings control usage and
priority independently and continue to preserve saved values. Registry
responses do not expose credentials.

| Method | Route | Purpose |
| --- | --- | --- |
| GET | /api/server | Server identity and metadata provider presentation | 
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
or volume membership nor changes reader progress. All remote adapters return
the same typed `PublicationSummary` (status, nullable totals and provenance).
They project these fields directly from provider responses rather than mapping
full series records. Cached full listings can supply the summary without any
new request. Current mapped fields and request paths:

| Provider | Summary request | Status | Chapter total | Volume total |
| --- | --- | --- | --- | --- |
| AniList | GraphQL id/status/chapters/volumes only | Yes | Yes | Yes |
| MangaBaka | Default series schema; full fallback if required keys absent | Yes | Reported total_chapters | Not supplied. The final volume label is a separate listing hint. |
| MangaDex | Manga listing without relationship expansion; no cover lookup | Yes | Not supplied | Not supplied |
| MangaUpdates | Existing series listing; project completed only | Completed only (FINISHED) | Not supplied | Not supplied |

MangaDex's lastChapter and lastVolume are intentionally not interpreted as counts.
Publication refresh opens the metadata comparison when linked providers disagree or a proposed value would replace a protected saved value. Matching manual values keep their existing provenance.
Missing values do not clear existing totals. Queued search prioritization is
internal transport scheduling, not a capability advertised to API consumers.

The four remote providers return cover URLs as metadata; that is not independent
artwork discovery. MangaDex remains series-only; see
[MangaDex publication structure notes](MANGADEX-PUBLICATION-STRUCTURE.md)
for future work. Future capabilities such as Artwork, PublicationStructure,
Tracking, Content and Identification have no placeholder adapters.

## Shared request scheduling

Every remote client has an independent `ProviderRequestScheduler` configured
with its own policy. Current remote policies retain the conservative existing
three-second request-start interval and default one-minute cooldown; upstream
Retry-After overrides the default. E-Hentai uses the same REST transport even
though its gallery lookup is interactive-only. ComicInfo uses the same gate
without network spacing and runs archive reads asynchronously.

- Explicit interactive actions (search, exact lookup, manual review, enlarged
  artwork, single-series refresh and confirmation) take highest priority.
- Passive display (visible artwork thumbnails and automatic linked metadata
  loading) waits outside the gate and yields to explicit actions. Both foreground
  classes have bounded queue and operation budgets.
- Batch (bulk and unattended refresh) waits cooperatively outside the gate and
  yields to both foreground classes. It may retry after a provider cooldown.
- Durable background suggestions do not queue. Busy gates or unavailable request
  slots defer the lookup without consuming an attempt; the worker persists the
  retry time. ComicInfo caches validated per-archive samples for 30 minutes
  (up to 32,768 entries) to avoid re-extraction after deferral; manual validation
  always reads the archives. The sample cache is not persisted across restarts.
- Network caches are checked before scheduling and again under the gate before
  reserving a network slot. Cooldowns are independent across services and apply
  to all priorities of the affected service.
- MangaDex token exchanges have their own gate and cooldown; the metadata API
  gate is never held while refreshing credentials. Each actual retry reserves a
  new slot.
- CDN artwork downloads have independent host gates, an 8 MiB per-rendition
  download limit, and one global prioritized image-processing slot. The host
  gate is released before decoding; at most four compressed renditions can
  occupy the download/processing pipeline, with one slot reserved for explicit
  actions. Cache
  invalidation rejects stale in-flight cache writes. Optional operator overrides:
  `ProviderArtwork:Hosts:<host>:MinimumSpacingMs` (default 0, range 0–60000)
  and `ProviderArtwork:Hosts:<host>:DefaultCooldownSeconds` (default 30,
  range 1–3600). Defaults are local policies, not published CDN limits.
- Identical in-flight REST and GraphQL requests share a response; exact
  artwork operation keys also coalesce. Explicit refreshes remain separate
  from ordinary reads. A higher-priority subscriber promotes queued work,
  including authentication and image processing; executing work is not
  interrupted. Each subscriber has its own cancellation and deadline, and
  the shared work is cancelled when the last subscriber leaves.
- The scheduler cannot interrupt an HTTP request, image encoding or archive
  read already running. General disk scanning and rendering remain separate;
  continuous explicit actions may defer lower-priority work.

Interactive title and exact-ID searches return normalized matches without
optional follow-up artwork lookups (MangaDex uses inline or cached cover
information; explicit review can resolve missing artwork). The opt-in
`stream=true` search response is NDJSON with cumulative `result`, `pending`
provider IDs and an opaque `continuation`. A targeted retry passes the
continuation and the failed provider with the same query and scope.
The server retains at most 32 short-lived search continuations (10-minute
expiration), scoped to the authenticated owner; retries preserve other
providers' results and use the same server grouping. Expired or mismatched
continuations return a conflict without changing the displayed results.
The normal JSON endpoint remains available. The WebUI can stop or replace a
search, use partial matches, and report each provider's completion, failure
or cancellation independently.

## Shared response contracts

All four remote series adapters map to `CatalogMetadataMatch` containing the
provider, string external ID, optional listing URL, `SeriesMetadata`, origin
and optional upstream identities. Ranked search wraps these matches, groups
and failures in `RankedMetadataResult`; exact lookup returns a single match.
ComicInfo contributes the same candidate shape with a null external ID and
embedded-file provenance. Composition and the WebUI consume these common
records; unavailable fields remain null or empty. `GalleryMetadata` remains
a separate gallery-operation contract (title, alternate title, category,
tags); it is not silently presented as a remote series match.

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
cover validation and identity rules. The original migration merged as PR #147 at
[c39209ce](https://github.com/desapoint/yomifold-server/commit/c39209ce3ef4fe1b0bf77ac4b6f13a82c0e66218).
Its native, Docker, migration and development-release workflows succeeded.
This follow-up requires fresh CI verification before merge. It preserves all
historical migration files, persisted provider identities, settings and
existing API paths. No new database migration is required.

The fixture-backed provider smoke test checks authentication, all six registry
entries and actual feature sets, unchanged defaults and priority, disabled
provider behavior, lookup/refresh, gallery and local metadata, cover workflows,
cross-provider identities, and retirement of the old provider API routes.
A dependency-free scheduler smoke project runs in native CI on Windows and
Linux and tests interactive priority, background deferral, batch yielding,
cancellation, independent providers, request spacing and shared cooldown.
Provider fixtures also verify normalized candidate keys, cold-cache lightweight
summary requests, and that summary reads do not fetch artwork or change
unrelated metadata.

Architecture checks run in CI alongside the file-coverage, chapter-structure
and provider-presentation JavaScript tests. Native smoke fixtures verify that
provider discovery and presentation agree, incomplete embedded titles do not
block a saved-work match, contradictory titles still require review, and
combined-only refreshes can safely apply embedded fields.
