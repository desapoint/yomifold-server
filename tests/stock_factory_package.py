"""Negative controls for the broker-only inventory, independent of the digest checks."""
from pathlib import Path
import os
import subprocess
import shutil
import sys
import tempfile
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "packaging/apk-verifier"))
from catalogue_manifest import compile_reviews, release
from check_factory import check, CLASSES, FACTORY


def rejected(root):
    try:
        check(root)
    except ValueError:
        return
    raise AssertionError("Accepted an invalid broker-only worker")


def review_controls():
    record = dict(package="org.yomifold.sample", signer="a" * 64, sha="b" * 64, size=100, code=1,
                  version="1.6.0", library="1.6", dex="c" * 64, entry="example.Source",
                  inventory=["example/Source"], operations=dict(popular=None), filters=False)
    route = dict(host="catalogue.example.org", path="/popular", includeLanguage=False, omitDefaults=False)
    payload, source = compile_reviews([record])
    assert b"example.Source" in payload and b"example.Source" in source
    for records in ([record, record], [dict(record, signer="")], [dict(record, filters=True)],
                    [dict(record, entry="example.Other")], [dict(record, inventory=record["inventory"] * 2)],
                    [dict(record, operations={"reader": None})], [dict(record, size=524289)],
                    *([dict(record, operations=dict(popular=dict(route, **change)))] for change in
                      [dict(host="127.0.0.1"), dict(host="example.org:443"), dict(path="/../escape"),
                       dict(path="/a?url="), dict(omitDefaults=True), dict(method="POST")])):
        try:
            compile_reviews(records)
        except ValueError:
            continue
        raise AssertionError("Invalid catalogue manifest accepted")
    print("Catalogue manifest identity, inventory, operation and route denials passed.")


def controls(stage):
    review_controls()
    check(stage)
    with tempfile.TemporaryDirectory() as folder:
        root = Path(folder)
        for name in CLASSES:
            (root / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(stage / name, root / name)
        shared = [Path("api/fixture/" + name + ".class") for name in ("CatalogueCall", "CatalogueProfile")]
        for path in shared:
            shutil.copyfile(stage / path, root / path)
        payload, generated = compile_reviews(release())
        (root / "catalogues.json").write_bytes(payload)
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
                if java == "FactoryInventory.java":
                    kit.writestr("factory/" + java, generated)
                else:
                    kit.write(FACTORY / java, "factory/" + java)
        check(root)
        (root / "catalogues.json").write_bytes(payload + b" ")
        rejected(root)
        (root / "catalogues.json").write_bytes(payload)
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
