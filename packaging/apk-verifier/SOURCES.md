# Private verifier source kit

This source archive accompanies the release for build review. It does not enable APK installation or execution. It contains no executable verifier or private keys.

1. Verify the outer digest from the release manifest before unpacking, then run `sha256sum -c SHA256SUMS.txt` in the extracted directory. Python 3.12 or later is recommended.
2. Run `python qualify_jdk.py sources` to verify the included OpenJDK source archive and Git tree. Read its LICENSE, ADDITIONAL_LICENSE_INFO, ASSEMBLY_EXCEPTION and module notices. The sources are unmodified.
3. The included Temurin build scripts retain their LICENSE and NOTICE. Read the build-farm instructions alongside the corresponding platform JSON. Each JSON records the binary digest, source and build commits, configuration, make arguments and build environment. The script revision and per-platform inputs must match the JDK release being serviced.
4. On a native target run `python qualify_jdk.py linux-x64`, substituting linux-arm64 or win-x64 when appropriate. This uses the original pinned binary archive from the working directory or downloads it from the vendor. To reproduce the underlying JDK from source, consult the included vendor build instructions and the exact platform configuration. The qualification workflow does not demonstrate a byte-identical rebuild from source.
5. Obtain `com.android.tools.build:apksig:9.0.0` from Google's Maven repository as apksig.jar. Run `python build.py qualification-jdk/jdk-21.0.13.1+2 apksig.jar stage` on the target. Linux needs a native C compiler and kernel development headers. The script checks the JAR digest, compiles the helper, builds the reduced runtime, retains notices and records file hashes. The included Apache license applies to Yomifold's helper and build code. The vendor licenses govern their respective artifacts.

Keep the kit paired with the exact corresponding binary version. Do not enable binary distribution until the complete release materials, delivery mechanism and per-platform security checks have been reviewed.
