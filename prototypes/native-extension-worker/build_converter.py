"""Compile a fixed subset of dex2jar and ASM from reviewed source archives only."""
import hashlib
from pathlib import Path
import re
import subprocess
import sys
import zipfile

HERE = Path(__file__).resolve().parent
LOCK = HERE / "converter.sha256"
MODULES = {
    "de/femtopedia/dex2jar": ("2.4.39", ("dex-reader-api", "dex-reader", "dex-ir", "dex-translator", "d2j-base-cmd")),
    "org/ow2/asm": ("9.11.1", ("asm", "asm-tree", "asm-analysis", "asm-commons", "asm-util")),
}


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def archive(path, files):
    with zipfile.ZipFile(path, "x") as bundle:
        for name, source in sorted(files.items()):
            data = source.read_bytes()
            if not name.endswith((".jar", ".class")):
                data = data.replace(b"\r\n", b"\n")
            info = zipfile.ZipInfo(name)
            info.create_system = 3
            bundle.writestr(info, data)


def build(javac, cache, out):
    cache.mkdir(exist_ok=True, parents=True)
    out.mkdir(exist_ok=False)
    pins = {n: h for h, n in (line.split() for line in LOCK.read_text().splitlines())}
    sources = {}
    for group, (version, modules) in MODULES.items():
        for module in modules:
            name = f"{module}-{version}-sources.jar"
            item = cache / name
            if not item.exists():
                url = f"https://repo.maven.apache.org/maven2/{group}/{module}/{version}/{name}"
                subprocess.run(["curl", "--fail", "--silent", "--show-error", "--retry", "3", url, "-o", item], check=True)
            if sha(item) != pins.pop(name):
                raise ValueError("Source integrity failure: " + name)
            sources[name] = item
            with zipfile.ZipFile(item) as z:
                for entry in z.namelist():
                    if not entry.endswith(".java") or entry.startswith("res/"):
                        continue
                    if module == "d2j-base-cmd" and entry != "com/googlecode/dex2jar/tools/Constants.java":
                        continue
                    if not re.fullmatch(r"(?:[A-Za-z0-9_]+/)+[A-Za-z0-9_]+\.java", entry):
                        raise ValueError(entry)
                    dest = out / "src" / entry
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    with dest.open("xb") as stream:
                        stream.write(z.read(entry))
    if pins:
        raise ValueError("Unconsumed source pins")
    entries = sorted(p.relative_to(out).as_posix() for p in (out / "src").rglob("*.java"))
    (out / "files").write_bytes(("\n".join(entries) + "\n").encode())
    subprocess.run([javac, "--release", "17", "-encoding", "UTF-8", "-proc:none", "-g:none",
                    "-classpath", "src", "-d", "classes", "@files"], cwd=out, check=True)
    license_path = HERE / "Apache-2.0.txt"
    if not license_path.exists():
        license_path = HERE.parents[1] / "packaging/apk-verifier/Apache-2.0.txt"
    header = (out / "src/org/objectweb/asm/Type.java").read_bytes().split(b"package org.objectweb.asm;")[0]
    if b"Redistribution and use" not in header or b"INRIA" not in header:
        raise ValueError("Missing ASM terms")
    (out / "ASM-LICENSE.txt").write_bytes(header)
    legal = {"Apache-2.0.txt": license_path, "ASM-LICENSE.txt": out / "ASM-LICENSE.txt",
             "NOTICE.txt": HERE / "CONVERTER-NOTICE.txt"}
    classes = out / "classes"
    binary = {p.relative_to(classes).as_posix(): p for p in classes.rglob("*.class")}
    archive(out / "converter.jar", {**binary, **{"META-INF/" + k: v for k, v in legal.items()}})
    archive(out / "converter-sources.zip", {**sources, **legal, LOCK.name: LOCK,
            "CONVERTER-NOTICE.txt": HERE / "CONVERTER-NOTICE.txt", "build_converter.py": Path(__file__)})
    print("Source kit", sha(out / "converter-sources.zip"), "converter", sha(out / "converter.jar"))


if __name__ == "__main__":
    build(*(Path(arg).resolve() for arg in sys.argv[1:]))
