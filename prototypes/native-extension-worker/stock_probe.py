"""Linux development test. No APK discovery, live transport, or production activation."""
import argparse
import os
from pathlib import Path
import shutil
import struct
import subprocess
import threading
import time

from source_api import HERE, WORKER, HTTP
from stock_abi import checked

PACKAGE = "eu.kanade.tachiyomi.extension.all.peppercarrot"
SIGNER = "9add655a78e96c4ec7a53ef89dccb557cb5d767489fac5e785d671a5a75d4da2"
APK = "tachiyomi-all.peppercarrot-v1.6.2.apk"
ENV = {"LANG": "C.UTF-8", "MALLOC_ARENA_MAX": "1"}
JAVA = """runtime/bin/java -XX:+DisableAttachMechanism -XX:-UsePerfData -XX:+UseSerialGC
-Xmx192m -XX:MaxMetaspaceSize=64m -XX:ActiveProcessorCount=2 -Xverify:all -Xshare:off
-XX:ReservedCodeCacheSize=32m -XX:CompressedClassSpaceSize=32m -Xss512k
-XX:+ExitOnOutOfMemoryError -XX:-CreateCoredumpOnCrash --disable-@files -cp .:apksig.jar""".split()
UPDATED = b"1700000000"
REPLIES = [
    UPDATED, b'[{"translated_languages":["en","fr"]}]', b"<div class='search-results'></div>",
    b'{"en":{"local_name":"English","iso_code":"en","translators":[]},'
    b'"fr":{"local_name":"French","iso_code":"fr","translators":[]}}', UPDATED, UPDATED,
]


MAVEN = (
    ("org.jsoup", "jsoup", "1.22.2"),
    ("org.jetbrains.kotlinx", "kotlinx-coroutines-core-jvm", "1.11.0"),
    ("org.jetbrains.kotlinx", "kotlinx-serialization-json-okio-jvm", "1.11.0"),
    ("com.squareup.okhttp3", "okhttp-jvm", "5.4.0"),
    ("com.squareup.okio", "okio-jvm", "3.17.0"),
    ("com.squareup.okhttp3", "okhttp-brotli", "5.4.0"),
    ("com.squareup.okhttp3", "okhttp-zstd", "5.4.0"),
)


def fetch(deps, pins):
    deps.mkdir(exist_ok=True)
    urls = {APK: "https://github.com/keiyoushi/extensions/releases/download/0a06b5f-0/" + APK}
    for group, artifact, version in MAVEN:
        name = f"{artifact}-{version}.jar"
        urls[name] = f"https://repo.maven.apache.org/maven2/{group.replace('.', '/')}/{artifact}/{version}/{name}"
    for name, url in urls.items():
        target = deps / name
        if not target.exists():
            subprocess.run(["curl", "-fsSL", "--proto", "=https", "--proto-redir", "=https",
                            "--retry", "3", "--max-time", "60", "--max-filesize", "8388608",
                            "-o", target, url], check=True)
        checked(target, pins[name])


def prepare(stage, deps, javac, pins):
    for _, artifact, version in MAVEN:
        name = f"{artifact}-{version}.jar"
        shutil.copyfile(checked(deps / name, pins[name]), stage / name)
    checked(stage / "converter.jar", "57cc8006149e3715f4606c1c5d6ad60f722e9908e8b79be72188b5eb0dcb7fb5")
    cp = []
    for coordinate, hashes in {**HTTP, **WORKER}.items():
        name = "kotlin.jar" if "kotlin-stdlib" in coordinate else coordinate.split("/")[-1] + ".jar"
        cp.append(str(checked(stage / name, hashes[0])))
    cp.append(str(stage / "kotlinx-coroutines-core-jvm-1.11.0.jar"))
    subprocess.run([javac, "--release", "8", "-Xlint:-options", "-proc:none", "-g:none",
                    "-cp", os.pathsep.join(cp), "-d", stage / "api",
                    *sorted(f for f in (HERE / "abi").glob("*.java") if f.name != "SyntheticSource.java")], check=True)
    subprocess.run([javac, "--release", "21", "-proc:none", "-cp", stage / "converter.jar",
                    "-d", stage, HERE / "StockProbe.java", HERE / "StockConversion.java"], check=True)


