"""Verify manifest-bound offsets, full-file fallback and preservation of saved progress."""
import argparse
from contextlib import closing
from hashlib import sha256
import json
from pathlib import Path
import sqlite3
from tempfile import TemporaryDirectory
from urllib.parse import urlencode
from uuid import uuid4
from zipfile import ZipFile

from foundation_smoke import Browser, LIBRARY_ROOTS, drop_published_cover_schema, drop_yomi_registry_schema, start_app, synthetic_png, wait_for_server
from migrations_smoke import entries, run_migrations, verified_snapshot


def write_archive(path, pages, comic_info=None):
    with ZipFile(path, "w") as archive:
        for name, red in pages:
            archive.writestr(name, synthetic_png(red, 30, 40))
        if comic_info is not None:
            archive.writestr("ComicInfo.xml", comic_info)


def window_path(opened, route):
    mapping = opened["mapping"]
    return mapping["endpoint"] + "/" + route + mapping["query"]


def verify_offsets(executable, fixture):
    primary = fixture / "media" / "primary"
    primary.mkdir(parents=True)
    data = fixture / "data"
    password = uuid4().hex
    first_path = primary / "Offset Story Ch.01.cbz"
    second_path = primary / "Offset Story Ch.02.cbz"
    volume_path = primary / "Offset Story Vol.02.cbz"
    folder_path = primary / "Folder Book Vol.03.cbz"
    unlisted_path = primary / "Unlisted Archive Vol.04.cbz"
    write_archive(first_path, [("01.png", 45), ("02.png", 46)])
    write_archive(second_path, [("01.png", 47), ("02.png", 48)])
    write_archive(volume_path, [("cover.png", 44), ("01.png", 45), ("02.png", 46), ("03.png", 47), ("04.png", 48)])
    write_archive(folder_path, [("Ch.01/01.png", 51), ("Ch.01/02.png", 52), ("Ch.02/01.png", 53), ("Ch.02/02.png", 54)])
    write_archive(unlisted_path, [("Ch.03/01.png", 71), ("Ch.04/01.png", 72), ("Ch.04/02.png", 73)])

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
        unlisted = files[unlisted_path.name]
        for key, title in ((offset_series, "Offset Story"), (folder_series, "Folder Book"),
                           (unlisted["seriesKey"], "Unlisted Archive")):
            owner.request(f"{LIBRARY_ROOTS}/{root}/series/{key}/metadata", 200, method="PUT", token=owner.csrf(),
                          body={"title": title, "kind": "manga"})
        first, second, volume = (files[item.name]["contentId"] for item in (first_path, second_path, volume_path))
        volume_file = files[volume_path.name]
        folder_content = files[folder_path.name]["contentId"]
        legacy_tags = {"language": "fr", "edition": "Digital", "group": "Original Team", "sourceType": "digital"}
        for entry in (volume_file, unlisted):
            old_tags = f"/api/versions/{root}/files/{entry['id']}"
            update(old_tags, {**legacy_tags, "contentId": entry["contentId"], "revision": 0})
            assert get(old_tags) == get(old_tags.replace("/versions/", "/releases/"))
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
        chapter_two_manifest = read(second)["manifestFingerprint"]
        releases_url = f"{LIBRARY_ROOTS}/{root}/series/{offset_series}/release-layouts"
        source_map = get(f"{releases_url}/source/{volume}?file={files[volume_path.name]['id']}")
        assert source_map["manifestFingerprint"] == baseline["manifestFingerprint"]
        assert [(row["chapter"], row["firstPage"], row["lastPage"]) for row in source_map["spans"]] == [("1", 1, 2), ("2", 3, 4)]
        owner.request(f"{releases_url}/source/{folder_content}?file={files[folder_path.name]['id']}", 404)
        default, = get(releases_url)
        assert default["isDefault"] and default["revision"] == 0 and default["name"] == "Default"
        default_url = releases_url + "/" + default["id"]
        projected = get(default_url)
        projected_layout = projected["layout"]
        assert projected == get(default_url) and projected["revision"] == 0
        assert projected["defaultSources"] == {"mapped": 1, "alternatives": 2, "unavailable": 0, "beyondLayoutLimit": 0}, projected
        assert {key: projected_layout[key] for key in ("language", "edition", "group")} == {
            key: legacy_tags[key] for key in ("language", "edition", "group")}
        assert [(row["kind"], row.get("label")) for row in projected_layout["items"] if not row.get("page")] == [
            ("volume", "2"), ("chapter", "1"), ("chapter", "2")], projected_layout
        assert [(row["page"]["contentId"], row["page"]["index"]) for row in projected_layout["items"] if row.get("page")] == [
            (volume, index) for index in range(5)]
        assert get(default_url + "/history") == []
        volume_node, chapter_node = uuid4().hex, uuid4().hex

        def reference(content, manifest, index, parent=None, extra=False):
            return {"id": uuid4().hex, "kind": "page", "parentId": parent, "extra": extra,
                    "page": {"contentId": content, "manifest": manifest, "index": index}}

        cover = reference(volume, baseline["manifestFingerprint"], 0)
        chapter_pages = [reference(second, chapter_two_manifest, 1, chapter_node),
                         reference(first, source_manifest, 0, chapter_node)]
        extras = reference(second, chapter_two_manifest, 0, chapter_node, extra=True)
        layout = {"name": "Default", "language": "en", "edition": "Reader's edition", "group": "Example",
            "publisher": "Example Press", "description": "An independent release", "cover": cover["page"],
            "items": [cover, {"id": volume_node, "kind": "volume", "label": "2"},
            {"id": chapter_node, "parentId": volume_node, "kind": "chapter", "label": "2"}, *chapter_pages, extras]}

        def save_layout(url, label, revision, items=None, status=200):
            response = owner.request(url, status, method="PUT", token=owner.csrf(),
                body={"layout": {**layout, "name": label, "items": layout["items"] if items is None else items}, "revision": revision})
            return json.loads(response) if response else None

        saved_default = save_layout(default_url, "Default", 0)
        assert saved_default["revision"] == 1 and saved_default["layout"]["cover"] == cover["page"]
        assert saved_default["layout"]["edition"] == layout["edition"] and saved_default["layout"]["group"] == layout["group"]
        assert get(f"/api/releases/{root}/files/{volume_file['id']}")["tags"]["edition"] == legacy_tags["edition"]
        assert save_layout(default_url, "Default", 1)["revision"] == 1
        sequence = default_url + "/sequence"
        assert get(sequence + "?revision=1")["pageCount"] == 3
        assert owner.request(default_url + "/cover?revision=1", 200) == synthetic_png(44, 30, 40)
        owner.request(default_url + "/cover?revision=2", 404)
        Browser(url).request(default_url + "/cover?revision=1", 401)
        foreign_cover = {"contentId": folder_content, "manifest": read(folder_content)["manifestFingerprint"], "index": 0}
        owner.request(default_url, 409, method="PUT", token=owner.csrf(),
                      body={"layout": {**layout, "cover": foreign_cover}, "revision": 1})
        assert owner.request(sequence + "/0?revision=1", 200) == synthetic_png(44, 30, 40)
        assert owner.request(sequence + f"/0?revision=1&node={chapter_node}", 200) == synthetic_png(48, 30, 40)
        assert owner.request(sequence + f"/1?revision=1&node={chapter_node}", 200) == synthetic_png(45, 30, 40)
        assert owner.request(sequence + f"/0?revision=1&node={chapter_node}&extras=true", 200) == synthetic_png(47, 30, 40)
        owner.request(sequence + f"/2?revision=1&node={chapter_node}", 404)
        Browser(url).request(sequence + "/0?revision=1", 401)
        owner.request(sequence.replace(offset_series, folder_series) + "/0?revision=1", 404)
        other_url = releases_url + "/" + uuid4().hex
        assert save_layout(other_url, "Alternate", 0)["revision"] == 1
        assert save_layout(other_url, "Alternate", 1, list(reversed(layout["items"])))["revision"] == 2
        assert owner.request(sequence + f"/0?revision=1&node={chapter_node}", 200) == synthetic_png(48, 30, 40)
        owner.request(other_url + "/sequence/0?revision=1", 404)
        assert owner.request(other_url + f"/sequence/0?revision=2&node={chapter_node}", 200) == synthetic_png(45, 30, 40)
        save_layout(other_url, "Stale write", 1, status=409)
        other_items = get(other_url + "?revision=1")["layout"]["items"]
        assert save_layout(other_url, "Alternate", 2, other_items)["revision"] == 3
        assert [row["revision"] for row in get(other_url + "/history")] == [3, 2, 1]
        save_layout(other_url, "Duplicated page", 3, [*layout["items"], {**cover, "id": uuid4().hex}], status=400)
        save_layout(other_url, "Stale page", 3, [reference(first, "0" * 64, 0)], status=409)
        assert get(other_url)["layout"]["name"] == "Alternate"
        orphan_id = uuid4().hex
        owner.request(releases_url, 409, method="PUT", token=owner.csrf(),
                      body=[{"id": orphan_id, "revision": 0, "layout": {"name": "Must roll back", "items": []}},
                            {"id": default["id"], "revision": 99, "layout": layout}])
        owner.request(releases_url + "/" + orphan_id, 404)
        assert get(default_url)["revision"] == 1
        missing_source = second_path.with_suffix(".hidden")
        second_path.rename(missing_source)
        try:
            save_layout(other_url, "Unavailable source", 3, status=409)
        finally:
            missing_source.rename(second_path)
        assert get(other_url)["revision"] == 3
        folder = next(item for item in owner.roots() if item["id"] == root)
        owner.request(f"{LIBRARY_ROOTS}/{root}", 200, method="PUT", token=owner.csrf(),
                      body={"path": folder["path"], "kind": "library", "allowDeletion": True})
        blocked = json.loads(owner.request(f"/api/file-operations/deletion/{root}/preview", 200, method="POST", token=owner.csrf(),
                          body={"scope": "library-series", "ids": [offset_series]}))
        assert blocked["items"] == [] and len(blocked["exclusions"]) == 3, blocked
        assert all("saved release layout" in item["reason"] for item in blocked["exclusions"])
        token = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
        yomi = Browser(url)
        mobile_series = f"/api/yomi/v1/series/{root}/{offset_series}"
        legacy_mobile = get(mobile_series)["chapters"]
        assert json.loads(yomi.request(mobile_series, 200, bearer=token))["chapters"] == legacy_mobile

        export_url = releases_url + "/mihon"
        export = {"releaseId": other_url.rsplit("/", 1)[-1], "order": "layout", "numbering": "sequential"}
        owner.request(export_url, 204, method="PUT", token=owner.csrf(), body={"export": export})
        assert get(export_url) == {"export": export}
        assert get(mobile_series)["chapters"] == legacy_mobile
        exported = json.loads(yomi.request(mobile_series, 200, bearer=token))["chapters"]
        chapter_item, other_item = exported
        assert chapter_item["chapter"] == "1" and other_item["title"] == "Other mapped pages"
        mobile_chapter = f"/api/yomi/v1/chapters/{root}/{chapter_item['contentId']}"
        metadata = json.loads(yomi.request(mobile_chapter, 200, bearer=token))
        assert metadata["pageCount"] == 2
        old_mobile_page = mobile_chapter + f"/pages/0?revision={metadata['pageRevision']}"
        assert yomi.request(old_mobile_page, 200, bearer=token) == synthetic_png(48, 30, 40)
        other_pages = f"/api/yomi/v1/chapters/{root}/{other_item['contentId']}"
        other_metadata = json.loads(yomi.request(other_pages, 200, bearer=token))
        assert other_metadata["pageCount"] == 1
        assert yomi.request(other_pages + f"/pages/0?revision={other_metadata['pageRevision']}", 200, bearer=token) == synthetic_png(44, 30, 40)
        # A stale source invalidates its entire exported chapter while leaving independent pages readable.
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            with database:
                database.execute("UPDATE reader_page_manifest SET fingerprint = ? WHERE content_id = ?", ("0" * 64, second))
            try:
                assert json.loads(yomi.request(mobile_series, 200, bearer=token))["chapters"] == [other_item]
                yomi.request(mobile_chapter, 422, bearer=token)
            finally:
                with database:
                    database.execute("UPDATE reader_page_manifest SET fingerprint = ? WHERE content_id = ?", (chapter_two_manifest, second))
        assert json.loads(yomi.request(mobile_series, 200, bearer=token))["chapters"] == exported
        owner.request(mobile_chapter, 422)
        assert save_layout(other_url, "Alternate", 3, list(reversed(layout["items"])))["revision"] == 4
        assert json.loads(yomi.request(mobile_series, 200, bearer=token))["chapters"] == exported
        yomi.request(old_mobile_page, 409, bearer=token)
        current_mobile = json.loads(yomi.request(mobile_chapter, 200, bearer=token))
        assert yomi.request(mobile_chapter + f"/pages/0?revision={current_mobile['pageRevision']}", 200,
                            bearer=token) == synthetic_png(45, 30, 40)

        owner.request(default_url + "?revision=1", 409, method="DELETE", token=owner.csrf())
        owner.request(other_url + "?revision=1", 409, method="DELETE", token=owner.csrf())
        owner.request(other_url + "?revision=4", 409, method="DELETE", token=owner.csrf())
        owner.request(export_url, 204, method="PUT", token=owner.csrf(), body={"export": None})
        assert json.loads(yomi.request(mobile_series, 200, bearer=token))["chapters"] == legacy_mobile
        owner.request(other_url + "?revision=4", 204, method="DELETE", token=owner.csrf())
        owner.request(other_url + "/sequence/0?revision=3", 404)
        assert get(releases_url)[0]["id"] == default["id"] and len(get(releases_url)) == 1
        assert second_path.is_file()

        folder_manifest = read(folder_content)["manifestFingerprint"]
        assert read(volume, chapter="1", volume="2", fromContent=first, fromPage=1,
                    fromManifest=source_manifest)["continuity"]["resume"]["pageIndex"] == 2
        assert read(volume, chapter="1", volume="2", fromContent=first, fromPage=1,
                    fromManifest="0" * 64)["continuity"]["resume"]["pageIndex"] == 1
        saved = progress(volume, 4, scrollOffset=275, expectedManifest=baseline["manifestFingerprint"])
        assert progress(volume, 2, saved["revision"], status=409, expectedManifest="0" * 64) == saved
        progress(first, 1, scrollOffset=120, expectedManifest=source_manifest)
        assert read(volume, chapter="1", volume="2")["continuity"]["resume"] == {"pageIndex": 2, "scrollOffset": 120}

        chapter_one = read(volume, chapter="1", volume="2", bounded="true")
        assert chapter_one["pageCount"] == 2 and chapter_one["mapping"]["physicalFirstPage"] == 1, chapter_one
        assert chapter_one["progress"]["pageIndex"] == 0
        switched = read(volume, chapter="1", volume="2", bounded="true", fromContent=first,
                        fromPage=1, fromManifest=source_manifest)
        assert switched["progress"]["pageIndex"] == 1
        mismatched = read(volume, chapter="1", volume="2", bounded="true", fromContent=first,
                          fromPage=1, fromManifest="0" * 64)
        assert mismatched["progress"]["pageIndex"] == 0
        assert owner.request(window_path(chapter_one, "pages/0"), 200) == synthetic_png(45, 30, 40)
        assert owner.request(window_path(chapter_one, "pages/1"), 200) == synthetic_png(46, 30, 40)
        owner.request(window_path(chapter_one, "pages/2"), 404)
        chapter_next = get(window_path(chapter_one, "ending"))["next"]
        assert chapter_next["chapter"] == "2" and chapter_next["contentId"] == volume
        chapter_two = read(volume, chapter="2", volume="2", bounded="true")
        assert chapter_two["pageCount"] == 2 and chapter_two["progress"]["pageIndex"] == 1
        assert chapter_two["progress"]["scrollOffset"] == 275 and not chapter_two["progress"]["completed"]
        finish = {"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1, "completed": True, "finishBoundary": True}
        chapter_saved = json.loads(owner.request(window_path(chapter_one, "progress"), 200, method="PUT",
                                  token=owner.csrf(), body=finish))
        assert chapter_saved["completed"] and chapter_saved["revision"] == 1
        assert get(f"/api/reader/{volume}")["progress"] == saved
        assert not read(volume, chapter="2", volume="2", bounded="true")["progress"]["completed"]
        assert json.loads(owner.request(window_path(chapter_one, "progress"), 200, method="PUT",
                          token=owner.csrf(), body=finish)) == chapter_saved
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            completed = database.execute("SELECT chapter_id FROM canonical_chapter_state WHERE completed = 1").fetchall()
            assert completed == [(chapter_one["mapping"]["canonicalChapterId"],)], completed
        assert read(volume, chapter="1", volume="2", bounded="true", preview="true")["mapping"] is None

        folder_book = read(folder_content)
        folder_span = next(span for span in folder_book["continuity"]["chapters"] if span["chapter"] == "2")
        legacy_key = f"yomi-chapter:{folder_content}:{folder_span['chapterId']}:1:2:3"
        legacy_id = sha256(legacy_key.encode()).hexdigest()[:32]
        unverifiable_id = uuid4().hex
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
            database.executemany("""INSERT INTO yomi_chapter_slice(root_id, id, content_id, page_revision, first_page, page_count, manifest)
                                      VALUES (?, ?, ?, 1, 2, 2, ?)""",
                                 [(root.upper(), legacy_id, folder_content, folder_manifest),
                                  (root.upper(), unverifiable_id, folder_content, "0" * 64)])
        prior_slices = catalog(folder_series)
        hidden_folder = folder_path.with_suffix(".hidden")
        folder_path.rename(hidden_folder)
        try:
            # Listing an indexed slice uses its persisted page map independently of media I/O.
            assert catalog(folder_series) == prior_slices
        finally:
            hidden_folder.rename(folder_path)
        virtual_id = next(item["contentId"] for item in prior_slices if item["chapter"] == "2")
        assert virtual_id == legacy_id
        virtual = f"/api/yomi/v1/chapters/{root}/{virtual_id}"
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
        bounded_fallback = read(volume, chapter="1", volume="2", bounded="true")
        assert bounded_fallback["mappingFallback"] and bounded_fallback["pageCount"] == 5
        assert bounded_fallback["progress"]["pageIndex"] == 2
        owner.request(window_path(chapter_one, "pages/0"), 409)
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
        # The first Mihon catalog request after upgrade must discover the same chapter
        # ranges even when this volume was never opened and has no pre-upgrade links.
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            assert database.execute("SELECT 1 FROM reader_page_manifest WHERE content_id = ?",
                                    (unlisted["contentId"],)).fetchone() is None
            assert database.execute("SELECT 1 FROM yomi_chapter_slice WHERE content_id = ?",
                                    (unlisted["contentId"],)).fetchone() is None
        mihon = Browser(url)
        series_endpoint = f"/api/yomi/v1/series/{root}/{unlisted['seriesKey']}"
        unlisted_chapters = json.loads(mihon.request(series_endpoint, 200, bearer=token))["chapters"]
        assert [chapter["chapter"] for chapter in unlisted_chapters] == ["4", "3"], unlisted_chapters
        chapter_path = f"/api/yomi/v1/chapters/{root}/{unlisted_chapters[0]['contentId']}"
        assert json.loads(mihon.request(chapter_path, 200, bearer=token))["pageCount"] == 2
        revision = json.loads(mihon.request(chapter_path, 200, bearer=token))["pageRevision"]
        assert mihon.request(chapter_path + f"/pages/0?revision={revision}", 200, bearer=token) == synthetic_png(72, 30, 40)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            assert database.execute("SELECT fingerprint FROM reader_page_manifest WHERE content_id = ?",
                                    (unlisted["contentId"],)).fetchone()[0]
        assert json.loads(mihon.request(series_endpoint, 200, bearer=token))["chapters"] == unlisted_chapters
        unlisted_layouts = f"{LIBRARY_ROOTS}/{root}/series/{unlisted['seriesKey']}/release-layouts"
        upgraded_default, = get(unlisted_layouts)
        assert upgraded_default["isDefault"] and upgraded_default["revision"] == 0
        upgraded_layout = get(unlisted_layouts + "/" + upgraded_default["id"])["layout"]
        assert upgraded_layout["language"] == legacy_tags["language"] and upgraded_layout["group"] == legacy_tags["group"]
        assert [row["page"]["index"] for row in upgraded_layout["items"] if row.get("page")] == [0, 1, 2]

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

        # The old URL verifies its exact slice on demand, even before the upgraded catalog lists the series.
        yomi = Browser(url)
        meta = json.loads(yomi.request(virtual, 200, bearer=token))
        assert meta["pageCount"] == 2
        page = virtual + f"/pages/0?revision={meta['pageRevision']}"
        yomi.request(page, 304, bearer=token, headers={"If-None-Match": old_etag})
        assert yomi.headers["Cache-Control"] == "private, no-cache"
        assert next(item["contentId"] for item in catalog(folder_series) if item["chapter"] == "2") == virtual_id
        assert yomi.request(page, 200, bearer=token) == synthetic_png(53, 30, 40)

        yomi.request(virtual.rsplit("/", 1)[0] + "/" + unverifiable_id, 422, bearer=token)
        yomi.request(virtual + f"/pages/0?revision={meta['pageRevision'] + 1}", 409, bearer=token)
        yomi.request(virtual + f"/pages/3?revision={meta['pageRevision']}", 404, bearer=token)
        archive = virtual.rsplit("/", 1)[0] + "/" + folder_content
        assert json.loads(yomi.request(archive, 200, bearer=token))["pageCount"] == 4
        audit = f"/api/yomi/virtual-chapters/{root}/audit"
        yomi.request(audit, 401, bearer=token)
        assert next(item for item in get(audit) if item["id"] == unverifiable_id)["state"] == "unverified"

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


def verify_ordered_releases(executable, fixture):
    primary = fixture / "media" / "primary"
    primary.mkdir(parents=True)
    data = fixture / "data"
    password = uuid4().hex
    first_path, second_path = (primary / f"Layout Story Ch.0{number}.cbz" for number in (1, 2))
    write_archive(first_path, [(f"{i}.png", 80 + i) for i in range(4)],
                  '<ComicInfo><Pages><Page Image="0" Type="Story"/></Pages></ComicInfo>')
    write_archive(second_path, [(f"{i}.png", 90 + i) for i in range(2)])
    loose_path = primary / "Layout Story"
    loose_path.mkdir()
    for i in range(2):
        (loose_path / f"{i}.png").write_bytes(synthetic_png(100 + i, 30, 40))

    def sign_in(url):
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        return owner

    with start_app(executable, data, primary.parent, password) as url:
        owner = sign_in(url)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        files = {file["relativePath"]: file for file in owner.files(root, "?view=all")["items"]}
        first, second, loose = (files[path.name] for path in (first_path, second_path, loose_path))
        series = first["seriesKey"]
        assert series == loose["seriesKey"], (first, loose)
        series_url = f"{LIBRARY_ROOTS}/{root}/series/{series}"
        owner.request(series_url + "/metadata", 200, method="PUT", token=owner.csrf(),
                      body={"title": "Layout Story", "kind": "manga"})
        layouts = series_url + "/release-layouts"

        def get(path):
            return json.loads(owner.request(path, 200))

        def source(entry):
            return get(f"{layouts}/source/{entry['contentId']}?file={entry['id']}")

        first_source, second_source, loose_source = map(source, (first, second, loose))
        assert loose["extension"] == "images" and first_source["pageCount"] == 4
        assert first_source["roles"] == {"0": "story"}
        assert len(first_source["spans"]) == len(second_source["spans"]) == 1
        implicit, = get(layouts)
        default_url = layouts + "/" + implicit["id"]
        assert get(default_url + "/overview")["coveredCanonicalChapters"] == 2

        def node(kind, label, parent=None, **attributes):
            return {"id": uuid4().hex, "kind": kind, "label": label, "parentId": parent, **attributes}

        def page(entry, indexed, index, parent, **attributes):
            return {"id": uuid4().hex, "kind": "page", "parentId": parent,
                    "page": {"contentId": entry["contentId"], "manifest": indexed["manifestFingerprint"], "index": index},
                    **attributes}

        def link(node, entry, indexed, first_page, last_page, pages):
            span, = indexed["spans"]
            return {"id": uuid4().hex, "node": node, "chapterId": span["chapterId"], "contentId": entry["contentId"],
                    "manifest": indexed["manifestFingerprint"], "spanFirst": span["firstPage"], "spanLast": span["lastPage"],
                    "first": first_page, "last": last_page, "occurrences": [page["id"] for page in pages]}

        volume = node("volume", "1")
        part, combined, bonus, empty = (node("chapter", label, volume["id"], exclusive=label == "99")
                                        for label in ("1", "2", "99", "100"))
        toc = page(loose, loose_source, 0, volume["id"], role="contents")
        part_pages = [page(first, first_source, index, part["id"]) for index in (0, 2)]
        combined_pages = [page(first, first_source, 3, combined["id"], role="credits"),
                          page(loose, loose_source, 1, combined["id"]), page(second, second_source, 0, combined["id"])]
        bonus_page = page(first, first_source, 1, bonus["id"])
        extra = page(second, second_source, 1, combined["id"], extra=True, role="front-cover")
        portions = [link(part["id"], first, first_source, 0, 1, part_pages),
                    link(combined["id"], first, first_source, 2, 3, combined_pages[:1]),
                    link(combined["id"], second, second_source, 0, 1, combined_pages[1:])]
        layout = {"name": "Chronological", "items": [volume, toc, part, *part_pages, combined, *combined_pages,
                                                     bonus, bonus_page, empty, extra], "correspondence": portions}
        alternate = layouts + "/" + uuid4().hex

        def save(path, revision, draft, status=200):
            response = owner.request(path, status, method="PUT", token=owner.csrf(), body={"revision": revision, "layout": draft})
            return json.loads(response) if response else None

        default = get(default_url)["layout"]
        # A 0097 snapshot had the same occurrence IDs and lacked reviewed portions.
        legacy = dict(default, correspondence=None)
        assert save(default_url, 0, legacy)["revision"] == 1
        bad_link = {**portions[0], "chapterId": uuid4().hex}
        save(alternate, 0, {**layout, "correspondence": [bad_link, *portions[1:]]}, 409)
        saved = save(alternate, 0, layout)
        assert saved["revision"] == 1 and all(portion["binding"] for portion in saved["layout"]["correspondence"])
        anchor = f"/api/reader/{first['contentId']}"
        anchor_query = urlencode({"file": first["id"], "root": root, "series": series, "release": saved["id"]})
        policy = series_url + "/release-policy"
        assert get(policy) == {"releaseId": None, "fallback": "strict", "priority": []}
        Browser(url).request(policy, 401)
        owner.request(policy, 400, method="PUT", body={"releaseId": saved["id"]})
        owner.request(policy, 409, method="PUT", token=owner.csrf(), body={"releaseId": uuid4().hex})
        owner.request(policy, 204, method="PUT", token=owner.csrf(), body={"releaseId": saved["id"]})
        assert get(policy)["releaseId"] == saved["id"]
        preferred_query = urlencode({"file": first["id"], "root": root, "series": series, "useReleasePreference": "true"})
        preferred_start = get(anchor + "?" + preferred_query)
        assert preferred_start["mapping"]["release"] == saved["id"]
        owner.request(window_path(preferred_start, "progress"), 200, method="PUT", token=owner.csrf(),
                      body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 0, "completed": True, "finishBoundary": True})
        assert get(anchor + "?" + preferred_query)["mapping"]["node"] == part["id"]
        assert get(anchor)["mapping"] is None  # Existing physical links remain explicit unless the client enables preferences.

        # A partial correspondence must not complete the canonical chapter even after the mapped section is read.
        partial_portion = {**portions[0], "last": 0, "occurrences": [part_pages[0]["id"]]}
        incomplete = save(layouts + "/" + uuid4().hex, 0, {**layout, "name": "Partial chapter",
                          "correspondence": [partial_portion]})
        partial_query = urlencode({"file": first["id"], "root": root, "series": series,
                                   "release": incomplete["id"], "node": part["id"]})
        partial = get(anchor + "?" + partial_query)
        finish_part = {"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1, "completed": True, "finishBoundary": True}
        csrf = owner.csrf()
        partial_result = json.loads(owner.request(window_path(partial, "progress"), 200, method="PUT", token=csrf, body=finish_part))
        assert partial_result["completed"]
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            assert database.execute("SELECT chapter_id FROM canonical_chapter_state WHERE completed = 1").fetchall() == []

        full_portion = {**portions[0], "last": portions[0]["spanLast"]}
        full_url = layouts + "/" + uuid4().hex
        full = save(full_url, 0, {**layout, "name": "Complete chapter", "correspondence": [full_portion, *portions[1:]]})
        part_query = urlencode({"file": first["id"], "root": root, "series": series, "release": full["id"], "node": part["id"]})
        part_book = get(anchor + "?" + part_query)
        part_progress = window_path(part_book, "progress")
        finish_part = {**finish_part, "updateId": str(uuid4())}
        owner.request(part_progress, 400, method="PUT", token=csrf, body={**finish_part, "pageIndex": 0})
        hidden_current = first_path.with_suffix(".hidden")
        first_path.rename(hidden_current)
        try:
            owner.request(part_progress, 422, method="PUT", token=csrf, body=finish_part)
        finally:
            hidden_current.rename(first_path)
        assert get(anchor + "?" + part_query)["progress"] == part_book["progress"]

        hidden_unrelated = second_path.with_suffix(".hidden")
        second_path.rename(hidden_unrelated)
        try:
            completed_part = json.loads(owner.request(part_progress, 200, method="PUT", token=csrf, body=finish_part))
        finally:
            hidden_unrelated.rename(second_path)
        assert completed_part["completed"] and completed_part["revision"] == 1
        assert json.loads(owner.request(part_progress, 200, method="PUT", token=csrf, body=finish_part)) == completed_part
        owner.request(part_progress, 409, method="PUT", token=csrf, body={**finish_part, "updateId": str(uuid4())})
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            completed = database.execute("SELECT chapter_id FROM canonical_chapter_state WHERE completed = 1").fetchall()
            assert completed == [(portions[0]["chapterId"],)], (completed, portions[0])
        assert save(full_url, 1, {**full["layout"], "name": "Updated complete chapter"})["revision"] == 2
        stale = owner.request(part_progress, 409, method="PUT", token=csrf, body={**finish_part, "baseRevision": 1})
        assert json.loads(stale)["mappingChanged"]

        native_series = f"/api/yomi/v1/series/{root}/{series}"
        native = get(native_series + "?nativeLayouts=true")["nativeChapters"]
        assert [entry["title"] for entry in reversed(native)] == ["Additional pages", "Chapter 1", "Chapter 2", "Chapter 99"]
        native_path = "/api/yomi/v1/" + next(entry["path"] for entry in native if entry["title"] == "Chapter 2")
        native_manifest = get(native_path)
        assert native_manifest["pageCount"] == 3
        assert owner.request(native_path + f"/pages/1?revision={native_manifest['pageRevision']}", 200) == synthetic_png(101, 30, 40)
        owner.request(native_path + "/pages/1?revision=0", 409)
        assert "nativeChapters" not in get(native_series)
        layout_reader = native_series + "/layout-reader"
        chooser = get(layout_reader + "?chapters=true")
        assert chooser["preferred"] == saved["id"] and chooser["release"] == saved["id"]
        assert chooser["chapters"] == list(reversed(native))
        assert chooser["chapters"][0]["pageRevision"] == native_manifest["pageRevision"]
        owner.request(layout_reader + "?release=" + uuid4().hex, 404)
        owner.request(layout_reader, 400, method="PUT", body={"releaseId": saved["id"]})

        # A translated layout uses different physical pages but the same reviewed canonical source offsets.
        translation = layouts + "/" + uuid4().hex
        translated = node("chapter", "11")
        translated_page = page(second, second_source, 0, translated["id"])
        translated_portion = link(translated["id"], first, first_source, 0, 0, [translated_page])
        target = save(translation, 0, {"name": "Translation", "items": [translated, translated_page],
            "correspondence": [translated_portion]})["id"]
        switching = f"{anchor}/release-switch?" + urlencode({"file": first["id"], "root": root, "series": series,
            "release": saved["id"], "node": part["id"], "target": target, "fromContent": first["contentId"],
            "fromManifest": first_source["manifestFingerprint"], "fromPage": 0})
        match = get(switching)
        assert match["status"] == "exact" and match["node"] == translated["id"]
        assert match["position"]["contentId"] == second["contentId"] and match["position"]["index"] == 0
        origin_book = get(anchor + "?" + anchor_query + "&node=" + part["id"])
        mapped_switch = window_path(origin_book, "release-switch/0") + "&target=" + target
        assert get(mapped_switch) == match
        assert get(anchor + "?" + anchor_query + "&node=" + part["id"])["progress"] == origin_book["progress"]
        Browser(url).request(mapped_switch, 401)
        for offset in (-1, origin_book["pageCount"]):
            owner.request(window_path(origin_book, f"release-switch/{offset}") + "&target=" + target, 404)
        owner.request(window_path(origin_book, "release-switch/0") + "&target=invalid", 400)
        owner.request(window_path(origin_book, "release-switch/0") + "&target=" + uuid4().hex, 409)
        displaced = first_path.with_suffix(".displaced")
        first_path.rename(displaced)
        try:
            owner.request(mapped_switch, 404)
        finally:
            displaced.rename(first_path)
        part_entry = next(entry for entry in native if entry["title"] == "Chapter 1")
        native_switch = "/api/yomi/v1/" + part_entry["path"] + "/switch"
        native_match_query = "?" + urlencode({"target": target, "page": 0, "revision": part_entry["pageRevision"]})
        native_match = get(native_switch + native_match_query)["match"]
        assert native_match["node"] == translated["id"] and native_match["pageIndex"] == 0
        owner.request(native_switch + f"?target={target}&page=0&revision=0", 409)
        owner.request(layout_reader, 204, method="PUT", token=owner.csrf(), body={"releaseId": target})
        assert get(policy)["releaseId"] == target
        owner.request(layout_reader, 204, method="PUT", token=owner.csrf(), body={"releaseId": saved["id"]})
        confirmed_switch = anchor + "?" + urlencode({"file": first["id"], "root": root, "series": series,
            "release": target, "node": translated["id"], "fromContent": match["position"]["contentId"],
            "fromManifest": match["position"]["manifest"], "fromPage": match["position"]["index"]})
        translated_reader = get(confirmed_switch)
        assert translated_reader["mapping"]["release"] == target
        assert owner.request(window_path(translated_reader, "pages/0"), 200) == synthetic_png(90, 30, 40)
        displaced = second_path.with_suffix(".displaced")
        second_path.rename(displaced)
        try:
            assert get(confirmed_switch)["mappingFallback"]
        finally:
            displaced.rename(second_path)
        boundary = get(window_path(translated_reader, "ending") + "&returnRelease=" + saved["id"])
        assert boundary["next"]["node"] == part["id"] and boundary["next"]["position"]["index"] == 2
        assert get(policy)["releaseId"] == saved["id"]

        replacement_url = layouts + "/" + uuid4().hex
        replacement = node("chapter", "20")
        replacement_pages = [page(second, second_source, index, replacement["id"]) for index in (0, 1)]
        replacement_id = save(replacement_url, 0, {"name": "Complete fallback", "items": [replacement, *replacement_pages],
            "correspondence": [link(replacement["id"], second, second_source, 0, 1, replacement_pages)]})["id"]
        fallback_query = urlencode({"file": second["id"], "root": root, "series": series, "chapter": second_source["spans"][0]["chapter"],
            "bounded": "true", "useReleasePreference": "true"})
        fallback_reader = f"/api/reader/{second['contentId']}?{fallback_query}"
        owner.request(policy, 204, method="PUT", token=owner.csrf(), body={"releaseId": target})
        strict = get(fallback_reader)
        assert strict["preferredReleaseUnavailable"] and strict["mapping"]["release"] is None
        owner.request(policy, 204, method="PUT", token=owner.csrf(),
                      body={"releaseId": target, "fallback": "priority", "priority": [saved["id"], replacement_id]})
        alternate_read = get(fallback_reader)
        assert alternate_read["fallbackRelease"] == "Complete fallback" and alternate_read["mapping"]["release"] == replacement_id
        assert alternate_read["fallbackReturnRelease"] == target
        owner.request(policy, 204, method="PUT", token=owner.csrf(), body={"releaseId": saved["id"], "fallback": "strict", "priority": []})

        web_chapter = anchor + "?" + anchor_query + "&node=" + combined["id"]
        physical_saved = json.loads(owner.request(anchor + "/progress", 200, method="PUT", token=owner.csrf(),
            body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1}))
        front = get(anchor + "?" + anchor_query)
        assert front["pageCount"] == 1 and front["mapping"]["label"] == "Additional pages", front
        assert owner.request(window_path(front, "pages/0"), 200) == synthetic_png(100, 30, 40)
        assert get(window_path(front, "ending"))["next"]["node"] == part["id"]
        web = get(web_chapter)
        assert web["pageCount"] == 3 and web["progress"]["pageIndex"] == 0, web
        assert any(option["id"] == saved["id"] and option["pages"] == 7 for option in get(anchor + "/releases")["layouts"])
        shared_position = urlencode({"fromContent": first["contentId"], "fromManifest": first_source["manifestFingerprint"], "fromPage": 3})
        assert get(anchor + "?" + anchor_query + "&" + shared_position)["mapping"]["node"] == combined["id"]
        assert owner.request(window_path(web, "pages/1"), 200) == synthetic_png(101, 30, 40)
        assert get(window_path(web, "ending"))["next"]["node"] == bonus["id"]
        owner.request(window_path(web, "pages/3"), 404)
        Browser(url).request(window_path(web, "pages/0"), 401)
        owner.request(window_path(web, "progress"), 200, method="PUT", token=owner.csrf(),
                      body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 0, "scrollOffset": 390})
        assert get(anchor)["progress"] == physical_saved
        assert get("/api/reader/resume")["mapping"]["node"] == combined["id"]
        overview = get(alternate + "/overview")
        assert overview["canonicalChapters"] == overview["coveredCanonicalChapters"] == 2, overview
        assert overview["chapters"] == 4 and overview["normalPages"] == 7 and overview["extras"] == 1, overview
        status = {chapter["id"]: chapter for chapter in overview["chapterDetails"]}
        assert status[bonus["id"]]["exclusive"] and status[empty["id"]]["availability"] == "missing"
        assert all(review["verified"] for review in overview["correspondence"])
        assert status[combined["id"]]["label"] == "2" and status[combined["id"]]["volume"] == "1"
        comparison = get(alternate + "/overview?includeSources=false")
        evidence = {review["id"]: review for review in comparison["correspondence"]}
        assert evidence[portions[0]["id"]]["evidence"]["chapterId"] == evidence[portions[1]["id"]]["evidence"]["chapterId"]
        assert evidence[portions[0]["id"]]["node"] != evidence[portions[1]["id"]]["node"]
        assert len({review["evidence"]["chapterId"] for review in evidence.values() if review["node"] == combined["id"]}) == 2
        default_overview = get(default_url + "/overview")
        assert default_overview["chapters"] == 2 and default_overview["canonicalChapters"] == comparison["canonicalChapters"]

        # An unsaved layout can be inspected without creating a release or replacing its saved revision.
        draft_layout = {**layout, "items": [item for item in layout["items"] if item["id"] != empty["id"]]}
        draft_overview = json.loads(owner.request(alternate + "/overview", 200, method="POST", token=owner.csrf(),
            body={"revision": 1, "layout": draft_layout}))
        assert draft_overview["chapters"] == 3 and draft_overview["canonicalChapters"] == 2
        assert get(alternate + "/overview")["chapters"] == 4
        owner.request(alternate + "/overview", 409, method="POST", token=owner.csrf(), body={"revision": 0, "layout": draft_layout})
        owner.request(alternate + "/overview", 400, method="POST", body={"revision": 1, "layout": draft_layout})
        sequence = alternate + "/sequence"
        query = f"?revision=1&node={combined['id']}"
        manifest = get(sequence + query)
        assert manifest["pageCount"] == 3 and manifest["available"] and manifest["revision"] == 1
        assert owner.request(sequence + "/0?revision=1", 200) == synthetic_png(100, 30, 40)
        for index, red in enumerate((83, 101, 90)):
            assert owner.request(f"{sequence}/{index}{query}", 200) == synthetic_png(red, 30, 40)
            assert owner.headers["X-Reader-Occurrence"] == combined_pages[index]["id"]
            if index == 1:
                loose_etag = owner.headers["ETag"]
        owner.request(f"{sequence}/3{query}", 404)
        assert owner.request(f"{sequence}/0{query}&extras=true", 200) == synthetic_png(91, 30, 40)
        position = sequence + "/positions/" + combined_pages[1]["id"]
        assert get(position + query)["index"] == 1
        Browser(url).request(position + query, 401)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            database.execute("UPDATE reader_page_manifest SET fingerprint = ? WHERE content_id = ?", ("0" * 64, loose["contentId"]))
            database.commit()
            try:
                assert not get(sequence + query)["available"]
                owner.request(sequence + "/1" + query, 404, headers={"If-None-Match": loose_etag})
            finally:
                database.execute("UPDATE reader_page_manifest SET fingerprint = ? WHERE content_id = ?",
                                 (loose_source["manifestFingerprint"], loose["contentId"]))
                database.commit()

        export = {"releaseId": saved["id"], "order": "layout", "numbering": "sequential"}
        owner.request(layouts + "/mihon", 204, method="PUT", token=owner.csrf(), body={"export": export})
        token = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
        yomi = Browser(url)
        assert "nativeChapters" not in json.loads(yomi.request(native_series + "?nativeLayouts=true", 200, bearer=token))
        yomi.request(native_path, 401, bearer=token)
        yomi.request(layout_reader, 401, bearer=token)
        yomi.request(native_switch + native_match_query, 401, bearer=token)
        catalog = json.loads(yomi.request(f"/api/yomi/v1/series/{root}/{series}", 200, bearer=token))["chapters"]
        target = next(chapter for chapter in catalog if chapter["chapter"] == "2")
        mobile = f"/api/yomi/v1/chapters/{root}/{target['contentId']}"
        mobile_manifest = json.loads(yomi.request(mobile, 200, bearer=token))
        mobile_url = f"{mobile}/pages/1?revision={mobile_manifest['pageRevision']}"
        assert yomi.request(mobile_url, 200, bearer=token) == synthetic_png(101, 30, 40)

        contributing_page = loose_path / "1.png"
        hidden = contributing_page.with_suffix(".hidden")
        contributing_page.rename(hidden)
        try:
            assert not get(sequence + query)["available"]
            web_fallback = get(web_chapter)
            assert web_fallback["mappingFallback"] and web_fallback["pageCount"] == 4
            assert web_fallback["progress"]["pageIndex"] == 3 and web_fallback["progress"]["scrollOffset"] == 390
            failure = get(alternate + "/overview")
            assert next(chapter for chapter in failure["chapterDetails"] if chapter["id"] == combined["id"])["availability"] == "partial"
            yomi.request(mobile, 422, bearer=token)
            yomi.request(mobile_url, 422, bearer=token)
        finally:
            hidden.rename(contributing_page)
        owner.request(window_path(web, "progress"), 200, method="PUT", token=owner.csrf(),
                      body={"updateId": str(uuid4()), "baseRevision": 1, "pageIndex": 1, "scrollOffset": 170})

        changes = {combined_pages[0]["id"]: {"extra": True}, combined["id"]: {"label": "2.5"}}
        changed = {**layout, "items": [{**item, **changes.get(item["id"], {})} for item in layout["items"]]}
        assert save(alternate, 1, changed)["revision"] == 2
        owner.request(window_path(web, "pages/0"), 409)
        assert json.loads(owner.request(mapped_switch, 409))["mappingChanged"]
        relocated = get(web_chapter)
        assert relocated["mapping"]["id"] == web["mapping"]["id"] and len(relocated["pageSizes"]) == 2
        assert relocated["progress"]["pageIndex"] == 0 and relocated["progress"]["scrollOffset"] == 170
        assert not relocated["mapping"]["canFinishFromResume"]
        assert owner.request(window_path(relocated, "pages/0"), 200) == synthetic_png(101, 30, 40)
        now = query.replace("revision=1", "revision=2")
        assert get(sequence + now)["id"] == manifest["id"]
        assert get(position + now)["index"] == 0
        owner.request(position + query, 404)
        yomi.request(mobile_url, 409, bearer=token)
        assert owner.request(sequence + "/0" + now, 200) == synthetic_png(101, 30, 40)
        assert owner.request(sequence + "/0" + now + "&extras=true", 200) == synthetic_png(83, 30, 40)
        overview = get(alternate + "/overview")
        assert overview["coveredCanonicalChapters"] == 1 and overview["partialCanonicalChapters"] == 1, overview
        assert next(review for review in overview["correspondence"] if review["id"] == portions[1]["id"])["reason"] == "Release pages changed"
        assert next(review for review in overview["correspondence"] if review["id"] == portions[1]["id"])["evidence"] is None
        assert get(default_url)["layout"]["items"] == legacy["items"]
        first_default = next(item for item in legacy["items"] if item.get("page") and not item["extra"])
        default_position = default_url + "/sequence/positions/" + first_default["id"] + "?revision=1"
        assert get(default_position)["index"] >= 0

    with start_app(executable, data, primary.parent, password) as url:
        owner = sign_in(url)
        assert get(web_chapter)["progress"] == relocated["progress"]
        assert get(anchor)["progress"] == physical_saved

    # Restore the legacy columns and re-run the migration against populated layout and full-file positions.
    target_schema = entries(data)[-1][0]
    occurrence_schema = next(version for version, name, _ in entries(data) if name.startswith("0098"))
    with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
        drop_yomi_registry_schema(database)
        database.execute("DROP TABLE reader_mapped_progress_event")
        database.execute("DROP TABLE reader_mapped_progress")
        database.execute("DROP INDEX publication_release_page_occurrence")
        database.execute("ALTER TABLE publication_release_page DROP COLUMN occurrence_id")
        database.execute("DELETE FROM schema_migration WHERE version >= ?", (occurrence_schema,))
        database.commit()
    run_migrations(executable, data)
    verified_snapshot(data, occurrence_schema - 1, target_schema)
    with start_app(executable, data, primary.parent, password) as url:
        owner = sign_in(url)
        assert get(default_position)["page"] == first_default["page"]
        assert get(position + now)["index"] == 0
        assert owner.request(sequence + "/0" + now + "&extras=true", 200) == synthetic_png(83, 30, 40)
        assert get(alternate + "/overview")["partialCanonicalChapters"] == 1
        assert get(anchor)["progress"] == physical_saved


