"""Paired actual HTTP qualification for the unstarted chapter-only batch path.

Create one synthetic catalog through real scan/metadata endpoints on the base,
copy the stopped database, and run both binaries on identical source media. No
production data, invented database rows, or baseline-specific expected labels.
"""
import argparse
import json
import math
import shutil
import sqlite3
import statistics
import time
from pathlib import Path
from zipfile import ZipFile

from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, synthetic_png, wait_for_server

PASSWORD = "Synthetic-fixture-20261225-only"


def get(owner, path):
    return json.loads(owner.request(path, 200))


def put(owner, path, payload):
    return json.loads(owner.request(path, 200, method="PUT", token=owner.csrf(), body=payload))


def scan(owner, root):
    owner.request(f"{LIBRARY_ROOTS}/{root}/scan", 202, method="POST", token=owner.csrf())
    deadline = time.monotonic() + 900
    while True:
        row = next(row for row in owner.roots() if row["id"] == root)
        if row["state"] not in ("queued", "scanning"):
            assert row["state"] == "complete", row
            return row["fileCount"]
        assert time.monotonic() < deadline, row
        time.sleep(0.25)


def book(path, index):
    with ZipFile(path, "w") as archive:
        for page in range(3):
            archive.writestr(f"{page}.png", synthetic_png(index % 230, (index // 230) % 230, page + 1, 40, 64))
        archive.comment = f"20261225-{index}".encode()


def prepare(executable, fixture, works, chapters):
    media = fixture / "media"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    for index in range(works):
        folder = primary / f"Bench Work {index:03}"
        folder.mkdir()
        for chapter in range(chapters):
            book(folder / f"Ch.{chapter + 1:03}.cbz", index * chapters + chapter)
    # Add independently named fallback cases outside the measured simple page.
    book(primary / "Complex Volume Vol.01.cbz", 1000001)
    book(primary / "Complex Read Ch.01.cbz", 1000002)
    book(primary / "Complex Read Ch.02.cbz", 1000003)
    book(primary / "Complex Declaration Ch.01.cbz", 1000004)
    book(primary / "Complex Fractional Ch.06.5.cbz", 1000005)
    data = fixture / "source"
    with start_app(executable, data, media, PASSWORD) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(PASSWORD)
        root = owner.roots()[0]["id"]
        assert scan(owner, root) == works * chapters + 5
        all_rows = owner.series(root, "?view=all&limit=500")["items"]
        assert len(all_rows) == works + 4
        for row in all_rows:
            title = row["title"]
            metadata = {"title": title, "kind": "manga"}
            if title.startswith("Bench Work"):
                metadata["totalChapters"] = chapters
            elif title == "Complex Volume":
                metadata["totalVolumes"] = 2
            elif title == "Complex Read":
                metadata["totalChapters"] = 2
            elif title == "Complex Declaration":
                metadata["totalChapters"] = 3
            put(owner, f"{LIBRARY_ROOTS}/{root}/series/{row['key']}/metadata", metadata)
        marked = next(row for row in all_rows if row["title"] == "Complex Read")
        owner.request(f"{LIBRARY_ROOTS}/{root}/series/{marked['key']}/chapter-progress?published=true",
                      204, method="PUT", token=owner.csrf(), body={"chapter": "1", "completed": True})
        print(f"Prepared {works * chapters} simple chapters and 5 complex files", flush=True)
    return root, media, data


def compare_binary(executable, data, media, root, works, chapters):
    result = {"queries": {}, "correctness": {}}
    snapshots = {}
    def cache_rows():
        with sqlite3.connect(data / "organizer.sqlite") as db:
            return db.execute("SELECT count(*) FROM cover_reading_summary").fetchone()[0]

    with start_app(executable, data, media, None) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(PASSWORD)
        # Diagnostic timeout permits measuring the known >15s base miss.
        original = owner.opener.open
        owner.opener.open = lambda req, timeout=15: original(req, timeout=120)
        query = "?view=library&search=Bench+Work&sort=title&limit=50&includeReading=true"
        assert cache_rows() == 0
        for offset in range(0, works, 50):
            before = time.perf_counter()
            rows = owner.series(root, query + f"&offset={offset}")
            ms = (time.perf_counter() - before) * 1000
            assert rows["total"] == works and len(rows["items"]) == min(50, works - offset)
            result["queries"][f"coldPage{offset}"] = ms
            snapshots.update((row["title"], row["readingProgress"]) for row in rows["items"])
            expected_cached = offset + len(rows["items"])
            print(f"cold page {offset}: {ms:.1f}ms; cached={cache_rows()}", flush=True)
            # A concurrent writer may legitimately prevent a consistent read
            # snapshot from being persisted. Do not change the first-response
            # latency or result comparison; retry only the storage of misses.
            retries = 0
            while cache_rows() < expected_cached and retries < 4:
                again = owner.series(root, query + f"&offset={offset}")
                assert again == rows, "Retry changed the correct returned snapshot"
                retries += 1
            assert cache_rows() == expected_cached
            result["queries"][f"coldPage{offset}PersistenceRetries"] = retries
        assert cache_rows() == works
        warm = []
        for _ in range(5):
            before = time.perf_counter()
            again = owner.series(root, query)
            warm.append((time.perf_counter() - before) * 1000)
            assert all(snapshots[row["title"]] == row["readingProgress"] for row in again["items"])
        result["queries"]["warmMs"] = warm
        result["queries"]["warmMedianMs"] = statistics.median(warm)
        result["queries"]["warmP95Ms"] = sorted(warm)[math.ceil(len(warm)*.95)-1]
        complex_rows = owner.series(root, "?view=library&search=Complex&includeReading=true&sort=title")
        snapshots.update((row["title"], row["readingProgress"]) for row in complex_rows["items"])
        assert len(complex_rows["items"]) == 4
        # Owner mark must invalidate exactly the affected summary, not the other works.
        target = owner.series(root, query + "&offset=0")["items"][0]
        url = f"{LIBRARY_ROOTS}/{root}/series/{target['key']}"
        before_rows = cache_rows()
        owner.request(url + "/chapter-progress?published=true", 204, method="PUT", token=owner.csrf(),
                      body={"chapter": "1", "completed": True})
        assert cache_rows() == before_rows - 1
        marked = owner.series(root, query + "&offset=0")["items"][0]["readingProgress"]
        snapshots["afterOwnerMark"] = marked
        assert cache_rows() == before_rows
        result["correctness"]["ownerMarkInvalidation"] = True
        # A metadata report cannot invent a denominator or erase a persisted mark.
        put(owner, url + "/metadata?published=true", {"title": target["title"], "kind": "manga", "totalChapters": chapters + 3})
        assert cache_rows() == before_rows - 1
        updated = owner.series(root, query + "&offset=0")["items"][0]["readingProgress"]
        snapshots["afterMetadataReport"] = updated
        assert cache_rows() == before_rows
        result["correctness"]["metadataInvalidation"] = True
    with start_app(executable, data, media, None) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(PASSWORD)
        assert owner.series(root, query + "&offset=0")["items"][0]["readingProgress"] == updated
        assert cache_rows() == before_rows
        result["correctness"]["restart"] = True
    with sqlite3.connect(data / "organizer.sqlite") as db:
        assert db.execute("PRAGMA integrity_check").fetchone() == ("ok",)
        assert not db.execute("PRAGMA foreign_key_check").fetchall()
        result["correctness"]["sqliteIntegrity"] = True
    result["snapshots"] = snapshots
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--fixture", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--works", type=int, default=100)
    parser.add_argument("--chapters", type=int, default=100)
    parser.add_argument("--prepare-only", action="store_true")
    parser.add_argument("--candidate-only", action="store_true", help="Reuse completed baseline output for the exact same source fixture")
    args = parser.parse_args()
    fixture = args.fixture.resolve()
    fixture.mkdir(parents=True, exist_ok=True)
    if not (fixture / "fixture.json").exists():
        root, media, data = prepare(str(args.baseline.resolve()), fixture, args.works, args.chapters)
        (fixture / "fixture.json").write_text(json.dumps({"root": root, "works": args.works, "chapters": args.chapters}))
    else:
        manifest = json.loads((fixture / "fixture.json").read_text())
        assert manifest["works"] == args.works and manifest["chapters"] == args.chapters
        root, media, data = manifest["root"], fixture / "media", fixture / "source"
    if args.prepare_only:
        return
    result = {"works": args.works, "chaptersPerWork": args.chapters, "seed": 20261225}
    if args.candidate_only:
        previous = json.loads(args.output.read_text())
        assert previous["works"] == args.works and previous["chaptersPerWork"] == args.chapters
        result["baseline"] = previous["baseline"]
    binaries = (("candidate", args.candidate),) if args.candidate_only else (("baseline", args.baseline), ("candidate", args.candidate))
    for name, binary in binaries:
        destination = fixture / name
        if destination.exists():
            # Keep any failed trial's files rather than altering or replacing it.
            destination.rename(fixture / f"{name}-prior-{time.time_ns()}")
        shutil.copytree(data, destination)
        result[name] = compare_binary(str(binary.resolve()), fixture / name, media, root, args.works, args.chapters)
        args.output.write_text(json.dumps(result, indent=2))
    assert result["baseline"]["snapshots"] == result["candidate"]["snapshots"], "Cover progress semantic mismatch"
    result["exactProgressParity"] = True
    args.output.write_text(json.dumps(result, indent=2))
    print("Exact all-work, owner mark, metadata and restart cover-progress parity", flush=True)


if __name__ == "__main__":
    main()
