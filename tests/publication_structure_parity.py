"""Qualify source-only structural PRs on the same indexed library and checkpoint.

Run the unchanged foundation/migration suites separately on both revisions.
This additional gate uses the base and candidate published executables on one
synthetic database, not two independent databases with unrelated generated IDs.
"""
import argparse
from contextlib import closing
from hashlib import sha256
import json
from pathlib import Path
import sqlite3
import subprocess
import tempfile
from uuid import uuid4
from zipfile import ZipFile

from foundation_smoke import (Browser, LIBRARY_ROOTS, start_app, wait_for_server,
                              synthetic_png, supports_quick_scan, verify_scan_checkpoints)


def verify_layout(base):
    def git(*args):
        return subprocess.check_output(["git", *args], text=True)

    git("diff", "--check", base, "HEAD")
    entries = [line.split("\t") for line in git("diff", "--name-status", "--find-renames=100%",
                                               base, "HEAD").splitlines()]
    tracked = git("ls-files").splitlines()
    server = "src/MangaOrganizer.Server/"
    moves = []
    for entry in entries:
        paths = entry[1:]
        if any(path.startswith(server) for path in paths):
            assert entry[0] == "R100" and len(paths) == 2, entry
            old, new = paths
            assert old.endswith(".cs") and new.startswith(server), entry
            assert Path(old).name == Path(new).name and old != new, entry
            assert old not in tracked and new in tracked, entry
            assert sum(Path(path).name == Path(new).name for path in tracked if path.startswith(server)) == 1, entry
            assert git("rev-parse", f"{base}:{old}").strip() == git("rev-parse", f"HEAD:{new}").strip(), entry
            moves.append((old, new))
        else:
            assert all(path == ".dockerignore" or path == "progress.md"
                       or path.startswith(("docs/", "tests/", ".github/workflows/"))
                       for path in paths), entry
    assert moves, "Structural parity gate must exercise source moves"
    for old, new in moves:
        # The impact manifest and progress ledger intentionally retain historical paths.
        needles = [old.removeprefix("src/"), old.removeprefix("src/").replace("/", "\\")]
        args = ["git", "grep", "-n", "-I", "-F"]
        for needle in needles:
            args += ["-e", needle]
        result = subprocess.run(args + ["--", ".", ":(exclude)docs/PUBLICATION-STRUCTURE-IMPACT.md",
                                          ":(exclude)progress.md"],
                                text=True, capture_output=True)
        assert result.returncode == 1, (old, result.returncode, result.stdout, result.stderr)
        # Explicit compile links and packaging/workflow references can use bare paths.
        result = subprocess.run(["git", "grep", "-n", "-I", "-F", "-e", Path(old).name, "--",
                                 "*.csproj", "*.props", "*.targets", "Dockerfile", ".dockerignore",
                                 "packaging/", ".github/workflows/"], text=True, capture_output=True)
        assert result.returncode == 1, (old, result.returncode, result.stdout, result.stderr)
        print(f"Verified byte-identical move: {old} -> {new}", flush=True)
    print("RF01/RF08: Git diff, blob equality, uniqueness and old-path references passed", flush=True)


