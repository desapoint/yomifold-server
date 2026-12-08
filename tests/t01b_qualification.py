"""T01B cross-revision qualification: keep durable state, not fabricated labels.

Run against the exact PR base and candidate binaries with one synthetic database.
Uses existing browser/scan helpers. No production data, provider calls or migrations
are simulated: the baseline and candidate apply their real migration chains.
"""
import argparse
from contextlib import closing
from hashlib import sha256
import json
from pathlib import Path
import sqlite3
import tempfile
import time
from statistics import median
from urllib.parse import urlencode
from uuid import uuid4
from zipfile import ZipFile

from foundation_smoke import Browser, LIBRARY_ROOTS, declare_chapter, start_app, wait_for_server, synthetic_png


# These are authoritative state, not derived caches. Compare exact rows including
# IDs, timestamps, inherited state, owner IDs, preferences and mapping history.
STATE_TABLES = (
    "canonical_chapter", "canonical_chapter_state", "canonical_chapter_mapping",
    "chapter_mapping_history", "chapter_mapping_exclusion", "chapter_automatic_mapping",
    "catalog_work", "catalog_work_alias", "catalog_work_redirect", "reading_progress",
    "reading_progress_event", "volume_completion", "chapter_volume_link",
    "content_chapter", "edition_volume_manifest", "edition_volume_release",
)


def read_json(owner, url):
    return json.loads(owner.request(url, 200))


def put(owner, url, body, status=204):
    return owner.request(url, status, method="PUT", token=owner.csrf(), body=body)


def write_book(path, color):
    with ZipFile(path, "w") as archive:
        for page in range(3):
            archive.writestr(f"{page:03}.png", synthetic_png(color, 40 + page, 71))


def durable_state(data):
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
        assert db.execute("PRAGMA integrity_check").fetchone() == ("ok",)
        assert db.execute("PRAGMA foreign_key_check").fetchall() == []
        return {name: sorted(db.execute(f'SELECT * FROM "{name}"').fetchall(), key=repr)
                for name in STATE_TABLES}


def version(data):
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
        return db.execute("SELECT MAX(version) FROM schema_migration").fetchone()[0]


