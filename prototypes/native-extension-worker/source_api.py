"""Prepare pinned developer-only Kotlin input and the original API fixture."""
import hashlib
import os
from pathlib import Path
import subprocess
import sys
import zipfile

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


WORKER = {
    "org/jetbrains/kotlin/kotlin-stdlib/2.3.20/kotlin-stdlib-2.3.20": (
        "0ae12504a5040ebaf37703908483420d1a5624dd1d93f357665f8c77c848a01e",
        "5c9707bb04725260c2c03d88a218dd4ea87749aefcc4663e71afa9559430f661",
        "c83c02d9a7e2e954730491c33c2f1dc03c27662e27b566ec2b44d2d018639b98",
    ),
    "org/jetbrains/kotlinx/kotlinx-serialization-core-jvm/1.11.0/kotlinx-serialization-core-jvm-1.11.0": (
        "f4a801c647d4351327cd9e1ac4113e2be9ea37a64ab0abae269c25a52e28f35d",
        "9c9b7d4aabc03e671b5297ca5d50931f7c961f3d7e36a67ce945921b08a7be40",
        "83039385976fdc494241f4572558a136e7b21116d7279b26daf335478bfacb57",
    ),
    "org/jetbrains/kotlinx/kotlinx-serialization-json-jvm/1.11.0/kotlinx-serialization-json-jvm-1.11.0": (
        "563a25b4eb5c9128ae9c2479f3d1a5c44dcd176112b91cf03682e906eba5c935",
        "8a0eae6ac1a42a0fbe1b850ea4e21ad71d2a8aa896ee2257b1492b471bd5c5fe",
        "dc6ffce390f328d9bca740a63b91092afd09f4473a1f2a80d77d64b3c5b505d3",
    ),
    "org/jetbrains/kotlinx/kotlinx-serialization-protobuf-jvm/1.11.0/kotlinx-serialization-protobuf-jvm-1.11.0": (
        "3a48b3959b6ddf54d9674bd4b4e3302694a24d24141b38ca98b6ac4fc657675f",
        "5e0da8595762ef9f077587434c939af582d7f9daa62518d9ca68f03f482a00da",
        "e2f74b9b7067ef7f91e5c5afb7657ea9a951692f7dbd0b10c8de14175ec3b66a",
    ),
}


def http_inputs(cache, pins=HTTP):
    jars = []
    for coordinate, digests in pins.items():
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


def compile_api(javac, dest, cache):
    jar, *serialization = http_inputs(cache, WORKER)
    files = sorted(f for f in (HERE / "abi").glob("*.java") if f.name not in {"SyntheticSource.java", "WorkerDispatcher.java", "StockCheck.java", "CatalogueCall.java", "CatalogueProfile.java"})
    subprocess.run([javac, "--release", "8", "-proc:none", "-g:none", "-cp",
                    os.pathsep.join(map(str, [jar, *serialization, *http_inputs(cache)])), "-d", dest, *files], check=True)
    return jar


def compile_reference(dest, android):
    # Build against upstream declarations only. Neither JAR enters the runtime.
    cache = dest.parent
    contract = "https://jitpack.io/com/github/mihonapp/tachiyomix/1.6.0/tachiyomix-1.6.0"
    rx = "https://repo.maven.apache.org/maven2/io/reactivex/rxjava/1.3.8/rxjava-1.3.8"
    for url, pin in (
        (contract + ".aar", "4cc1ec3ecadf7d741322795fff36e639cc6da24aa01dbc391445b2c49c8a899a"),
        (contract + ".pom", "3f9f5d09c4a0cf303539be07ef394b68319b53341eb9bc282b29e3f8d6978802"),
        (rx + ".jar", "387df880f226b01cea4b1026d96d34e1da27d5801562742cfce0413c21ef7690"),
        (rx + ".pom", "96fdaec881d636743b667d1974ad3fddd384137b3c7038f28f9720c16216002e"),
        (rx + "-sources.jar", "00036f911a23becd239d1d2870886f3d18ea22f08ce5d33eb05c4ae5009a62f1"),
    ):
        path = cache / url.split("/")[-1]
        if not path.exists():
            subprocess.run(["curl", "-fsS", "--retry", "3", url, "-o", path], check=True)
        if hashlib.sha256(path.read_bytes()).hexdigest() != pin:
            raise ValueError("Unreviewed reference compiler input")
    with zipfile.ZipFile(cache / "tachiyomix-1.6.0.aar") as archive:
        classes = archive.read("classes.jar")
    if hashlib.sha256(classes).hexdigest() != "46e4e596af9a277096e5c317752c84cc2271e325fe4355ccda60e428a800df1f":
        raise ValueError("Unexpected upstream class archive")
    api = cache / "tachiyomix-classes.jar"
    api.write_bytes(classes)
    cp = [android, api, cache / "rxjava-1.3.8.jar", kotlin(cache), *http_inputs(cache)]
    subprocess.run(["javac", "--release", "8", "-proc:none", "-g:none", "-cp", os.pathsep.join(map(str, cp)),
                    "-d", dest, HERE / "abi" / "SyntheticSource.java"], check=True)


if __name__ == "__main__":
    compile_reference(Path(sys.argv[1]), Path(sys.argv[2]))
