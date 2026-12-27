"""Prepare pinned developer-only Kotlin input and the original API fixture."""
import hashlib
from pathlib import Path
import subprocess
import sys

HERE = Path(__file__).resolve().parent
BASE = "https://repo.maven.apache.org/maven2/org/jetbrains/kotlin/kotlin-stdlib/2.2.21/"
PINS = {
    ".jar": "6558a3d233da56a20934b32159f9db5f86ed5816ef098f78a2c223dc6abb79dd",
    "-sources.jar": "664f515359444a92267a13266101431a630f99d6b8d04407a92b1a0e558d33ee",
    ".pom": "cf31f923196c63aedecd0a57c24269bd3702a4e47c0bf0bd64b5ada5de522272",
}


def kotlin(cache):
    for suffix, digest in PINS.items():
        file = cache / ("kotlin-stdlib-2.2.21" + suffix)
        if not file.exists():
            subprocess.run(["curl", "-fsS", "--retry", "3", BASE + file.name, "-o", file], check=True)
        if hashlib.sha256(file.read_bytes()).hexdigest() != digest:
            raise ValueError("Kotlin input mismatch")
    return cache / "kotlin-stdlib-2.2.21.jar"


def compile_api(javac, dest, cache, include_source=False):
    jar = kotlin(cache)
    files = sorted(f for f in (HERE / "abi").glob("*.java") if include_source or f.name != "SyntheticSource.java")
    subprocess.run([javac, "--release", "8", "-proc:none", "-g:none", "-cp", jar, "-d", dest, *files], check=True)
    return jar


if __name__ == "__main__":
    compile_api("javac", Path(sys.argv[1]), Path(sys.argv[1]).parent, True)
