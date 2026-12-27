"""Offline, exact-input method inventory. Never load or execute APK classes."""
import argparse
import hashlib
import os
from pathlib import Path
import re
import struct
import subprocess
from zipfile import ZipFile


def checked(path, digest):
    if path.stat().st_size > 8 * 1024 * 1024 or hashlib.sha256(path.read_bytes()).hexdigest() != digest:
        raise ValueError(f"Unreviewed input {path}")
    return path


def methods(data):
    def number(offset):
        return struct.unpack_from("<I", data, offset)[0]

    def string(index):
        pos = number(number(60) + 4 * index)
        while data[pos] >= 128:
            pos += 1
        return data[pos + 1:data.index(b"\0", pos + 1)].decode("utf8", "replace")

    def typename(index):
        return string(number(number(68) + index * 4))

    def signature(index):
        _, result, args = struct.unpack_from("<III", data, number(76) + index * 12)
        params = struct.unpack_from(f"<{number(args)}H", data, args + 4) if args else ()
        return "(" + "".join(map(typename, params)) + ")" + typename(result)

    internal = {typename(number(number(100) + 32 * i)) for i in range(number(96))}
    print(f"{len(data)} DEX bytes, {len(internal)} classes")
    for i in range(number(88)):
        owner, proto, name = struct.unpack_from("<HHI", data, number(92) + i * 8)
        target = typename(owner)
        if target not in internal and target.startswith("L"):
            yield target[1:-1].replace("/", "."), string(name), signature(proto)


def declarations(jars, owners):
    # Only inspect reviewed Maven artifacts. No APK is on the tool classpath.
    with_classes = set()
    for jar in jars:
        with ZipFile(jar) as archive:
            with_classes.update(name[:-6].replace("/", ".") for name in archive.namelist()
                                if name.endswith(".class"))
    targets = sorted((owners | {"org.jsoup.nodes.Node", "org.jsoup.nodes.Element",
                                "kotlinx.serialization.SerialFormat", "androidx.preference.Preference",
                                "androidx.preference.PreferenceGroup", "androidx.preference.TwoStatePreference",
                                "androidx.preference.DialogPreference"}) & with_classes)
    if not targets:
        return
    output = subprocess.check_output(["javap", "-public", "-s", "-classpath",
                                      os.pathsep.join(map(str, jars)), *targets],
                                     text=True, timeout=60)
    owner = None
    parents = {}
    declared = set()
    previous = ""
    for line in output.splitlines():
        match = re.search(r"\b(?:class|interface) ([\w.$]+)", line)
        if match:
            owner = match[1]
            base = re.search(r" extends ([\w.$]+)", line)
            if base and base[1] in targets:
                parents[owner] = base[1]
        if line.strip().startswith("descriptor: (") and "(" in previous:
            method = previous.split("(")[0].split()[-1]
            declared.add((owner, "<init>" if method == owner else method, line.split()[-1]))
        previous = line
    yield from declared
    for owner in targets:
        ancestor = parents.get(owner)
        while ancestor:
            for target, method, descriptor in declared:
                if target == ancestor and method != "<init>":
                    yield owner, method, descriptor
            ancestor = parents.get(ancestor)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apks", type=Path)
    parser.add_argument("dependencies", type=Path)
    args = parser.parse_args()
    manifest = Path(__file__).with_name("stock-inputs.sha256")
    packages, jars = [], []
    for line in manifest.read_text().splitlines():
        digest, name = line.split()
        if name.endswith(".apk"):
            packages.append(checked(args.apks / name, digest))
        else:
            jars.append(checked(args.dependencies / name, digest))
    missing = False
    for package in packages:
        print(package.name, package.stat().st_size, "APK bytes")
        with ZipFile(package) as archive:
            refs = set(methods(archive.read("classes.dex")))
        selected = {r for r in refs if r[0].startswith((
            "org.jsoup.", "kotlinx.", "okhttp3.", "okio.", "androidx.preference."))}
        found = set(declarations(jars, {r[0] for r in selected}))
        print(f"{len(selected & found)}/{len(selected)} declaration signatures matched")
        for item in sorted(selected - found):
            missing = True
            print("Check inheritance or missing dependency", *item)
        for item in sorted(refs):
            if item[0].startswith(("android.", "androidx.", "uy.", "eu.kanade.")):
                print("Host", *item)
    if missing:
        raise SystemExit("Unexpected declaration mismatch")


if __name__ == "__main__":
    main()
