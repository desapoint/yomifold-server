"""Generate equivalent multi-chapter CBZ, RAR4 and RAR5 archives for the extractor tests."""
from pathlib import Path
import sys
from zipfile import ZipFile, ZipInfo

from foundation_smoke import stored_rar, synthetic_png


target = Path(sys.argv[1])
target.mkdir(parents=True, exist_ok=True)
wrapper = "[Fixture Group] - Harbor Epic Chapters 36-40"
entries = [(f"{wrapper}/cover.png", synthetic_png(10, 30, 90))]
for chapter, count in enumerate((27, 28, 37, 19, 27), start=36):
    suffix = "v2" if chapter == 37 else ""
    entries.extend((f"{wrapper}/[Fixture Group] - Harbor Epic C{chapter}{suffix}/{page + 1}.png",
                    synthetic_png(chapter, page, 25)) for page in range(count))
entries.reverse()
with ZipFile(target / "bundle.cbz", "w") as archive:
    for name, body in entries:
        archive.writestr(ZipInfo(name, (2020, 1, 1, 0, 0, 0)), body)
for version in (4, 5):
    (target / f"bundle-rar{version}.cbr").write_bytes(stored_rar(entries, rar5=version == 5))
    (target / f"solid-rar{version}.cbr").write_bytes(stored_rar(entries, rar5=version == 5, solid=True))
