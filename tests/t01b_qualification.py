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


def write_book(path, color, marker=None):
    with ZipFile(path, "w") as archive:
        for page in range(3):
            archive.writestr(f"{page:03}.png", synthetic_png(color, 40 + page, 71))
        if marker is not None:
            archive.comment = str(marker).encode()


def durable_state(data):
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
        assert db.execute("PRAGMA integrity_check").fetchone() == ("ok",)
        assert db.execute("PRAGMA foreign_key_check").fetchall() == []
        return {name: sorted(db.execute(f'SELECT * FROM "{name}"').fetchall(), key=repr)
                for name in STATE_TABLES}


def version(data):
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
        return db.execute("SELECT MAX(version) FROM schema_migration").fetchone()[0]


AVAILABILITY_FIELDS = {
    "identifiedChapterCount": "identified_count", "ownedChapterCount": "owned_count",
    "readableChapterCount": "readable_count", "knownMissingChapterCount": "missing_count",
    "unavailableChapterCount": "unavailable_count", "unresolvedChapterCount": "unresolved_count",
}


def availability_rows(data):
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
        db.row_factory = sqlite3.Row
        rows = {(row["root_id"].lower(), row["series_key"]): dict(row)
                for row in db.execute("SELECT * FROM chapter_availability_summary")}
        assert not db.execute("""
            SELECT 1 FROM chapter_availability_dependency d
            LEFT JOIN chapter_availability_summary s ON s.id = d.summary_id
            WHERE s.id IS NULL LIMIT 1
            """).fetchone(), "orphan availability dependency"
        assert not db.execute("""
            SELECT 1 FROM chapter_availability_summary s WHERE NOT EXISTS (
                SELECT 1 FROM chapter_availability_dependency d WHERE d.summary_id = s.id)
            LIMIT 1
            """).fetchone(), "summary without invalidation dependencies"
        return rows


def cache_key(root, series):
    return (root.lower(), series)


