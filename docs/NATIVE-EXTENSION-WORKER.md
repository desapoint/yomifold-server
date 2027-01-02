# Yomifold-owned extension execution and acquisition

Status: owner-approved direction (server-side Mihon-compatible sources without a separate install/configuration; Android user chooses device download or server download). This supersedes the earlier *separately installed companion* assumption in [EXTENSIONS.md](EXTENSIONS.md) for the intended product. It does not automatically enable arbitrary extensions, choose a default store, or approve redistribution of upstream components. First implement and qualify the smallest opt-in worker slice; no server or Android production feature from this feasibility document alone.

## Product boundary

Yomifold owns settings, source trust and lifecycle, acquisition queue, remote API, source-to-library provenance and review. A minimal worker is a private implementation component of Yomifold Server: bundled JVM runtime and selected compatible source API/converter, no second web UI, network listener, service to manually install or independent database. The server launches/stops and version-checks it. No dependency on a separate Suwayomi install. The prototype may audit a pinned upstream JAR as a developer-only classpath dependency without starting its application; production distribution requires explicit license and dependency review and reducing the runtime to necessary modules. A clean original implementation of the host protocol and policy is preferable to copying unrelated application logic. Upstream compatibility varies by library version, Android API usage, DEX conversion, native libraries, network/WebView/cookies and preferences.

Install/update only explicitly trusted packages from owner-approved origins, signed by the pinned verified signer with a supported API range and artifact digest. Verify actual APK cryptographic signatures before conversion/activation; do not treat certificate extraction, package names or repository listing as trust. Reject unsupported formats, versions, invalid signatures, changed signer, malformed metadata, ambiguous class names and oversized files. Execute code in an out-of-process worker with restricted filesystem, staging, no main library/secrets/socket, bounded CPU/RAM/time and output, no arbitrary destinations. Network mediation must be enforceable (including redirects and DNS/rebinding), fail closed when unavailable. Test sandboxing on actual Windows and Docker/Unraid before enabling there. No default third-party source list, paywall bypass or real content in test fixtures. Keep dependencies and license notices inventoried.

## Server extension repositories (owner-approved)

Yomifold Server itself must offer the same essential repository lifecycle as Mihon Android: owner adds/removes HTTPS index URLs, refreshes catalog, searches and filters languages, displays available vs installed, and installs, updates or uninstalls individual packages with their originating repository recorded. Use the actual versioned Mihon repository index contract; do not presume every index variant works. No default/bundled repo. A synthetic local HTTPS repository fixture (controlled trust anchor; no production TLS exceptions) must qualify indexing, parsing, refresh, filtering, lifecycle and error states before acquisition. A separately qualified signed manual APK fallback may be available when a repository is unavailable, with the same explicit trust and version gates. Never silently install a missing server source merely because the Android copy exists.

Repository URL/origin is distinct from signer trust. Validate HTTPS and redirects/rebinding, bound requests/bytes, reject malformed or hostile JSON/manifest, preserve trusted prior inventory on timeout/offline, expose errors and incompatibilities (ABI/library/API version, native/WebView requirements) without invoking code. On first install show repository, package, version, source names/IDs/languages, signer fingerprint and requested scope; require owner trust before conversion/loading. Compare verified APK signer, artifact metadata package/version/library/API/source declarations and expected repository index data; confirm source identities via controlled loaded runtime before registering. Pin repository identity and signer per package; same package from different repository, signer rotation or version rollback requires explicit review, never silently substitute or downgrade. Installed vs available is tracked per origin and package, source IDs remain full-width decimal strings. Removing repository must not silently uninstall package or transfer trust. Uninstall/update should stop active work, safely retain or explicitly remove extension-scoped settings and credentials, preserve library/provenance and prevent partial activation; atomically stage verified updates with rollback of failed activation. Settings and credentials scoped to installed source with redacted logs, not copied across device/server or untrusted packages. Repository administration is privileged; browsing/download permissions separate. No arbitrary repository access/install is authorized by this design document.

## Device or server acquisition

Yomifold Android should offer **Download on this device** or **Download to server** when a chapter is selected from an enabled extension. Show the compatible target and whether the server has a matching enabled source; if server source unavailable/unsupported, clearly offer device-only fallback rather than uploading an APK or quietly rerouting. Device downloads use Android's installed trusted extension, device-scoped credentials, designated local storage, and device queue; remain available offline according to later separate Android storage/reader work. Server downloads run independently when phone closes, use server-installed approved extension and server-scoped credential/settings storage, and do not require phone upload or forwarding raw extension credentials. Installing sources on server is a distinct authorized action, not triggered implicitly by a download request. Credentials, cookies, authentication/WebView states are not transferable automatically across runtimes.

### Authenticated server API (proposed)

A request binds the authenticated owner/requester and server instance to `{package, sourceId (decimal string, preserve 64-bit), sourceLanguage, extensionVersion, stableMangaId, stableChapterId, target=server, idempotencyKey}`. Use source-native opaque identities (often relative identifiers internally represented by source URLs) from a validated search/detail/chapter result. Do not accept arbitrary fetch URLs, user-supplied authoritative metadata, absolute paths, raw credentials or untrusted source code. A stable source locator must be validated against the installed compatible package/source and re-resolved server-side to confirm manga/chapter association and current chapter page list. The worker returns typed data, never arbitrary host paths. Unknown/mismatched source/version should return actionable unsupported/unavailable status. Permission, source trust, credentials and target path are checked before queue admission; no out-of-band side effects.

Durably store intended job and provenance before submission. A server-owned idempotency key plus source identity deduplicates retries; different requesters may link to a shared job and one requester cancellation should not remove another's valid intent. Provide remote job progress/state, retry and cancellation, app reconnect snapshot and resumable polling/updates; cancellation stops only the intended work and never deletes already committed library files. Bound retries and downloads, enforce timeout and page/byte limits, report authentication/unsupported as blocked, reconcile unknown outcomes before retry. No implicit deletion. Keep output in worker-only restricted staging; verify safe archive entries, page count/order/content hashes, expected chapter coverage and stable artifact; import through existing no-clobber journal and duplicate/release/edition association review. A terminal worker success is not library success. Recover interrupted jobs and distinguish downloaded/verified/imported. The existing [acquisition contract](source-audit/EXTENSION-ACQUISITION-CONTRACT.md) informs persistent lifecycle and import safeguards.

### Source metadata and conflicts

On server, resolve authoritative source manga details and chapters with the same trusted installed source; store original source ID, package/version/language, source manga/chapter IDs, retrieved timestamp, artwork source/validated bytes, origin and provenance. Normalize into Yomifold metadata draft: title, author/artist/staff, description, cover, genres/tags, publication status, source chapter number/name (fractional labels preserved, unknown allowed), language, scanlator and other declared source attributes. Distinguish reported structure, local coverage, verified editions and reader data; do not fabricate total chapters or use an unsupported ordinal as a chapter identity. Source labels/genre may not map directly to canonical tags/status; preserve raw value if ambiguous. Validate image URLs at source-worker boundary and import cover through existing bounded, normalized cover pipeline. Match existing canonical work by verified provider/source identity where possible; same title alone is insufficient. Show conflicting titles, staff, descriptions, status, artwork, tags, chapter mapping or existing reviewed metadata as a proposed draft/review, not silent overwrite. Retain provenance and owner choices across imports/retries, avoid duplicate chapters and preserve existing reading progress. On device-only flow source metadata belongs to local app/library and does not automatically become server metadata; a future authorized import mechanism may submit provenance for verification, not trust phone values.

## Browse, association and admission (owner-approved)

Browse offers per-extension Popular, Latest and source-defined filters, when qualified. Global federated search queries only user-selected enabled sources, with bounded concurrency, per-source timeout/cancellation, progressive independent results and explicit unavailable/error states. Do not crawl or pre-index entire external catalogs. Persist selected/imported works and their source metadata/availability only; temporary discovery results have a bounded lifetime.

An inline **Add to Library** dialog on Browse reuses the existing Import association mechanism, rather than forcing navigation. Reuse the existing metadata page/form and association search, opened from this dialog, with source metadata prefilled as a draft. The user can explicitly use source metadata, edit it, or fetch another configured metadata provider. Linking an existing work preserves its reviewed fields unless individually selected to override by explicit review; attach the remote source identity and snapshot of chapter availability without copying a second work. Do not create a separate metadata form. Before admission, associate the remote release with an existing confirmed canonical work whenever verified stable provider/source identity or reviewed evidence supports the match. Use aliases, title, author, edition and language as evidence, never title alone for automatic merging. Unknown new titles are reviewed/admitted; unresolved or ambiguous matches go to Import â†’ Needs attention, not silently appearing as duplicate Library cards. Reuse Import/Tools association and dedupe, preserve distinct release variants, ownership/coverage, progress and reviewed canonical metadata. An already associated source identity is idempotent; later download verifies and attaches to that existing release. No whole-catalog indexing or unreviewed duplicate admission as a side effect of Browse.

## One Library and local-first performance (owner-approved)

Remote source works belong to the same existing Library, not a second catalog. Persist indexed source snapshots and stable source/remote-release references under canonical work/edition/release and coverage identity. Preserve source-provided chapter/volume availability and manifest freshness, never equate a provider's reported range with locally owned coverage or fabricate unknown counts. A remote release has a validated source pointer until fetched; normal Library cards, facets, search, reading state, alternative releases and dedupe remain the same entry points. Expose release-specific local/downloaded, remote, queued and unavailable/stale states with clear provenance. Local-first deterministic selection of available copies (or explicit saved preference), with remote reading lazy and only authorized; local reads never depend on worker/network availability. A partially local series can link many independent extension source/manga identities, including distinct source entries in one installed package, to the same canonical series. Compute the union of verified chapter coverage only across compatible edition/language/variant associations; preserve alternatives and distinguish conflicting coverage, rather than silently equating labels. Resolve local-first or by user-preferred source; refresh, cache freshness, availability and failure status are independent per source. Unlinking one source must preserve the canonical series, local files, reading progress, other source links and original download provenance. Qualify overlap, missing chapters, unequal edition/language variants, one failed source, preferred selection and unlink with multiple sources. A user may read a missing release remotely or download validated pages into a verified CBZ, attaching the local release to its existing canonical series and source association rather than recreating the series or resetting reading progress. A verified downloaded/imported artifact transitions the existing remote-release association to local availability instead of duplicating a work; distinct editions remain distinct. Preserve reviewed metadata, canonical chapter/volume identity, owner progress and original provenance through completion/retry/refresh/outage.

