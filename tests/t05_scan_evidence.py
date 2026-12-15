"""Check T05 against the packaged scanner and its published SQLite inventory."""
import argparse
from contextlib import closing
from hashlib import sha256
import json
import os
from pathlib import Path
import sqlite3
import tempfile
import time
from uuid import uuid4
from zipfile import ZipFile, ZipInfo

from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, synthetic_png, verify_reader_loads_pages_on_demand, wait_for_server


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

        owner.scan(root)
        owner.scan(import_root, full=True)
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
            stream.truncate(384 * 1024 ** 2)
        owner.request(f"{LIBRARY_ROOTS}/{root}/scan?full=true", 202, method="POST", token=owner.csrf())

        def wait_for(predicate):
            deadline = time.monotonic() + 45
            while time.monotonic() < deadline:
                current = next(item for item in owner.roots() if item["id"] == root)
                if predicate(current):
                    return current
                time.sleep(0.01)
            raise AssertionError(current)

        wait_for(lambda item: (item["scanProgress"] or {}).get("phase") == "hashing"
                 and item["scanProgress"].get("currentPath") == slow.name)
        os.replace(replacement, renamed)
        finished = wait_for(lambda item: item["state"] not in {"queued", "scanning"})
        assert finished["state"] == "complete" and finished["lastScan"]["processedFiles"] == 4, finished
        new, = observations(new_digest)
        assert json.loads(new[3])["Folders"][0]["Path"] == "Ch.3"
        new_path, = paths(new_digest)
        assert new_path[2] == 2 and new_path[0] == renamed.relative_to(primary).as_posix(), new_path
        assert observations(discarded) == [] and paths(discarded) == [] and page_maps(discarded) == []
        assert [page["Name"] for page in json.loads(page_maps(new_digest)[0][2])][:2] == [
            "Ch.3/001.png", "Ch.3/002.png"
        ]
        assert [row[0] for row in paths(digest)] == [copy.name]
        assert read("PRAGMA foreign_key_check") == []
        reader_token = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
        verify_reader_loads_pages_on_demand(owner, Browser(address), root, primary, reader_token)
    print("T05 passed: scoped extraction, file reuse and replacement, and reader verification on both clients.", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", required=True, type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory:
        verify_scan_archive_evidence(str(args.app.resolve()), Path(directory))
