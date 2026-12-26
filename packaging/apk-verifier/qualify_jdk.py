"""Verify pinned Temurin qualification inputs. No server or startup downloads."""
from pathlib import Path
import subprocess
import zipfile

import hashlib
import tarfile
import sys


def git_id(kind, data):
    # Git object identity only. SHA-256 pins the complete transport archive.
    header = kind + b" " + str(len(data)).encode() + b"\0"
    return hashlib.sha1(header + data, usedforsecurity=False).digest()


def tree_id(entries):
    records = []
    for name, entry in entries.items():
        if isinstance(entry, dict):
            records.append((name + b"/", b"40000 " + name + b"\0" + tree_id(entry)))
        else:
            mode, oid = entry
            records.append((name, mode + b" " + name + b"\0" + oid))
    return git_id(b"tree", b"".join(data for _, data in sorted(records)))


def source_tree(archive):
    root = {}
    with tarfile.open(archive, "r|gz") as tar:
        for member in tar:
            if member.isdir():
                continue
            prefix, *path = member.name.encode().split(b"/")
            if prefix != b"jdk-21.0.13.1+2-src" or not path or any(p in (b"", b"..", b".") for p in path):
                raise ValueError(member.name)
            folder = root
            for name in path[:-1]:
                folder = folder.setdefault(name, {})
            if member.issym():
                mode, data = b"120000", member.linkname.encode()
            elif member.isfile():
                mode = b"100755" if member.mode & 0o100 else b"100644"
                data = tar.extractfile(member).read()
            else:
                raise ValueError(member.name)
            if path[-1] in folder:
                raise ValueError(member.name)
            folder[path[-1]] = mode, git_id(b"blob", data)
    return tree_id(root).hex()

BUILD = "8799347eca78943c35c07c3b1842df37f0467f11"
TREE = "2311adcb7ca11e20288448e1435c11102029fcf7"
BASE = "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13.1%2B2/"
INPUTS = {
    "sources": ("OpenJDK21U-jdk-sources_21.0.13.1_2.tar.gz",
                "427e3eaec042f61c93258b5a42c86f3ddbad45a2ba95132dd4a3e3c07414bc8c"),
    "linux-arm64": ("OpenJDK21U-jdk_aarch64_linux_hotspot_21.0.13.1_2.tar.gz",
                    "8c72816a6b308842d5ed1f13e5826b69c567da4784f7238d7e800efa71fe54b1"),
    "linux-x64": ("OpenJDK21U-jdk_x64_linux_hotspot_21.0.13.1_2.tar.gz",
                  "bb8a93f9ae6e7a693b2b721e85dbeff26ae1a77447985a8d7afcdd9c7cf6222e"),
    "win-x64": ("OpenJDK21U-jdk_x64_windows_hotspot_21.0.13.1_2.zip",
                "bbebea1469996b276683c9299c227b294f85c847039c82633218186a4ad4fbf2"),
}


def verify(target, archive):
    with archive.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != INPUTS[target][1]:
            raise ValueError("JDK archive digest mismatch")
    if target == "sources":
        if source_tree(archive) != TREE:
            raise ValueError("Source archive does not match the pinned JDK build tree")
        print("Source tree verified", TREE, "at adoptium/jdk21u", BUILD)
        return
    root = Path("qualification-jdk")
    root.mkdir()
    if target == "win-x64":
        with zipfile.ZipFile(archive) as package:
            package.extractall(root)
    else:
        with tarfile.open(archive) as package:
            package.extractall(root, filter="data")
    release = (root / "jdk-21.0.13.1+2" / "release").read_text(encoding="utf8").splitlines()
    arch = "aarch64" if target == "linux-arm64" else "x86_64"
    system = "Windows" if target == "win-x64" else "Linux"
    for field in ('IMPLEMENTOR="Eclipse Adoptium"', 'JAVA_RUNTIME_VERSION="21.0.13.1+2-LTS"',
                  f'SOURCE=".:git:{BUILD[:12]}"', f'OS_ARCH="{arch}"', f'OS_NAME="{system}"'):
        if field not in release:
            raise ValueError("Unexpected JDK provenance, expected " + field)
    print("Verified", target, INPUTS[target][1], BUILD)


if __name__ == "__main__":
    target = sys.argv[1]
    name, _ = INPUTS[target]
    path = Path(name)
    if not path.exists():
        subprocess.run(["curl", "--proto", "=https", "--proto-redir", "=https", "--fail", "--location",
                        "--retry", "2", "--silent", "--show-error", BASE + name, "-o", name], check=True)
    verify(target, path)
