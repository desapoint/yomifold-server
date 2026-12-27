"""Developer-only experiment using a freshly signed repository smoke fixture."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys

stage, fixtures, jar = (Path(p).resolve() for p in sys.argv[1:4])
here = Path(__file__).resolve().parent
with jar.open("rb") as stream:
    sha = hashlib.sha256()
    while chunk := stream.read(1024 * 1024):
        sha.update(chunk)
if sha.hexdigest() != "57cc8006149e3715f4606c1c5d6ad60f722e9908e8b79be72188b5eb0dcb7fb5":
    raise ValueError("Unreviewed converter")
meta = json.loads((fixtures / "public-fixture.json").read_text())
apk = (fixtures / "v1.apk").read_bytes()
digest = hashlib.sha256(apk).hexdigest()
if digest != meta["digests"]["v1.apk"] or not 0 < len(apk) <= 65536:
    raise ValueError("Wrong fixture revision")
java = [stage / "runtime/bin/java", "-XX:+DisableAttachMechanism", "-XX:+UseSerialGC",
        "-XX:-UsePerfData", "-XX:ActiveProcessorCount=2", "-Xmx192m", "-XX:MaxMetaspaceSize=64m",
        "-Xverify:all", "-Xshare:off", "-XX:ReservedCodeCacheSize=32m", "-XX:CompressedClassSpaceSize=32m",
        "-Xss512k", "-XX:+ExitOnOutOfMemoryError", "-XX:-CreateCoredumpOnCrash", "-cp", ".:apksig.jar"]


def run(args, body):
    return subprocess.run(java + args, cwd=stage, input=body, stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE, timeout=25, env={"LANG": "C.UTF-8", "MALLOC_ARENA_MAX": "1"})


if sys.platform == "win32":
    # Signature verification and execution must both go through WindowsVerifier.
    if len(sys.argv) != 5:
        raise SystemExit("Use the hosted AppContainer test on Windows")
else:
    verified = run(["VerifyPackage", meta["signers"]["trusted"], "org.yomifold.synthetic.fixture", "1", "1.4.1"], apk)
    if verified.returncode or verified.stdout != digest.encode():
        raise ValueError("Fixture signature or identity failed")
if len(sys.argv) == 5:
    javac = Path(sys.argv[4]).resolve()
    if (stage / "files.sha256").exists():
        raise ValueError("Use a disposable copy of the published test payload")
    from source_api import compile_api, http_inputs, WORKER
    source_apk = (fixtures / "source.apk").read_bytes()
    source_digest = hashlib.sha256(source_apk).hexdigest()
    if source_digest != meta["digests"]["source.apk"] or not 0 < len(source_apk) <= 65536:
        raise ValueError("Wrong source fixture revision")
    stdlib = compile_api(javac, stage / "api", stage.parent)
    for dep in [*http_inputs(stage.parent), *http_inputs(stage.parent, WORKER)[1:]]:
        shutil.copyfile(dep, stage / dep.name)
    shutil.copyfile(stdlib, stage / "kotlin.jar")
    shutil.copyfile(jar, stage / "converter.jar")
    pin = stage / "FixturePin.java"
    with pin.open("x") as f:
        f.write('interface FixturePin { String APK = "' + digest + '"; String SOURCE = "' + source_digest + '"; }')
    subprocess.run([javac, "--release", "21", "-proc:none", "-cp", jar, "-d", stage,
                    pin, here / "DexProbe.java", here / "ConvertFixture.java"], check=True)
    sys.exit(0)
if len(sys.argv) != 4:
    raise ValueError("Expected disposable payload, synthetic fixtures and reviewed converter")
for body in (apk[:-1], apk):
    result = run(["DexProbe", str(jar)], body)
    if body == apk:
        if result.returncode or result.stdout != b"synthetic-instance":
            raise RuntimeError(result.stderr[:2048])
    elif result.returncode != 1 or result.stdout or b"Unexpected fixture" not in result.stderr:
        raise RuntimeError("Revision rejection failed", result.stderr[:1024])
print("Verified signed synthetic DEX instantiation under Linux isolation and rejected changed input.")
