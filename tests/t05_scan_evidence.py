"""Check T05 against the packaged scanner and its published SQLite inventory."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, contextmanager
from hashlib import sha256
import json
import os
from pathlib import Path
from shutil import copyfile
import sqlite3
import tempfile
import time
from uuid import uuid4
from zipfile import ZipFile, ZipInfo

from foundation_smoke import (Browser, LIBRARY_ROOTS, start_app, stored_rar, supports_quick_scan, synthetic_png,
                              verify_reader_loads_pages_on_demand, wait_for_server)


def wait_for_scan(owner, root, predicate):
    deadline = time.monotonic() + 45
    while time.monotonic() < deadline:
        row = next(item for item in owner.roots() if item["id"] == root)
        if predicate(row):
            return row
        time.sleep(0.01)
    raise AssertionError(row)


@contextmanager
def during_hashing(owner, root, path):
    # The background scan may finish before the caller receives HTTP 202.
    # Arm a separate authenticated observer first. Do not join the submitter
    # until the mutation has happened in the observed hashing window.
    token = owner.csrf()
    observer = Browser(owner.url, owner.cookies)
    def status():
        return next(item for item in observer.roots() if item["id"] == root)

    assert status()["scanProgress"] is None
    with ThreadPoolExecutor(max_workers=1) as pool:
        submitted = pool.submit(owner.request, f"{LIBRARY_ROOTS}/{root}/scan?full=true",
                                202, method="POST", token=token)
        deadline = time.monotonic() + 45
        while time.monotonic() < deadline:
            if submitted.done():
                submitted.result()
            row = status()
            progress = row["scanProgress"]
            if progress and progress["phase"] == "hashing" and progress["currentPath"] == path.name:
                yield row
                submitted.result()
                return
            time.sleep(0.01)
        raise AssertionError(row)


def write_bundle(path, first_chapter):
    with ZipFile(path, "w") as archive:
        for chapter in (first_chapter, 4):
            for page in (1, 2):
                name = f"Ch.{chapter}/{page:03}.png"
                archive.writestr(ZipInfo(name, (2020, 1, 1, 0, 0, 0)), synthetic_png(chapter, page, 25))
    return sha256(path.read_bytes()).digest()


def verify_scan_archive_evidence(executable, fixture):
    media = fixture / "t05-media"
    data = fixture / "t05-data"
    primary, intake = media / "primary", media / "archive"
    original = primary / "Series" / "First Edition" / "Vol.2.cbz"
    original.parent.mkdir(parents=True)
    intake.mkdir()
    digest = write_bundle(original, 1)
    copy = intake / "Copied volume.cbz"
    copy.write_bytes(original.read_bytes())
    loose = primary / "Loose Series"
    loose.mkdir()
    for page in (1, 2):
        (loose / f"Ch.8 - Scene {page:03}.png").write_bytes(synthetic_png(8, page, 25))
    (primary / "Broken.cbz").write_bytes(b"not an archive")

    def read(sql, args=()):
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
            return db.execute(sql, args).fetchall()

    def observations(hash_value):
        return read("""SELECT e.extractor_revision, e.page_revision, e.observed_at, e.evidence
            FROM structure_archive_extraction e JOIN library_content c ON e.content_id = c.id
            WHERE c.sha256 = ? ORDER BY e.extractor_revision, e.page_revision""", (hash_value,))

    def page_maps(hash_value):
        return read("""SELECT m.page_revision, m.fingerprint, m.pages
            FROM reader_page_manifest m JOIN library_content c ON m.content_id = c.id
            WHERE c.sha256 = ? ORDER BY m.page_revision""", (hash_value,))

    def paths(hash_value):
        return read("""SELECT s.relative_path, s.id, s.revision, s.source, folder.relative_path, s.root_id
            FROM structure_current_path_snapshot s JOIN structure_folder_context folder ON folder.id = s.folder_id
            WHERE s.observed_sha256 = ? ORDER BY s.relative_path""", (hash_value,))

    password = uuid4().hex
    with start_app(executable, data, media, password) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        roots = {Path(root["path"]).name: root["id"] for root in owner.roots()}
        root, import_root = roots["primary"], roots["archive"]
        owner.request(f"{LIBRARY_ROOTS}/{import_root}", 200, method="PUT", token=owner.csrf(),
                      body={"path": str(intake), "kind": "import"})
        owner.scan(root)
        owner.scan(import_root)

        original_path = original.relative_to(primary).as_posix()
        initial_paths = paths(digest)
        assert [(row[0], row[2], row[3], row[4]) for row in initial_paths] == [
            (copy.name, 1, "scan", ""), (original_path, 1, "scan", "Series/First Edition")], initial_paths
        assert len({row[5] for row in initial_paths}) == 2
        assert read("""SELECT parent_path FROM structure_folder_context
            WHERE lower(root_id) = ? AND relative_path = 'Series/First Edition'""", (root.lower(),)) == [("Series",)]
        before, = observations(digest)
        evidence = json.loads(before[3])
        manifest, = page_maps(digest)
        assert manifest[0] == before[1] and len(manifest[1]) == 64, manifest
        assert [page["Name"] for page in json.loads(manifest[2])] == [
            "Ch.1/001.png", "Ch.1/002.png", "Ch.4/001.png", "Ch.4/002.png"
        ]
        assert page_maps(sha256(b"not an archive").digest()) == [(before[1], None, None)]
        assert evidence["PageCount"] == 4 and [(row["Path"], row["FirstPage"], row["LastPage"]) for row in evidence["Folders"]] == [
            ("Ch.1", 0, 1), ("Ch.4", 2, 3)], evidence
        assert json.loads(observations(sha256(b"not an archive").digest())[0][3])["State"] == 2
        loose_evidence, = read("""SELECT evidence FROM structure_archive_extraction e JOIN structure_current_path_snapshot s
            ON e.content_id = s.observed_content_id WHERE s.relative_path = 'Loose Series'""")
        assert json.loads(loose_evidence[0])["Structure"]["PageLabels"][0]["Span"] == {"FirstPage": 0, "LastPage": 1}

        # The reusable evidence is past the first batch. Reject a redundant attempt to publish it.
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
            (content_id,) = db.execute("SELECT id FROM library_content WHERE sha256 = ?", (digest,)).fetchone()
            assert int(content_id, 16) > 520
            db.executemany("INSERT INTO library_content (id, sha256) VALUES (?, ?)", [
                (f"{index:032x}", sha256(f"Batch padding {index}".encode()).digest()) for index in range(1, 521)])
            db.execute(f"""
                CREATE TRIGGER verify_cross_batch_evidence_reuse BEFORE INSERT ON structure_archive_extraction
                WHEN NEW.content_id = '{content_id}'
                BEGIN
                    SELECT RAISE(ABORT, 'The scan should reuse existing evidence from a subsequent batch');
                END;
                """)
        owner.scan(root)
        owner.scan(import_root, full=True)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
            db.execute("DROP TRIGGER verify_cross_batch_evidence_reuse")
        assert observations(digest) == [before] and paths(digest) == initial_paths
        assert page_maps(digest) == [manifest]

        # A different page-order revision cannot satisfy a cache lookup.
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
            db.execute("""UPDATE structure_archive_extraction SET page_revision = 99 WHERE content_id =
                (SELECT id FROM library_content WHERE sha256 = ?)""", (digest,))
        owner.scan(import_root)
        active, prior = observations(digest)
        assert active[:2] == before[:2] and json.loads(active[3]) == evidence
        assert prior[1:3] == (99, before[2])

        renamed = original.with_name("Vol.02.cbz")
        original.rename(renamed)
        owner.scan(root)
        visible = paths(digest)
        assert {row[0] for row in visible} == {copy.name, renamed.relative_to(primary).as_posix()}
        assert read("SELECT live_file_id FROM structure_path_snapshot WHERE id = ?", (initial_paths[1][1],)) == [(None,)]
        assert observations(digest) == [active, prior]

        # Let hashing finish the changed path, then replace its bytes while a
        # later file is being hashed. Carry its mtime and size across replacement.
        # Use a second change from previously unseen bytes to verify that the
        # discarded attempt does not publish even its new staged extraction.
        discarded = write_bundle(renamed, 2)
        replacement = fixture / "replacement.cbz"
        new_digest = write_bundle(replacement, 3)
        old = renamed.stat()
        assert replacement.stat().st_size == old.st_size
        os.utime(replacement, ns=(old.st_atime_ns, old.st_mtime_ns))
        slow = primary / "z-scan-race.pdf"
        with slow.open("wb") as stream:
            stream.truncate(1024 ** 3)  # Same observation window as the archive-pair test.
        with during_hashing(owner, root, slow):
            os.replace(replacement, renamed)
        finished = wait_for_scan(owner, root, lambda item: item["state"] not in {"queued", "scanning"})
        assert finished["state"] == "complete" and finished["lastScan"]["processedFiles"] == 4, finished
        first_total = finished["lastScan"]["totalBytes"]
        assert finished["lastScan"]["bytesRead"] == first_total + renamed.stat().st_size, finished
        new, = observations(new_digest)
        assert json.loads(new[3])["Folders"][0]["Path"] == "Ch.3"
        new_path, = paths(new_digest)
        assert new_path[2] == 2 and new_path[0] == renamed.relative_to(primary).as_posix(), new_path
        assert observations(discarded) == [] and paths(discarded) == [] and page_maps(discarded) == []
        assert [page["Name"] for page in json.loads(page_maps(new_digest)[0][2])][:2] == [
            "Ch.3/001.png", "Ch.3/002.png"
        ]
        assert [row[0] for row in paths(digest)] == [copy.name]
        assert read("SELECT archive_entry FROM library_series_cover WHERE relative_path = ?",
                    (renamed.relative_to(primary).as_posix(),)) == [("Ch.3/001.png",)]

        # An arrival outside the changed archive's group requires a fresh discovery.
        replacement = fixture / "replacement-with-arrival.cbz"
        fallback_digest = write_bundle(replacement, 0)
        old = renamed.stat()
        replacement_size = replacement.stat().st_size
        os.utime(replacement, ns=(old.st_atime_ns, old.st_mtime_ns))
        arrival = fixture / "new-arrival.cbz"
        arrival_digest = write_bundle(arrival, 7)
        arrival_size = arrival.stat().st_size
        with during_hashing(owner, root, slow) as still_published:
            assert still_published["fileCount"] == 4, still_published
            os.replace(arrival, primary / arrival.name)
            os.replace(replacement, renamed)
        finished = wait_for_scan(owner, root, lambda item: item["state"] not in {"queued", "scanning"})
        assert finished["state"] == "complete" and finished["lastScan"]["processedFiles"] == 5, finished
        final_total = first_total - old.st_size + replacement_size + arrival_size
        assert finished["lastScan"]["bytesRead"] == first_total + replacement_size + final_total, finished
        assert [row[0] for row in paths(fallback_digest)] == [renamed.relative_to(primary).as_posix()]
        assert [row[0] for row in paths(arrival_digest)] == [arrival.name]
        assert read("SELECT archive_entry FROM library_series_cover WHERE relative_path = ?",
                    (renamed.relative_to(primary).as_posix(),)) == [("Ch.0/001.png",)]

        # An archive already hashed by the scan loses its cached evidence while it reads a later file.
        import_only = intake / "Concurrent Cache Reset Ch.05.cbz"
        reset_digest = write_bundle(import_only, 5)
        owner.scan(import_root)
        assert len(observations(reset_digest)) == 1
        copyfile(import_only, primary / import_only.name)
        with during_hashing(owner, root, slow):
            with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
                result = db.execute("""DELETE FROM structure_archive_extraction
                    WHERE content_id = (SELECT id FROM library_content WHERE sha256 = ?)""", (reset_digest,))
                assert result.rowcount == 1
        finished = wait_for_scan(owner, root, lambda item: item["state"] not in {"queued", "scanning"})
        assert finished["state"] == "complete", finished
        assert len(observations(reset_digest)) == 1 and len(paths(reset_digest)) == 2
        assert read("PRAGMA foreign_key_check") == []
        reader_token = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
        verify_reader_loads_pages_on_demand(owner, Browser(address), root, primary, reader_token)
    print("T05 passed: scoped extraction, file reuse and replacement, and reader verification on both clients.", flush=True)


def verify_archive_pair_checkpoint(executable, fixture):
    media, data = fixture / "pair-media", fixture / "pair-data"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    marker = primary / "00 Existing.cbz"
    write_bundle(marker, 1)
    first = primary / "01 Archive Vol.1.cbr"
    duplicate = primary / "02 Duplicate Vol.1.cbr"
    changed = primary / "03 Changing Vol.1.cbr"
    slow = primary / "04 Large Vol.1.cbr"
    archive = stored_rar([("1.png", synthetic_png(1, 2, 3))], rar5=True, solid=True).ljust(1024 ** 2, b"\0")
    old = stored_rar([("1.png", synthetic_png(4, 5, 6))], rar5=True, solid=True).ljust(len(archive), b"\0")
    replacement = stored_rar([("1.png", synthetic_png(7, 8, 9))], rar5=True, solid=True).ljust(len(archive), b"\0")
    password = uuid4().hex

    def hashing_pair(item):
        progress = item["scanProgress"] or {}
        return progress.get("phase") == "hashing" and progress["processedFiles"] >= 3 and progress["bytesRead"] >= 64 * 1024 ** 2

    with start_app(executable, data, media, password) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        root = next(item["id"] for item in owner.roots() if Path(item["path"]).name == "primary")
        route = f"{LIBRARY_ROOTS}/{root}/scan"
        owner.scan(root)
        first.write_bytes(archive)
        duplicate.write_bytes(archive)
        changed.write_bytes(old)
        with slow.open("wb") as file:
            file.write(archive)
            file.truncate(1024 ** 3)
        token = owner.csrf()
        owner.request(route + "?full=true", 202, method="POST", token=token)
        wait_for_scan(owner, root, hashing_pair)
        owner.request(route + "/pause", 202, method="POST", token=token)
        paused = wait_for_scan(owner, root, lambda item: item["state"] == "paused")
        assert paused["fileCount"] == 1 and paused["scanProgress"]["processedFiles"] >= 3, paused

    stamp = changed.stat()
    alternate = fixture / "pair-replacement.cbr"
    alternate.write_bytes(replacement)
    os.utime(alternate, ns=(stamp.st_atime_ns, stamp.st_mtime_ns))
    os.replace(alternate, changed)
    (primary / "05 Arrived after pause.cbz").write_bytes(b"not in the saved scan plan")

    with start_app(executable, data, media, None) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        assert wait_for_scan(owner, root, lambda item: item["state"] == "paused")["scanProgress"] == paused["scanProgress"]
        owner.request(route + "/resume", 202, method="POST", token=owner.csrf())
        result = wait_for_scan(owner, root, lambda item: item["state"] == "complete")
        assert result["fileCount"] == 5 and result["lastScan"]["processedFiles"] == 5, result
        if supports_quick_scan(primary):
            assert result["lastScan"]["reusedFiles"] >= 3, result
        by_name = {item["relativePath"]: item for item in owner.files(root, "?view=all")["items"]}
        assert set(by_name) == {path.name for path in (marker, first, duplicate, changed, slow)}, by_name
        assert by_name[first.name]["contentId"] == by_name[duplicate.name]["contentId"]
        assert by_name[changed.name]["sha256"] == sha256(replacement).hexdigest()
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
            assert db.execute("""SELECT count(*) FROM structure_archive_extraction e JOIN library_content c ON c.id = e.content_id
                WHERE c.sha256 = ?""", (sha256(archive).digest(),)).fetchone() == (1,)
            assert db.execute("SELECT id FROM library_content WHERE sha256 = ?", (sha256(old).digest(),)).fetchone() is None
    print("P10 passed: duplicate archive evidence, pause and restart, and changed-file revalidation.", flush=True)


def verify_retry_cover_groups(executable, fixture):
    media, data = fixture / "cover-groups-media", fixture / "cover-groups-data"
    primary = media / "primary"
    (primary / "Atlas").mkdir(parents=True)
    (primary / "Boreal").mkdir()
    (media / "archive").mkdir()
    first, remaining, source = (primary / path for path in (
        "Atlas/Atlas Vol.01.cbz", "Atlas/Atlas Vol.02.cbz", "Boreal/Boreal Vol.02.cbz"))
    (primary / "Atlas" / "cover.png").write_bytes(synthetic_png(90, 30, 10))
    for chapter, path in enumerate((first, remaining, source), 1):
        write_bundle(path, chapter)
    password = uuid4().hex

    def covers():
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
            return dict(db.execute("SELECT series_key, relative_path FROM library_series_cover"))

    def relative(path):
        return path.relative_to(primary).as_posix()

    with start_app(executable, data, media, password) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        root = next(row["id"] for row in owner.roots() if Path(row["path"]).name == "primary")

        def files():
            return {row["relativePath"]: row for row in owner.files(root, "?view=all")["items"]}

        owner.scan(root)
        before = files()
        atlas, boreal = (before[relative(path)]["seriesKey"] for path in (first, source))
        assert atlas != boreal
        for key, title in ((atlas, "Atlas"), (boreal, "Boreal")):
            owner.request(f"{LIBRARY_ROOTS}/{root}/series/{key}/metadata", 200, method="PUT", token=owner.csrf(),
                          body={"title": title, "kind": "manga"})
        assert covers()[atlas] == "Atlas/cover.png"

        incoming = fixture / "rewrite.cbz"
        copyfile(source, incoming)
        old = first.stat()
        os.utime(incoming, ns=(old.st_atime_ns, old.st_mtime_ns))
        slow = primary / "z-late.pdf"
        with slow.open("wb") as stream:
            stream.truncate(1024 ** 3)  # Same observation window as the archive-pair test.
        with during_hashing(owner, root, slow):
            os.replace(incoming, first)
        scan = wait_for_scan(owner, root, lambda row: row["state"] not in {"queued", "scanning"})
        assert scan["state"] == "complete", scan
        assert scan["lastScan"]["bytesRead"] == scan["lastScan"]["totalBytes"] + old.st_size, scan
        after = files()
        assert after[relative(first)]["seriesKey"] == boreal
        assert after[relative(first)]["contentId"] == after[relative(source)]["contentId"]
        assert after[relative(remaining)]["seriesKey"] == atlas
        repaired = covers()
        assert repaired[atlas] == relative(remaining), repaired
        owner.scan(root, full=True)
        assert files()[relative(first)]["seriesKey"] == boreal
        assert covers() == repaired
    print("P11 passed: both affected covers and the group move match a fresh full scan.", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", required=True, type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory:
        verify_scan_archive_evidence(str(args.app.resolve()), Path(directory))
        verify_archive_pair_checkpoint(str(args.app.resolve()), Path(directory))
        verify_retry_cover_groups(str(args.app.resolve()), Path(directory))
