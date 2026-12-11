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
    write_archive(media / volume, [("cover.png", 10), ("00-preface.png", 11), ("Ch.1/01.png", 12),
        ("Ch.2/01.png", 13), ("Ch.2/02.png", 14), ("Ch.2/03.png", 15), ("ZZ-afterword.png", 16)])
    write_archive(media / flat, [("Ch.1 - Page 01.png", 31), ("Ch.1 - Page 02.png", 32),
        ("Ch.2 - Page 01.png", 33), ("Ch.2 - Page 02.png", 34)])
    write_archive(media / ambiguous, [("01/Ch.2/01.png", 41), ("01/Ch.2/02.png", 42),
        ("02/Ch.2/01.png", 43), ("02/Ch.2/02.png", 44)])
    write_archive(media / wrong_volume, [("Vol.2/Ch.2/01.png", 51), ("Vol.2/Ch.2/02.png", 52), ("cover.png", 53)])

    with start_app(executable, data, media.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        files = {file["relativePath"]: file for file in owner.files(root, "?view=all")["items"]}
        for filename in (volume, flat, ambiguous, wrong_volume):
            file = files[filename]
            series = f"{LIBRARY_ROOTS}/{root}/series/{file['seriesKey']}"
            owner.request(series + "/metadata", 200, method="PUT", token=owner.csrf(),
                          body={"title": filename.split(" Vol.")[0], "kind": "manga"})
            owner.request(series + "/coverage?published=true", 204, method="PUT", token=owner.csrf(),
                          body={"contentId": file["contentId"], "volume": "3", "chapters": ["1", "2"]})

        def path(filename):
            return f"/api/reader/{files[filename]['contentId']}"

        def read(filename, chapter=None, **overrides):
            file = files[filename]
            query = {"file": file["id"], "root": root, "series": file["seriesKey"], "continuity": "true", **overrides}
            if chapter is not None:
                query["chapter"] = chapter
                query.setdefault("volume", "3")
            return json.loads(owner.request(path(filename) + "?" + urlencode(query), 200))

        def save(page, revision, offset):
            return json.loads(owner.request(path(volume) + "/progress", 200, method="PUT", token=owner.csrf(),
                body={"pageIndex": page, "baseRevision": revision, "updateId": str(uuid4()), "scrollOffset": offset}))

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


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="yomifold-reader-chapter-entry-") as temporary:
        verify_chapter_entry(args.app.resolve(), Path(temporary))
    print("Indexed chapter entry, saved positions, and full-file fallback passed.")