def verify_yomi_registry(executable, fixture):
    primary = fixture / "media" / "primary"
    primary.mkdir(parents=True)
    data = fixture / "data"
    password = uuid4().hex
    archive = primary / "Registry Story Vol.01.cbz"
    write_archive(archive, [("cover.png", 100), *((f"{index:03}.png", 100 + index) for index in range(1, 9))])
    labels = ["999999.000001", "999999.000002", "999999.000003", "Omake"]
    with start_app(executable, data, primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        file, = owner.files(root, "?view=all")["items"]
        content, series = file["contentId"], file["seriesKey"]
        base = f"{LIBRARY_ROOTS}/{root}/series/{series}"
        catalog_path = f"/api/yomi/v1/series/{root}/{series}"

        def put(path, payload, status=204):
            return owner.request(path, status, method="PUT", body=payload, token=owner.csrf())

        put(base + "/metadata", {"title": "Registry Story", "kind": "manga"}, 200)
        put(base + "/coverage?published=true", {"contentId": content, "volume": "1", "chapters": labels})
        editor = f"{base}/chapter-starts/{file['id']}?contentId={content}"

        def set_starts(starts):
            review = json.loads(owner.request(editor, 200))
            assert [row["chapter"] for row in review["chapters"]] == labels
            put(editor, {"revision": review["revision"], "starts": {
                row["chapterId"]: page for row, page in zip(review["chapters"], starts, strict=True)}})

        set_starts([2, 4, 7, 9])
        token = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
        reader = Browser(url)

        def get(path):
            return json.loads(reader.request(path, 200, bearer=token))

        initial = get(catalog_path)["chapters"]
        assert [row["chapter"] for row in initial] == list(reversed(labels)), initial
        assert all(f"Chapter {row['chapter']}" in row["title"] for row in initial)
        target = next(row["contentId"] for row in initial if row["chapter"] == labels[1])
        path = f"/api/yomi/v1/chapters/{root}/{target}"
        manifest = get(path)
        old_revision = manifest["pageRevision"]
        assert manifest["pageCount"] == 3
        assert reader.request(path + f"/pages/0?revision={old_revision}", 200, bearer=token) == synthetic_png(103, 30, 40)
        old_etag = reader.headers["ETag"]
        reader.request(path + "/pages/0", 409, bearer=token)
        reader.request(path + f"/pages/-1?revision={old_revision}", 404, bearer=token)
        reader.request(path.replace(root, str(uuid4())), 422, bearer=token)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            projected = database.execute("SELECT generation, chapters FROM yomi_catalog_projection").fetchall()
            assert len(projected) == 1 and json.loads(projected[0][1])
        # A hit reads the persisted projection. The temporary media move does not cause an archive open.
        hidden = archive.with_suffix(".hidden")
        archive.rename(hidden)
        try:
            assert get(catalog_path)["chapters"] == initial
            reader.request(path, 422, bearer=token)
        finally:
            hidden.rename(archive)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            assert database.execute("SELECT generation, chapters FROM yomi_catalog_projection").fetchall() == projected

        set_starts([2, 5, 7, 9])
        # Refreshing the chapter directly must detect the edit even before the catalog is fetched again.
        changed = get(path)
        assert changed["pageCount"] == 2 and changed["pageRevision"] > old_revision
        reader.request(path + f"/pages/0?revision={old_revision}", 409, bearer=token, headers={"If-None-Match": old_etag})
        assert reader.request(path + f"/pages/0?revision={changed['pageRevision']}", 200, bearer=token) == synthetic_png(104, 30, 40)
        assert [row["contentId"] for row in get(catalog_path)["chapters"]] == [row["contentId"] for row in initial]
        put(base + "/metadata", {"title": "Registry Story Revised", "kind": "manga"}, 200)
        assert get(catalog_path)["title"] == "Registry Story Revised" and get(path) == changed
        renamed = primary / "Registry Story Vol.01 (Digital).cbz"
        archive.rename(renamed)
        owner.scan(root)
        assert [row["contentId"] for row in get(catalog_path)["chapters"]] == [row["contentId"] for row in initial]
        assert get(path) == changed

    with start_app(executable, data, primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        reader = Browser(url)
        assert get(path) == changed
        assert [row["contentId"] for row in get(catalog_path)["chapters"]] == [row["contentId"] for row in initial]
        folder = next(item for item in owner.roots() if item["id"] == root)
        put(f"{LIBRARY_ROOTS}/{root}", {"path": folder["path"], "kind": "import"}, 200)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            assert database.execute("SELECT active FROM yomi_virtual_chapter WHERE id = ?", (target,)).fetchone() == (0,)
        reader.request(catalog_path, 404, bearer=token)
        reader.request(path, 422, bearer=token)
        put(f"{LIBRARY_ROOTS}/{root}", {"path": folder["path"], "kind": "library"}, 200)
        assert get(path) == changed

        write_archive(primary / "Unrelated Control.cbz", [("01.png", 209)])
        renamed.unlink()
        owner.scan(root)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            assert database.execute("SELECT active FROM yomi_virtual_chapter WHERE id = ?", (target,)).fetchone() == (0,)
        reader.request(catalog_path, 404, bearer=token)
        reader.request(path, 422, bearer=token)
        reader.request(path + f"/pages/0?revision={changed['pageRevision']}", 422, bearer=token)
        audit = json.loads(owner.request(f"/api/yomi/virtual-chapters/{root}/audit", 200))
        assert next(row for row in audit if row["id"] == target)["state"] == "retired"
        owner.request("/api/yomi/reader-token", 204, method="DELETE", token=owner.csrf())
        reader.request(path, 401, bearer=token)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="yomifold-t08-") as temporary:
        verify_offsets(args.app.resolve(), Path(temporary))
    with TemporaryDirectory(prefix="yomifold-t17-") as temporary:
        verify_ordered_releases(args.app.resolve(), Path(temporary))
    with TemporaryDirectory(prefix="yomifold-t09-") as temporary:
        verify_yomi_registry(args.app.resolve(), Path(temporary))
    print("Reader offsets, ordered releases, stable Yomi chapter URLs, range revisions, and migration passed")
