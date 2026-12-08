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
    title = "Upgrade Evidence Fixture"
    english = primary / f"{title} Ch.01 [English].cbz"
    french = primary / f"{title} Ch.01 [French].cbz"
    duplicate = english.with_name(english.name + ".cbz")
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
        assert version(data) == 83, version(data)
        assert durable_state(data) == before_db, "Migration changed authoritative state"
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
            assert db.execute("SELECT COUNT(*) FROM chapter_publication_declaration").fetchone() == (0,)
            assert db.execute("SELECT COUNT(*) FROM chapter_availability_summary").fetchone() == (0,)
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


def verify_catalog(executable, fixture, evidence):
    """Focused E03/E06/E07: exact labels, release identity, and unresolved scope."""
    media, data = fixture / "media", fixture / "data"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    for number in range(1, 11):
        for language, color in (("English", 30 + number), ("French", 50 + number)):
            book = primary / f"Language Evidence Ch.{number:02} [{language}].cbz"
            write_book(book, color)
            book.with_name(book.name + ".cbz").write_bytes(book.read_bytes())
    for number in range(1, 8):
        write_book(primary / f"Fraction Evidence Ch.{number:02}.cbz", 80 + number)
    for volume in (1, 2):
        write_book(primary / f"Reset Evidence Vol.{volume:02}.cbz", 110 + volume)
    for number in (1, 2, 4, 5):
        write_book(primary / f"Gap Evidence Ch.{number:02}.cbz", 130 + number)
    password = uuid4().hex
    with start_app(executable, data, media, password) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)

        def register(title, count, volumes=None):
            (series,) = owner.series(root, "?" + urlencode({"search": title}))["items"]
            url = f"{LIBRARY_ROOTS}/{root}/series/{series['key']}"
            put(owner, url + "/metadata", {"title": title, "kind": "manga",
                "totalChapters": count, "totalVolumes": volumes, "status": "RELEASING"}, 200)
            files = owner.files(root, "?" + urlencode({"view": "library", "search": title, "limit": 100}))["items"]
            return url, {Path(row["relativePath"]).name: row for row in files}

        def catalog(url, query=""):
            return read_json(owner, url + "/chapters?published=true&limit=100" + query)

        def summary(url):
            return read_json(owner, url + "/details?published=true")["chapterSummary"]

        def ending(row):
            return read_json(owner, f"/api/reader/{row['contentId']}/ending?file={row['id']}")

        def manifest(url, edition, volume, labels, content_ids, absolute=False, full=None):
            change = {"edition": edition, "volume": volume, "chapters": labels,
                      "contentIds": content_ids, "absoluteNumbering": absolute}
            if full:
                change["fullVolumeContentId"] = full
            put(owner, url + "/edition-volumes?published=true", change)

        # E03: seven integer files and one reviewed fractional missing label.
        fraction, files = register("Fraction Evidence", 8)
        initial = summary(fraction)
        assert initial["identifiedChapterCount"] == 7 and initial["knownMissingChapterCount"] == 0, initial
        manifest(fraction, "Absolute reviewed", "1", ["1-6", "6.5", "7"], [], absolute=True)
        identified = summary(fraction)
        assert identified["identifiedChapterCount"] == 8 and identified["ownedChapterCount"] == 7, identified
        assert identified["knownMissingChapterCount"] == 1 and identified["highestObservedChapterLabel"] == "7", identified
        missing = catalog(fraction, "&availability=missing")
        assert missing["total"] == 1 and missing["items"][0]["chapter"] == "6.5", missing
        gap = ending(files["Fraction Evidence Ch.06.cbz"])
        assert gap["gap"] and gap["next"]["chapter"] == "7", gap
        assert [row["chapter"] for row in gap["missingChapterLabels"]] == ["6.5"], gap
        assert gap["missingChapters"] == [] and gap["possibleChapterGaps"] == [], gap
        # E11: update the same ordered reviewed manifest, keeping the exact fractional ID.
        manifest(fraction, "Absolute reviewed", "1", ["1-6", "6.5", "7", "Extra: Afterword"], [], absolute=True)
        tail = ending(files["Fraction Evidence Ch.07.cbz"])
        assert tail["next"] is None and [row["chapter"] for row in tail["missingChapterLabels"]] == ["Extra: Afterword"], tail
        assert tail["missingChapters"] == [] and tail["unplacedMissingChapterLabels"] == []
        assert catalog(fraction, "&search=6.5")["items"][0]["chapterId"] == missing["items"][0]["chapterId"]
        evidence["E03_E11"] = {"before": initial, "after": identified, "fractionalGap": gap, "namedTail": tail}
        print("E03/E11: summary, missing filter, decimal gap, reviewed named ordering", flush=True)

        # E06: forty physical locations, twenty different contents, ten logical chapters.
        language, files = register("Language Evidence", 10)
        assert len(files) == 40 and len({row["contentId"] for row in files.values()}) == 20
        rows = catalog(language, "&availability=multiple")
        assert rows["total"] == 10 and all(row["readableFiles"] == 2 for row in rows["items"]), rows
        preferred = files["Language Evidence Ch.01 [French].cbz"]["contentId"]
        english = files["Language Evidence Ch.01 [English].cbz"]["contentId"]
        put(owner, language + "/chapter-preference?published=true", {"chapter": "1", "contentId": preferred})
        put(owner, f"/api/reader/{english}/progress", {"updateId": str(uuid4()), "baseRevision": 0,
                                                       "pageIndex": 2, "completed": True}, 200)
        after = catalog(language)
        assert after["total"] == 10 and sum(row["completed"] for row in after["items"]) == 1, after
        assert after["items"][0]["preferredContentId"] == preferred
        assert read_json(owner, f"/api/reader/{preferred}")["progress"]["revision"] == 0
        languages = summary(language)
        assert languages["identifiedChapterCount"] == 10 and languages["readChapterCount"] == 1, languages
        evidence["E06"] = {"locations": len(files), "contents": 20, "summary": languages,
                           "preferred": preferred}
        print("E06: duplicate locations and translations preserve preference and independent positions", flush=True)

        # E07: volume-local reset labels are distinct. A third unowned edition
        # claiming the same tuple is reviewable, not a third identified chapter.
        reset, files = register("Reset Evidence", 2, 2)
        for volume in ("1", "2"):
            asset = files[f"Reset Evidence Vol.{int(volume):02}.cbz"]["contentId"]
            manifest(reset, "Reset " + volume, volume, ["1"], [asset], full=asset)
        local = catalog(reset)
        assert local["total"] == 2, local
        assert len({row["chapterId"] for row in local["items"]}) == 2, local
        assert summary(reset)["identifiedChapterCount"] == 2
        manifest(reset, "Unresolved alternate", "1", ["1"], [])
        review = read_json(owner, reset + "/chapter-model?published=true&limit=100")["items"]
        alternate = next(row for row in review if row["edition"] == "Unresolved alternate")
        assert alternate["publicationEvidence"] == "unresolved", alternate
        disputed = summary(reset)
        assert disputed["identifiedChapterCount"] == 2 and disputed["unresolvedChapterCount"] >= 1, disputed
        put(owner, reset + "/chapter-declaration", {"chapter": "1", "active": True, "revision": "0" * 64}, 409)
        owner.request(reset + "/chapter-declaration/preview", 409, method="POST", token=owner.csrf(),
                      body={"chapter": "1", "active": True})
        canonical = next(row for row in local["items"] if row["volume"] == "1")["chapterId"]
        mapping = {"referenceId": alternate["id"], "expectedId": alternate["canonicalId"], "canonicalId": canonical}
        impact = json.loads(owner.request(reset + "/chapter-model/preview?published=true", 200,
                                          method="POST", token=owner.csrf(), body=mapping))
        put(owner, reset + "/chapter-model?published=true", {**mapping, "revision": impact["revision"]})
        resolved = summary(reset)
        assert resolved["identifiedChapterCount"] == 2 and resolved["unresolvedChapterCount"] == 0, resolved
        assert {row["chapterId"] for row in catalog(reset)["items"]} == {row["chapterId"] for row in local["items"]}
        evidence["E07"] = {"beforeReview": disputed, "afterReview": resolved}
        print("E07: scoped reset identities and explicit crosswalk", flush=True)

        # E09: possible numeric gap becomes confirmed only on declaration.
        gap_url, files = register("Gap Evidence", 5)
        source = files["Gap Evidence Ch.02.cbz"]
        possible = ending(source)
        assert possible["possibleChapterGaps"] == [{"first": 3, "last": 3}]
        assert possible["missingChapterLabels"] == [] and summary(gap_url)["knownMissingChapterCount"] == 0
        declare_chapter(owner, gap_url, "3")
        confirmed = ending(source)
        assert confirmed["missingChapters"] == [{"first": 3, "last": 3}], confirmed
        assert confirmed["possibleChapterGaps"] == [] and summary(gap_url)["knownMissingChapterCount"] == 1
        final = ending(files["Gap Evidence Ch.05.cbz"])
        assert final["next"] is None and final["missingChapters"] == [] and final["coverageUnknown"]
        evidence["E09"] = {"possible": possible, "confirmed": confirmed, "tail": final}
        print("E09: no count-generated missing or terminal labels", flush=True)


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
    parser.add_argument("--mode", choices=("upgrade", "catalog", "benchmark", "all"), default="all")
    args = parser.parse_args()
    baseline, candidate = str(args.baseline.resolve()), str(args.candidate.resolve())
    evidence = {}
    with tempfile.TemporaryDirectory() as directory:
        fixture = Path(directory)
        try:
            if args.mode in ("upgrade", "all"):
                verify_upgrade(baseline, candidate, fixture / "upgrade", evidence)
            if args.mode in ("catalog", "all"):
                verify_catalog(candidate, fixture / "catalog", evidence)
            if args.mode in ("benchmark", "all"):
                evidence["performance"] = {
                    "series": 60, "baseline": benchmark(baseline, fixture / "baseline-bench", 60),
                    "candidate": benchmark(candidate, fixture / "candidate-bench", 60),
                }
                print("Filter benchmark (synthetic, seconds):", json.dumps(evidence["performance"]), flush=True)
        finally:
            args.output.write_text(json.dumps(evidence, indent=2, sort_keys=True) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
