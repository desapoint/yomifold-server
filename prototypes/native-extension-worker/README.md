# Native source worker feasibility fixture

This Linux-only original Yomifold research prototype is not a production installer or a proven security sandbox. It runs one named synthetic APK signed by a disposable trusted fixture signer; no real source, credentials, paid content or third-party repository. No separate Suwayomi service or database. The fixture explicitly overrides transport using an original test interceptor, not stock NetworkHelper/DI.

Audited upstream main c10e0a66367bf4053de972d4f55dfeaa27f5ac41 (MPL-2.0); pinned published Suwayomi v2.4.2373 fat JAR SHA256 dd05d523cc785b7acf90c9feac0bc84c53d5fb3af5ab2a33653646e2076e5217 used only as developer test classpath. Actual API and dex2jar; JVM verification enabled, computed stack frames. Do not redistribute the fat JAR; production needs reduced modules and license/dependency notices reviewed.

Requires OpenJDK21, official Gradle 9.9.2 archive, Android Build Tools 36.0.0 and platform36, Python3, bwrap and libseccomp. Extract official artifacts in a disposable directory. Do not share disposable APK keys.

```sh
PROBE=/path/to/yomifold-server/prototypes/native-extension-worker
mkdir -p compiled
java -cp 'gradle-9.9.2/lib/*' org.jetbrains.kotlin.cli.jvm.K2JVMCompiler -no-stdlib -no-reflect -classpath upstream.jar -d compiled/worker.jar "$PROBE/Worker.kt"
java -cp 'gradle-9.9.2/lib/*' org.jetbrains.kotlin.cli.jvm.K2JVMCompiler -no-stdlib -no-reflect -classpath 'upstream.jar:compiled/worker.jar' -d compiled/source.jar "$PROBE/SyntheticSource.kt"
python "$PROBE/build-fixture.py" --source-jar compiled/source.jar --android-jar android/android-36/android.jar --tools android/android-16 --out synthetic-apks
python "$PROBE/qualify.py" --upstream upstream.jar --worker compiled/worker.jar --apks synthetic-apks --tools android/android-16 --out qualification
```

Private read-only inputs, private mount/user/PID/IPC/UTS namespaces, clear env, tmpfs, direct-network syscall block, CPU/address/FD/FSIZE and JVM limits, bounded transport. New network namespace setup unavailable in this cloud; seccomp is the tested direct-network control, not a proof of adversarial containment. No host library or real secret accessed. Production requires reviewed stronger process tree and resource isolation, broker, Windows and Docker tests, stock API/DI compatibility. No actual Yomifold API/UI, Android app, or release yet.

### Actual Yomifold server qualification entry point

The Debug server build can map a fixed synthetic qualification action only when ASP.NET Core is in Development mode and the local operator explicitly sets `YOMIFOLD_SYNTHETIC_NATIVE_PROBE_ENABLED=1` plus an absolute `YOMIFOLD_SYNTHETIC_NATIVE_PROBE_ROOT` to the disposable fixture layout (including the source repo as `yomifold/`). It is absent from Release builds. The HTTP action is loopback-only, authenticated and CSRF checked, with no user-provided packages, URLs or commands, one concurrent qualification and bounded child output/time. Normal server/library routes never invoke it. Successful output is a synthetic qualification JSON, not a registered source or production feature. The trusted developer fixture files are not included in normal packages.

Build the Debug server with the locked dependencies, then call the actual host using fresh temporary data:
```sh
dotnet build src/MangaOrganizer.Server/MangaOrganizer.Server.csproj --no-self-contained -p:RestoreLockedMode=true
python prototypes/native-extension-worker/host-smoke.py --dotnet /path/to/dotnet --server src/MangaOrganizer.Server/bin/Debug/net10.0/MangaOrganizer.Server.dll --fixture-root /path/to/disposable/fixture --out /path/to/new/evidence
```
This checks default/production absence, authentication/CSRF, missing fixture fail-closed, successful synthetic execution, unchanged local root response and healthy API. No end-user UI or package runtime yet.

## Single-class DEX isolation check

The Synthetic DEX qualification workflow runs the repository smoke test's signed storage fixture on Linux x64, Linux ARM64 and Windows x64. On Linux use its two invocations of probe_dex.py with a fresh disposable copy of the candidate apk-verifier directory, the CI public fixtures, the standalone converter.jar and the pinned JDK compiler. The first invocation checks signature, manifest, signer and APK revision and builds the test harness. The second rechecks those inputs and runs the experiment with the copy mounted read-only in a non-root, offline container. Never compile into the packaged stage.