def probe(stage, body, negative=None):
    # Never accept a URL, arbitrary message length or log stream from the child.
    with subprocess.Popen(JAVA + ["StockProbe"], cwd=stage,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                          close_fds=True, env=ENV) as child:
        timer = threading.Timer(20, child.kill)
        timer.start()
        try:
            child.stdin.write(struct.pack(">I", len(body)))
            if len(body) == 109903:
                child.stdin.write(body)
            child.stdin.flush()
            if negative != "APK":
                for index, reply in enumerate(REPLIES, 1):
                    if child.stdout.read(1) != bytes([index]):
                        raise ValueError("Unexpected slot", child.stderr.read(800))
                    if index == 1 and negative == "oversize":
                        child.stdin.write(struct.pack(">H", 4097))
                        break
                    if index == 1 and negative == "truncated":
                        child.stdin.write(b"\x00\x05x")
                        break
                    child.stdin.write(struct.pack(">H", len(reply)) + reply)
                    child.stdin.flush()
            child.stdin.close()
            result = child.stdout.read(4)
            error = child.stderr.read(4097)
            code = child.wait(timeout=2)
            if negative:
                expected = {"APK": b"Unreviewed APK", "oversize": b"Invalid reply size",
                            "truncated": b"Incomplete reply"}[negative]
                if code == 0 or result or expected not in error:
                    raise ValueError("Missing rejection", negative, error[:600])
            elif result != b"OK" or error or code:
                raise ValueError("Discovery failed", error[:800])
        finally:
            if child.poll() is None:
                child.kill()
            timer.cancel()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("stage", type=Path, help="Trusted prepared Linux dex-stage from the synthetic qualification")
    parser.add_argument("inputs", type=Path)
    parser.add_argument("--prepare", type=Path, metavar="OUTPUT",
                        help="Fetch hash-pinned inputs and compile only. No extension runs in this step.")
    parser.add_argument("--javac", default="javac")
    args = parser.parse_args()
    pins = {name: digest for digest, name in (line.split() for line in
            (HERE / "stock-inputs.sha256").read_text().splitlines())}
    if args.prepare:
        fetch(args.inputs, pins)
        shutil.copytree(args.stage, args.prepare)
        prepare(args.prepare, args.inputs, args.javac, pins)
        # WindowsVerifier owns AppContainer process creation and pipe bounds.
        # Supply a fixed offline transcript and require the exact slot acknowledgments.
        (args.inputs / "replies.bin").write_bytes(b"".join(struct.pack(">H", len(r)) + r for r in REPLIES))
        return
    if os.name != "posix":
        raise SystemExit("Use the hosted WindowsVerifier AppContainer test")
    import resource
    if os.geteuid() == 0:
        raise PermissionError("Run unprivileged")
    stage = args.stage
    body = checked(args.inputs / APK, pins[APK]).read_bytes()
    for signer in ("0" * 64, SIGNER):
        result = subprocess.run(JAVA + ["VerifyPackage", signer, PACKAGE, "106002", "1.6.2"],
                                cwd=stage, input=body, env=ENV, capture_output=True, timeout=20)
        if signer == SIGNER:
            if result.returncode or result.stdout.strip() != pins[APK].encode():
                raise ValueError("Signer or revision mismatch")
        elif not result.returncode:
            raise ValueError("Wrong signer accepted")
    for invalid in (body[:-1], body + b"x", bytes([body[0] ^ 1]) + body[1:]):
        probe(stage, invalid, "APK")
    for error in ("oversize", "truncated"):
        probe(stage, body, error)
    start = time.monotonic()
    probe(stage, body)
    print("Stock Popular, language filter, details and rejection checks passed.",
          round(time.monotonic() - start, 3), "seconds, child high water",
          resource.getrusage(resource.RUSAGE_CHILDREN).ru_maxrss, "KiB")


if __name__ == "__main__":
    main()
