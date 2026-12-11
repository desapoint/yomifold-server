"""Verify manifest-bound offsets, full-file fallback and preservation of saved progress."""
import argparse
from contextlib import closing
import json
from pathlib import Path
import sqlite3
from tempfile import TemporaryDirectory
from urllib.parse import urlencode
from uuid import uuid4
from zipfile import ZipFile

from foundation_smoke import Browser, LIBRARY_ROOTS, drop_published_cover_schema, start_app, synthetic_png, wait_for_server
from migrations_smoke import entries, run_migrations, verified_snapshot


def write_archive(path, pages):
    with ZipFile(path, "w") as archive:
        for name, red in pages:
            archive.writestr(name, synthetic_png(red, 30, 40))


def verify_offsets(executable, fixture):
    primary = fixture / "media" / "primary"
    primary.mkdir(parents=True)
    data = fixture / "data"
    password = uuid4().hex
    first_path = primary / "Offset Story Ch.01.cbz"
    second_path = primary / "Offset Story Ch.02.cbz"
    volume_path = primary / "Offset Story Vol.02.cbz"
    folder_path = primary / "Folder Book Vol.03.cbz"
    write_archive(first_path, [("01.png", 45), ("02.png", 46)])
    write_archive(second_path, [("01.png", 47), ("02.png", 48)])
    write_archive(volume_path, [("cover.png", 44), ("01.png", 45), ("02.png", 46), ("03.png", 47), ("04.png", 48)])
    write_archive(folder_path, [("Ch.01/01.png", 51), ("Ch.01/02.png", 52), ("Ch.02/01.png", 53), ("Ch.02/02.png", 54)])

    def signed_in(url):
        wait_for_server(url)
        browser = Browser(url)
        browser.sign_in(password)
        return browser

    def get(path, **kwargs):
        return json.loads(owner.request(path, 200, **kwargs))

    def read(content, **kwargs):
        query = urlencode({"continuity": "true", **kwargs})
        return get(f"/api/reader/{content}?{query}")

    def progress(content, page, revision=0, status=200, **changes):
        return json.loads(owner.request(f"/api/reader/{content}/progress", status, method="PUT", token=owner.csrf(),
            body={"pageIndex": page, "baseRevision": revision, "updateId": str(uuid4()), **changes}))

    def update(path, body):
        owner.request(path, 204, method="PUT", token=owner.csrf(), body=body)

    def catalog(series):
        return get(f"/api/yomi/v1/series/{root}/{series}")["chapters"]

    with start_app(executable, data, primary.parent, password) as url:
        owner = signed_in(url)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        files = {file["relativePath"]: file for file in owner.files(root, "?view=all")["items"]}
        offset_series, folder_series = files[first_path.name]["seriesKey"], files[folder_path.name]["seriesKey"]
        for key, title in ((offset_series, "Offset Story"), (folder_series, "Folder Book")):
            owner.request(f"{LIBRARY_ROOTS}/{root}/series/{key}/metadata", 200, method="PUT", token=owner.csrf(),
                          body={"title": title, "kind": "manga"})
        first, second, volume = (files[item.name]["contentId"] for item in (first_path, second_path, volume_path))
        folder_content = files[folder_path.name]["contentId"]
        coverage = f"{LIBRARY_ROOTS}/{root}/series/{offset_series}/coverage?published=true"
        for content, chapters in ((first, ["1"]), (second, ["2"]), (volume, ["1", "2"])):
            update(coverage, {"contentId": content, "volume": "2", "chapters": chapters})

        baseline = read(volume, deferDiscovery="true")
        assert baseline["continuity"]["chapters"] == [] and baseline["continuity"]["discoveryPending"] is True
        assert owner.request(f"/api/reader/{volume}/pages/0", 200) == synthetic_png(44, 30, 40)
        query = urlencode({"file": files[volume_path.name]["id"], "root": root, "series": offset_series,
                           "manifest": baseline["manifestFingerprint"]})
        defer = f"/api/reader/{volume}/continuity?{query}"
        owner.request(defer.replace(baseline["manifestFingerprint"], "f" * 64), 409)
        assert [(span["firstPage"], span["lastPage"]) for span in get(defer)] == [(1, 2), (3, 4)]
        assert "discoveryPending" not in read(volume, deferDiscovery="true")["continuity"]
        source_manifest = read(first)["manifestFingerprint"]
        folder_manifest = read(folder_content)["manifestFingerprint"]
        assert read(volume, chapter="1", volume="2", fromContent=first, fromPage=1,
                    fromManifest=source_manifest)["continuity"]["resume"]["pageIndex"] == 2
        assert read(volume, chapter="1", volume="2", fromContent=first, fromPage=1,
                    fromManifest="0" * 64)["continuity"]["resume"]["pageIndex"] == 1
        saved = progress(volume, 4, scrollOffset=275, expectedManifest=baseline["manifestFingerprint"])
        assert progress(volume, 2, saved["revision"], status=409, expectedManifest="0" * 64) == saved
        progress(first, 1, scrollOffset=120, expectedManifest=source_manifest)
        assert read(volume, chapter="1", volume="2")["continuity"]["resume"] == {"pageIndex": 2, "scrollOffset": 120}

        prior_slices = catalog(folder_series)
        hidden_folder = folder_path.with_suffix(".hidden")
        folder_path.rename(hidden_folder)
        try:
            # Listing an indexed slice uses its persisted page map independently of media I/O.
            assert catalog(folder_series) == prior_slices
        finally:
            hidden_folder.rename(folder_path)
        virtual_id = next(item["contentId"] for item in prior_slices if item["chapter"] == "2")
        virtual = f"/api/yomi/v1/chapters/{root}/{virtual_id}"
        token = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
        assert get(virtual, bearer=token)["pageCount"] == 2
        assert owner.request(virtual + "/pages/0", 200, bearer=token) == synthetic_png(53, 30, 40)
        old_etag = owner.headers["ETag"]

        # A persisted alignment with the right page count and revision still needs the exact manifest.
        stale_source = first_path.with_suffix(".hidden")
        first_path.rename(stale_source)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            database.execute("UPDATE reader_chapter_alignment SET release_manifest = ? WHERE chapter_content_id = ? AND release_content_id = ?",
                             ("0" * 64, first, volume))
            database.commit()
        fallback = read(volume, chapter="1", volume="2")
        assert fallback["pageCount"] == 5 and fallback["progress"] == saved
        assert fallback["continuity"]["resume"] is None
        assert [span["chapter"] for span in fallback["continuity"]["chapters"]] == ["2"]
        stale_source.rename(first_path)

    # Exercise the real migration with persisted progress, alignments and virtual links from the old schema.
    target_schema = entries(data)[-1][0]
    with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
        for table, columns in (("reading_progress", ["manifest"]), ("reader_chapter_alignment", ["chapter_manifest", "release_manifest"]),
                               ("yomi_chapter_slice", ["manifest"])):
            for column in columns:
                database.execute(f"ALTER TABLE {table} DROP COLUMN {column}")
        database.execute("DROP TABLE IF EXISTS reader_chapter_starts")
        drop_published_cover_schema(database)
        database.execute("DELETE FROM schema_migration WHERE version >= 91")
        database.commit()
    assert entries(data)[-1][0] == 90
    run_migrations(executable, data)
    verified_snapshot(data, 90, target_schema)

    with start_app(executable, data, primary.parent, password) as url:
        owner = signed_in(url)
        after = read(volume, chapter="1", volume="2")
        assert after["manifestFingerprint"] == baseline["manifestFingerprint"] and after["progress"] == saved
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            assert database.execute("SELECT fingerprint FROM reader_page_manifest WHERE content_id = ?", (volume,)).fetchall() == [
                (baseline["manifestFingerprint"],)
            ]
        # Reverification can find the chapter start, while a legacy resume without a manifest stays with its own file.
        resume = after["continuity"]["resume"]
        assert resume["pageIndex"] == 1 and resume.get("scrollOffset") is None, after["continuity"]
        assert read(first)["progress"]["scrollOffset"] == 120

        # An old virtual URL can still reach the full parent before the catalog verifies and binds its slice again.
        yomi = Browser(url)
        meta = json.loads(yomi.request(virtual, 200, bearer=token))
        assert meta["pageCount"] == 4
        page = virtual + f"/pages/0?revision={meta['pageRevision']}"
        assert yomi.request(page, 200, bearer=token, headers={"If-None-Match": old_etag}) == synthetic_png(51, 30, 40)
        assert yomi.headers["Cache-Control"] == "private, no-cache"
        assert catalog(folder_series) == prior_slices
        assert yomi.request(page, 200, bearer=token) == synthetic_png(53, 30, 40)

        for test_manifest, test_revision in (("f" * 64, meta["pageRevision"]), (folder_manifest, meta["pageRevision"] + 1)):
            with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
                database.execute("UPDATE yomi_chapter_slice SET manifest = ?, page_revision = ? WHERE id = ?",
                    (test_manifest, test_revision, virtual_id))
                database.commit()
            assert json.loads(yomi.request(virtual, 200, bearer=token))["pageCount"] == 4
            assert yomi.request(virtual + "/pages/3", 200, bearer=token) == synthetic_png(54, 30, 40)

        # Replacing the archive at the same path and with the same number of pages never inherits offsets from its old ID.
        write_archive(folder_path, [(f"{index:02}.png", 60 + index) for index in range(4)])
        owner.scan(root, full=True)
        current = next(file for file in owner.files(root, "?view=all")["items"] if file["relativePath"] == folder_path.name)
        assert current["contentId"] != folder_content
        owner.request(f"{LIBRARY_ROOTS}/{root}/series/{folder_series}/association", 204, method="POST", token=owner.csrf(),
                      body={"fileId": current["id"], "contentId": current["contentId"]})
        assert [item["contentId"] for item in catalog(folder_series)] == [current["contentId"]]
        assert read(current["contentId"])["manifestFingerprint"] != folder_manifest
        yomi.request(virtual, 422, bearer=token)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="yomifold-t08-") as temporary:
        verify_offsets(args.app.resolve(), Path(temporary))
    print("T08 reader offsets, migration, and full-file fallback passed")
