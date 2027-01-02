"""Stage a private JRE 21, pinned apksig and verifier for a native qualification build."""
import argparse
import sys
import hashlib
from pathlib import Path
import shutil
import zipfile
import subprocess

cli = argparse.ArgumentParser()
cli.add_argument("jdk", type=Path)
cli.add_argument("apksig", type=Path)
cli.add_argument("out", type=Path)
cli.add_argument("--worker", action="store_true")
cli.add_argument("--qualify-factory", action="store_true", help="Test-only, never publish this stage")
cli.add_argument("--broker-search", "--qualify-search", dest="qualify_search", action="store_true",
                 help="Include broker search and reader classes and matching sources alongside the worker")
args = cli.parse_args()
if args.qualify_search and (not args.worker or args.qualify_factory):
    cli.error("Search candidate requires worker without offline factory")
if args.qualify_factory and not args.worker:
    cli.error("Factory qualification requires the isolated worker")
if hashlib.sha256(args.apksig.read_bytes()).hexdigest() != "562cd0a88890960d2ece48e116c61f12872222f1dcc306890799382bc019b201":
    raise SystemExit("Expected official com.android.tools.build:apksig:9.0.0")
release = (args.jdk / "release").read_text(encoding="utf8")
if 'JAVA_VERSION="21.' not in release:
    raise SystemExit("Expected a reviewed JDK 21")
out = args.out.resolve()
out.mkdir(parents=True, exist_ok=False)
if sys.platform == "linux":
    subprocess.run(["cc", "-O2", "-fPIC", "-shared", "-Wl,-z,relro,-z,now", "-fstack-protector-strong",
                    "-I", args.jdk / "include", "-I", args.jdk / "include/linux",
                    Path(__file__).with_name("isolate-linux.c"), "-o", out / "isolate.so"], check=True)
shutil.copyfile(args.apksig, out / "apksig.jar")
shutil.copyfile(Path(__file__).with_name("Apache-2.0.txt"), out / "Apache-2.0.txt")
with zipfile.ZipFile(out / "apksig.jar") as jar:
    (out / "apksig-LICENSE.txt").write_bytes(jar.read("LICENSE"))
    for name in ("NOTICE", "META-INF/NOTICE"):
        if name in jar.namelist():
            (out / ("apksig-" + name.replace("/", "-") + ".txt")).write_bytes(jar.read(name))
# Limit provenance to release metadata. Never include builder paths or credentials.
metadata = [line for line in release.splitlines() if line.partition("=")[0] in
            {"IMPLEMENTOR", "JAVA_RUNTIME_VERSION", "OS_ARCH", "OS_NAME", "SOURCE"}]
(out / "provenance.txt").write_text(
    "com.android.tools.build:apksig:9.0.0 (Apache-2.0)\n" +
    "Private OpenJDK image (see runtime/legal for module terms)\n" +
    "\n".join(metadata) + "\n", encoding="utf8")
print(*metadata, sep="\n")
subprocess.run([args.jdk / "bin/javac", "--release", "21", "-proc:none", "-cp", out / "apksig.jar",
                "-d", out, Path(__file__).with_name("VerifyPackage.java")], check=True)
subprocess.run([args.jdk / "bin/jlink", "--add-modules", "java.base,jdk.crypto.ec", "--strip-debug",
                "--no-header-files", "--no-man-pages", "--output", out / "runtime"], check=True)
# Flatten legal symlinks for Windows-hosted cross-publish and portable archives.
for path in (out / "runtime/legal").rglob("*"):
    if path.is_symlink():
        original = path.resolve()
        if not original.is_relative_to(out) or not original.is_file():
            raise SystemExit("Unexpected external link in JDK notices")
        path.unlink()
        shutil.copyfile(original, path)
for module in ("java.base", "jdk.crypto.ec"):
    if not (out / "runtime/legal" / module / "LICENSE").is_file():
        raise SystemExit("Missing OpenJDK module license")
if args.worker:
    from worker_stage import stage_worker
    stage_worker(args.jdk, out)
    if args.qualify_factory or args.qualify_search:
        import os
        from worker_stage import WORK
        factory = WORK / "factory"
        loader = ["FactoryLoader.java", "FactorySearch.java", "FactoryReader.java", "FactoryInventory.java", "FactoryCatalogue.java"]
        api = ["BrokerSearch.java", "BrokerReader.java"]
        if args.qualify_factory:
            loader.append("FactoryProbe.java")
            api.append("FactoryCheck.java")
        from catalogue_manifest import compile_reviews, release
        payload, inventory = compile_reviews(release())
        (out / "catalogues.json").write_bytes(payload)
        generated = out / "FactoryInventory.java"
        generated.write_bytes(inventory)
        for release, cp, target, names in [
                ("21", str(out), out, loader),
                ("8", os.pathsep.join([str(out / "api"), str(out / "*")]), out / "api", api)]:
            subprocess.run([args.jdk / "bin/javac", "--release", release, "-proc:none",
                            "-cp", cp, "-d", target, *(generated if name == generated.name else factory / name for name in names)], check=True)
        generated.unlink()
        with zipfile.ZipFile(out / "worker-legal/sources.zip", "a") as kit:
            for name in loader + api:
                kit.writestr(zipfile.ZipInfo("factory/" + name), inventory if name == generated.name else (factory / name).read_bytes())
with (out / "files.sha256").open("x", encoding="utf8", newline="\n") as manifest:
    for path in sorted(out.rglob("*")):
        if path.is_symlink():
            raise SystemExit("Unexpected link in runtime")
        if path.is_file() and path.name != "files.sha256":
            print(hashlib.sha256(path.read_bytes()).hexdigest(), path.relative_to(out).as_posix(), file=manifest)
