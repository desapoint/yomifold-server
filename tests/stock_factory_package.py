"""Negative controls for the broker-only inventory, independent of the digest checks."""
from pathlib import Path
import os
import subprocess
import shutil
import sys
import tempfile
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "packaging/apk-verifier"))
from check_factory import check, CLASSES, FACTORY


def rejected(root):
    try:
        check(root)
    except ValueError:
        return
    raise AssertionError("Accepted an invalid broker-only worker")


def controls(stage):
    check(stage)
    with tempfile.TemporaryDirectory() as folder:
        root = Path(folder)
        for name in CLASSES:
            (root / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(stage / name, root / name)
        shared = [Path("api/fixture/" + name + ".class") for name in ("CatalogueCall", "CatalogueProfile")]
        for path in shared:
            shutil.copyfile(stage / path, root / path)
        legal = root / "worker-legal"
        legal.mkdir()
        notice = legal / "NOTICE.txt"
        shutil.copyfile(stage / "worker-legal/NOTICE.txt", notice)
        sources = legal / "sources.zip"
        with zipfile.ZipFile(sources, "w") as kit:
            for path in shared:
                source = "abi/" + path.stem + ".java"
                kit.write(FACTORY.parent / source, source)
            for name in CLASSES:
                java = Path(name).stem + ".java"
                kit.write(FACTORY / java, "factory/" + java)
        check(root)
        inventory = root / "FactoryInventory.class"
        inventory.write_bytes(inventory.read_bytes() + b"ProfilePins")
        rejected(root)
        shutil.copyfile(stage / inventory.name, inventory)
        for extra in ["FactoryProbe.class", "api/fixture/FactoryCheck.class", "ProfileProbe.class", "ProfilePins.class"]:
            (root / extra).touch()
            rejected(root)
            (root / extra).unlink()
        for name in (*CLASSES, *shared):
            (root / name).unlink()
            rejected(root)
            shutil.copyfile(stage / name, root / name)
        notice.write_bytes(b"altered")
        rejected(root)
        shutil.copyfile(stage / "worker-legal/NOTICE.txt", notice)
        with zipfile.ZipFile(sources, "w") as kit:
            for path in shared:
                source = "abi/" + path.stem + ".java"
                kit.write(FACTORY.parent / source, source)
            for name in CLASSES:
                java = Path(name).stem + ".java"
                kit.writestr("factory/" + java, b"changed" if java == "FactorySearch.java"
                             else (FACTORY / java).read_bytes())
        rejected(root)
    print("Broker-only inventory, mixed probes, missing files, notices and source mismatch passed.")


if __name__ == "__main__":
    stage = Path(sys.argv[1])
    controls(stage)
    # Only trusted compiled ABI and a generated in-process test double. No APK loader.
    jdk = Path(os.environ["JAVA_HOME"]) / "bin"
    cp = os.pathsep.join(map(str, (stage / "api", stage / "kotlin.jar",
                                   stage / "kotlinx-coroutines-core-jvm-1.11.0.jar")))
    with tempfile.TemporaryDirectory() as classes:
        converter = os.pathsep.join(map(str, (stage, stage / "converter.jar")))
        subprocess.run([jdk / "javac", "--release", "21", "-proc:none", "-cp", converter, "-d", classes,
                        Path(__file__).with_name("InventoryControls.java")], check=True, timeout=60)
        subprocess.run([jdk / "java", "-Xmx64m", "-cp", classes + os.pathsep + converter,
                        "InventoryControls"], check=True, timeout=30)
        subprocess.run([jdk / "javac", "--release", "21", "-proc:none", "-cp", cp, "-d", classes,
                        Path(__file__).with_name("CatalogueControls.java")], check=True, timeout=60)
        subprocess.run([jdk / "java", "-Xmx64m", "-cp", classes + os.pathsep + cp,
                        "fixture.CatalogueControls"], check=True, timeout=30)