def verify_indexed_library(baseline, candidate, fixture, *, qualify_source_context=False):
    media, data = fixture / "parity-media", fixture / "parity-data"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    volume = primary / "Parity Series Vol.01.cbz"
    renamed = primary / "Parity Series Volume 01.cbz"
    single = primary / "Parity Series Ch.07.cbz"
    labels = ("1", "2.5", "3")
    # Reverse insertion order to verify the existing ordered page manifest.
    with ZipFile(volume, "w") as archive:
        for i, label in reversed(list(enumerate(labels))):
            for page in (1, 0):
                archive.writestr(f"Vol.1 Ch.{label}/{page:03}.png", synthetic_png(30 + i * 2 + page, 20, 60))
    with ZipFile(single, "w") as archive:
        for page in range(3):
            archive.writestr(f"{page:03}.png", synthetic_png(80 + page, 20, 60))
    password = uuid4().hex

    def read_json(owner, url):
        return json.loads(owner.request(url, 200))

    def scan_state(owner, root):
        last = owner.scan(root)["lastScan"]
        return {field: last[field] for field in ("full", "discoveredFiles", "hashedFiles", "reusedFiles", "bytesRead")}

    def snapshot(owner, root, key):
        base = f"{LIBRARY_ROOTS}/{root}/series/{key}"
        inventory = owner.files(root, "?view=all&includeCoverage=true")["items"]
        files = {row["contentId"]: row for row in inventory}
        assert len(inventory) == len(files) == 2, inventory
        book = files[volume_id]
        standalone = files[single_id]
        result = {
            "server": str(owner.server_id()),
            "roots": sorted(row["id"] for row in owner.roots()),
            "files": {cid: {field: row[field] for field in ("id", "relativePath", "seriesKey", "sha256", "coverage")}
                      for cid, row in files.items()},
            "chapter_model": read_json(owner, base + "/chapter-model?published=true"),
            "reviewed_coverage": read_json(owner, base + f"/coverage?contentId={single_id}"),
            "chapters": read_json(owner, base + "/chapters?published=true")["items"],
            "reader_progress": read_json(owner, f"/api/reader/{single_id}")["progress"],
        }
        context = f"root={root}&series={key}&file={book['id']}"
        manifest = read_json(owner, f"/api/reader/{volume_id}?{context}&continuity=true&volume=1&chapter=2.5")
        result["volume_manifest"] = {
            "pageCount": manifest["pageCount"], "pageRevision": manifest["pageRevision"],
            "chapters": [(row["chapter"], row["firstPage"], row["lastPage"]) for row in manifest["continuity"]["chapters"]],
            "pages": [sha256(owner.request(f"/api/reader/{volume_id}/pages/{i}", 200)).hexdigest()
                      for i in range(manifest["pageCount"])],
        }
        mobile = read_json(owner, f"/api/yomi/v1/series/{root}/{key}")["chapters"]
        result["mobile"] = []
        for row in mobile:
            endpoint = f"/api/yomi/v1/chapters/{root}/{row['contentId']}"
            manifest = read_json(owner, endpoint)
            result["mobile"].append({
                **row, "manifest": manifest,
                "pages": [sha256(owner.request(endpoint + f"/pages/{i}", 200)).hexdigest()
                          for i in range(manifest["pageCount"])],
            })
        assert result["volume_manifest"]["chapters"] == [(label, i * 2, i * 2 + 1)
                                                        for i, label in enumerate(labels)], result["volume_manifest"]
        assert len(mobile) == 4 and volume_id not in {row["contentId"] for row in mobile}, mobile
        assert {row["chapter"] for row in mobile if row["contentId"] != single_id} == set(labels), mobile
        assert result["reviewed_coverage"] == [{"volume": "2", "chapter": "7"}], result["reviewed_coverage"]
        assert standalone["coverage"]["chapters"] == ["7"], standalone
        assert any(row["label"] == "7" and row["completed"] and row["preferredContentId"] == single_id
                   for row in result["chapter_model"]["items"]), result["chapter_model"]
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
            assert db.execute("PRAGMA integrity_check").fetchone() == ("ok",)
            result["scan_evidence"] = db.execute("""
                SELECT content_id, volume_hint, chapter_hint, scan_chapters, scan_chapter_source
                FROM library_file ORDER BY content_id
                """).fetchall()
            result["inferred"] = db.execute("""
                SELECT content_id, volume, chapters FROM inferred_volume_chapters ORDER BY content_id
                """).fetchall()
        return result

    with start_app(baseline, data, media, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        inventory = {row["relativePath"]: row for row in owner.files(root, "?view=all&includeCoverage=true")["items"]}
        volume_id, single_id = inventory[volume.name]["contentId"], inventory[single.name]["contentId"]
        key = inventory[volume.name]["seriesKey"]
        assert inventory[single.name]["seriesKey"] == key
        base = f"{LIBRARY_ROOTS}/{root}/series/{key}"
        owner.request(base + "/metadata", 200, method="PUT", token=owner.csrf(),
                      body={"title": "Parity Series", "kind": "manga"})
        owner.request(base + "/coverage", 204, method="PUT", token=owner.csrf(),
                      body={"contentId": single_id, "volume": "2", "chapters": ["7"]})
        owner.request(f"/api/reader/{single_id}/progress", 200, method="PUT", token=owner.csrf(),
                      body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1})
        owner.request(base + "/chapter-preference", 204, method="PUT", token=owner.csrf(),
                      body={"volume": "2", "chapter": "7", "contentId": single_id})
        owner.request(base + "/chapter-progress", 204, method="PUT", token=owner.csrf(),
                      body={"volume": "2", "chapter": "7", "completed": True})
        before_scan = scan_state(owner, root)
        before = snapshot(owner, root, key)
        assert before["reader_progress"]["pageIndex"] == 1, before["reader_progress"]
        expected_reuse = 2 if supports_quick_scan(primary) else 0
        assert before_scan["reusedFiles"] == expected_reuse, before_scan

    with start_app(candidate, data, media, None) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        assert snapshot(owner, root, key) == before, "Indexed database changed on binary replacement"
        if qualify_source_context:
            other_root, = [item for item in before["roots"] if item != root]
            anonymous = Browser(url)
            anonymous.request(f"/api/yomi/v1/series/{root}/{key}", 401)
            anonymous.request(f"/api/reader/{volume_id}/pages/0", 401)
            owner.request(f"/api/yomi/v1/series/{other_root}/{key}", 404)
            owner.request(f"/api/yomi/v1/chapters/{other_root}/{volume_id}", 422)
            with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
                indexed = database.execute("""SELECT root_id, location_id, observed_content_id, relative_path, source
                    FROM structure_current_path_snapshot ORDER BY relative_path""").fetchall()
                expected = [(root.lower(), row["id"], content_id, row["relativePath"], "legacy-index")
                            for content_id, row in before["files"].items()]
                assert sorted((row[0].lower(), *row[1:]) for row in indexed) == sorted(expected), indexed
                assert database.execute("PRAGMA foreign_key_check").fetchall() == []
        after_scan = scan_state(owner, root)
        assert after_scan == before_scan, (before_scan, after_scan)
        assert snapshot(owner, root, key) == before, "Unchanged rescan changed indexed semantics"
        print("RF09: unchanged indexed database, coverage, IDs, preferences, progress, page bytes and reuse passed", flush=True)

        volume.rename(renamed)
        moved_scan = scan_state(owner, root)
        assert moved_scan["discoveredFiles"] == 2, moved_scan
        assert moved_scan["reusedFiles"] == (1 if expected_reuse else 0), moved_scan
        after = snapshot(owner, root, key)
        assert after["files"][volume_id]["relativePath"] == renamed.name
        if qualify_source_context:
            with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
                history = database.execute("""SELECT relative_path, source FROM structure_path_snapshot
                    WHERE observed_content_id = ? ORDER BY source""", (volume_id,)).fetchall()
                assert history == [(volume.name, "legacy-index"), (renamed.name, "scan")], history
                assert database.execute("SELECT relative_path FROM structure_current_path_snapshot WHERE observed_content_id = ?", (volume_id,)).fetchall() == [(renamed.name,)]
                assert database.execute("SELECT relative_path FROM structure_current_path_snapshot WHERE observed_content_id = ?", (single_id,)).fetchall() == [(single.name,)]
            print("T03C: root/reader authorization, exact upgrade provenance and moved-source invalidation passed", flush=True)
        # Paths, physical location IDs and display titles can legitimately reflect the rename.
        # Compare all other previously captured fields and exact slice IDs/page bytes.
        before["files"][volume_id]["relativePath"] = renamed.name
        before["files"][volume_id]["id"] = after["files"][volume_id]["id"]
        for result in (before, after):
            for row in result["mobile"]:
                row.pop("title")
            # Legacy catalog rows may include display paths; stable semantic chapter state is in chapter_model.
            result.pop("chapters")
        assert after == before, "Rename changed content identity, coverage, canonical state or page sequence"
        print("RF09: rename retained content, chapter IDs, reviewed state, preferences and virtual pages", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base-ref", required=True)
    parser.add_argument("--baseline", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    args = parser.parse_args()
    verify_layout(args.base_ref)
    with tempfile.TemporaryDirectory() as directory:
        fixture = Path(directory)
        verify_indexed_library(str(args.baseline.resolve()), str(args.candidate.resolve()), fixture)
        verify_scan_checkpoints(str(args.baseline.resolve()), fixture, resume_executable=str(args.candidate.resolve()))
    print("RF09: paused baseline checkpoint resumed by candidate; existing rename and queued review assertions passed", flush=True)


if __name__ == "__main__":
    main()