No source network in ordinary Library list, search, filter or local metadata details routes. Serve cached indexed, persisted source metadata, chapter/volume availability and last-known freshness; refresh asynchronously on bounded per-source jobs with explicit timeout/backoff, cancellation, queue priority for active reader and local operations, controlled memory/CPU and acquisition concurrency. Remote manifest/page retrieval occurs only on explicit selection/reading; authorized reusable cover/page cache is bounded, versioned and invalidated by source identity and freshness. Avoid eagerly loading remote pages/covers across catalog lists; show cached artwork or placeholder. Source downtime or disabled worker must leave local-only browsing, reading and review fully usable with stale/unavailable remote labels. No global lock between acquisition/network worker and reader; no unbounded polling, search fan-out, scan coupling or hidden broad invalidation.

Qualification gate: mixed representative large catalogs with exact matched local-only baseline before/after p50/p95 for Library first load, search, filter, details and pages; measure CPU/RSS/IO under refresh/download versus idle, including real local read while remote source fails. Preserve exact result ordering/identities and pagination, local progress, alternatives/dedupe, metadata conflict resolution, chapter/volume availability. Prefer no material regression in established local routes, investigate tail or resource changes and don't claim hardware-wide performance from one cloud fixture. Measure remote route separately, surface timeouts/errors, and avoid adding remote network to local route latency. This gate precedes broad integration and release, beyond first APK feasibility slice.

## Phased implementation and realistic complexity

1. **Feasibility (current):** pin audited ABI and toolchain; one synthetic APK signer verified before actual DEX conversion/class instantiation; worker lists source, search/details/chapter/page with controlled local fixture; reject untrusted/tampered input; enforce private filesystem and mediated/no arbitrary network. Fail closed rather than claim support. Small days-scale investigation, exact current ABI/platform dependency is first risk.
2. **Safe runtime + packaging:** extract/qualify only necessary API/model/network/Android compatibility components, review licenses/notices, lifecycle/version compatibility, Windows sandbox supervision and Linux namespace/syscall restrictions, provision compatible trusted source settings, credential isolation/network broker and actual supported extension fixtures. Bundle private JRE and worker in single Windows installer/portable and Docker distribution; no extra installation. Multiple weeks possible depending on compatibility/security/redistribution. WebView/complex JS/cloud-challenge sources are separate and may remain unsupported.
3. **Repository lifecycle:** qualify synthetic compatible HTTPS index + trusted signed APK, browsing/language and installed filters, update/uninstall, offline/malformed/changed signer/repo/downgrade cases; prerequisite for user-managed downloads. Several days to weeks depending on compatibility/trust/UI.
4. **Server acquisition vertical slice:** opt-in authenticated typed source listing/search/details/download API, persistent queue and provenance, staging/import mapping and review, retry/cancel/recovery and dedupe. Several weeks subject to queue/import contracts; synthetic failure and restart tests mandatory.
5. **Android:** reuse existing secure API and device queue/reader architecture; target chooser, source availability, remote progress/cancel, clear fallback, independent credential states. Android device/offline storage and server runtime are separate test gates; several weeks after server contract stable. Browser/Android UI review and actual physical device testing required.

No full compatibility ETA or universal APK promise. This architecture is more work than a companion adapter but removes separate setup while retaining a narrow process boundary and Yomifold's own data/progress authority.

## Multi-release reading correspondence (owner-approved extension of existing policy)

Follow [Reading continuity](READING-CONTINUITY.md) and [Release identity](RELEASE-IDENTITY.md); retain the five independent evidence layers (canonical chapter, publication manifest, release coverage, actual versioned page boundaries, cross-release correspondence). Multiple remote sources and local releases of one logical chapter may have independent languages, groups, editions/variants, release IDs, content IDs and ordered manifest revisions. Source chapter availability is not proof of physical image offset or correspondence. A local volume requires verified chapter boundaries before mapping its chapter pages. Do not assume identical page counts or transfer a raw page number across different releases.

Honor eligible strict language/group/edition rules, explicit chapter/session overrides, and flexible preferences; apply local-first or preferred source only among eligible releases. For a switch, verify exact ordered decoded-image matches and neighboring anchors in both manifests, including duplicate cover/title/credit pages, extra ads, missing/reordered content, split/combined scans, differing translations and unknown bounds. Perceptual/approximate alignment remains a labeled candidate until separately qualified/reviewed, never a verified transfer by itself. Store canonical chapter progress independently of each release's physical position and manifest revision, preserving explicit overrides. If no verified mapping exists, open the target's own saved position or offer explicit preview/choice; never silently advance chapter completion. On unavailable/stale source or failed switch, preserve current reader state.

Cache only confirmed mappings keyed by both release/content IDs, canonical chapter, both page-order revisions, boundary versions and algorithm version; invalidate affected mappings only when content/order/boundaries change. Compute remotely only on explicit read/switch under bounded cache/broker budgets, never download remote pages during Library browse or association. Downloaded remote content may reuse exact verified manifest correspondence when bytes/order are confirmed; converted/recompressed content requires verification. Downloaded local files and provenance remain after source unlink; no invented volume segmentation.

Acceptance: one canonical chapter with three independently identified releases (two remote differing page layout/translation and one local volume with versioned boundaries), exact matching and counterexamples, missing/source-stale states, explicit strict/flexible filters and overrides, switch/resume/progress and no duplicate/chapter conflicts. Include no side effects on failed switch, downloaded content accessibility after unlink, selective mapping invalidation and bounded remote matching with matched local-route p50/p95. This is a later test and implementation gate, not part of the initial worker prototype.

## Repository manager first implementation (experimental)

Tools â†’ Extensions uses the existing authenticated owner session and CSRF, no separate WebUI or service. The manager starts disabled. The owner can select **Enable manager** here without editing files or setting an environment variable. Schema 118 stores this choice. A pre-existing `YOMIFOLD_NATIVE_REPOSITORIES_ENABLED=1` sets the initial default, while an explicit 0 locks the manager off. Disabling keeps repositories and packages and prevents further manager actions until re-enabled. It persists trusted repository, indexed catalog metadata, verified stored package information and immutable event provenance in schema 117. No source membership or Library coverage is created. Repository refresh is explicit, single-operation bounded, with stale last-known catalog on failure. Search and language/installed filters read local persisted snapshots; ordinary Library routes have no dependency on extension network or catalog. The response caps displayed results at 1,000 with explicit count/filtering. Source IDs remain decimal strings. Remove repository leaves verified stored package and provenance; uninstall removes its active record and unreferenced artifact while retaining event history. Re-adding same signed origin preserves identity when there is installation history; changed signer/origin, version downgrade, conflicting source IDs and alternate bytes for same version are rejected. An update replaces record only after new signed artifact verification and atomic DB commit; old artifact remains until then. A crash may leave an orphan staging/content-addressed file but cannot mark an unverified artifact installed.

The tested Mihon schema is pinned to current official commit 2c2122124d5d33981833919a424ca022a1afdfce, Apache-2.0. This original implementation supports legacy repo.json/index.min.json and current inline/same-origin external JSON lists with explicit source IDs. Inline .pb catalogs may be raw or gzip files. Legacy v2 redirection remains unsupported. HTTPS only, no user-supplied credentials/query/fragment, proxies or cookies. The sole APK redirect exception is described in EXTENSIONS.md. DNS addresses checked at each connection and socket connects only to the validated IP, rejecting private/local/reserved/mapped/transition destinations. Public TLS validation is standard. A Development-only exact local loopback origin and exact fresh valid-name certificate fingerprint are available exclusively for controlled test fixtures; no general insecure TLS mode. Limits include JSON 16 MiB, 5,000 entries/40,000 source declarations, 10 repos, 50 MiB APK, 200 MiB expanded APK, 100 stored packages and bounded artifact quota. No network on ordinary Library routes, no automatic install.

**Important:** a repository-declared source is not an activated source. The install action verifies/stores signed APK bytes only; it never executes arbitrary APKs, and all packages have runtime unavailable status (the Debug-only synthetic worker is separate). On Linux only, explicit operator-configured official Android Build Tools `YOMIFOLD_APKSIGNER_PATH` and `YOMIFOLD_AAPT2_PATH` absolute paths enable signature and binary manifest checks. Without both, browsing still works and installation/update are disabled. Tools must come from a trusted developer or packaging environment; they are not bundled yet. This is not the promised final single-installer runtime. Production distribution requires independently reviewed verifier/JVM runtime, resource isolation, license and redistribution qualification, Windows/Docker tests, broader real APK compatibility, activation and credential model. The fixture signer is not trusted by default and no repo is preconfigured. Nonpublic destinations, undeclared sources, native-library APKs and incompatible versions fail closed; only actual future worker registration can qualify source availability. Backups preserve database metadata and provenance; after restoring an older backup a removed APK may be reported missing, never silently executable. Uninstall is explicit; files are never placed in the manga library directory.

The next step is qualified packaged verifier/worker and runtime activation, then Browse and unified Library/download queue plan. Do not advertise broad operational extension support based on this storage slice.

### Reproducible repository manager tests

Build the normal WebUI and .NET server Debug output using repository-locked dependencies. On a disposable Linux development host with official Android Build Tools 36.0.0, Android platform 36 and Java/compiler, run:

```sh
python tests/native_extension_repository_smoke.py --dotnet /path/to/dotnet --server src/MangaOrganizer.Server/bin/Debug/net10.0/MangaOrganizer.Server.dll --tools /path/to/build-tools/36.0.0 --android-jar /path/to/platforms/android-36/android.jar --out /path/to/new/disposable-evidence
```

The optional `--ecj` points to a trusted ECJ compiler if JDK javac is unavailable; `--fixture-cache` is only for disposable public synthetic signed APK bytes and fingerprint metadata. The harness generates its own temporary TLS and signer keys; no real repository, APK, content or production data. The `--serve` fixture enables the corresponding real-browser test in `tests/native_extension_repository_ui.cjs`; it supports disabled and no-verifier fixture modes. Existing publication evidence exercises the deterministic public-address filter matrix without contacting those addresses, and migrations smoke checks 116â†’117 upgrade plus previous migrations.

### Local qualification on 2026-12-26

Windows x64 passed locked restore, Debug build, migration smoke including schema 116 to 117, publication evidence and self-contained Release startup, authentication, scan and restart. Node 24 passed npm ci, TypeScript and Vite after separating the ChapterCountOverview component filename from the provisionalChapters module on case-insensitive filesystems.

