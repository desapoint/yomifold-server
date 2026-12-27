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

The PR-only fixture job additionally compiles the original abi/SyntheticSource.java with D8 and signs source.apk using the same disposable signer. The existing v1 storage control remains separate. SourceWorkerSmoke checks the signature, package identity and revision before passing a 32-byte host-fetched title and the original APK through the child's stdin. The isolated loader accepts only the separately pinned DEX, with a distinct API loader. It calls Popular, Latest and positive and negative Search through the JVM Source interface. It returns a bounded identity and title that must match the fresh synthetic HTTPS result.

The Java declarations are an original subset of JVM descriptors based on [Mihon Source](https://github.com/mihonapp/mihon/blob/2c2122124d5d33981833919a424ca022a1afdfce/source-api/src/main/kotlin/eu/kanade/tachiyomi/source/Source.kt) and its model types. Popular completes immediately. Latest and Search return Kotlin's suspension marker before the confined thread requests protocol 1, slot 0 on stdout and reads the 32-byte HTTPS reply from stdin. The host creates the operation-specific TLS request after receiving that marker. Popular uses the same slot before reading the result title. FixtureFeed then delivers one callback on that same thread. The signed source computes the result and the continuation checks Kotlin failures. No additional threads or outbound sockets are needed. Tests reject truncated, oversized and malformed replies. Filters are empty and only title/URL reads are exercised. There is no Android environment, general coroutine scheduler, RxJava, HttpSource, OkHttp or general source networking. This is not stock-extension compatibility.

The test uses Kotlin standard library 2.2.21 (JetBrains, Apache-2.0) for real coroutine interface types. See source_api.py for the Maven Central binary, matching source and POM SHA-256 values. The test loads only three coroutine types and distributes none. Before release, include corresponding materials, preserve required notices, review the selected classes and verify the compatibility surface separately from the converter. Source ABI test files and the Kotlin JAR never enter the published verifier stage.

## Signed factory review

The synthetic class implements the [SourceFactory descriptor](https://github.com/mihonapp/mihon/blob/2c2122124d5d33981833919a424ca022a1afdfce/source-api/src/main/kotlin/eu/kanade/tachiyomi/source/SourceFactory.kt) and returns two distinct signed 64-bit IDs. The developer harness sends one bounded request per isolated process: big-endian source ID, mode byte, big-endian page number, one-byte UTF-8 query length (at most 64), query bytes, a 32-byte title fetched from the fixture TLS listener, then the exact signed APK. This deliberately restricted protocol only accepts the pinned test DEX. No host URL, credentials or library path is passed.

The test host adapts the child replies to ExtensionDiscovery, validates identity and the exact fixture response, and explicitly selects the two results for ExtensionWorkLinks. It seeds the verified package row in a temporary migrated database, verifies idempotency and conflicts, then rolls back. The outage is injected at the transport boundary. The fixture reuses a prefetched response for each source and is not a general HTTP implementation. This test does not exercise a user-facing review screen.
