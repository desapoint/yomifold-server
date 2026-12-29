"""Negative controls for the broker-only inventory, independent of the digest checks."""
from pathlib import Path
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
        legal = root / "worker-legal"
        legal.mkdir()
        notice = legal / "NOTICE.txt"
        shutil.copyfile(stage / "worker-legal/NOTICE.txt", notice)
        sources = legal / "sources.zip"
        with zipfile.ZipFile(sources, "w") as kit:
            for name in CLASSES:
                java = Path(name).stem + ".java"
                kit.write(FACTORY / java, "factory/" + java)
        check(root)
        for extra in ["FactoryProbe.class", "api/fixture/FactoryCheck.class"]:
            (root / extra).touch()
            rejected(root)
            (root / extra).unlink()
        for name in CLASSES:
            (root / name).unlink()
            rejected(root)
            shutil.copyfile(stage / name, root / name)
        notice.write_bytes(b"altered")
        rejected(root)
        shutil.copyfile(stage / "worker-legal/NOTICE.txt", notice)
        with zipfile.ZipFile(sources, "w") as kit:
            for name in CLASSES:
                java = Path(name).stem + ".java"
                kit.writestr("factory/" + java, b"changed" if java == "FactorySearch.java"
                             else (FACTORY / java).read_bytes())
        rejected(root)
    print("Broker-only inventory, mixed probes, missing files, notices and source mismatch passed.")


if __name__ == "__main__":
    controls(Path(sys.argv[1]))