Ubuntu under WSL passed the Linux x64 Release package smoke and the Debug repository API lifecycle using fresh synthetic APKs, Android Build Tools 36 and Java 21. Chromium exercised Tools > Extensions in disabled, missing-verifier and enabled modes, including rejection of a mismatched signer, update, mobile layout, removal and uninstall. The browser recorded no outside requests or console errors. Python integrity checks used SQLite 3.53.3 because older SQLite builds cannot parse existing JSON operators in schema triggers. The verifier clears its environment and uses /usr/bin:/bin, so an isolated JDK requires a trusted launcher that selects its own Java executable.

These checks cover package storage. They do not qualify third-party execution, bundled signature verification, real-source compatibility or large-catalog performance.

## Private verifier qualification builds

The private verifier build uses Java 21 and the standalone [Android apksig 9.0.0 library](https://dl.google.com/dl/android/maven2/com/android/tools/build/apksig/9.0.0/apksig-9.0.0.pom). It needs neither an Android SDK nor a system JRE at the destination. No APK code is loaded. Ordinary builds still require the prior Linux developer tools for verification. Do not publish private bundles until the remaining checks below are complete.

### Build and test

Use an independently reviewed target-native JDK 21.0.13 and the official Maven artifact com.android.tools.build:apksig:9.0.0. The build script checks its SHA-256 against the tested JAR. Run from the repository root after the normal locked client build and dotnet restore. Use an empty output directory for each publish. Produce the control with no PrivateApkVerifierDir property and the same RID. Each runtime must be built on its own target OS and architecture. Preserve executable permissions on Linux.

~~~sh
python3 packaging/apk-verifier/build.py "$JDK" "$APKSIG_JAR" .git/verifier-stage
dotnet publish src/MangaOrganizer.Server -c Release -r linux-x64 --no-self-contained --no-restore -o .git/control
dotnet publish src/MangaOrganizer.Server -c Release -r linux-x64 --no-self-contained --no-restore -p:PrivateApkVerifierDir="$PWD/.git/verifier-stage" -o .git/candidate
python3 tests/native_extension_repository_smoke.py --packaged-verifier --dotnet "$DOTNET" --server .git/candidate/MangaOrganizer.Server.dll --unverified-server .git/control/MangaOrganizer.Server.dll --fixture-cache "$CACHE" --tools "$TOOLS" --android-jar "$ANDROID_JAR" --out .git/new-evidence
~~~

Use win-x64 and --self-contained on Windows. The synthetic cache described above and OpenSSL are needed for the fixture, not for the resulting app. Use --serve and a new output directory with tests/native_extension_repository_ui.cjs for the Chromium lifecycle. For an integrity control, change a byte of VerifyPackage.class in a separate disposable copy of the candidate, use that as --unverified-server, and add --serve-no-verifier with browser mode no-verifier.

### Boundaries and measured evidence

The server embeds the staged file hashes at build time. It checks the private package on first extension status use and again before verification. A packaged build cannot fall back to PATH or operator tools. The trusted installation directory must be protected against local writes. Hashing does not prevent a concurrent local attacker with write access from replacing files during launch. The checker runs in a fresh process with a cleared environment, a capped JVM heap and metaspace, bounded output, and a 25-second deadline. APK bytes enter over stdin. Android apksig verifies the signature and signer, then the checker tests literal manifest values and extension declarations. Only a matching digest may proceed to storage. Existing archive, downgrade, rollback and source ownership checks remain. No worker or source is activated.

On 2026-12-26 the authenticated synthetic suite passed on Windows x64, Linux x64 under WSL2, and a non-root read-only Docker container with networking disabled and loopback fixtures. Chromium on Windows and Linux enabled the manager through Tools without environment settings and passed signed install, wrong-signer rejection, update, repository removal and uninstall. A changed verifier class prevented installation in the Windows browser test. One local library request during an intentionally blocked refresh took 12.6 ms on Windows, 42.7 ms under WSL2 and 9.5 ms in Docker. These are individual observations, not a performance guarantee.

Production gates include verified redistribution notices and matching sources, pinned reproducible JDK inputs, security servicing and OS-enforced process containment. JVM heap controls alone cannot isolate native allocations, network or filesystem access. Do not enable execution through this helper. The earlier container probe found EPERM for each of user, mount, PID, network, IPC and UTS namespace creation. Landlock ABI 3 could restrict file reads on container-local storage but denied even the allowed file on a Windows bind mount. Do not loosen Docker policy. Windows AppContainer profile isolation is unverified and would require testing outside this checkout.

### Resource controls and release gates for PR 258

**Still a qualification build.** On Windows the private helper runs in a [Job Object](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects) limited to one active process and 512 MiB committed process memory. Failure to assign the job aborts before input is sent. Closing the job terminates its members. The trusted JVM starts before assignment, and the job does not isolate file or socket access. Run the API test above via `tests/verifier_job.py` on Windows to apply an additional 768 MiB outer job to the whole test tree. The Windows x64 run peaked at 440,266,752 bytes job commit. Chromium passed enablement, signed install, upgrade rejection, replacement, removal and uninstall with no external requests.

The Linux x64 Docker fixture uses UID 1654, read-only mounts, no network except loopback, no capabilities, no new privileges, 768 MiB memory and swap total, two CPUs and 160 processes. This constrains the whole test container. A normal server needs network access, so the fixture does not prove independent confinement of a child in a networked server. Keep APK execution disabled. File, network and credential isolation require separate positive and negative tests before activating any worker.

The API harness now submits truncated ZIP data, a manifest over 1 MiB, 4,097 entries, a path over 512 characters and more than 200 MiB expanded content. Each synthetic archive is below 512 KiB on the wire. Rejections must return 400 within ten seconds, leave the original verified digest installed and remove partial files. This covers these cases only. The server still parses ZIP metadata before starting its private process.

Initial Linux ARM64 evidence was limited to a QEMU 7.2 user-mode run in an offline, read-only non-root container. Java 21.0.13.1 AArch64 verified the exact v1 and v2 fixture digests and rejected the wrong signer, tampering, unsigned bytes, missing class declaration, missing feature and wrong package. An earlier comparison failed and did not reproduce. Cross-linking reported that native debug symbols could not be stripped. No native ARM64 package or server lifecycle is qualified by this result. Require native ARM64 build and regression evidence before shipping.

### Redistribution and security servicing policy

* The build verifies the fixed apksig JAR digest, retains its AOSP attribution and any NOTICE, and stages the [Apache 2.0 terms](https://www.apache.org/licenses/LICENSE-2.0) with the runtime. SDK build tools and synthetic signing keys must stay out of packages.
* Retain the complete jlink legal tree for java.base and jdk.crypto.ec and the vendor/version/target provenance. Check the supplied GPLv2 terms, Classpath Exception, assembly exception and third-party module notices for each target. Before distribution pin each vendor archive by hash and provide matching complete corresponding source and build materials alongside the binary. A version string or upstream link alone is insufficient release evidence. Source matching and redistribution review remain open.
* The release maintainer must check upstream advisories before every release and at least at each quarterly JDK update. Track [Microsoft OpenJDK servicing](https://learn.microsoft.com/en-us/java/openjdk/support), [Temurin support](https://adoptium.net/support) and apksig updates independently. For affected builds suspend distribution until patched or disable the private package. Rebuild from newly reviewed inputs, rerun native signed, altered-package and resource tests per target, and publish updated checksums, provenance and corresponding sources together. Never auto-download replacement verifier code on server startup.
* Keep native verifier qualification separate from standard build CI. A passing standard build omits the private package. Do not promote it until native tests, redistribution, resource isolation and operational servicing gates are evidenced.

### Integration checkpoint after catalog icons (main 5687b16)

The Windows x64 and Linux x64 Docker qualification builds with the private verifier passed the signed synthetic repository suite with the new icon migration. An altered verifier class blocked installation. Windows reported 437,284,864 peak job commit bytes for the entire test job. The non-root Docker test used no network, a read-only root, no capabilities, 768 MiB and 160 PIDs. Five invalid or over-limit packages were rejected in 12-17 ms each on this run. A local read took 10.1 ms during a blocked refresh. These single-run observations are not performance guarantees. Neither test executed an extension.

Keep the verifier out of standard packages until all distribution and containment gates pass. Keep activation independently disabled. Do not require a user-managed service or environment variable. Repository opt-in and the icon list work independently. Chromium opened Tools > Extensions and imported the public Keiyoushi protobuf catalog on Windows and non-root Docker. All 1,804 entries had approved icon mappings on Windows. Only a sample of images was fetched.

After isolation is qualified, support per-source Popular, Latest, search and filters, then bounded global search. Carry package and exact source identifiers with every result. Reuse import review to create a canonical series or link several sources to an existing series while preserving local files and metadata. Never merge by title alone. Keep release-specific progress and require verified ordered page matches before transferring it. Queue idempotent server downloads by source and chapter, preserving local-first reads and a separate device download choice.

### Hosted native qualification and distribution boundary

[Qualification run 51960265638](https://github.com/desapoint/yomifold-server/actions/runs/51960265638) on e89cd217 used Temurin 21.0.13.1+2-LTS and the pinned apksig 9.0.0 JAR. The runner and JDK both reported native AArch64 on Linux ARM64. Both Linux targets used a non-root Docker test container with no network, read-only root, dropped capabilities and bounded resources. Windows x64 used a Job Object. The same disposable signed v1 and v2 packages retained identical digests on all three targets. Altered verifier controls blocked installation. Restart, update, rollback, uninstall and five malformed or over-limit cases passed. Observed rejection times were 14.5-20 ms on ARM64. Windows peak job commitment was 463,056,896 bytes. The tests do not execute APK code.

The qualification workflow uploads only synthetic public fixtures for one day. Candidate packages, JDKs and signing keys stay on ephemeral runners. Each job verifies a standard publish omits the private directory even with an ambient PrivateApkVerifierDir variable. Only the explicit MSBuild global property stages a candidate. Standard release and Docker builds never request it.

The native lifecycle gate now passes for these inputs. The runner's moving JDK 21 selection is for tests only. Before enabling distribution, pin vendor binaries and source archive hashes by target, verify source revision and build scripts, review module and third-party notices, and provide corresponding sources with each release. Test denied access to server data, private credentials and network from the actual child process on both platforms. The container boundary around a whole test suite cannot prove isolation of a child from its parent. Reject an unavailable sandbox before providing input. No third-party activation is authorized by verifier qualification.

### Pinned verifier JDK inputs

The private qualification jobs use [Temurin 21.0.13.1+2](https://github.com/adoptium/temurin21-binaries/releases/tag/jdk-21.0.13.1%2B2) archives pinned by SHA-256 in `packaging/apk-verifier/qualify_jdk.py`. A separate JDK used to generate disposable test APKs never enters the candidate. Use Python 3.12 or newer in an empty scratch directory. Run the script with `sources` and then the host target (`linux-arm64`, `linux-x64` or `win-x64`). It checks existing archives by exact filename or downloads them from the pinned vendor release. It never runs on the server.

The upstream tag resolves to 7a7090bd432d. The vendor binaries identify [the Adoptium build commit](https://github.com/adoptium/jdk21u/commit/8799347eca78943c35c07c3b1842df37f0467f11) instead. The source check reads the vendor archive without extracting it and verifies every file's Git tree identity against that commit, including executable modes and symbolic links. The independently pinned SHA-256 archive digest is checked first. On updates check the vendor release, exact commit, tree ID, module notices, patches and advisories again. Replace the pins together and repeat the full native matrix.

This verifies the JDK source tree used for qualification. Distribution still requires review of the vendor build recipe and other corresponding build materials, actual source delivery alongside releases, notices and an OS sandbox. Standard release packages contain no private runtime.

### Linux child filter qualification

The Linux qualification build compiles a small native library into the private verifier's integrity manifest. Trusted Java code opens its pinned JAR and initializes security providers first. Before reading any APK bytes it checks the redirected pipes and permits only read-only descriptors for the runtime module image, verifier JAR and random devices. It sets no-new-privileges and installs a seccomp syscall allowlist with thread synchronization. Unsupported architectures, failed descriptor checks, unavailable thread synchronization or failed denial probes abort verification. This requires no Docker security overrides or nested namespaces.

The filter excludes new file opens, filesystem changes, network operations, process creation and executable launches. It permits writes only to redirected output and error. Each invocation checks denial of read and write opens on /dev/null and creation of IPv4, IPv6 and Unix sockets. The direct runner test uses a parent that can open a synthetic file and listen on loopback, then verifies the child refuses each inherited descriptor. The separate Docker lifecycle uses the real server API. Use `python3 tests/verifier_linux.py candidate/apk-verifier fixtures` with the public signed fixture set.

This is specific to the trusted, single-use package verifier. Do not reuse it for arbitrary APK execution. It does not protect against flaws in trusted JVM startup or replace Windows process isolation. The verifier remains outside standard packages.

### Windows AppContainer qualification

The private Windows candidate starts the trusted verifier suspended with an AppContainer SID and zero capabilities. It passes only the three redirected pipe handles, assigns the one-process memory-limited Job Object, then resumes. Setup failure aborts without a normal process fallback. The original #264 test used a pre-provisioned profile. The installed-path candidates below replace that setup.

The initial disposable hosted runner created a test profile, scheduled its cleanup and granted the test SID read and execute permission on test payloads only. An unrestricted synthetic control must open a sibling file for reading and writing and connect to a live loopback listener. The same trusted probe inside the verifier boundary must fail all three. The signed storage suite follows this check. The harness does not run extensions. A fixed test SID and CI ACL setup are qualification-only. Shipping requires installer and portable ACL handling, denial checks against actual data locations, service-account and update validation, and source delivery.

### Resource gates before package input

For Linux candidates the JVM warms up without APK input, then lowers soft and hard address-space limits to at most 512 MiB, total process CPU to at most 20 seconds and core-file size to zero. Stricter host limits take precedence. Seccomp then denies attempts to change limits. The child verifies current virtual size and an oversized anonymous allocation failure. The direct test checks the actual child limits from the parent while stdin is still empty. The server also retains its independent 25-second wall deadline. The address-space bound includes native allocations and virtual reservations. It is distinct from Windows Job Object committed memory. Keep container-wide memory limits as a separate defense.

The Windows hosted qualification on [PR #264](https://github.com/desapoint/yomifold-server/pull/264) passed the denial probe, signed lifecycle and sandboxed Chrome owner UI using the temporary profile and narrowly scoped read/execute ACL. Release #264's Windows portable ZIP was separately opened with disposable data and showed the expected disabled verification and runtime status after manager opt-in. User-managed installations have no qualification profile. Creating and servicing a private profile and ACL for each installation remains a separate release gate.

### Corresponding build materials

The three vendor binary metadata files identify the same Temurin build recipe at [8d9fd6fa](https://github.com/adoptium/temurin-build/commit/8d9fd6fa96e5066571a13823b07c2934e5958d8b). The qualification job checks each JSON digest, its binary hash, source commit, build recipe and presence of configure and make settings. It checks the original recipe archive hash and required license, attribution and build files. It then assembles the exact JDK source, recipe, platform configuration, helper source, scripts and build instructions twice and compares the archives. See [SOURCES.md](../packaging/apk-verifier/SOURCES.md).

This tests repeatable assembly from the same checkout. It does not rebuild the vendor JVM from source. No candidate JDK or source kit is uploaded by this workflow. A future verifier release must publish its matching kit and checksums alongside the binaries, retain the corresponding kit for each distributed version and include applicable notices in each package. A missing or mismatched kit must prevent publication. The owner must be able to obtain the source with the same access as the binary.

### Automatic Windows isolation for installed and portable candidates

For each signature check the parent requests a unique temporary AppContainer profile. A fresh directory under the server account's temporary storage has a protected ACL for that user and read/execute access for the new container SID. The parent copies the verifier without following reparse points, verifies the copy against the embedded manifest, and launches from there. It never grants access on the original program tree or stores APKs in the staging directory. Normal completion and exception paths dispose the private copy and profile. A forced parent termination or power loss can leave unused staging files or a profile, whose random identity is never reused. Accounts lacking profile or filesystem ACL support fail closed.

The Windows qualification workflow uses the self-contained executable, including a portable ZIP extracted under a path with spaces and an installation made with the normal Inno Setup script. It exercises Tools > Extensions with disposable signed APKs and checks for profile and directory cleanup and unchanged verifier folder permissions. No pre-provisioned ACL or profile is used. The package tests stay separate from standard release activation and do not run downloaded extension code.

## Source delivery before binary distribution

Release CI assembles the pinned source kit independently of the server builds. Publication verifies the downloaded archive against the assembly job digest before pushing any images. GitHub Releases carries `Yomifold-verifier-sources.zip` alongside the packages and covers it in `SHA256SUMS.txt`. Verify the kit from the same tag and follow its SOURCES.md. Existing installations need no additional files.

This step ships sources only. Keep the verifier out of public binaries until the release archive is verified and the exact target packages pass isolation, integrity and installed lifecycle checks. Storage approval never grants extension execution.

## Linux packaging qualification

The pull request job exercises native x64 and ARM64 self-contained apphosts after a tar round trip with synthetic signed fixtures and an altered verifier control. A disposable local image copies the framework-dependent candidate into the final ASP.NET stage from Dockerfile. It tests the child with the image's own app user, read-only root and no network or host mounts. The separate lifecycle test still runs the server in non-root Python containers. Neither test publishes a candidate or verifies a downloaded public release. Public builds remain unchanged.

## Official package gate

The release workflow requires the pinned source kit and calls the complete qualification workflow before native and container packaging. Only the stage from the matching successful target job is consumed. Release checks repeat the Windows browser lifecycle on the installer and ZIP, Linux API lifecycle on extracted archives, and signed and malformed input checks in the final Docker images. The matching source kit ships with GitHub release assets and inside official images under /app/verifier-source. Keep local builds without these inputs fail-closed. No extension bytecode is executed.

This supersedes the source-only rollout described above. Continue to service the pinned toolchain and review its notices and sources together. Source execution remains a separate security decision.

## Reviewed discovery selections

A discovery request identifies the exact installed APK digest alongside package, signer and source ID. Retain successful results server-side and select only an exact opaque item ID from that page. Revalidate the installation in the canonical work transaction. A changed package requires a fresh search and review. The link identity remains stable across updates and the original provenance stays intact. This internal contract grants no execution or external API access. No background network calls are introduced.

## Dynamic class containment probe

The qualification jobs compile an original, benign Java fixture into a separate copy of the runtime. The launcher defines only those fixed class bytes in a child loader after Linux lockdown or inside the Windows AppContainer. A control must read and open a synthetic server file for writing and reach a live loopback listener. The isolated run must deny all three and still return its result. Nothing from this probe is added to the release stage.

On Linux, JDK 21 can fail socket initialization with EPERM before connect. Preloading NioSocketImpl in the local WSL experiment instead caused isolation setup to reject the process. Do not relax descriptor checks or allow sockets. A future source transport must broker requests through bounded pipes, without giving source code access to a network stack. This probe does not establish DEX conversion safety, compatibility with the Android ABI, complete host data isolation or resistance to malicious bytecode. Separate qualification remains mandatory before enabling any extension runtime.

## In-memory DEX experiment

See the [fixed single-class experiment](../prototypes/native-extension-worker/README.md). The Linux verifier sandbox blocks the earlier prototype's converted JAR path. The pinned developer converter can instead emit length-prefixed class records in memory. Keep JVM verification enabled and resolve trusted legacy ASM types before lockdown. Reject input until restrictions are active. Do not open additional files, permit sockets or accept arbitrary package code to make the experiment pass. The experiment is separate from installation and does not enable browsing.

## Standalone converter supply chain

The fixed DEX qualification now compiles the reader, reader API, IR, translator and one constants class from dex2jar 2.4.39 sources (Apache-2.0), with ASM 9.11.1 (BSD-3-Clause). We excluded d2j-external because its published source archive contains no Java sources while its binary bundles Android dx and ASM. We also excluded the command-line tools, and reject conversion errors through our own handler. The full server JAR used by the historical Kotlin prototype is unnecessary for the isolated single-class test.

Qualification produces a companion source archive with the ten original source JARs, build instructions, checksums, notices and license texts. Keep those materials paired with the exact converter if later approved for distribution. This review covers the converter subset only. No runtime binary is added to the release. The Android and Mihon ABI, HTTP dependencies and explicitly mediated source network still require their own review. Source traffic must use bounded messages to the host, with per-source trusted origins and request budgets, no ambient credentials, validated TLS and checked DNS destinations. The loader must never gain raw sockets or direct access to library paths.

## Discovery network boundary

The internal broker is scoped to one server-selected package, signer, source ID and APK hash. The host must construct exact GET destinations from a reviewed source policy and an owner-initiated operation. Only the next integer slot may be selected by a worker. Never accept its URL, method, headers or credentials. A session allows up to four serial same-origin HTTPS requests, at most 128 KiB each, four seconds per request and eight seconds total. Failed slots are consumed. No repository release redirects apply.

The TLS test uses a disposable loopback listener with a certificate pin in Development. It checks that Production refuses loopback, including when fixture settings are present. The broker is internal and has no public caller. A production source still needs an approved origin and route policy, cancellation on revocation, bounded IPC and a qualified ABI adapter. Existing library reads do not start a broker.

## Signed source and bounded response pipe

The developer-only test exercises one signed, DEX-pinned Source implementation with immediate Popular and single-resumption Latest and Search against a server-planned HTTPS response. The signed reference source compiles against upstream TachiyomiX 1.6.0 independently from the host adapter. It uses SManga.Companion.create() and overrides the six HttpSource request/parse hooks using pinned OkHttp and Okio value types. The adapter requests one fixed broker slot during Popular or after suspension for Latest and Search. Direct client and RxJava overrides remain unsupported. The host chooses the HTTPS path from the validated discovery query. The production signature verifier never provisions a slot. A fresh host title must survive the bounded input and output pipes alongside the expected source and series identity. Windows uses a disposable AppContainer and Linux uses the non-root child sandbox. The worker cannot supply a URL. See the [fixture scope and dependency pins](../prototypes/native-extension-worker/README.md). No executable owner-facing source is registered. The current test cannot establish isolation for arbitrary bytecode or compatibility with stock HTTP sources. Do not treat a successful installation as permission to execute.

## Compatibility review after linked release qualification

At [Suwayomi-Server c10e0a6](https://github.com/Suwayomi/Suwayomi-Server/tree/c10e0a66367bf4053de972d4f55dfeaa27f5ac41), the repository license and NetworkHelper.kt are MPL-2.0. AndroidCompat/src/main/java/android/net/Uri.java carries an AOSP Apache-2.0 header and a modification notice. It imports Parcel, Parcelable, Environment, StrictMode, Log and UriCodec. The AndroidCompat build brings in configuration, settings, polyglot and image dependencies. Do not include the whole module or inherit a native network client. Review file-level licenses, retain notices, pin all transitive inputs and provide matching source for any reused MPL files. No code from that checkout is bundled by this review.

The pinned TachiyomiX 1.6.0 declarations require getMangaUpdate and getPageList continuation signatures, SChapter fields, Page constructors with android.net.Uri, and protected chapterListRequest/Parse and pageListRequest/Parse hooks. RxJava overrides, injection, Android preferences, generated IDs and multi-class sources require independent qualification. Start with the smallest signed reference using mediated slots. Verify a separately authored compatible package before claiming interoperability. The server-side reviewed transfer session is provider-neutral and accepts only ordered page payloads, never extension-supplied destinations. The MangaDex adapter remains a temporary built-in reference.

## Source factory boundary

The isolated signed two-class test now resolves a real CatalogueSource language descriptor, generated source ID, explicit negative ID and mutable SManga fields. This improves developer compatibility coverage only. The owner-facing goal is installed source browsing, federated search and reviewed Add or Link before further reading or transfer work.

Static comparison at [Keiyoushi b7e8d35](https://github.com/keiyoushi/extensions-source/tree/b7e8d357b1ede708f592bac9c6256c49302af900) shows why a successful installation alone cannot qualify execution. Xkcd and PepperCarrot both use KeiSource, Android preferences, coroutine APIs, jsoup and serialization. KeiSource itself replaces the private HttpSource headers delegate by reflection, expects application context and uses OkHttp compression and interceptor APIs beyond our pinned 4.12.0 subset. Xkcd also uses packaged assets and a text interceptor. Neither APK was run. Do not substitute a browser mock or adapter result for an independent package acceptance test. Keep a host-authorized origin policy and bounded IPC for every operation.

### Compatibility review after Browse (#292)

Reviewed Suwayomi-Server at c10e0a66367bf4053de972d4f55dfeaa27f5ac41. AndroidCompat includes Apache-2.0 Android declarations, but JavaSharedPreferences.kt is MPL-2.0 and uses PropertiesSettings. JsonSharedPreferences also introduces backing storage. The MPL-2.0 server NetworkHelper owns a real network client. Importing these directly would expand filesystem, network and dependency scope. No upstream implementation is copied or distributed here. The development worker implements private per-invocation preferences and one brokered GET with original code. See the prototype README for its exact scope.

Keiyoushi core b7e8d357b1ede708f592bac9c6256c49302af900 uses reflective headers delegation, injected services and coroutine APIs. The released verifier accepted Pepper&Carrot 1.6.2 (DEX 94,372 bytes, 89 classes) and xkcd 1.6.2 (92,836 bytes, 83 classes). Neither is admitted by the two-class signed fixture gate (65,536-byte APK, 16,384-byte DEX). Both still need audited dependency injection, AndroidX preferences, coroutine and parser support and policy-controlled client configuration. Qualify those dependencies and conversion limits independently before admitting a reviewed revision. Never substitute a package name for signer and revision validation. Browse and reviewed library links remain unchanged.

### Stock method review and runtime selection

See prototypes/native-extension-worker/stock_abi.py and its README for the pinned
offline comparison. Prefer Pepper&Carrot for initial confined qualification. It needs
LocaleList and Base64 but avoids xkcd's additional Canvas, Bitmap and StaticLayout
method references. Both reference Injekt, filters, source models and network services.
A method reference alone does not establish that a browse operation executes it.

* Model AndroidX switch/list preferences as bounded settings declarations. The reviewed
  AAR depends on AppCompat, fragments and RecyclerView and is unsuitable as a headless runtime.
* Evaluate coroutine cancellation, mutexes, deferred results and serialization with a
  host-controlled dispatcher. Disallow free scheduling and unbounded parser input.
* OkHttp 5 includes builder and interceptor APIs absent from the isolated facade.
  A full library client would reintroduce transport. Keep final request admission,
  deadlines, redirects and byte accounting in the host after any request mutation.
  Qualify enqueue/cancel races and compression expansion before enabling these calls.
* Restrict jsoup to in-memory parsing, without URL fetching. Audit class initialization
  and resources in the minimal JVM before considering distribution.

The APKs exceed the 65,536-byte input cap by 44,367 and 60,720 bytes.
The DEX inputs exceed the 16,384-byte cap by 77,988 and 76,452 bytes respectively and
require 87 and 81 more classes than the signed reference. File sizes alone say nothing
about converter peak memory or CPU. Converted output has a separate 65,536-byte cap.
Retain all limits until confined conversion-only
measurements and boundary regressions justify a separate qualified policy.

Local Linux x64 conversion-only measurement (three fresh non-root JVMs per input,
192 MiB Java heap, same isolation before reading input, 20 second parent deadline).
The separate measuring process checked exact DEX hashes, used the #293 converter with
skipDebug and computeFrames, and counted writes into a discard sink capped at 512 KiB.
No output class was retained, loaded or executed. Pepper&Carrot produced 183,374 bytes
in 0.90-0.95 seconds wall time including startup. xkcd produced 169,539 bytes in
0.88-0.91 seconds. The maximum child RSS across all six runs was 115,880 KiB.
This excludes retained bytecode, class loading, dependency initialization and execution.
Do not size a production worker from these numbers. Windows, ARM64, malformed-input
and concurrent library load measurements remain outstanding.

### Service and callback qualification

A confined conversion-only inspection of the pinned Pepper&Carrot DEX found
FullTypeReference signature strings for Application, Json and ProtoBuf. The
entry class is keiyoushi.source.Generated, a configurable HttpSource. The
development worker supplies these three services, a shared network helper and
single-thread deferred broker callbacks. The signed factory test exercises the
host implementation, including JSON parsing and protobuf module initialization.
The stock package remains outside the fixture gate. No runtime permission follows
from constant-pool strings. Verify actual converted type signatures, ConfigurableSource,
AndroidX and source models, OkHttp 5 interceptors and cancellation, and parser inputs
before requesting a stock browse operation. Retain independent size and class gates.

### Exact stock execution checkpoint after #295

The offline Linux x64 development worker executed the signed Pepper&Carrot 1.6.2
APK, source 279282683217001983, against generated replies. Actual source code
produced Popular results, changed the selection from English to French, and
returned French details. Latest is disabled by this source and a nonempty search
raises "No search". Do not advertise either operation. The successful child took
about 2.0 seconds including startup. The highest child RSS for the stock test
including verifier and rejection runs was about 150,000 KiB. The host deadline
remains 20 seconds with 192 MiB JVM heap and existing OS memory and CPU controls.
No execution limit changed for the installed product.

Before product activation qualify Windows AppContainer execution, normal live
broker transport with independent host authorization for every resource, real
response limits and cancellation, policy for optional origins, checked result
framing and identity/revision revalidation through Browse. Account for larger
real settings and serialized language lists. Review dependency distribution,
compare concurrent local reading and keep the product closed to all unqualified
revisions. Do not use the generated-response harness as an adapter. Shared Library
presentation and Import review, one Link to library action, grouped package and
language selectors, and subsequent direct Browse reading remain separate work.

### Live metadata qualification after #296

The offline stock check passed Windows AppContainer and non-root Docker on
Linux x64 and ARM64 in #296. On Linux x64, run the same non-root stock_probe.py
command with --live to exercise the exact signed APK with real public metadata.
CI keeps the six generated responses and no external worker network.

The development host accepts six ordered byte slots. It chooses fixed paths,
pins checked public IPv4 destinations with normal TLS hostname verification,
does not forward child headers or credentials, and rejects redirects, encoding,
invalid framing, content types, unexpected structure and size overflow. The
project-specific Framagit search page is required by this APK. Returning 403
stopped the operation. Treat that second origin as a separate permission in
any product integration. No API accepts an arbitrary destination.

| Resource | Observed bytes | Ceiling |
| --- | ---: | ---: |
| Update marker (three requests) | 31 each | 128 each |
| Episodes | 34,703 | 49,152 |
| Public project HTML | 143,229 | 163,840 |
| Languages | 18,299 | 24,576 |
| Total | 196,324 | 212,992 |

The host and child enforce the byte ceilings before forwarding and allocating
respectively. The ordered host fetch retains a 15-second total deadline.
A fresh measurement of the five static requests took 0.12 to 0.41 seconds
each. The project search took 7.74 seconds on one request and 13.92 seconds
to first byte on another. Reserve at most 14 seconds for that exact slot
and 3 seconds per static request, always subject to the remaining total.
A timeout or invalid response aborts the entire frame. Qualification logs
only slot, hostname, elapsed time and bytes before forwarding validated data.
The Python development probe also has a 20-second hard
watchdog including startup. The ephemeral stock preference value measured
8,304 UTF-16 units. Cap each at 12,288 and each store at 32,768 combined.
Keep the synthetic profile's 2,048-unit per-value limit. Kotlin deserialization
tolerates additive JSON fields. Unknown URLs, invalid signatures, truncated
frames, aggregate overflow and cancellation while awaiting a reply are tested.

The Tools-installed APK passed live Popular, French filtering and details in
4.081 seconds in the separate Linux x64 worker. The suite child high-water RSS
was 147,980 KiB. No Latest or free-text search. No product execution or live
Windows/ARM claim. Production still needs host policy, per-operation result
validation, cancellation through the server, packaging review and Browse
revalidation. Keep shared Library/Import review and direct reading on the roadmap.

### Packaged discovery profile after #298

The owner request must explicitly authorize isolated Popular, page one. Bind
package, installed version, source ID, language, signer and digest. Validate the
embedded runtime manifest and independently reverify the exact APK buffer.
The fixed public plan uses NativeExtensionTransport. Recheck the installed
revision before launch and before issuing any review selection. One active
operation has a 35-second outer deadline. The metadata budget from #297 is
unchanged. The V1 response contains six ordered slot acknowledgments and two
bounded language/title pairs. Accept only the qualified en and fr pair.
No extension-supplied URLs, network clients, APKs or external service are shipped.
Negative fixture operations are excluded from the Browse invocation.

The release stage uses --worker with the same pinned JDK as the verifier.
worker-maven.json and source_api.py pin the Maven inputs, and build_converter.py
pins converter sources. Ship worker-legal alongside the runtime, including the
matching original source archives, build inputs, POMs, Apache, BSD and MIT
notices. Class-only repacking omits public suffix data, codecs and the original
OkHttpClient. Compile-only HTTP libraries stay out of the payload.
Review advisories and upstream notices with each verifier servicing cycle and
before any version change. Rebuild the manifest and rerun rejection tests,
live qualification and packaged owner acceptance on all three native targets
before expanding a profile. Disable an affected revision until requalified.

### Stock MangaDex qualification boundary

The installed 1.6.9 revision e9049cc86d2289565f228420777c2f09d1970b4753ed0dd999beb33719044b96 measures 118138 APK bytes and 164428 DEX bytes with 186 classes. Static method references alone do not establish which paths work. The current Pepper&Carrot worker accepts only its exact reviewed input. Do not enable MangaDex by raising the size checks.

Use independent signed fixtures for the shared Filter.Group, Select, Sort.Selection, TriState, Text and CheckBox contracts and exact factory language IDs. Qualify bounded coroutineScope, async, awaitAll, cancellation and Mutex handling. Mediate final requests after interceptor changes including URL, header, redirect and cache handling. No child sockets or Android intents. Recheck dependency licensing and measured resource limits, then test the exact confined stock revision with authorized fixtures on Windows and non-root Linux x64 and ARM64. Keep the adapter explicit until Popular, Latest, search, extension-defined filters and sorting, paging and source identity migration are demonstrated. Server download work must retain local-first selection, exact source chapter and release identity, and separate progress absent verified correspondence.

## Stock factory qualification, offline only

The development stock stage also tests the Keiyoushi 19bb42f-0 MangaDex
1.6.9 APK. Fetch it only by the digest in stock_probe.py. Verify the signer,
package and version before running FactoryProbe in the existing sandbox.
The runner and generated replies are excluded from the shipped stage. The
APK is never redistributed. No new JAR or network capability is required.

This build has a 164,560-byte DEX. The measured 383,566-byte conversion
exceeds the 192 KiB single-source limit. Only the exact factory DEX can use
384 KiB, with an exact 186-class inventory. Linux x64 qualification took
3.24 seconds for a successful child and peaked below 160 MiB RSS locally.
Keep the standard process, heap, time, file and network restrictions.

Check 62 distinct source IDs, the aggregate, English and French identities,
Latest and 13 top-level filters for each of those three. English Popular,
Latest, search and a sorted second page use five generated responses of at
most 8 KiB each. The tests check safe ratings, query ordering, offset and
the observed request headers, without forwarding headers or contacting
MangaDex. This proves neither live access nor full pagination or filter parity.

The separate opt-in `[live stock]` qualification installs this revision
through the packaged server's owner repository API in disposable storage.
The server must keep the unqualified revision out of Browse. The test
rechecks the stored APK's length, digest, signature and package identity
inside the test boundary. Only the host fetches metadata for Hiroshi Seo's
[Ubunchu!](https://seotch.wordpress.com/ubunchu/) for a noncommercial
compatibility check. No pages or images are acquired. The host and child
check the English safe search independently. The host rejects a different
work, rating, offset, count or more than 8192 bytes. The confined APK must
request exactly one slot and return the expected title, path and terminal
page. Popular, Latest and sorted pagination still use generated records.
This test does not authorize general live queries or distribute the APK.

The development probe accepts individual host-selected operations on the exact signed factory.
Bind each operation to the requested source ID and language, limit pages,
validate filter type and sort bounds, and preserve the APK's ordered IDs and
next-page decision. Exercise English and French with generated records only.
The approved live search remains a separate fixed host policy.

Linux x64 local qualification used the owner-installed revision above.
The isolated factory passed Popular and Latest page one and two search
pages with Status / Ongoing and Chapter uploaded at ascending in both
languages using generated replies. Search sends offsets 0 and 20. Check
one reply slot for Popular and search, two for Latest, and distinct result
IDs with the next-page flag true then false for search. Reject unsupported
IDs, modes and pages before consuming replies. The installed-package test
also runs the generated French second page after the live English check.
These small records do not establish full-page response sizes, arbitrary
filter combinations, or permission to retrieve live feeds.

For owner Browse qualification, bind explicit consent to each exact package,
signer and revision. Display the host's network scope before execution.
Reading requires a separate advertised capability. Exercise the normal
owner install and Browse UI in an isolated test build. Generated pages
must stay out of releases and must never become Library records.
### Installed factory Browse preview

Only the PR qualification job builds a separate preview with both
`--worker --qualify-factory` and `tests/stock_browse/Qualification.targets`.
The job passes generated records from the prepared stock inputs directory,
checks the preview manifest before and after publish and runs
`tests/stock_package_live.py <preview-server> --preview` on disposable data.
The normal verifier archive must exclude FactoryProbe. The preview is
never a release input. There is no runtime setting to turn it on.

Manual Chromium acceptance on non-root Linux x64 used a disposable
owner, Tools > Extensions, enable, inspect the Keiyoushi index, verify
the pinned signer and install MangaDex 1.6.9. In Browse select MangaDex,
then French at 390 px and English at 1440 px. Confirm no worker action
before approval. Check Popular and Latest against generated titles.
For English, search Ubunchu with no status filter and verify the
actual title Ubunchu! and ID a6bfedbc-9846-4a97-9fcb-77a426d978e6.
Select ongoing and search Yomifold in each language. Confirm the two
successive generated responses report next page then end, with distinct
IDs and titles. The browser combines them into one Library-sized page.
Generated results have no retained selection. The preview supplies no artwork, chapters or reader.
Real Popular, Latest, arbitrary search, full-size pages and unrestricted
filter combinations remain unqualified. No artwork or page was requested
from MangaDex. The installed factory only receives bounded metadata.

Bind stock search results to broker-validated metadata before accepting
a page. Reject missing, extra, duplicate or reordered IDs, changed titles,
incorrect continuation and wrong query offsets. Keep each frame payload within
8192 bytes. Never discard required data to make a response fit. Test the
20-result boundary with generated compact records and a distinct final
page. This does not authorize live feeds or unreviewed Library changes.

Local non-root Linux x64 Chromium qualification at 390 px (French) and
1440 px (English) returned 20 ordered titles then one distinct final
title through the owner-installed factory. The generated first page
measured 6,961 bytes without its length header. A generated verbose
20-row example measured 11,661 bytes and exceeds a single frame.
The preview accepts only one or two pages, exact English title fields,
a safe rating and a matching ongoing status when filtered. Each page
is compared independently. The test checks 21 distinct IDs across
pages. There is no live multi-page consistency guarantee.
Live verification still covers only the single approved title.
Keep existing links on their current revisions until live operation
coverage and reviewed migration of each source identity are qualified.

For verbose generated search qualification, bind one page to one request
and one acknowledgement. Use two length-prefixed frames within the existing
two-reply allowance, including a SHA-256 checksum in the first frame.
Check exact framing, digest and EOF before the signed parser receives any
metadata. Keep the original JSON byte-for-byte, including UTF-8 across
frame boundaries. Do not change any live transport limit, approval or
Library selection policy.

The first frame contains the 32-byte checksum and 8,160 page bytes.
The second contains the remaining 33 to 8,192 bytes. The maximum page
is 16,352 bytes. Larger pages fail closed. The checksum detects transport
corruption. Package identity and request authorization remain separate
checks. Only the preview's generated first filtered page uses this framing.

Non-root Linux x64 qualification exercised a 12,075-byte page split
inside a UTF-8 character. The isolated operation returned 1,191 bytes in
2.266 seconds in one local run. Peak RSS across the verifier and worker
children was 152,496 KiB (maximum individual child, not combined usage).
Chromium verified 20 ordered IDs and a distinct final result at 390 and
1440 pixels. Oversized, truncated, corrupted and trailing frames failed.
Live single-title search retained the one-frame limit. Verbose live pages
remain unqualified and generated pages cannot create Library selections.

Only the test build may retain a review selection for the approved live
English result after the host verifies the exact signed source and matches
the complete worker transcript to the approved response. Generated hits
never receive a selection. Use the normal Import editor, confirmation,
duplicate and revision checks on disposable data. Never change an existing
association or transfer reading progress on the basis of a title.

Local owner qualification on non-root Linux x64 opened the prefilled
Ubunchu! review in Chromium at 390 and 1440 pixels. Leaving mobile review
unconfirmed left the result unlinked. Confirming the desktop review made
one work visible in the ordinary Library. The test-only profile passes
validated publication status, year and original language to Browse.
It does not grant any new live queries or ship a stock activation.

In the installed preview, wait for the actual source GET before fetching.
Use one host-owned slot bound to the source ID and exact HTTPS plan.
Only a fixed-size request digest crosses the pipe. A mismatch, cancellation
or second request must never start a fetch. The digest checks agreement
with the independently authorized plan. It is not a trust credential.
Qualify the English and French identities against the same approved work,
including the extension's Completed filter and explicit reviewed linkage.

Protocol 2 sends the version, slot zero and SHA-256 of the exact UTF-8
sequence GET, newline, decimal source ID, newline, absolute request URL.
The host already owns the approved identity, method, origin and query.
No worker URL, header or credential is forwarded. The worker receives
one bounded response after the match. Existing protocol 1 fixture slots
cannot satisfy a version 2 request.

Local non-root Linux x64 Chromium qualification used desktop English
search to create one reviewed Ubunchu! work. At 390 pixels choose French,
Completed, then search Ubunchu. Review the suggested work and confirm
the link. The owner API checks distinct source IDs, the same remote ID,
duplicate creation denial, idempotent attachment, retained summary and
one Library entry after disabling extensions. This demonstrates source
selection and filtering, not availability of translated chapters.
Keep one isolated operation in flight per Browse search and allow the
remaining concurrent slots to serve other providers.

Use one framed search operation in the installed preview for generated
and approved records. Send a version, page, status, ordering, framing mode,
unsigned big-endian UTF-8 byte count and title over the private input pipe.
Never place user text in process arguments. Reject unsupported fields and
invalid encoding before any request. Generated searches must also match
the exact GET digest, including encoded title, ordering and offset, before
the host releases any fixture data. They receive no network authority.
The approved title allowlist belongs to host policy.

Keep the temporary metadata route until the shared broker can validate
user-selected operations, language, filters, page and ordering, return
bounded progressive results, and preserve existing canonical links and
progress. Verify a permitted live source through installed Browse before
changing routing. Keep unsupported revisions disabled.

### Installed worker input

The released worker and factory qualification share one APK input path.
Each admitted profile supplies its exact length and version. Recheck the
installed identity after isolated signature verification and before any
metadata work. Frame the same verified bytes without reopening the path
for execution. Keep the final identity checks and separate capability
gates. A same-size replacement must fail owner Browse before transport.

### Verbose catalog pages

A signed factory may need a full page before it can decide pagination.
For generated search qualification, validate the original collection
within the existing 128 KiB broker ceiling before reducing any fields.
Only a search synopsis map may be emptied. Preserve all other fields,
order and IDs. Compare the complete worker output against the original
page. Never use the reduced representation for details or Library edits.
Fail closed if the result cannot fit two existing frames. This does not
authorize new live searches or enable factory distribution.

The English generated search retains the split UTF-8 regression. The
French generated search exercises a 113,481-byte first page with 20
ordered IDs, then one distinct final ID. The two payload frames remain
at most 8,192 bytes each, including the first frame's 32-byte digest.
The original 128 KiB network limit and one-frame live limit still apply.
A response dominated by tags, relationships or other retained fields may
still exceed the paired limit and must be rejected in full.

Production activation still requires authorized representative live
queries beyond the single test title, per-operation agreement on live
ordering, filters and pagination, and reviewed packaging of the factory
entry points without generated responses or qualification dependencies.
The signed APK is installed by the owner and is never redistributed.
Do not advertise general stock search, Popular or Latest from these tests.

### Live filter agreement

Use only approved Ubunchu metadata. Exercise the stock Ongoing filter
and Chapter uploaded at ascending against that completed work. Require
a successful, terminal, empty collection from the broker and an explicit
empty result from the signed worker. An error, a missing transcript or
a different result is never a successful empty page. No review token,
link, artwork or reading activity is authorized by this operation.

On non-root Linux x64 the installed signed 1.6.9 factory returned a
terminal empty page for English in the owner API and French in mobile
Chromium. Switching French to Completed returned the approved ID and
allowed a reviewed second link to the existing English work. The ordinary
Library displayed one work. This proves exact request agreement for the
sort parameter, not the order of a multi-item live result.

Release packaging must continue excluding FactoryProbe. Its entry point
still accepts offline operations, and the separate qualification server
embeds generated replies. A production entry point needs live-only
dispatch, independent source notices, and an authorized corpus for
multi-result ordering and pagination. Do not substitute the unfiltered
Popular or Latest feed for an approved content set.

### Broker-only factory candidate

Keep the signed inventory, loader isolation, digest verification and
factory identity checks common. Separate the broker-only command and
its parser from the standalone test dispatcher. The candidate accepts
only a search and an exact English or French source ID. No caller may
supply a class, origin or URL. Compile the candidate independently with
matching sources and without offline factory classes. Keep release
packaging unchanged pending cross-platform and content qualification.

Reproduce with the pinned verifier inputs from the private-verifier job.
Use `build.py <jdk> <apksig> search-stage --worker --qualify-search`,
validate its manifest, and publish the server with Qualification.targets,
`BrokerOnly=true` and the absolute PrivateApkVerifierDir for search-stage.
Validate the published manifest again and run
`tests/stock_package_live.py <server> --broker-only` on disposable data.
The separate `--qualify-factory` build retains offline regression coverage.
Neither is uploaded as a release verifier. The Java candidate includes
FactoryLoader, FactorySearch and BrokerSearch and their matching sources
in the worker source kit. No new dependency or APK is distributed.

Local non-root Linux x64 Chromium acceptance at 1440 and 390 px installed
the signed APK after explicit owner approval, searched Ubunchu, reviewed
one English work, and linked French to it after Ongoing returned zero
and Completed returned the approved ID. All languages found both linked
identities and ordinary Library displayed the work. The candidate rejects
offline commands and unsupported modes. The exact authorized live scope
contains one work. Live multi-item order and pagination require a query
known to return multiple authorized works (over 20 for a second page).
A blanket feed query is outside this scope. Reading and downloads for
this factory remain disabled.

### Two-page read-only stock qualification

Build the broker-only candidate with `-p:PagingAudit=true` as well. Run
`dotnet run --project tests/publication_evidence -c Release -- --projection`
first. With explicit permission for the fixed live scope, run
`python tests/stock_package_live.py <candidate> --paging`. The dedicated
`[stock paging]` PR check uses disposable owner data. The package, signer,
revision, English source 2499283573021220255, School query, safe rating,
ongoing filter, ascending latest chapter upload order and offsets 0 and 20
are fixed. No chapters, review tokens, links or Library writes are authorized.

The ordinary 128 KiB limit per broker response remains. Two pages allow at
most 262,144 network bytes and 40 records in this check. Validate the original
collection, offset, count, type, IDs, rating and status before projection.
Prefer the English primary title, otherwise the first nonblank primary title
in provider order. Keep the entire primary title map. Reject disagreement
with the signed parser. Never invent or truncate a title.

Only this read-only qualification profile clears descriptions, links, tags,
alternate titles, translated language lists and relationships. The projection
cannot supply details, covers or Library metadata. Compare the complete
ordered ID, title and continuation transcript against the original response
both after projection and after signed parsing. Preserve the two 8,192-byte
frames with a 32-byte checksum, at most 16,352 payload bytes per page.
An oversized page fails as a unit. The shared Browse UI uses a 20-item
page only for this two-page preview. It stops before a third request even
when the source reports more results. Production factory activation remains off.

Linux x64 owner qualification measured 49,612 and 63,654 bytes. The earlier
synopsis-only reduction left 43,344 and 54,807 bytes. The search projection
measured 12,730 and 12,659 bytes with one and three missing English titles.
All 40 IDs were distinct. The 1440 and 390 pixel Chromium layouts matched
the worker order for both pages. Previous and Next reused the results.
This establishes order against those two responses only, not a stable
snapshot of the provider or support for other operations. The offline
check_paging.py checker covers the broker log alone.

### Transition from the temporary adapter

The paging candidate advertises only English source 2499283573021220255
and its single approved ongoing filter. It must not advertise a French
factory or silently fall back to the built-in aggregate. Reject a different
query, language identity, status or page before launching a worker. The
two-page profile requires two complete 20-record batches. Reject a repeated
ID before adding any records from that batch. Keep the failed offset for
explicit Retry source. Normal Library page size and other providers retain
their existing behavior.

Run tests/stock_browse/verify_paging.cjs by passing an authenticated Playwright
page on a disposable loopback paging candidate after verified installation.
It supplies an overlapping second batch locally, then verifies explicit retry,
rendered source order at 1440 and 390 pixels and cached back/forward navigation.
Only the approved School ongoing metadata requests may reach the live broker.

Production still routes the pinned 1.6.8 and 1.6.9 English, French and aggregate
identities through the temporary adapter. Before switching, qualify equivalent
source selection, translation semantics, supported filters and ordering, more
than two pages, Popular and Latest, and correct capability reporting for
unsupported revisions. Verify details and covers separately from reduced search
rows. Exercise reviewed linking and chapter availability against an upgraded
database with the original package, signer, source and remote IDs, retaining
canonical works, manual artwork and existing release-specific progress.
Test outages, retry and rollback on packaged Windows and non-root Linux x64
and ARM64. Keep the production factory excluded until these gates and the
redistribution, isolation and authorization checks pass. A single English
metadata query cannot establish these capabilities.

### Review saved adapter associations

In Library, expand Source series and open a saved MangaDex record, or use
Source information in the linked series. Review extension identity compares
the owner-selected canonical work, saved package, signer, source ID, remote
UUID and original revision with local installation records. It reads a single
SQLite snapshot on demand. It does not fetch metadata, execute an APK, change
routing, grant trust or persist an approval. Verify the installed bytes again
before any future execution or transition.

The adapter and stock packages labelled 1.6.9 have different digests.
Recognize the exact recorded adapter revisions and the independently qualified
stock digest separately. English and French retain independent source keys.
An aggregate association stays on the adapter. Never infer a replacement
from a title or language. Existing canonical redirects resolve at review time.
The link key already matches the stock identity, so no rewrite is needed.
Retain original signer and package provenance, covers, metadata, chapter and
edition mappings and progress. A matching record only establishes identity,
not operational parity or permission to switch. Recheck the current records
and artifact at any subsequent approval. Continue to require a separate
review for refreshed chapter mappings on a different revision.

### Durable identity review

In Library, open the source association and choose Review extension identity.
Saving records an owner-specific decision for the reviewed English or French
identity after checking the installed artifact and rechecking the review
inside the transaction. A stale decision requires fresh review. Removing
the binding deletes only that evidence. Installation or link updates invalidate
it. Neither action changes the original association, canonical work, cover,
chapter mappings or reading state, or authorizes runtime or media access.

Local qualification used a disposable database and a desktop save followed
by mobile removal after restart. The confined Linux x64 worker ran the signed
MangaDex 1.6.9 package with generated English and French Popular, Latest and
two-page Search responses. Live operation parity remains a separate gate.

Browse resolves saved identities in the page's existing link lookup. Only
the reviewing owner, exact source, language, installed revision and current
canonical work can open saved Library sources via this shortcut. Recheck
the decision before opening. Keep legacy linked badges after revocation.
Generated pages must never mint a selection or grant new media access.

### Stock search execution boundary

The server owns the signed factory identity, command encoding, single reply
slot, isolated launch and full transcript comparison. The qualification
assembly supplies the approved operation and bounded response callback.
Only its independently authorized live single-result profile can mark a
selection reviewable. Generated pages and the two-page audit remain read-only.
No release route registers a factory until its live scope and packaging are
qualified. A Library binding never authorizes execution or external traffic.

### Release worker inventory

The release worker includes the isolated search entry point, loader and
broker implementation with their exact Java sources and existing notices.
Build with `--worker --broker-search`. Check the stage and published worker
with `packaging/apk-verifier/check_factory.py` alongside the full manifest
check. Reject offline probes, mixed profiles and mismatched source kits.
The restricted paging and broker qualification builds consume this same
stage. Generated operations remain in a separate non-publishable build.

Shipping the command does not register a new source. Release builds omit
the qualification profile, generated responses and query permissions.
Production registration still requires an approved operation profile,
explicit owner consent and tested migration for every supported operation.

For offline search verification, publish with Qualification.targets,
GeneratedSearch=true, the generated StockInputs directory and the
broker-only PrivateApkVerifierDir. This profile accepts only generated
ongoing searches at pages 1 and 2. Non-root Linux x64 owner Browse
returned 20 then 1 ordered records for both English and French against
the signed 1.6.9 APK. Popular and Latest returned Unsupported. The local
test reused the cached matching worker. CI builds the release stage afresh.

### Owner approval for bounded factory operations

The broker-only paging and generated search profiles require an explicit
owner decision for one source, language, signer, installation and operation
notice. Each decision permits two ordered page attempts within five minutes.
A replacement or revocation cancels outstanding work. Restart forgets the
grant. Retries require new approval after a failed attempt. No token is
written to disk or accepted as Library association consent. Registration
requires an approved server profile. The fixed School metadata test does
not authorize general production search, media retrieval or Library writes.

Run tests/stock_browse/verify_generated_approval.cjs with a signed-in,
disposable owner page on the GeneratedSearch build. Local non-root Linux
x64 Chromium checks used the signed APK with generated English (1440 px)
and French (390 px) pages. Each returned 20 results then one final result
after Next page. Revoking cleared results. A fresh server rejected the prior
approval against the same test database. The regular Library page size does
not request a second authorized batch automatically.

### Owner-entered native title search

Offer the exact signed stock MangaDex 1.6.9 English source as an inactive
search candidate in Browse. The owner selects that extension, types a title,
approves sending that title to api.mangadex.org, then searches. Each grant
binds that exact title, installation, signer, language and revision for
five minutes and at most two ordered pages. The only operation is the APK's
safe-rated ongoing metadata search in ascending latest chapter upload order.
Each page requires a separate action. No cross-source automatic opt-in,
fallback, review token, file access, cover fetch or Library mutation.
Keep all other factory operations disabled. Live development qualification
remains restricted to the fixed School paging audit. Exercise other titles
against generated inputs, never by widening that audit.

The release Browse client also checks the entire signed search response before
advancing a page. An overlapping, oversized or incomplete non-final response
is rejected without displaying a partial list. Empty results and short final
pages remain valid. Test with generated responses first. In the approved
School paging test the injected overlap never reaches the server, so retry
uses the still-unspent second-page authorization. A server failure after a
request has consumed its grant requires new owner approval.

### Linked reading boundary

The Library detail selector resolves the installed package, signer, source ID,
revision and language against the registered DirectReading capability. Only
the existing isolated Pepper&Carrot profile qualifies. A match selection is
owner-bound for ten minutes. The host resolves the episode from the current
snapshot, checks the current canonical target and compares the ordered image
digest before replacing the reader session. No local position is copied.
The English generated fixture changes one JPEG and withdraws a match. The
French WebUI fixture exercises page-two resume on desktop and mobile.

Static inspection of the local MangaDex 1.6.9 APK matching Stock169
(`2861e4d1407dd697ba016af584b0a0b846a524e7d8f20948e2237bd87af55d04`)
found getMangaUpdate, getPageList, /feed, /chapter/, /at-home/server/,
/data/, /data-saver/ and externalUrl references. These strings are not
runtime evidence. FactorySearch permits only search and BrokerSearch binds
a title and search filters. Qualify chapter-list requests separately using
generated responses and a dedicated grant. Verify series and chapter identity,
language, rating, pagination and external-release rejection before considering
a separate manifest and image-host policy. Never reuse the search grant for
pages or trust a returned baseUrl as authorization.

### Factory reader qualification

Exercise chapter and page operations only in the offline qualification stage.
A signed source must return chapters for the selected work and language,
then an ordered manifest for a selected open chapter. Treat returned URLs
as untrusted evidence. Never forward one to a client or fetch it as part of
this test. Keep the release search entry point and its grants unchanged.

The shared worker invokes the source's asynchronous getMangaUpdate and
getPageList. It checks work identity, at most 100 chapters, open access,
and 1–128 contiguous pages with distinct bounded locators. Source-specific
validation still applies before any locator can become a broker request.

For signed MangaDex 1.6.9, the development probe uses the APK's Popular
result in English or French, eleven generated chapters and two ordered page
paths. Each language pins all three framed responses (5,975 bytes total).
The stock chapter feed requests all four content ratings despite safe-only
preferences. This offline observation grants no network permission. Live
reading requires a qualified safe-rated feed with bounded pagination,
independent manifest and image authorization, validated origins and layout
binding to the selected release. Search consent does not cover these steps.
No page bytes are requested or returned by the probe.

### Host policy for offline chapter qualification

Never forward the worker's multi-rating URL. Build safe-only feed requests
from the selected work and verified source language. Require a safe title
and one exact parent per chapter. A chapter without a separate rating
inherits only that verified parent's rating. Reject conflicting ratings,
external chapters, unstable totals, repeated releases and partial results.
Bind an ordered page layout to that release and an independently approved
origin. The qualification origin is reserved under .invalid. No production
image host or reader grant is registered.

The host qualification accepts up to five contiguous pages of ten releases,
8 KiB per response. Oversized feeds fail as a whole. The Windows host projects ten rows and one row
into the pinned worker collection. Linux checks the same projected bytes
using the independently generated transcript. The APK requests a 500-row
envelope. This does not increase the 50-release host ceiling. Each worker
frame remains bounded to 8 KiB, with 16,352 bytes overall.
The host compares the complete reported page sequence before decoding
generated JPEGs with the normal page validator. No client route is enabled.

### Bounded worker bridge

Validate every safe feed page before returning one complete collection to
the isolated source. Preserve row order and reject overflow rather than
truncating. Pin the generated projection for each language. Require separate
release-scoped manifest and image authorization, including after each reply.
The offline probe selects chapter one from the second host page.

### Owner-scoped reader sessions

A reviewed release binds owner, package, signer, digest, source, language,
work, chapter, revision and page count. Feed, manifest and image access
are independent and expire together. Check the grant before and after
transport and on each cached read. Reject stale sessions after revocation
or restart. Only generated transport is registered in qualification. No
live factory reader admission exists until a packaged reader command,
owner review and approved image origins have been qualified.

### Pending product acceptance

* Stock search permission does not cover artwork or Find metadata. Qualify
  installed Browse through reviewed remote-only creation with a locally
  cached default cover and the normal provider picker. Group package and
  language, preserve manual artwork and progress, and use shared provider
  contracts for refresh and multiple links.
* Web reader transfer does not provide Android chapter selection. Offer
  Download to server alongside device download using stable source, work
  and release identity, reviewed Import, deduplication, cancel and retry.

### Packaged reader command

Keep search and reading separate. The host verifies the installed signed
revision and current release permissions, then supplies a bounded packet
containing the selected source, work, release revision, ordered chapter
identities and three validated replies. The worker checks the packet digest,
selected identity and APK ordering before returning relative page paths.
The digest detects corruption and does not confer authority. No development
probe, network grant or automatic owner approval belongs in the package.

POST /api/extensions/direct/approval requires owner authentication, CSRF,
an unexpired offer and an exact release echo. Explicit feed, manifest and
image approval consumes the offer once. Revocation invalidates the cached
session. Only the offline qualification supplies an offer. Live admission
requires a qualified provider profile, authorized image origin and review
UI. No caller can provide a transport, APK path or command via this route.

### Chapter review in Browse and Library

Offer access on the shared chapter list only when a server profile matches
the installed signed revision, source, language, work and chapter. Loading
the list uses local evidence only. Explain the profile and destinations,
ask independently for feed, manifest and image access, then open the shared
reader. Back preserves the session. Revoke denies cached reads. A session
cannot authorize transfer or edit Library state. The generated qualification
profile must never be included in a release or treated as live permission.

### Reviewing the executable inventory

The installed worker checks the signed APK revision and DEX digest before
conversion. The converter compares the class count and a separate SHA-256
inventory digest against trusted build inputs. For independent review, list
the DEX class descriptors, remove the leading L and trailing semicolon,
keep slash-separated names, reject duplicates, sort in ASCII order and hash
the ASCII names joined by LF without a trailing LF. Review the actual list
and dependency changes before updating any pin. Never enroll an APK by
copying a digest supplied by a repository or by the extension.

The small catalogue profile retains the 32-class, 64 KiB DEX and 128 KiB
output ceilings. Only the previously reviewed 89-class and 186-class
inventories use the 192 KiB and 384 KiB output budgets respectively.
The converter rejects missing or extra output classes before loading code.
Matching the inventory does not authorize discovery, any Browse operation,
HTTP access or reading. The larger factory still uses its existing scoped
commands. Fixture inventories stay outside the release.

### Catalogue review authority

The release build takes its catalogue reviews only from
`packaging/apk-verifier/catalogues.json`. It compiles application identities
and exact inventory pins into the isolated loader and embeds the matching
policy in the server. Release checks compare both with the reviewed inputs.
The initial empty list grants nothing. Existing independently qualified
stock commands keep their narrower approvals.

Each review identifies the package, signer, exact APK SHA-256 and size,
version code and name, library, DEX SHA-256, audited entry point, slash-form
class inventory, operations and filter permission. An omitted operation is
denied. A null route is offline only. A route names a fixed HTTPS host and
path and declares whether to include the language and omit default values.
The host validates the exact request and limits each page to one bounded GET.
The small profile accepts only a reviewed single DEX with up to 32 classes.
Review the code, distribution rights, actual traffic plan and platform
qualification before accepting a record. A package signature, repository
entry or owner click alone cannot supply any of those permissions.

Tools > Extensions shows the reviewed limits before offline discovery.
Consent binds the full policy and installation to the owner. Browse requires
a separate decision. No automatic network access accompanies installation.
Independent distribution of new profiles would require a trusted reviewer
key, authenticated updates, rollback prevention and revocation. No such key
is provisioned by this release.