def verify_upgrade(baseline, candidate, fixture, evidence):
    media, data = fixture / "media", fixture / "data"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    title = "T01B Upgrade Fixture"
    english = primary / f"{title} Ch.01 [English].cbz"
    french = primary / f"{title} Ch.01 [French].cbz"
    duplicate = primary / f"{title} Ch.01 [English] (Copy).cbz"
    second = primary / f"{title} Ch.02.cbz"
    removed = primary / f"{title} Ch.08.cbz"
    for number, path in enumerate((english, french, second, removed)):
        write_book(path, 30 + number)
    duplicate.write_bytes(english.read_bytes())
    password = uuid4().hex

    def models(owner, url):
        return {row["id"]: row for row in read_json(owner, url + "/chapter-model?published=true&limit=100")["items"]}

    def list_chapters(owner, url, suffix=""):
        return read_json(owner, url + "/chapters?published=true&limit=100" + suffix)

    def content_snapshot(owner, content):
        path = f"/api/reader/{content}"
        manifest = read_json(owner, path)
        return {"progress": manifest["progress"], "pageRevision": manifest["pageRevision"],
                "pages": [sha256(owner.request(path + f"/pages/{index}", 200)).hexdigest()
                          for index in range(manifest["pageCount"])]}

    def mobile_snapshot(owner, root, key):
        return read_json(owner, f"/api/yomi/v1/series/{root}/{key}")["chapters"]

    def summary(owner, url):
        return read_json(owner, url + "/details?published=true")["chapterSummary"]

    def card(owner, root):
        return owner.series(root, "?" + urlencode({"view": "library", "search": title,
                                                  "includeReading": "true"}))["items"][0]["readingProgress"]

    with start_app(baseline, data, media, password) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        files = {row["relativePath"]: row for row in owner.files(root, "?limit=100")["items"]}
        english_id = files[english.name]["contentId"]
        assert files[duplicate.name]["contentId"] == english_id
        assert files[french.name]["contentId"] != english_id
        removed_id = files[removed.name]["contentId"]
        key = files[english.name]["seriesKey"]
        url = f"{LIBRARY_ROOTS}/{root}/series/{key}"
        put(owner, url + "/metadata", {"title": title, "kind": "manga", "totalChapters": 8,
                                       "totalVolumes": 2, "status": "RELEASING"}, 200)
        put(owner, url + "/chapter-volume", {"chapter": "2", "volume": "2"})
        put(owner, url + "/chapter-preference?published=true", {"chapter": "1", "contentId": english_id})
        put(owner, url + "/chapter-preference?published=true", {"chapter": "8", "contentId": removed_id})
        for label, completed in (("1", True), ("6", True), ("7", False), ("8", True)):
            put(owner, url + "/chapter-progress?published=true", {"chapter": label, "completed": completed})
        put(owner, f"/api/reader/{english_id}/progress", {"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1}, 200)
        refs = models(owner, url)
        old = {label: next(row for row in refs.values() if row["label"] == label and row["id"] == row["canonicalId"])
               for label in ("1", "6", "7", "8")}
        mapping = {"referenceId": old["7"]["id"], "expectedId": old["7"]["id"], "canonicalId": old["6"]["id"]}
        preview = json.loads(owner.request(url + "/chapter-model/preview?published=true", 200, method="POST",
                                           token=owner.csrf(), body=mapping))
        put(owner, url + "/chapter-model?published=true", {**mapping, "revision": preview["revision"]})
        assert models(owner, url)[old["6"]["id"]]["completionConflict"]
        removed.unlink()
        owner.scan(root)
        before_model = models(owner, url)
        before_catalog = list_chapters(owner, url)
        assert before_catalog["total"] >= 8, before_catalog
        assert before_model[old["8"]["id"]]["completed"] is True
        before_reader = content_snapshot(owner, english_id)
        before_mobile = mobile_snapshot(owner, root, key)
        before_card = card(owner, root)

    before_version = version(data)
    assert before_version == 81, before_version
    # A synthetic second owner row in the real baseline schema tests projection
    # isolation without inventing a multi-user HTTP feature in this single-owner server.
    # The second owner must not cause the authenticated owner's chapter 2 to read.
    other_owner = str(uuid4())
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
        second_ref = next(row for row in before_model.values() if row["label"] == "2")
        db.execute("INSERT INTO canonical_chapter_state(owner_id, chapter_id, imported_completed) VALUES (?, ?, 1)",
                   (other_owner, second_ref["canonicalId"]))
        assert db.execute("SELECT COUNT(*) FROM cover_reading_summary").fetchone()[0] > 0
    before_db = durable_state(data)

    with start_app(candidate, data, media, None) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        assert version(data) == 82, version(data)
        assert durable_state(data) == before_db, "Migration changed authoritative state"
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
            assert db.execute("SELECT COUNT(*) FROM chapter_publication_declaration").fetchone() == (0,)
            assert db.execute("SELECT COUNT(*) FROM cover_reading_summary").fetchone() == (0,)
        after_model = models(owner, url)
        assert {id_: {k: v for k, v in row.items() if k != "publicationEvidence"}
                for id_, row in after_model.items()} == before_model, (before_model, after_model)
        assert after_model[old["8"]["id"]]["publicationEvidence"] == "history-only"
        assert after_model[old["6"]["id"]]["completionConflict"]
        assert content_snapshot(owner, english_id) == before_reader
        assert mobile_snapshot(owner, root, key) == before_mobile
        active = list_chapters(owner, url)
        assert active["total"] == 2 and {row["chapter"] for row in active["items"]} == {"1", "2"}, active
        assert read_json(owner, url + "/chapters?published=true&availability=missing")["total"] == 0
        assert read_json(owner, url + "/chapters?published=true&availability=multiple")["total"] == 1
        assert {row["chapter"]: row["completed"] for row in active["items"]} == {"1": True, "2": False}, active
        before_activation = summary(owner, url)
        assert before_activation["identifiedChapterCount"] == before_activation["ownedChapterCount"] == 2
        assert before_activation["readChapterCount"] == 1 and before_activation["historicalReadCount"] >= 1
        assert before_activation["reportedChapterCount"] == 8
        after_card = card(owner, root)
        evidence["upgrade"] = {"beforeVersion": before_version, "afterVersion": version(data),
                               "beforeCatalog": before_catalog, "afterCatalog": active,
                               "beforeCard": before_card, "afterCard": after_card,
                               "summary": before_activation,
                               "preservedStateRows": {table: len(rows) for table, rows in before_db.items()}}
        print("E12/E18: exact baseline-to-candidate state, reader bytes, mobile IDs and owner isolation passed", flush=True)

        preview = declare_chapter(owner, url, "8")
        assert preview["referenceId"] == old["8"]["id"], preview
        activated = list_chapters(owner, url, "&availability=missing")
        assert activated["total"] == 1 and activated["items"][0]["chapterId"] == old["8"]["id"], activated
        assert activated["items"][0]["completed"]
        assert summary(owner, url)["identifiedChapterCount"] == 3
        declare_chapter(owner, url, "8", active=False)
        assert summary(owner, url)["identifiedChapterCount"] == 2
        assert models(owner, url)[old["8"]["id"]]["completed"]
        assert models(owner, url)[old["8"]["id"]]["publicationEvidence"] == "history-only"
        assert content_snapshot(owner, english_id) == before_reader
        put(owner, url + "/metadata?published=true", {"title": title, "kind": "manga", "totalChapters": 1,
                                                      "totalVolumes": 2, "status": "FINISHED"}, 200)
        assert summary(owner, url)["identifiedChapterCount"] == 2
        assert summary(owner, url)["reportedChapterCount"] == 1
        assert card(owner, root)["status"] == "reading"
        owner.scan(root)
        assert {row["chapter"]: row["chapterId"] for row in list_chapters(owner, url)["items"]} == {
            row["chapter"]: row["chapterId"] for row in active["items"]}
        print("E06/E08/E12/E14/E16/E18: declarations, aliases, count refresh and rescan assertions passed", flush=True)

        offline = media / "offline"
        primary.rename(offline)
        try:
            owner.scan(root, "unavailable")
            unavailable = summary(owner, url)
            assert unavailable["identifiedChapterCount"] == unavailable["ownedChapterCount"] == 2, unavailable
            assert unavailable["readableChapterCount"] == 0 and unavailable["knownMissingChapterCount"] == 0, unavailable
            assert unavailable["unavailableChapterCount"] == 2, unavailable
            evidence["offline"] = unavailable
        finally:
            offline.rename(primary)
        owner.scan(root)
        restored = summary(owner, url)
        assert restored["readableChapterCount"] == 2 and restored["unavailableChapterCount"] == 0, restored
        assert content_snapshot(owner, english_id) == before_reader
        assert mobile_snapshot(owner, root, key) == before_mobile
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
            assert db.execute("SELECT imported_completed FROM canonical_chapter_state WHERE owner_id = ?",
                              (other_owner,)).fetchall() == [(1,)]
        print("E15/E18: offline/re-add and private synthetic owner state assertions passed", flush=True)


def benchmark(executable, fixture, count):
    media, data = fixture / "media", fixture / "data"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    for index in range(count):
        # Separate folders preserve series grouping, and unique bytes prevent false
        # duplicate identities. These are deliberately simple, tiny archives.
        folder = primary / f"Bench Work {index:03}"
        folder.mkdir()
        write_book(folder / "Ch.01.cbz", index % 200 + 10)
    password = uuid4().hex
    with start_app(executable, data, media, password) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        series = owner.series(root, "?limit=100")
        assert series["total"] == count, series["total"]
        for row in series["items"]:
            put(owner, f"{LIBRARY_ROOTS}/{root}/series/{row['key']}/metadata",
                {"title": row["title"], "kind": "manga", "totalChapters": 1}, 200)
        cases = {"broad": "?view=library&minAvailableChapters=1&limit=10",
                 "selective": "?view=library&minAvailableChapters=1&search=" + series["items"][0]["title"].replace(" ", "+") + "&limit=10"}
        results = {}
        for name, query in cases.items():
            durations = []
            expected = count if name == "broad" else 1
            for attempt in range(4):
                start = time.perf_counter()
                rows = owner.series(root, query)
                elapsed = time.perf_counter() - start
                assert rows["total"] == expected, (name, rows)
                if attempt:
                    durations.append(elapsed)
            results[name] = {"total": expected, "seconds": durations, "medianSeconds": median(durations)}
        return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    baseline, candidate = str(args.baseline.resolve()), str(args.candidate.resolve())
    evidence = {}
    with tempfile.TemporaryDirectory() as directory:
        fixture = Path(directory)
        try:
            verify_upgrade(baseline, candidate, fixture / "upgrade", evidence)
            evidence["performance"] = {
                "series": 60, "baseline": benchmark(baseline, fixture / "baseline-bench", 60),
                "candidate": benchmark(candidate, fixture / "candidate-bench", 60),
            }
            print("Filter benchmark (synthetic, seconds):", json.dumps(evidence["performance"]), flush=True)
        finally:
            args.output.write_text(json.dumps(evidence, indent=2, sort_keys=True) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
