"""Verify the broker-only release profile in addition to the complete digest manifest."""
from pathlib import Path
import sys
import hashlib
from catalogue_manifest import compile_reviews, release
import zipfile

HERE = Path(__file__).resolve().parent
FACTORY = HERE.parents[1] / "prototypes/native-extension-worker/factory"
CLASSES = {"FactoryInventory.class", "FactoryCatalogue.class", "FactoryReader.class", "api/fixture/BrokerReader.class", "FactoryLoader.class", "FactorySearch.class", "api/fixture/BrokerSearch.class"}


def check(root):
    if any((root / name).exists() for name in ("ProfileProbe.class", "ProfilePins.class")):
        raise ValueError("Offline catalogue authority in release stage")
    payload, inventory = compile_reviews(release())
    if not (root / "catalogues.json").is_file() or (root / "catalogues.json").read_bytes() != payload:
        raise ValueError("Unreviewed catalogue data")
    if not (root / "FactoryInventory.class").is_file() or hashlib.sha256(payload).hexdigest().encode() not in (root / "FactoryInventory.class").read_bytes():
        raise ValueError("Mismatched catalogue digest")
    legal = root / "worker-legal"
    if (legal / "NOTICE.txt").read_bytes() != (HERE / "WORKER-NOTICE.txt").read_bytes():
        raise ValueError("Worker notice mismatch")
    entries = {p.relative_to(root).as_posix() for p in root.rglob("*.class")
               if p.name.startswith(("Factory", "BrokerSearch", "BrokerReader"))}
    if entries != CLASSES:
        raise ValueError(f"Unexpected factory inventory: {sorted(entries ^ CLASSES)}")
    if b"ProfilePins" in (root / "FactoryInventory.class").read_bytes():
        raise ValueError("Offline catalogue inventory in release stage")
    if not all((root / ("api/fixture/" + name + ".class")).is_file() for name in ("CatalogueCall", "CatalogueProfile")):
        raise ValueError("Missing shared catalogue invocation")
    with zipfile.ZipFile(legal / "sources.zip") as kit:
        for shared in ("abi/CatalogueCall.java", "abi/CatalogueProfile.java"):
            if kit.namelist().count(shared) != 1 or kit.read(shared) != (FACTORY.parent / shared).read_bytes():
                raise ValueError("Catalogue source mismatch")
        expected = {"factory/" + Path(name).stem + ".java" for name in CLASSES}
        if sorted(n for n in kit.namelist() if n.startswith("factory/")) != sorted(expected):
            raise ValueError("Unexpected factory source inventory")
        for name in expected:
            if kit.read(name) != (inventory if name == "factory/FactoryInventory.java" else (FACTORY / Path(name).name).read_bytes()):
                raise ValueError("Worker source mismatch: " + name)


if __name__ == "__main__":
    check(Path(sys.argv[1]))