The child opens trusted dependencies before locking down, resolves ASM Type while the JVM can still link its verifier, and reads the APK through stdin only after seccomp and resource checks. It accepts only the exact test revision and independently pinned synthetic classes.dex, converts into memory, and constructs the single expected class in a separate loader with JVM verification enabled. A changed input must fail before conversion. The original class only has a marker and a constructor. It does not implement a Mihon source.

This is a developer test. The single-class workflow does not download or use the upstream server JAR. The older Kotlin experiment above remains developer-only. No production DEX path, Android API compatibility, general bytecode safety, source HTTP broker or third-party activation is established. Larger inputs would require separate conversion budgets and a qualified worker. The existing Kotlin prototype remains independent.

On Windows the Python script only prepares the test copy. The hosted publication evidence harness verifies the signed APK through WindowsVerifier and runs the fixed DEX probe twice with the same launcher, once with a changed revision and once with the verified bytes. Each call uses a separate capability-free AppContainer and Job Object. No Windows probe is run outside the hosted sandbox. The unrelated access-control test still runs a benign control for comparison.

## Standalone converter

Run `python build_converter.py /path/to/pinned/javac cache built` with the corresponding Temurin input from packaging/apk-verifier. The output contains converter.jar and converter-sources.zip. Extract the latter and repeat the command with the extracted script and the extracted directory as cache to reproduce both artifacts offline.

The converter uses Maven Central source JARs verified against converter.sha256 before extraction. The exact selected modules and versions are listed in build_converter.py. The bytecode probe rejects any converter outside the reviewed digest. To update, review source changes, licenses, notices, advisories and module dependencies, compare rebuilds and requalify all supported architectures before changing that digest. Never supply an APK other than the controlled signed fixture. Do not publish the prototype with the server.

## Source method experiment

