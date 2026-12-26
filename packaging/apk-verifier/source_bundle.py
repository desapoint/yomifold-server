"""Assemble corresponding sources for the private verifier without executable payloads."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import zipfile

from qualify_jdk import BASE, BUILD, INPUTS, TREE, verify

RECIPE = "8d9fd6fa96e5066571a13823b07c2934e5958d8b"
RECIPE_SHA = "0c9489a96b3c58c463327af7b33c147f2855da79a032ccad7aca2b9f377e5eea"
METADATA = {
    "linux-arm64": "bed6fd5fd695b312291e99bcd7e92f54ca35733d75ecef3c2d80319a748db0b6",
    "linux-x64": "dc13f9d1d86ee998767cb5f803b2872c976f805c0a83acd4554302d48d3b3ec7",
    "win-x64": "eb05ddc92d3be26198938436b58ac49e60a39bfd02a5f1bdf70c45d2b7b9f6a8",
}
HERE = Path(__file__).resolve().parent


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def fetch(path, url, digest):
    if not path.exists():
        subprocess.run(["curl", "--proto", "=https", "--proto-redir", "=https", "--fail",
                        "--location", "--retry", "2", "--silent", "--show-error", url, "-o", path], check=True)
    with path.open("rb") as stream:
        require(hashlib.file_digest(stream, "sha256").hexdigest() == digest, path.name)


def assemble(destination):
    destination.mkdir(exist_ok=False)
    source = Path(INPUTS["sources"][0])
    verify("sources", source)
    recipe = Path(f"temurin-build-{RECIPE}.tar.gz")
    fetch(recipe, f"https://codeload.github.com/adoptium/temurin-build/tar.gz/{RECIPE}", RECIPE_SHA)
    with tarfile.open(recipe) as archive:
        for entry in ("LICENSE", "NOTICE", "README.md", "build-farm/make-adopt-build-farm.sh"):
            require(archive.getmember(f"temurin-build-{RECIPE}/{entry}").isfile(), entry)
    entries = [source, recipe]
    for target, checksum in METADATA.items():
        binary, digest = INPUTS[target]
        metadata = Path(binary + ".json")
        fetch(metadata, BASE + metadata.name, checksum)
        data = json.loads(metadata.read_bytes())
        require(data["sha256"] == digest and data["openjdk_source"] ==
                "https://github.com/adoptium/jdk21u/commit/" + BUILD and data["buildRef"] ==
                "https://github.com/adoptium/temurin-build/commit/" + RECIPE and
                data["configure_arguments"] and data["make_command_args"], target)
        entries.append(metadata)
    entries.extend(HERE / name for name in ("Apache-2.0.txt", "build.py", "VerifyPackage.java",
                                            "isolate-linux.c", "qualify_jdk.py", "source_bundle.py", "SOURCES.md"))
    target = destination / "Yomifold-verifier-sources.zip"
    expected = {}
    with zipfile.ZipFile(target, "x") as bundle:
        for path in sorted(entries, key=lambda item: item.name):
            with path.open("rb") as stream:
                expected[path.name] = hashlib.file_digest(stream, "sha256").hexdigest()
                stream.seek(0)
                with bundle.open(zipfile.ZipInfo(path.name), "w") as member:
                    shutil.copyfileobj(stream, member)
        manifest = "".join(f"{digest}  {name}\n" for name, digest in expected.items())
        bundle.writestr(zipfile.ZipInfo("SHA256SUMS.txt"), manifest)
    with zipfile.ZipFile(target) as bundle:
        require(bundle.namelist() == [*expected, "SHA256SUMS.txt"], "Unexpected bundle members")
        require(bundle.read("SHA256SUMS.txt") == manifest.encode(), "Manifest mismatch")
        for name, digest in expected.items():
            with bundle.open(name) as member:
                require(hashlib.file_digest(member, "sha256").hexdigest() == digest, name)
    with target.open("rb") as stream:
        print("Verified source bundle", hashlib.file_digest(stream, "sha256").hexdigest(),
              "JDK tree", TREE, "build scripts", RECIPE)


if __name__ == "__main__":
    assemble(Path(sys.argv[1]))