def assert_cached_summary(owner, root, url, data, summary):
    key = url.rsplit("/", 1)[-1]
    query = "?" + urlencode({"view": "library", "seriesKey": key, "minAvailableChapters": 0, "limit": 1})
    # A concurrent writer may legitimately prevent an obsolete snapshot from
    # being persisted. Retry a few times after the preceding write has committed.
    for _ in range(4):
        filtered = owner.series(root, query)
        assert filtered["total"] == 1, filtered
        cache = availability_rows(data)
        if cache_key(root, key) in cache:
            row = cache[cache_key(root, key)]
            assert all(row[column] == summary[field] for field, column in AVAILABILITY_FIELDS.items()), (row, summary)
            assert "owner_id" not in row and "read_count" not in row
            return row
    raise AssertionError("The consistent availability snapshot was not persisted")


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
        assert version(data) == 84, version(data)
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
        assert_cached_summary(owner, root, url, data, before_activation)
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
        assert cache_key(root, key) not in availability_rows(data)
        assert_cached_summary(owner, root, url, data, summary(owner, url))
        assert owner.series(root, "?view=library&availability=missing")["total"] == 1
        declare_chapter(owner, url, "8", active=False)
        assert cache_key(root, key) not in availability_rows(data)
        assert summary(owner, url)["identifiedChapterCount"] == 2
        assert_cached_summary(owner, root, url, data, summary(owner, url))
        assert owner.series(root, "?view=library&availability=missing")["total"] == 0
        assert models(owner, url)[old["8"]["id"]]["completed"]
        assert models(owner, url)[old["8"]["id"]]["publicationEvidence"] == "history-only"
        assert content_snapshot(owner, english_id) == before_reader
        put(owner, url + "/metadata?published=true", {"title": title, "kind": "manga", "totalChapters": 1,
                                                      "totalVolumes": 2, "status": "FINISHED"}, 200)
        assert summary(owner, url)["identifiedChapterCount"] == 2
        assert summary(owner, url)["reportedChapterCount"] == 1
        assert cache_key(root, key) not in availability_rows(data)
        assert_cached_summary(owner, root, url, data, summary(owner, url))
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
            assert cache_key(root, key) not in availability_rows(data)
            assert_cached_summary(owner, root, url, data, unavailable)
            assert owner.series(root, "?view=library&availability=unknown")["total"] == 1
            assert owner.series(root, "?view=library&availability=missing")["total"] == 0
            evidence["offline"] = unavailable
        finally:
            offline.rename(primary)
        owner.scan(root)
        restored = summary(owner, url)
        assert restored["readableChapterCount"] == 2 and restored["unavailableChapterCount"] == 0, restored
        assert cache_key(root, key) not in availability_rows(data)
        assert_cached_summary(owner, root, url, data, restored)
        assert content_snapshot(owner, english_id) == before_reader
        assert mobile_snapshot(owner, root, key) == before_mobile
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
            assert db.execute("SELECT imported_completed FROM canonical_chapter_state WHERE owner_id = ?",
                              (other_owner,)).fetchall() == [(1,)]
        print("E15/E18: offline/re-add and private synthetic owner state assertions passed", flush=True)

        # E18: rename the only location of chapter 2, not a duplicate that
        # could mask loss of the renamed asset. Keep the actual physical
        # checkpoint as well as the canonical reference and reviewed volume.
        second_id = next(row["contentId"] for row in owner.files(root, "?view=library&limit=100")["items"]
                         if row["relativePath"] == second.name)
        put(owner, f"/api/reader/{second_id}/progress",
            {"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1}, 200)
        second_before = content_snapshot(owner, second_id)
        state_before = models(owner, url)
        active_before = list_chapters(owner, url)
        cache_before = assert_cached_summary(owner, root, url, data, summary(owner, url))
        renamed = second.with_name(f"{title} Ch.02 [Renamed].cbz")
        second.rename(renamed)
        owner.scan(root)
        files_after = owner.files(root, "?view=library&limit=100")["items"]
        assert not any(row["relativePath"] == second.name for row in files_after), files_after
        (renamed_file,) = [row for row in files_after if row["relativePath"] == renamed.name]
        assert renamed_file["contentId"] == second_id, renamed_file
        assert content_snapshot(owner, second_id) == second_before
        assert content_snapshot(owner, english_id) == before_reader
        assert {row["chapter"]: (row["chapterId"], row["completed"], row.get("volume"), row.get("preferredContentId"))
                for row in list_chapters(owner, url)["items"]} == {
                    row["chapter"]: (row["chapterId"], row["completed"], row.get("volume"), row.get("preferredContentId"))
                    for row in active_before["items"]}
        assert models(owner, url) == state_before
        cache_after = assert_cached_summary(owner, root, url, data, summary(owner, url))
        assert all(cache_after[column] == cache_before[column] for column in AVAILABILITY_FIELDS.values())
        assert assert_cached_summary(owner, root, url, data, summary(owner, url)) == cache_after
        owner.scan(root)
        assert content_snapshot(owner, second_id) == second_before
        assert models(owner, url) == state_before
        assert_cached_summary(owner, root, url, data, summary(owner, url))
        evidence["E18_rename"] = {"oldPath": second.name, "newPath": renamed.name, "contentId": second_id,
                                  "beforeCatalog": active_before, "afterCatalog": list_chapters(owner, url),
                                  "beforeAvailability": cache_before, "afterAvailability": cache_after}
        print("E18: same-bytes rename, physical checkpoint, reviewed identity and cached summary assertions passed", flush=True)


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
    write_book(primary / "Unavailable Evidence Ch.01.cbz", 150)
    # A valid archive with no supported image entries is deterministic on all
    # platforms and exercises the existing scan's persisted zero page count.
    with ZipFile(primary / "Unavailable Evidence Ch.02.cbz", "w") as archive:
        archive.writestr("notes.txt", "No readable pages")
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
            result = read_json(owner, url + "/details?published=true")["chapterSummary"]
            assert_cached_summary(owner, root, url, data, result)
            return result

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

        # E08: ten numbered publications plus one explicitly work-scoped bonus.
        # Compare every active canonical ID and owner state, not merely counts.
        bonus = "Extra: Bonus"
        declare_chapter(owner, language, bonus)
        put(owner, language + "/chapter-progress?published=true", {"chapter": bonus, "completed": True})
        put(owner, language + "/chapter-progress?published=true", {"chapter": "10", "completed": True})

        def chapter_state(url):
            rows = catalog(url)["items"]
            return {row["chapter"]: {"id": row["chapterId"], "completed": row["completed"],
                    "volume": row.get("volume"), "preferred": row.get("preferredContentId")} for row in rows}

        exact_before = chapter_state(language)
        assert len(exact_before) == 11 and set(exact_before) == {str(n) for n in range(1, 11)} | {bonus}
        assert exact_before[bonus]["completed"] and exact_before[bonus]["volume"] is None
        assert exact_before["1"]["preferred"] == preferred
        assert sum(state["completed"] for state in exact_before.values()) == 3
        bonus_summary = []
        for reported in (10, 9, None):
            put(owner, language + "/metadata?published=true", {"title": "Language Evidence", "kind": "manga",
                "totalChapters": reported, "status": "RELEASING"}, 200)
            current = summary(language)
            assert current["reportedChapterCount"] == reported and current["reportedCountScope"] == "unknown", current
            assert current["identifiedChapterCount"] == 11 and current["ownedChapterCount"] == 10, current
            assert current["readChapterCount"] == 3 and current["knownMissingChapterCount"] == 1, current
            assert current["countScope"] == "identified-including-extras" and current["verifiedFinalChapterLabel"] is None
            assert chapter_state(language) == exact_before
            assert read_json(owner, f"/api/reader/{preferred}")["progress"]["revision"] == 0
            assert catalog(language, "&availability=missing")["items"][0]["chapterId"] == exact_before[bonus]["id"]
            bonus_summary.append(current)
        evidence["E08"] = {"chapters": exact_before, "reports": bonus_summary}
        print("E08: ten numbered chapters plus named bonus, 10→9→null report, exact identities and owner state passed", flush=True)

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

        # E15: the scanner has explicit zero-page evidence, not a missing asset.
        broken, files = register("Unavailable Evidence", 2)
        unreadable = files["Unavailable Evidence Ch.02.cbz"]["contentId"]
        assert unreadable is not None
        owner.request(f"/api/reader/{unreadable}", 422)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
            assert db.execute("SELECT archive_page_count FROM library_content WHERE id=?", (unreadable,)).fetchone() == (0,)
        unavailable = summary(broken)
        assert unavailable["identifiedChapterCount"] == unavailable["ownedChapterCount"] == 2, unavailable
        assert unavailable["readableChapterCount"] == 1 and unavailable["unavailableChapterCount"] == 1, unavailable
        assert unavailable["knownMissingChapterCount"] == 0 and unavailable["catalogCompleteness"] == "unknown"
        assert catalog(broken, "&availability=missing")["total"] == 0
        (bad_row,) = catalog(broken, "&search=2")["items"]
        assert bad_row["readableFiles"] == 0 and not bad_row.get("missing", False), bad_row
        broken_key = broken.rsplit("/", 1)[-1]
        for availability, expected in (("unknown", 1), ("missing", 0), ("complete", 0)):
            assert owner.series(root, "?" + urlencode({"view": "library", "seriesKey": broken_key,
                "availability": availability}))["total"] == expected
        # The available first chapter must not advertise the known zero-page
        # archive as its next readable release or invent a missing label.
        bad_ending = ending(files["Unavailable Evidence Ch.01.cbz"])
        assert bad_ending["next"] is None and bad_ending["missingChapterLabels"] == [], bad_ending
        assert bad_ending["missingChapters"] == [] and bad_ending["coverageUnknown"], bad_ending
        evidence["E15_unreadable"] = {"summary": unavailable, "ending": bad_ending}
        print("E15: known zero-page archive is owned but unavailable, not missing or complete", flush=True)

        # E17: a real intake draft and reviewed file coverage in the same group
        # must never leak into the published chapter catalog or persisted summary.
        folder = next(item for item in owner.roots() if item["id"] == root)
        put(owner, f"{LIBRARY_ROOTS}/{root}", {"path": folder["path"], "kind": "both"}, 200)
        published_before = summary(language)
        published_rows = chapter_state(language)
        published_key = language.rsplit("/", 1)[-1]
        write_book(primary / "Language Evidence Ch.11.cbz", 191)
        owner.scan(root)
        (pending,) = owner.series(root, "?" + urlencode({"view": "pending", "search": "Language Evidence"}))["items"]
        pending_files = owner.files(root, "?" + urlencode({"view": "pending", "search": "Language Evidence"}))["items"]
        (draft_file,) = [row for row in pending_files if row["relativePath"] == "Language Evidence Ch.11.cbz"]
        pending_url = f"{LIBRARY_ROOTS}/{root}/series/{pending['key']}"
        folder = next(item for item in owner.roots() if item["id"] == root)
        draft = {"selected": "local", "drafts": {"local": {"values": {"title": "Draft title only",
                    "kind": "manga", "totalChapters": 99}}}, "cover": {"kind": "automatic"}}
        draft_url = f"{LIBRARY_ROOTS}/{root}/import-drafts"
        staged = json.loads(put(owner, draft_url + "/" + pending["key"],
            {"importRevision": folder["importRevision"], "draft": draft}, 200))
        assert read_json(owner, draft_url)[pending["key"]] == staged
        put(owner, pending_url + "/coverage", {"contentId": draft_file["contentId"], "volume": "1", "chapters": ["42"]})
        # Intake review owns the uncommitted edit; the ordinary chapter catalog
        # still reflects indexed evidence (raw chapter 11), not staged chapter 42.
        draft_rows = read_json(owner, pending_url + "/coverage?" + urlencode({"contentId": draft_file["contentId"]}))
        assert any(row["chapter"] == "42" and row.get("volume") == "1" for row in draft_rows), draft_rows
        intake_catalog = read_json(owner, pending_url + "/chapters?published=false&limit=100")
        assert any(row["chapter"] == "11" for row in intake_catalog["items"]), intake_catalog
        intake_details = read_json(owner, pending_url + "/details?published=false")
        assert intake_details["chapterSummary"]["ownedChapterCount"] == 11, intake_details
        assert summary(language) == published_before and chapter_state(language) == published_rows
        assert catalog(language, "&search=42")["total"] == 0 and catalog(language, "&search=11")["total"] == 0
        filtered = {"view": "library", "seriesKey": published_key}
        for params, expected in (({"minAvailableChapters": 10, "maxAvailableChapters": 10}, 1),
                                 ({"minAvailableChapters": 11}, 0), ({"minTotalChapters": 99}, 0)):
            query = "?" + urlencode({**filtered, **params})
            assert owner.series(root, query)["total"] == expected
            assert owner.files(root, query)["total"] == (40 if expected else 0)
        draft_counts = assert_cached_summary(owner, root, language, data, published_before)
        assert draft_counts["owned_count"] == 10 and draft_counts["identified_count"] == 11
        assert not any(row["relativePath"] == draft_file["relativePath"]
                       for row in owner.files(root, "?" + urlencode({**filtered, "limit": 100}))["items"])
        evidence["E17_draft"] = {"publishedBefore": published_before, "publishedAfter": summary(language),
                                 "draftLabels": [row["chapter"] for row in draft_rows], "intakeCatalog": intake_catalog,
                                 "intakeSummary": intake_details["chapterSummary"], "maintained": draft_counts}
        print("E17: staged import metadata and coverage excluded from published details, catalog and indexed filters", flush=True)


def benchmark(executable, fixture, count, *, maintained=False):
    media, data = fixture / "media", fixture / "data"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    for index in range(count):
        folder = primary / f"Bench Work {index:03}"
        folder.mkdir()
        # A unique comment prevents duplicate bytes even at the larger scale.
        write_book(folder / "Ch.01.cbz", index % 200 + 10, marker=index)
    password = uuid4().hex
    results = {}

    def timed(owner, root, query, expected, files=False):
        start = time.perf_counter()
        page = owner.files(root, query) if files else owner.series(root, query)
        elapsed = time.perf_counter() - start
        assert page["total"] == expected, (query, page)
        return elapsed

    def measure(owner, root, query, expected, files=False):
        first = timed(owner, root, query, expected, files)
        durations = [timed(owner, root, query, expected, files) for _ in range(5)]
        return {"total": expected, "firstSeconds": first, "seconds": durations,
                "medianSeconds": median(durations)}

    with start_app(executable, data, media, password) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        series = []
        for offset in range(0, count, 100):
            page = owner.series(root, f"?limit=100&offset={offset}")
            assert page["total"] == count, page["total"]
            series.extend(page["items"])
        assert len(series) == len({row["key"] for row in series}) == count
        for row in series:
            put(owner, f"{LIBRARY_ROOTS}/{root}/series/{row['key']}/metadata",
                {"title": row["title"], "kind": "manga", "totalChapters": 1}, 200)
        selected = series[0]
        key = cache_key(root, selected["key"])
        url = f"{LIBRARY_ROOTS}/{root}/series/{selected['key']}"
        broad = "?view=library&minAvailableChapters=1&limit=10"
        selective = broad + "&search=" + selected["title"].replace(" ", "+")
        complete = "?view=library&availability=complete&limit=10"
        missing = "?view=library&availability=missing&limit=10"
        unknown = "?view=library&availability=unknown&limit=10"

        if maintained:
            assert availability_rows(data) == {}
        results["broad"] = measure(owner, root, broad, count)
        if maintained:
            # After the cold fill, every warm query must use the same stored rows.
            before = availability_rows(data)
            assert len(before) == count, (len(before), count)
            for row in before.values():
                assert (row["identified_count"], row["owned_count"], row["readable_count"],
                        row["missing_count"], row["unavailable_count"], row["unresolved_count"]) == (1, 1, 1, 0, 0, 0), row
        results["selective"] = measure(owner, root, selective, 1)
        results["complete"] = measure(owner, root, complete, count)
        results["files"] = measure(owner, root, broad, count, files=True)
        if maintained:
            assert availability_rows(data) == before, "warm filters rebuilt unchanged summaries"
            # Explicitly exercise pagination and all maintained aggregates against
            # the shared live detail projection, before any changed-work timing.
            first = owner.series(root, broad + "&sort=title")["items"]
            next_page = owner.series(root, broad + "&sort=title&offset=10")["items"]
            assert len(first) == len(next_page) == 10
            assert not ({row["key"] for row in first} & {row["key"] for row in next_page})
            live = read_json(owner, url + "/details?published=true")["chapterSummary"]
            assert_cached_summary(owner, root, url, data, live)
            assert availability_rows(data) == before
            # A manual reading mark is owner state, not publication availability.
            put(owner, url + "/chapter-progress?published=true", {"chapter": "1", "completed": True})
            assert availability_rows(data) == before, "reading mark invalidated owner-independent metrics"
            assert read_json(owner, url + "/details?published=true")["chapterSummary"]["readChapterCount"] == 1
            timed(owner, root, broad + "&reading=started", 1)
            assert availability_rows(data) == before
            # Only one work's report changes. The next filter refreshes that row
            # without recalculating or rewriting the other count - 1 summaries.
            start = time.perf_counter()
            put(owner, url + "/metadata?published=true", {"title": selected["title"], "kind": "manga", "totalChapters": 2}, 200)
            results["metadataUpdateSeconds"] = time.perf_counter() - start
            unchanged = {k: v for k, v in before.items() if k != key}
            assert availability_rows(data) == unchanged, "metadata update invalidated unrelated summaries"
            def persisted_one(query, expected):
                # Save() deliberately declines to install a snapshot if another
                # connection committed meanwhile (or the writer is busy). The
                # HTTP response must still be correct on every attempt. Only an
                # absent selected row may be retried; never tolerate rewriting
                # unrelated rows, stale values, or a permanently missing row.
                for retry in range(4):
                    rows = availability_rows(data)
                    assert {k: v for k, v in rows.items() if k != key} == unchanged, (
                        "unrelated summary changed", sorted(set(unchanged) - set(rows)),
                        [k for k in unchanged if k in rows and rows[k] != unchanged[k]])
                    if key in rows:
                        assert len(rows) == count
                        return rows, retry
                    if retry < 3:
                        timed(owner, root, query, expected)
                raise AssertionError(("selected summary was not persisted after four correct responses", key))

            results["oneDirtySeconds"] = timed(owner, root, broad, count)
            refreshed, retries = persisted_one(broad, count)
            results["oneDirtyPersistenceRetries"] = retries
            assert refreshed[key]["identified_count"] == 1 and refreshed[key]["missing_count"] == 0
            timed(owner, root, complete, count - 1)
            timed(owner, root, unknown, 1)
            timed(owner, root, missing, 0)
            # A declaration establishes a real missing label. Withdrawal
            # invalidates the same group but must not erase the earlier read.
            declare_chapter(owner, url, "2")
            assert availability_rows(data) == unchanged
            timed(owner, root, missing, 1)
            live = read_json(owner, url + "/details?published=true")["chapterSummary"]
            current = assert_cached_summary(owner, root, url, data, live)
            assert current["identified_count"] == 2 and current["missing_count"] == 1
            assert {k: v for k, v in availability_rows(data).items() if k != key} == unchanged
            declare_chapter(owner, url, "2")
            assert availability_rows(data)[key] == current, "idempotent declaration rewrote summary"
            declare_chapter(owner, url, "2", active=False)
            assert availability_rows(data) == unchanged
            timed(owner, root, missing, 0)
            withdrawn, _ = persisted_one(missing, 0)
            assert withdrawn[key]["identified_count"] == 1 and withdrawn[key]["missing_count"] == 0
            assert read_json(owner, url + "/details?published=true")["chapterSummary"]["readChapterCount"] == 1
            # Page-count discovery is a separate invalidation dependency. Use
            # the real DB write trigger and verify the original page-ratio rule.
            file = owner.files(root, "?view=library&" + urlencode({"seriesKey": selected["key"]}))["items"][0]
            with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
                db.execute("UPDATE library_content SET archive_page_count=12 WHERE id=?", (file["contentId"],))
            assert availability_rows(data) == unchanged, "page update did not invalidate exactly one work"
            page_query = broad + "&minPagesPerChapter=6&maxPagesPerChapter=6"
            timed(owner, root, page_query, 1)
            paged, _ = persisted_one(page_query, 1)
            assert paged[key]["page_sum"] == 12
            # Rewarm every candidate if the last selective call left a miss,
            # then compare persisted state across an actual server restart.
            timed(owner, root, broad, count)
            persisted = availability_rows(data)
            assert len(persisted) == count
            results["cacheRows"] = count
            results["unchangedRowsAfterMutation"] = count - 1
            print(f"Maintained summary: {count} rows, targeted metadata/declaration/page invalidation, owner mark isolation and exact counts passed", flush=True)

    if maintained:
        with start_app(executable, data, media, None) as address:
            wait_for_server(address)
            owner = Browser(address)
            owner.sign_in(password)
            assert availability_rows(data) == persisted, "persisted summaries lost at restart"
            results["afterRestartSeconds"] = timed(owner, root, broad, count)
            assert availability_rows(data) == persisted, "restart filter rebuilt unchanged summaries"
            print(f"Maintained summary: {count} rows reused after restart", flush=True)
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--previous", type=Path, help="Last qualified T01B binary without the maintained projection")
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
                previous = str(args.previous.resolve()) if args.previous else None
                evidence["performance"] = {}
                for count in (60, 240):
                    measured = {"series": count,
                                "baseline": benchmark(baseline, fixture / f"baseline-bench-{count}", count)}
                    if previous and count == 60:
                        measured["previous"] = benchmark(previous, fixture / "previous-bench-60", count)
                    measured["candidate"] = benchmark(candidate, fixture / f"candidate-bench-{count}", count, maintained=True)
                    evidence["performance"][str(count)] = measured
                    print("Filter benchmark (synthetic, seconds):", json.dumps(measured), flush=True)
                    # Regression ceiling, not a production SLA: same-run warm
                    # broad queries should be near baseline, with a small fixed
                    # allowance for the extra indexed cohort selection.
                    baseline_warm = measured["baseline"]["broad"]["medianSeconds"]
                    candidate_warm = measured["candidate"]["broad"]["medianSeconds"]
                    assert candidate_warm <= max(2 * baseline_warm, baseline_warm + 0.04), measured
                    if previous:
                        old = measured.get("previous")
                        if old:
                            assert candidate_warm < old["broad"]["medianSeconds"], measured
        finally:
            args.output.write_text(json.dumps(evidence, indent=2, sort_keys=True) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