The PR-only job signs the original D8-built SyntheticSource with a disposable key. The host checks package, signer and revision. DexProbe accepts only the reviewed DEX and signed APK digest. The source extends a narrow original adapter for [Mihon HttpSource](https://github.com/mihonapp/mihon/blob/2c2122124d5d33981833919a424ca022a1afdfce/source-api/src/main/kotlin/eu/kanade/tachiyomi/source/online/HttpSource.kt). It overrides the three protected request/parse pairs for Popular, Latest and Search. Its code uses real OkHttp request builders and reads the response body with Okio. It has no dependency on the fixture broker API.

The adapter accepts only the exact headerless GET to the fixture origin, operation, page and optional search term. Negative controls cover origin, query, headers and method. Only protocol 1 and slot 0 cross stdout. The host independently builds the authorized HTTPS request and supplies a 32-byte test body. Popular completes immediately. Latest and Search resume once on the same confined thread. The worker receives no HTTP client, cookies, proxy configuration or credentials. No Android environment, RxJava overrides, injected NetworkHelper, custom headers, arbitrary URLs or nonempty filters are supported. This test establishes no compatibility with an installed third-party package.

Development dependencies are Kotlin stdlib 2.2.21 (JetBrains), OkHttp 4.12.0 and Okio JVM 3.6.0 (Square), all Apache-2.0. source_api.py pins binary, source archive and POM SHA-256 values. The trusted bootstrap reads pinned class bytes and initializes the bundled JDK timezone table before lockdown. Extension code is loaded only after isolation. None of these artifacts ship in the verifier. Any runtime distribution must include applicable licenses, notices, matching materials and a servicing review.

## Signed factory review

The synthetic class implements the [SourceFactory descriptor](https://github.com/mihonapp/mihon/blob/2c2122124d5d33981833919a424ca022a1afdfce/source-api/src/main/kotlin/eu/kanade/tachiyomi/source/SourceFactory.kt) and returns two distinct signed 64-bit IDs. The developer harness sends one bounded request per isolated process: big-endian source ID, mode byte, big-endian page number, one-byte UTF-8 query length (at most 64), query bytes, a big-endian four-byte APK length and the exact signed APK. A separate slot exchange delivers the 32-byte title from the fixture TLS listener. This deliberately restricted protocol only accepts the pinned test DEX. No host URL, credentials or library path is passed.

The test host adapts the child replies to ExtensionDiscovery, validates identity and the exact fixture response, and explicitly selects the two results for ExtensionWorkLinks. It seeds the verified package and two series in a disposable migrated database. The guarded store rechecks the signed APK digest, presents matches and verifies idempotency, conflicts and changed-artifact rejection. The outage is injected at the transport boundary. Each operation uses a live controlled HTTPS response. This test does not exercise a user-facing review screen.

## Independent reference compilation

The APK build compiles only SyntheticSource.java against [TachiyomiX 1.6.0](https://github.com/mihonapp/tachiyomix/tree/4e1ff5957ae025dc8c9e900cb5d23f9ace5bbadb) and its compile-time dependencies. The upstream AAR, POM and embedded classes.jar are SHA-256 pinned. RxJava 1.3.8 is needed only for inherited signatures. Both projects declare Apache-2.0. Do not ship their compile-only inputs. The worker class loader receives neither upstream stubs nor RxJava. The signed source APK contains exactly the reviewed SyntheticSource factory and ReferenceCatalogue implementation. Conversion requires that exact class set, rejects repeated names and cannot shadow a host dependency. The signed storage-only fixture still accepts one class. The worker supplies CatalogueSource.getLang(), the SManga companion factory and mutable title, URL, artist, author, description, thumbnail, status, genre and initialized descriptors. Generated thumbnail paths are checked in the worker and are never fetched.

This qualifies the request/parse override subset with a standard generated source ID and an explicit negative ID, and empty filters. Sources requiring custom clients, injected NetworkHelper, RxJava execution, Android services, additional classes or other response models remain unsupported. The loopback fixture policy cannot authorize a public source.


The known synthetic/en/1 identifier is 8557254305307731218. The legacy name/language/version mapping is for interoperability only. Trust still uses the package, signer and exact SHA-256 revision. Rebuild the signed reference with Android build tools 36.0.0 and platform 36. The reviewed classes.dex digest is 932d472ef74663b359fcc52e86a20d9e14c2605b20c9e2ff9254b2bbb02c2c8c. Any change requires renewed review, including the exact class set.

### Android preferences and client boundary

Compile the signed reference against the real Android SDK before TachiyomiX (which includes a placeholder Context), and genuine pinned OkHttp. Only the worker substitutes its own okhttp3.OkHttpClient and excludes that class and its nested classes from the dependency loader. Request, response, Call and body types remain upstream. The full client initialized a connection pool requiring java.util.logging, absent from the minimal image. The replacement has no connection pool, builder, interceptors or transport. Popular uses synchronous newCall().execute() through NetworkHelper. Latest and Search still use the fixture continuation. The host supplies one fixed 32-byte reply. A different origin, extra query, cookie, HEAD, cancellation and replay are negative cases. This is a method compatibility test, not an arbitrary HTTP proxy.

Preference state lasts only for this invocation. The test passes a fresh Context directly, checks isolation between stores and contexts, and rejects non-private access and oversize values. There is no persistent settings service or Android UI.

### Reproduce the offline stock method review

Use JDK 21 javap on PATH and Python 3. Run
`python stock_abi.py APK_DIRECTORY DEPENDENCY_DIRECTORY` from this directory.
Supply the two previously verified Keiyoushi 1.6.2 APKs named in stock-inputs.sha256.
The script checks exact file hashes before parsing. It never loads the APK as JVM code.
Supply these Maven Central JARs under their standard filenames in DEPENDENCY_DIRECTORY.

- org.jsoup:jsoup:1.22.2
- org.jetbrains.kotlinx:kotlinx-coroutines-core-jvm:1.11.0
- org.jetbrains.kotlinx:kotlinx-serialization-core-jvm:1.11.0
- org.jetbrains.kotlinx:kotlinx-serialization-json-jvm:1.11.0
- org.jetbrains.kotlinx:kotlinx-serialization-json-okio-jvm:1.11.0
- com.squareup.okhttp3:okhttp-jvm:5.4.0
- com.squareup.okio:okio-jvm:3.17.0

Also extract classes.jar as preference-1.2.1.jar from Google Maven
androidx.preference:preference:1.2.1 (AAR SHA-256
40ca8adfdb7effb61facb39bd9ca2e2f3a40d106743b0cd6dc9e21e8bedd4f85).
This is a candidate API comparison, not identification of the original AndroidX build.
The remaining versions follow the Keiyoushi catalog reviewed in docs/NATIVE-EXTENSION-WORKER.md
and the OkHttp JVM POM. The published POMs declare MIT for jsoup and Apache-2.0
for the other candidates. No dependency is shipped by this audit. Before redistribution
review transitives, corresponding sources, licenses, notices and update policy.

For these fixed inputs the audit matches public name and JVM descriptor for 139/139
Pepper&Carrot and 133/133 xkcd external method references in the five selected families.
The parent lookup covers the observed single-parent chains only. It does not check
fields, invoke kind, reflective access, reachability, class initialization, transitive
linkage or runtime behavior. Host lines include AndroidX requirements even when the
upstream signature matches. This tool cannot grant execution or replace verification.

### Worker-scoped services and deferred broker calls

The signed reference still compiles with Kotlin 2.2.21. The worker uses Kotlin
stdlib 2.3.20 and kotlinx serialization core, JSON and protobuf 1.11.0
(JetBrains, Apache-2.0). source_api.py pins each binary, matching source and POM.
No new artifacts ship. The original service registry follows the method shapes
reviewed in null2264/injekt at 4135455a2a. No registrar or upstream implementation
is bundled. A fresh worker shares one Application/Context and network helper.
JSON and ProtoBuf use library defaults. Unregistered types fail closed.

Latest and Search enqueue one call and return suspended before the owner thread
dispatches the callback. This is deferred delivery on a single thread. Host
deadlines and cancellation still control a blocked pipe. Cancellation before
dispatch, queue overflow, duplicate delivery, and unregistered services are
negative cases. No connection pool, dispatcher threads or direct sockets are added.
The signed fixture exercises the host path. It does not prove that a converted
third-party class retains usable generic reflection metadata or can run its own
coroutine dispatcher, interceptor stack or serializers.

### Confined stock discovery test (Linux development only)

Run from the checkout using the trusted dex-stage and qualification JDK created by
the signed synthetic workflow. Use a fresh stock-stage directory.

```sh
worker=prototypes/native-extension-worker
python3 "$worker/stock_probe.py" dex-stage stock-inputs --prepare stock-stage --javac "$javac"
python3 "$worker/stock_probe.py" stock-stage stock-inputs
```

The first command only prepares the test. It checks the published Keiyoushi
19bb42f-0 APK digest, Maven binaries, and the pinned converter. The second runs
unprivileged with a trusted read-only stage. Use the network-disabled Docker command
in private-verifier.yml for CI. The APK is a local test input only. Never redistribute
it or add the worker to release artifacts via this test.

The verifier checks package, version code and name, exact signer and APK digest before
the worker receives the bytes. After OS lockdown the child independently checks length,
APK, DEX and the 89 expected class paths. The 192 KiB translated stream ceiling covers
the approximately 188,000 bytes observed after translation with under 5% headroom.
StockConversion recognizes only direct trivial Object, ContinuationImpl and enum
constructor forwarding patterns, preserves Kotlin method names and adds runtime
receiver casts at internal branch joins. JVM verification remains fully enabled.
This converter path only applies to the fixed test input. Other optimizer patterns
need independent qualification.

The stock APK runs Popular, a language filter through empty-query Search, and
getMangaUpdate for details only. Assert English and French identities, a 13-item
initial result and the source's rejection of free-text search. Test inputs are
generated JSON, HTML and timestamps. No remote content is fetched by the worker.
The host only accepts six ordered slot bytes. No child-provided URL, header, body,
cookie, redirect or proxy can be forwarded. The measured stock slot ceilings are 128 bytes per timestamp, 48 KiB for episodes, 160 KiB for project HTML and 24 KiB for languages, with 208 KiB total.
The dispatcher executes on the owning thread with eight queued and 64 dispatched
tasks per operation. Negative cases include a wrong signer, modified package,
invalid frame lengths, short and oversize replies, unplanned requests, queue
overflow and conversion overflow. Synthetic fixture limits remain separate.

Additional test-only inputs are jsoup 1.22.2 (MIT), coroutines and serialization
JSON/Okio 1.11.0, OkHttp JVM/Brotli/Zstd 5.4.0 and Okio JVM 3.17.0 (Apache-2.0).
Compile the narrow client against the pinned 4.12 Call/Chain interfaces. At runtime
only the observed subset of 5.4 methods is supported. No socket client, decompression
engines or challenge-solving browser are provided. The response transcript uses
identity encoding. The host chooses the user agent and refuses access challenges.
The 19bb42f-0 rebuild has the same Pepper&Carrot version, signer and source ID
as 0a06b5f-0 but different APK and DEX bytes. The worker pairs each allowed
length with its own APK and DEX digests. Existing installations keep their
original identity. A third build must pass qualification independently.

See stock-inputs.sha256 and source_api.py for digests. These tests grant no
redistribution approval for the runtime or dependencies.

On Windows the same preparation step also writes the six generated length-prefixed replies to stock-inputs/replies.bin. The hosted --dex-probe test uses WindowsVerifier to check both signer cases and launch the pinned package inside AppContainer. It requires the exact six slot acknowledgments and a bounded V1 result containing the English Popular and filtered French detail identities and titles. This offline check grants no live HTTP access.

For a same-repository qualification PR, include [live stock] in its title at
creation. The hosted .NET metadata host fetches only the six fixed resources
through NativeExtensionTransport under a 15-second deadline. A binary pipe
feeds the validated snapshot into --stock-live, which independently checks
the framing, metadata and budgets before running signer checks and the worker.
The child stays in AppContainer or network-disabled non-root Docker. The host
prefetches this fixed plan. This is not interactive Browse, a production RPC
protocol, or general APK support. Do not expose the test program as a service.
