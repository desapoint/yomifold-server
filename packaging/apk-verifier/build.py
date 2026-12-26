"""Stage a private JRE 21, pinned apksig and verifier for a native qualification build."""
import argparse
import hashlib
from pathlib import Path
import shutil
import subprocess

cli = argparse.ArgumentParser()
cli.add_argument("jdk", type=Path)
cli.add_argument("apksig", type=Path)
cli.add_argument("out", type=Path)
args = cli.parse_args()
if hashlib.sha256(args.apksig.read_bytes()).hexdigest() != "562cd0a88890960d2ece48e116c61f12872222f1dcc306890799382bc019b201":
    raise SystemExit("Expected official com.android.tools.build:apksig:9.0.0")
if 'JAVA_VERSION="21.' not in (args.jdk / "release").read_text():
    raise SystemExit("Expected a reviewed JDK 21")
out = args.out.resolve()
out.mkdir(parents=True, exist_ok=False)
shutil.copyfile(args.apksig, out / "apksig.jar")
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
with (out / "files.sha256").open("x", encoding="utf8", newline="\n") as manifest:
    for path in sorted(out.rglob("*")):
        if path.is_symlink():
            raise SystemExit("Unexpected link in runtime")
        if path.is_file() and path.name != "files.sha256":
            print(hashlib.sha256(path.read_bytes()).hexdigest(), path.relative_to(out).as_posix(), file=manifest)
