"""Verify chapter entry against the indexed archive and the Web reader manifest."""
import argparse
from contextlib import closing
import json
from pathlib import Path
import sqlite3
from tempfile import TemporaryDirectory
from urllib.parse import urlencode
from uuid import uuid4

from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, synthetic_png, wait_for_server
from t08_reader_offsets import write_archive


def verify_chapter_entry(executable, fixture):
    media = fixture / "media" / "primary"
    media.mkdir(parents=True)
    data = fixture / "data"
    password = uuid4().hex
    volume = "Chapter Entry Vol.03.cbz"
    flat = "Flat Entry Vol.03.cbz"
    ambiguous = "Ambiguous Entry Vol.03.cbz"
    wrong_volume = "Wrong Volume Entry Vol.03.cbz"
    manual = "Manual Entry.cbz"
    unaligned = "First Alignment Vol.03.cbz"
    standalone = "First Alignment Ch.02.cbz"
    write_archive(media / volume, [("cover.png", 10), ("00-preface.png", 11), ("Ch.1/01.png", 12),
        ("Ch.2/01.png", 13), ("Ch.2/02.png", 14), ("Ch.2/03.png", 15), ("ZZ-afterword.png", 16)])
    write_archive(media / flat, [("Ch.1 - Page 01.png", 31), ("Ch.1 - Page 02.png", 32),
        ("Ch.2 - Page 01.png", 33), ("Ch.2 - Page 02.png", 34)])
    write_archive(media / ambiguous, [("01/Ch.2/01.png", 41), ("01/Ch.2/02.png", 42),
        ("02/Ch.2/01.png", 43), ("02/Ch.2/02.png", 44)])
    write_archive(media / wrong_volume, [("Vol.2/Ch.2/01.png", 51), ("Vol.2/Ch.2/02.png", 52), ("cover.png", 53)])
    write_archive(media / manual, [("001.png", 61), ("002.png", 62), ("003.png", 63), ("004.png", 64),
        ("005.png", 65), ("006.png", 66), ("cover.png", 67)])
    write_archive(media / unaligned, [("cover.png", 70), ("01.png", 71), ("02.png", 72), ("03.png", 73), ("04.png", 74)])
    write_archive(media / standalone, [("01.png", 73), ("02.png", 74)])

    with start_app(executable, data, media.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        files = {file["relativePath"]: file for file in owner.files(root, "?view=all")["items"]}
        for filename in (volume, flat, ambiguous, wrong_volume, manual, unaligned):
            file = files[filename]
            series = f"{LIBRARY_ROOTS}/{root}/series/{file['seriesKey']}"
            owner.request(series + "/metadata", 200, method="PUT", token=owner.csrf(),
                          body={"title": Path(filename).stem.split(" Vol.")[0], "kind": "manga"})
            owner.request(series + "/coverage?published=true", 204, method="PUT", token=owner.csrf(),
                          body={"contentId": file["contentId"], "volume": None if filename == manual else "3", "chapters": ["1", "2"]})

        unaligned_key = files[unaligned]["seriesKey"]
        assert files[standalone]["seriesKey"] == unaligned_key
        owner.request(f"{LIBRARY_ROOTS}/{root}/series/{unaligned_key}/coverage?published=true", 204,
                      method="PUT", token=owner.csrf(),
                      body={"contentId": files[standalone]["contentId"], "volume": "3", "chapters": ["2"]})

        def path(filename):
            return f"/api/reader/{files[filename]['contentId']}"

        def read(filename, chapter=None, **overrides):
            file = files[filename]
            query = {"file": file["id"], "root": root, "series": file["seriesKey"], "continuity": "true",
                     "deferDiscovery": "true", **overrides}
            if chapter is not None:
                query["chapter"] = chapter
                query.setdefault("volume", "3")
            return json.loads(owner.request(path(filename) + "?" + urlencode({key: val for key, val in query.items() if val is not None}), 200))

        def save(page, revision, offset, filename=volume):
            return json.loads(owner.request(path(filename) + "/progress", 200, method="PUT", token=owner.csrf(),
                body={"pageIndex": page, "baseRevision": revision, "updateId": str(uuid4()), "scrollOffset": offset}))

        # Whole-volume opens may defer matching. A direct Chapter 2 link needs the
        # newly verified start in its initial response, before any page is shown.
        unaligned_book = read(unaligned)
        assert unaligned_book["continuity"]["discoveryPending"] is True
        assert unaligned_book["continuity"]["chapters"] == []
        first_open = read(unaligned, "2")
        assert first_open["continuity"]["resume"] == {"pageIndex": 3, "scrollOffset": None}, first_open["continuity"]
        assert owner.request(path(unaligned) + "/pages/3", 200) == synthetic_png(73, 30, 40)

        full = read(volume)
        assert full["pageCount"] == 7 and "chapterEntryPage" not in full["continuity"]
        assert owner.request(path(volume) + "/pages/0", 200) == synthetic_png(10, 30, 40)
        earlier_progress = save(2, 0, 780)
        chapter = read(volume, "2")
        assert chapter["continuity"].get("chapterEntryPage") == 3, chapter["continuity"]
        assert chapter["continuity"]["resume"] is None and chapter["progress"] == earlier_progress
        assert owner.request(path(volume) + "/pages/3", 200) == synthetic_png(13, 30, 40)
        inside_chapter = save(4, earlier_progress["revision"], 300)
        resumed = read(volume, "2")
        assert "chapterEntryPage" not in resumed["continuity"] and resumed["progress"] == inside_chapter

        flat_entry = read(flat, "2")
        assert flat_entry["continuity"].get("chapterEntryPage") == 2, flat_entry["continuity"]
        assert owner.request(path(flat) + "/pages/2", 200) == synthetic_png(33, 30, 40)
        for name, chapter_number, scope in ((ambiguous, "2", {}), (wrong_volume, "2", {}),
                (flat, "2", {"volume": "2"}), (flat, "9", {}), (flat, "2", {"preview": "true"})):
            fallback = read(name, chapter_number, **scope)
            assert fallback["pageCount"] > 0
            assert "chapterEntryPage" not in (fallback["continuity"] or {}), (name, scope, fallback["continuity"])
            assert (fallback["continuity"] or {}).get("resume") is None, (name, scope, fallback["continuity"])

        with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
            database.execute("UPDATE structure_archive_extraction SET page_revision = 99 WHERE content_id = ?",
                             (files[flat]["contentId"],))
        stale = read(flat, "2")
        assert stale["pageCount"] == 4 and "chapterEntryPage" not in stale["continuity"]
        assert stale["progress"] == flat_entry["progress"]

        def editor_path(filename):
            file = files[filename]
            return (f"{LIBRARY_ROOTS}/{root}/series/{file['seriesKey']}/chapter-starts/{file['id']}"
                    f"?contentId={file['contentId']}")

        def review(filename):
            return json.loads(owner.request(editor_path(filename), 200))

        def update(filename, revision, starts, status=204):
            owner.request(editor_path(filename), status, method="PUT", token=owner.csrf(),
                          body={"revision": revision, "starts": starts})

        before = review(manual)
        assert before["pageCount"] == 7 and [row["chapter"] for row in before["chapters"]] == ["1", "2"]
        first, second = (chapter["chapterId"] for chapter in before["chapters"])
        assert "chapterEntryPage" not in read(manual, "2", volume=None)["continuity"]
        update(manual, before["revision"], {first: 4, second: 4}, 400)
        update(manual, before["revision"], {first: 0, second: 5}, 400)
        update(manual, before["revision"], {second: 8}, 400)
        update(manual, before["revision"], {"0" * 32: 4}, 409)
        owner.request(editor_path(manual), 400, method="PUT", body={"revision": before["revision"], "starts": {second: 5}})
        update(manual, before["revision"], {second: 5})
        assert read(manual, "2", volume=None)["continuity"]["chapterEntryPage"] == 4
        assert owner.request(path(manual) + "/pages/0", 200) == synthetic_png(67, 30, 40)
        assert owner.request(path(manual) + "/pages/4", 200) == synthetic_png(64, 30, 40)
        assert "chapterEntryPage" not in read(manual, "1", volume=None)["continuity"]
        assert "chapterEntryPage" not in read(manual, "2", volume="3")["continuity"]
        update(manual, before["revision"], {}, 409)
        current = review(manual)
        assert [row["page"] for row in current["chapters"]] == [None, 5]
        update(manual, current["revision"], {first: 2, second: 5})

        saved_first = save(2, 0, 95, manual)
        assert "chapterEntryPage" not in read(manual, "1", volume=None)["continuity"]
        opening = read(manual, "2", volume=None)
        assert opening["continuity"]["chapterEntryPage"] == 4 and opening["progress"] == saved_first
        saved_second = save(5, saved_first["revision"], 43, manual)
        owner.scan(root)
        assert [row["page"] for row in review(manual)["chapters"]] == [2, 5]
        reopening = read(manual, "2", volume=None)
        assert "chapterEntryPage" not in reopening["continuity"] and reopening["progress"] == saved_second
        assert read(manual, "1", volume=None)["continuity"]["chapterEntryPage"] == 1
        assert "chapterEntryPage" not in read(manual)["continuity"]

        detected = review(volume)
        detected_second = next(row["chapterId"] for row in detected["chapters"] if row["chapter"] == "2")
        update(volume, detected["revision"], {detected_second: 3})
        assert read(volume, "2")["continuity"]["chapterEntryPage"] == 2
        update(volume, review(volume)["revision"], {})
        assert "chapterEntryPage" not in read(volume, "2")["continuity"]  # existing progress inside the indexed span

        with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
            database.execute("UPDATE reader_chapter_starts SET manifest = ? WHERE content_id = ?", ("0" * 64, files[manual]["contentId"]))
        assert "chapterEntryPage" not in read(manual, "1", volume=None)["continuity"]
        assert [row["page"] for row in review(manual)["chapters"]] == [None, None]
        assert read(manual)["progress"] == saved_second


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="yomifold-reader-chapter-entry-") as temporary:
        verify_chapter_entry(args.app.resolve(), Path(temporary))
    print("Indexed, manual, and first-time aligned chapter entry, saved positions, and full-file fallback passed.")
