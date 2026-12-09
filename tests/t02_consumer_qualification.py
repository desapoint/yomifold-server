"""T02 targeted cross-version semantics and representative scan reuse.
Full 10,870-entry physical discovery and cache instrumentation remain T13.
"""
import argparse
import json
from pathlib import Path
import tempfile
import time
from uuid import uuid4
from zipfile import ZipFile

from foundation_smoke import Browser, start_app, wait_for_server, synthetic_png, supports_quick_scan, verify_scan_checkpoints
from publication_structure_parity import verify_indexed_library


def scan_workload(baseline, candidate, fixture):
    media, data = fixture / "scan-media", fixture / "scan-data"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    names = ("Ch.006.050 - 15-Year Lie.cbz", "Ch.7 Part 2.cbz", "Ch.7 Part 10.cbz",
             "c001-011 (v01).cbz", "Vol.1-3 Ch.1-30.cbz", "Ch.0.cbz",
             "Ch.5-2.cbz", "Ch.001 - [Season 1] Ep.0.cbz")
    count = 240
    for index in range(count):
        folder = primary / f"Fixture Work {index:04}"
        folder.mkdir()
        with ZipFile(folder / names[index % len(names)], "w") as book:
            book.writestr("001.png", synthetic_png(index % 200 + 10, 30, 60))
            book.comment = str(index).encode()
    password = uuid4().hex
    reuse = supports_quick_scan(primary)

    def scan(owner, root, full=False):
        start = time.perf_counter()
        last = owner.scan(root, full=full)["lastScan"]
        result = {field: last[field] for field in ("full", "discoveredFiles", "hashedFiles", "reusedFiles", "bytesRead")}
        assert result["discoveredFiles"] == count, result
        return {"seconds": round(time.perf_counter() - start, 3), "counters": result}

    def snapshot(owner, root):
        rows = []
        for offset in range(0, count, 100):
            page = owner.files(root, f"?view=all&includeCoverage=true&limit=100&offset={offset}")
            assert page["total"] == count, page["total"]
            rows.extend(page["items"])
        assert len(rows) == len({row["id"] for row in rows}) == count
        return {row["id"]: {field: row[field] for field in ("contentId", "relativePath", "seriesKey", "coverage")}
                for row in rows}

    with start_app(baseline, data, media, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        initial = scan(owner, root, full=True)
        expected = snapshot(owner, root)
        before = scan(owner, root)
        assert before["counters"]["reusedFiles"] == (count if reuse else 0), before
        assert snapshot(owner, root) == expected

    with start_app(candidate, data, media, None) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        assert snapshot(owner, root) == expected
        after = scan(owner, root)
        assert after["counters"] == before["counters"], (before, after)
        assert snapshot(owner, root) == expected
        full = scan(owner, root, full=True)
        assert snapshot(owner, root) == expected
    print(json.dumps({"T02RepresentativeScan": {"files": count, "quickScanSupported": reuse,
                                                "baselineFull": initial, "baselineUnchanged": before,
                                                "candidateUnchanged": after, "candidateFull": full}}), flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", required=True, type=Path)
    parser.add_argument("--candidate", required=True, type=Path)
    args = parser.parse_args()
    baseline, candidate = str(args.baseline.resolve()), str(args.candidate.resolve())
    with tempfile.TemporaryDirectory() as directory:
        fixture = Path(directory)
        verify_indexed_library(baseline, candidate, fixture)
        verify_scan_checkpoints(baseline, fixture, resume_executable=candidate)
        scan_workload(baseline, candidate, fixture)
    print("T02 indexed upgrade, checkpoint, representative scan, and stable IDs/page bytes passed.", flush=True)


if __name__ == "__main__":
    main()
