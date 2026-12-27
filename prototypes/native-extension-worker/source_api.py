"""Prepare pinned developer-only Kotlin input and the original API fixture."""
import hashlib
import os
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


HTTP = {
    "com/squareup/okhttp3/okhttp/4.12.0/okhttp-4.12.0": (
        "b1050081b14bb7a3a7e55a4d3ef01b5dcfabc453b4573a4fc019767191d5f4e0",
        "d91a769a4140e542cddbac4e67fcf279299614e8bfd53bd23b85e60c2861341c",
        "7c737040a9419522e7c50cc027416a70fe7c7629e52b219935ade6b4119c7d38",
    ),
    "com/squareup/okio/okio-jvm/3.6.0/okio-jvm-3.6.0": (
        "67543f0736fc422ae927ed0e504b98bc5e269fda0d3500579337cb713da28412",
        "870a42a7b468af8fd24d67b7b62e5861aab398c56f15a80b10642e7001564e2f",
        "61b4d7c515a0894ffad925fd7052620c1425a86433fd35113b5fab0de890a57f",
    ),
}


def http_inputs(cache):
    jars = []
    for coordinate, digests in HTTP.items():
        for suffix, digest in zip((".jar", "-sources.jar", ".pom"), digests):
            file = cache / (coordinate.split("/")[-1] + suffix)
            if not file.exists():
                url = "https://repo.maven.apache.org/maven2/" + coordinate + suffix
                subprocess.run(["curl", "-fsS", "--retry", "3", url, "-o", file], check=True)
            if hashlib.sha256(file.read_bytes()).hexdigest() != digest:
                raise ValueError("HTTP input mismatch")
            if suffix == ".jar":
                jars.append(file)
    return jars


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
    subprocess.run([javac, "--release", "8", "-proc:none", "-g:none", "-cp", os.pathsep.join(map(str, [jar, *http_inputs(cache)])), "-d", dest, *files], check=True)
    return jar


if __name__ == "__main__":
    compile_api("javac", Path(sys.argv[1]), Path(sys.argv[1]).parent, True)
