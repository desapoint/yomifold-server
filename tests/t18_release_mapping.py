#!/usr/bin/env python3
"""Verify that Auto-map previews and saved drafts share the real publication layout contracts."""

import argparse
import json
import sqlite3
from contextlib import closing
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4

from foundation_smoke import Browser, LIBRARY_ROOTS, drop_reader_visibility_schema, start_app, synthetic_png, wait_for_server, webp_dimensions
from migrations_smoke import run_migrations, verified_snapshot
from t08_reader_offsets import write_archive


def verify(executable, fixture):
    primary = fixture / "media" / "primary"
    source_folder = primary / "Mapped Story"
    source_folder.mkdir(parents=True)
    volume_path = source_folder / "Mapped Story Vol.03.cbz"
    write_archive(volume_path, [
        ("cover.png", 50), ("Ch.13/01.png", 51), ("Ch.13/02.png", 52),
        ("Ch.13.5/01.png", 53), ("Ch.14/01.png", 54),
    ])
    chapter_path = source_folder / "Mapped Story Ch.15.cbz"
    write_archive(chapter_path, [("01.png", 56), ("02.png", 57)])
    foreign_path = primary / "Different Story Ch.01.cbz"
    write_archive(foreign_path, [("01.png", 60)])
    password = uuid4().hex
    with start_app(executable, fixture / "data", primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        files = {Path(item["relativePath"]).name: item for item in owner.files(root, "?view=all")["items"]}
        volume, chapter, foreign = (files[path.name] for path in (volume_path, chapter_path, foreign_path))
        series = volume["seriesKey"]
        assert chapter["seriesKey"] == series
        for key, title in ((series, "Mapped Story"), (foreign["seriesKey"], "Different Story")):
            owner.request(f"{LIBRARY_ROOTS}/{root}/series/{key}/metadata", 200, method="PUT", token=owner.csrf(),
                          body={"title": title, "kind": "manga"})
        owner.request(f"{LIBRARY_ROOTS}/{root}/series/{series}/coverage?published=true", 204,
                      method="PUT", token=owner.csrf(),
                      body={"contentId": volume["contentId"], "volume": "3", "chapters": ["13", "13.5", "14"]})

        endpoint = f"{LIBRARY_ROOTS}/{root}/series/{series}/release-layouts"

        def get(route):
            return json.loads(owner.request(route, 200))

        def post(layout, sources, destination=None, reviewed=False, status=200):
            body = {"layout": layout, "sources": sources, "destination": destination, "reviewed": reviewed}
            response = owner.request(endpoint + "/auto-map", status, method="POST", token=owner.csrf(), body=body)
            return json.loads(response) if status == 200 else None

        def read_source(file, path=endpoint):
            return get(f"{path}/source/{file['contentId']}?file={file['id']}")

        def reference(file, manifest):
            return {"fileId": file["id"], "contentId": file["contentId"], "manifest": manifest}

        volume_details = read_source(volume)
        assert sorted(volume_details["paths"]) == sorted(["cover.png", "Ch.13/01.png", "Ch.13/02.png", "Ch.13.5/01.png", "Ch.14/01.png"]), volume_details
        assert [(span["chapter"], span["firstPage"], span["lastPage"]) for span in volume_details["spans"]] == [
            ("13.5", 1, 1), ("13", 2, 3), ("14", 4, 4)], volume_details
        source = reference(volume, volume_details["manifestFingerprint"])
        next_source = reference(chapter, read_source(chapter)["manifestFingerprint"])
        foreign_source = reference(foreign, read_source(foreign, endpoint.replace(series, foreign["seriesKey"]))["manifestFingerprint"])
        empty = {"name": "Verified draft", "items": []}
        released = get(endpoint)
        Browser(url).request(endpoint + "/auto-map", 401, method="POST", body={"layout": empty, "sources": [source]})
        owner.request(endpoint + "/auto-map", 400, method="POST", body={"layout": empty, "sources": [source]})
        post(empty, [foreign_source], reviewed=True, status=404)
        post(empty, [{**source, "manifest": "0" * 64}], reviewed=True, status=409)
        post(empty, [{**source, "first": 0, "last": 5}], status=409)
        post(empty, [{**source, "first": 2, "last": 1}], status=400)
        part = post(empty, [{**source, "first": 0, "last": 1}])
        assert part["assigned"] == 1 and part["unresolved"] == 1
        assert [item["label"] for item in part["layout"]["items"] if item["kind"] == "chapter"] == ["13.5"]

        target = uuid4().hex
        initial = {"name": "Alternate", "items": [{"id": target, "kind": "volume", "label": "2"}]}
        conflict = post(initial, [source], target)
        assert conflict["layout"]["items"][0]["id"] == target and len(conflict["layout"]["items"]) == 1
        assert conflict["assigned"] == 0 and conflict["unresolved"] == 5
        assert all(issue["canReview"] for issue in conflict["issues"])
        reviewed = post(initial, [source], target, reviewed=True)
        assert reviewed["assigned"] == 4 and reviewed["unresolved"] == 1
        assert all(item["parentId"] == target for item in reviewed["layout"]["items"] if item["kind"] == "chapter")
        assert [(span["volume"], span["chapter"]) for span in read_source(volume)["spans"]] == [
            ("3", "13.5"), ("3", "13"), ("3", "14")]

        volume_3, chapter_14 = uuid4().hex, uuid4().hex
        existing = {"name": "Verified draft", "items": [
            {"id": volume_3, "kind": "volume", "label": "3"},
            {"id": chapter_14, "kind": "chapter", "label": "14", "parentId": volume_3},
        ]}
        preview = post(existing, [source, next_source])
        assert preview["assigned"] == 6 and preview["unresolved"] == 1, preview
        projected = preview["layout"]
        assert [(item["id"], item["label"]) for item in projected["items"] if item["kind"] == "chapter"][2] == (chapter_14, "14")
        assert [item["label"] for item in projected["items"] if item["kind"] == "chapter"] == ["13", "13.5", "14", "15"]
        assert get(endpoint) == released and read_source(volume)["assignments"] == []
        again = post(projected, [source])
        assert again["assigned"] == 0 and again["unresolved"] == 1 and again["layout"] == projected

        release = uuid4().hex
        named_release = endpoint + "/" + release
        source_tags = f"/api/releases/{root}/files/{volume['id']}"
        original_tags = get(source_tags)["tags"]
        release_tags = {"censorship": "decensored", "color": "full-color", "sourceType": "digital"}
        tagged_layout = {**projected, **release_tags}
        for field in release_tags:
            owner.request(named_release, 400, method="PUT", token=owner.csrf(),
                          body={"layout": {**tagged_layout, field: "invalid"}, "revision": 0})
        edition = json.loads(owner.request(named_release, 200, method="PUT", token=owner.csrf(),
                                           body={"layout": tagged_layout, "revision": 0}))
        assert edition["revision"] == 1
        saved_layout = get(named_release)["layout"]
        assert all(saved_layout[field] == value for field, value in release_tags.items())
        assert get(source_tags)["tags"] == original_tags
        chapter_13_5 = next(item["id"] for item in edition["layout"]["items"] if item.get("label") == "13.5")
        assignments = read_source(volume)["assignments"]
        assert {item["index"] for item in assignments} == {1, 2, 3, 4}
        assert next(item for item in assignments if item["index"] == 1)["parentId"] == chapter_13_5
        assert owner.request(named_release + f"/sequence/0?revision=1&node={chapter_13_5}", 200) == synthetic_png(53, 30, 40)
        assert read_source(volume)["spans"] == volume_details["spans"]
        owner.request(named_release, 200, method="PUT", token=owner.csrf(),
                      body={"layout": {**edition["layout"], "censorship": "unknown"}, "revision": 1})
        assert get(named_release)["layout"]["censorship"] == "unknown"
        assert get(named_release + "?revision=1")["layout"]["censorship"] == "decensored"

        # The editor can place a whole archive directly in a volume without creating chapter nodes.
        direct_release = f"{endpoint}/{uuid4().hex}"
        direct_volume = uuid4().hex
        manifest = volume_details["manifestFingerprint"]
        direct_layout = {"name": "Volume only", "items": [
            {"id": direct_volume, "kind": "volume", "label": "3"},
            *({"id": uuid4().hex, "kind": "page", "parentId": direct_volume,
               "page": {"contentId": volume["contentId"], "manifest": manifest, "index": index}}
              for index in range(volume_details["pageCount"])),
        ]}
        direct = json.loads(owner.request(direct_release, 200, method="PUT", token=owner.csrf(),
                                          body={"layout": direct_layout, "revision": 0}))
        assert [node["kind"] for node in direct["layout"]["items"]] == ["volume"] + ["page"] * 5
        volume_sequence = f"{direct_release}/sequence"
        query = f"?revision=1&node={direct_volume}"
        assert get(volume_sequence + query)["pageCount"] == 5
        assert owner.request(volume_sequence + "/0" + query, 200) == synthetic_png(50, 30, 40)
        assert owner.request(volume_sequence + "/4" + query, 200) == synthetic_png(54, 30, 40)

        # Assign whole archives through the Library entry point without rewriting the saved layouts.
        series_url = endpoint.removesuffix("/release-layouts")
        def assign(file, preferred=False):
            inventory = owner.files(root, "?view=library&includeCoverage=true")["items"]
            indexed = next(item for item in inventory if item["id"] == file["id"])
            change = {"fileId": indexed["id"], "contentId": indexed["contentId"], "seriesKey": indexed["seriesKey"],
                      "revision": indexed["coverage"]["revision"], "volume": "3", "chapters": [],
                      "assignWholeVolume": True, "makePreferred": preferred}
            owner.request(f"{LIBRARY_ROOTS}/{root}/file-coverage?published=true", 204, method="PUT", token=owner.csrf(),
                          body={"changes": [change]})
            return change

        assign(volume)
        assert {row["chapter"] for row in read_source(volume)["spans"]} == {"13", "13.5", "14"}
        old = assign(chapter)
        options = series_url + "/volume-releases?published=true&volume=3"
        alternates = get(options)
        assert [entry["contentId"] for entry in alternates] == [volume["contentId"], chapter["contentId"]], alternates
        assert alternates[0]["preferred"] and all(entry["openWholeFile"] for entry in alternates), alternates
        assert read_source(chapter)["spans"] == []
        assert get(named_release + "?revision=1")["layout"] == saved_layout
        owner.request(f"{LIBRARY_ROOTS}/{root}/file-coverage?published=true", 409, method="PUT", token=owner.csrf(),
                      body={"changes": [old]})
        assign(chapter, preferred=True)
        assert get(options)[0]["contentId"] == chapter["contentId"]
        reading = next(row for row in get(series_url + "/details?published=true")["volumeReading"] if row["volume"] == "3")
        assert reading["contentId"] == chapter["contentId"] and reading["openWholeFile"] and reading["releaseCount"] == 2, reading
        reader = f"/api/reader/{chapter['contentId']}"
        context = f"?root={root}&series={series}&file={chapter['id']}"
        assert get(reader + context)["pageCount"] == 2
        assert owner.request(reader + "/pages/0" + context, 200) == synthetic_png(56, 30, 40)
        assert owner.request(reader + "/pages/1" + context, 200) == synthetic_png(57, 30, 40)
    print("T18 passed layout mapping, tag history, whole-volume assignment, alternate preference, and full archive reading.")


def verify_page_review(executable, fixture):
    primary = fixture / "media" / "primary"
    folder = primary / "Page Review"
    folder.mkdir(parents=True)
    write_archive(folder / "Page Review Vol.01.cbz", [
        ("00-cover.png", 61), ("10/01.png", 62), ("10/02.png", 63), ("20/01.png", 64),
        ("20/02.png", 65), ("30/BONUS/01.png", 66), ("40/01.png", 67),
    ])
    password = uuid4().hex
    with start_app(executable, fixture / "data", primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        file, = owner.files(root, "?view=all")["items"]
        content, series = file["contentId"], file["seriesKey"]
        base = f"{LIBRARY_ROOTS}/{root}/series/{series}"
        source_url = f"{base}/release-layouts/page-review/{content}?file={file['id']}"
        web_url = f"/api/reader/{content}?root={root}&series={series}&file={file['id']}"
        mobile_url = f"/api/yomi/v1/chapters/{root}/{content}"

        def get(path):
            return json.loads(owner.request(path, 200))

        def put(path, body, status=200):
            result = owner.request(path, status, method="PUT", token=owner.csrf(), body=body)
            return json.loads(result)

        def chapter(label):
            matches = [item for item in get(base + "/chapters?published=true")["items"] if item["chapter"] == label]
            assert len(matches) == 1 and matches[0]["contentId"] == content, matches
            return matches[0]

        def save(review, marks, status=200):
            return put(source_url, {"manifest": review["manifest"], "revision": review["revision"], "marks": marks}, status)

        def mapped(book, resource):
            return book["mapping"]["endpoint"] + "/" + resource + book["mapping"]["query"]

        put(base + "/metadata", {"title": "Page Review", "kind": "manga", "totalChapters": 22})
        source = get(source_url)
        assert source["paths"] == ["00-cover.png", "10/01.png", "10/02.png", "20/01.png", "20/02.png", "30/BONUS/01.png", "40/01.png"]
        old = source["review"]
        first = save(old, [{"index": 1, "chapter": "1"}])
        assert chapter("1").get("pageCount") is None, chapter("1")
        open_first = get(web_url + "&bounded=true&chapter=1&volume=1")
        assert open_first["progress"]["pageIndex"] == 1 and not open_first["mapping"], open_first
        save(old, [{"index": 1, "chapter": "1"}], 409)
        save(first, [{"index": 1, "chapter": "1", "chapterEnd": 5}], 400)

        gap_marks = [{"index": 1, "chapter": "1"}, {"index": 3, "chapter": "7"}, {"index": 5, "extrasEnd": 5}]
        gap = save(first, gap_marks)
        assert chapter("1").get("pageCount") is None and chapter("7").get("pageCount") is None
        save(gap, [gap_marks[0], dict(gap_marks[1], chapterEnd=7), gap_marks[2]], 400)
        save(gap, [gap_marks[0], dict(gap_marks[1], extrasEnd=6)], 400)
        end_marks = [gap_marks[0], dict(gap_marks[1], chapterEnd=6), gap_marks[2]]
        through_end = save(gap, end_marks)
        assert chapter("7")["pageCount"] == 3
        final_chapter = get(web_url + "&bounded=true&chapter=7&volume=1")
        assert final_chapter["mapping"]["chapter"] == "7" and final_chapter["pageCount"] == 3, final_chapter
        assert owner.request(mapped(final_chapter, "pages/2"), 200) == synthetic_png(67, 30, 40)
        later_start = save(through_end, [*end_marks, {"index": 6, "chapter": "8"}])
        assert chapter("7")["pageCount"] == 2 and chapter("8").get("pageCount") is None
        gap = save(later_start, gap_marks)
        assert chapter("7").get("pageCount") is None
        both = save(gap, [
            {"index": 1, "chapter": "1"}, {"index": 2, "hidden": True},
            {"index": 3, "chapter": "2", "chapterEnd": 4}, {"index": 5, "extrasEnd": 5},
            {"index": 6, "chapter": "8"},
        ])
        assert chapter("1")["pageCount"] == 1 and chapter("2")["pageCount"] == 2
        assert chapter("8").get("pageCount") is None
        assert not any(item["chapter"] == "7" for item in get(base + "/chapters?published=true")["items"])
        assert get(source_url)["review"] == both
        raw_page = f"{base}/release-layouts/page-review/{content}/pages/2?file={file['id']}&manifest={both['manifest']}"
        assert owner.request(raw_page, 200) == synthetic_png(63, 30, 40)
        thumbnail = owner.request(raw_page + "&thumbnail=true", 200)
        assert thumbnail[:4] == b"RIFF" and owner.headers["Content-Type"] == "image/webp"
        owner.request(raw_page + "&thumbnail=true", 304, headers={"If-None-Match": owner.headers["ETag"]})
        assert next(row for row in get(base + "/details?published=true")["volumeReading"] if row["volume"] == "1")["pageCount"] == 5

        # Progress remains physical even while the reader uses a filtered projection.
        put(f"/api/reader/{content}/progress", {"pageIndex": 2, "baseRevision": 0, "updateId": str(uuid4())})
        web = get(web_url)
        assert web["mapping"]["reviewedWhole"] and web["pageCount"] == 5 and web["progress"]["pageIndex"] == 2, web
        for index, red in enumerate((61, 62, 64, 65, 67)):
            assert owner.request(mapped(web, f"pages/{index}"), 200) == synthetic_png(red, 30, 40)
        saved = put(mapped(web, "progress"), {"pageIndex": 3, "baseRevision": 1, "updateId": str(uuid4())})
        assert saved["pageIndex"] == 3
        second = get(web_url + "&bounded=true&continuity=true&chapter=2&volume=1")
        assert second["mapping"]["chapter"] == "2" and second["pageCount"] == 2, second
        old_page = mapped(second, "pages/0")
        assert owner.request(old_page, 200) == synthetic_png(64, 30, 40)
        conditional = {"If-None-Match": owner.headers["ETag"]}
        owner.request(old_page, 304, headers=conditional)
        owner.request(old_page.replace("volume=1", "volume=999"), 409, headers=conditional)
        Browser(url).request(old_page, 401)

        put(mapped(second, "progress"), {"pageIndex": 0, "baseRevision": 0, "updateId": str(uuid4()), "scrollOffset": 17})
        changed_marks = [dict(mark, hidden=True) if mark["index"] == 3 else mark for mark in both["marks"]]
        masked = save(both, changed_marks)
        owner.request(old_page, 409, headers=conditional)
        owner.request(mapped(web, "pages/0"), 409)
        masked_second = get(web_url + "&bounded=true&continuity=true&chapter=2&volume=1")
        assert masked_second["mapping"]["chapter"] == "2" and masked_second["pageCount"] == 1, masked_second
        assert masked_second["progress"].get("scrollOffset") is None, masked_second
        assert owner.request(mapped(masked_second, "pages/0"), 200) == synthetic_png(65, 30, 40)
        put(mapped(masked_second, "progress"), {"pageIndex": 0, "baseRevision": 1, "updateId": str(uuid4())})
        both = save(masked, both["marks"])

        mobile = get(mobile_url)
        assert mobile["pageCount"] == 5
        assert owner.request(mobile_url + f"/pages/2?revision={mobile['pageRevision']}", 200) == synthetic_png(64, 30, 40)
        catalog = get(f"/api/yomi/v1/series/{root}/{series}")["chapters"]
        assert [(item["title"], item["contentId"]) for item in catalog] == [("Volume 1 · Chapters 1–2, 8", content)], catalog
        current_file, = owner.files(root, "?view=library&includeCoverage=true")["items"]
        owner.request(f"{LIBRARY_ROOTS}/{root}/file-coverage?published=true", 204, method="PUT", token=owner.csrf(),
                      body={"changes": [{"fileId": file["id"], "contentId": content, "seriesKey": series,
                                         "revision": current_file["coverage"]["revision"], "volume": "3", "chapters": [],
                                         "assignWholeVolume": True}]})
        assert chapter("2")["volume"] == "3" and chapter("2")["pageCount"] == 2
        assert get(base + "/volume-releases?volume=3&published=true")[0]["contentId"] == content
        save(both, [])
        owner.request(mobile_url + f"/pages/2?revision={mobile['pageRevision']}", 409)
        restored = get(web_url)
        assert restored["pageCount"] == 7 and restored["progress"]["pageIndex"] == 4 and not restored["mapping"], restored

        # A reviewed prologue occupies one reported slot without moving existing reading marks.
        put(base + "/metadata", {"title": "Page Review", "kind": "manga", "totalChapters": 199})
        chapters = base + "/chapters?published=true&includeProvisional=true"
        provisional_progress = base + "/provisional-chapters/progress"
        assert [row["chapter"] for row in get(chapters + "&offset=197&limit=3")["items"]] == ["198", "199"]
        owner.request(provisional_progress, 204, method="PUT", token=owner.csrf(), body={"completed": True,
            "chapters": [{"slot": 12, "chapter": "12"}, {"slot": 199, "chapter": "199"}]})
        zero = save(get(source_url)["review"], [{"index": 0, "chapter": "0"}])
        assert chapter("0")["volume"] == "3"
        assert [row["chapter"] for row in get(chapters + "&volume=3")["items"]] == ["0"]
        assert get(chapters + "&search=199")["items"][0]["completed"]
        owner.request(provisional_progress, 204, method="PUT", token=owner.csrf(), body={"completed": False,
            "chapters": [{"slot": 199, "chapter": "199"}]})
        first_page = get(chapters + "&limit=2")
        assert first_page["total"] == 199 and [row["chapter"] for row in first_page["items"]] == ["0", "1"]
        assert [row["chapter"] for row in get(chapters + "&offset=197&limit=3")["items"]] == ["197", "198"]
        assert get(chapters + "&search=199")["total"] == 0
        assert [(row["chapter"], row["provisionalSlot"]) for row in get(chapters + "&reading=read")["items"]] == [("12", 12)]
        save(zero, [{"index": 0, "chapter": "0"}, {"index": 4, "hidden": True}, {"index": 6, "chapter": "199"}])
        assert chapter("199")["volume"] == "3"
        published_page = mapped(get(web_url), "pages/0")
        assert owner.request(published_page, 200) == synthetic_png(61, 30, 40)
        put(f"{LIBRARY_ROOTS}/{root}", {"path": str(primary), "kind": "import"})
        owner.request(published_page, 409)
    print("Page review passed partial starts, explicit folder ranges, chapter gaps, hidden pages, physical progress, and shared reader delivery.")


def verify_visible_counts_upgrade(executable, fixture):
    primary = fixture / "media" / "primary"
    folder = primary / "Counted Chapter"
    folder.mkdir(parents=True)
    write_archive(folder / "Counted Chapter Ch.01.cbz", [
        ("00-cover.png", 80), ("01.png", 81), ("02-bonus/01.png", 82),
        ("02-bonus/02.png", 83), ("03.png", 84), ("04.png", 85),
    ])
    (folder / "cover.png").write_bytes(synthetic_png(20, 50, 90, 900, 1350))
    data = fixture / "data"
    password = uuid4().hex

    def get(browser, path):
        return json.loads(browser.request(path, 200))

    def put(browser, path, payload):
        return json.loads(browser.request(path, 200, method="PUT", token=browser.csrf(), body=payload))

    def check_counts(browser):
        item, = browser.files(root, "?view=library")["items"]
        chapter, = get(browser, f"{base}/chapters?published=true")["items"]
        web_reader = get(browser, web_url)
        mobile = get(browser, mobile_url)
        assert item["pageCount"] == 6 and chapter["pageCount"] == web_reader["pageCount"] == mobile["pageCount"] == 3
        assert web_reader["progress"]["pageIndex"] == 1
        assert get(browser, f"{base}/details?published=true")["reading"]["pageCount"] == 3
        assert browser.request(mobile_url + f"/pages/1?revision={mobile['pageRevision']}", 200) == synthetic_png(84, 30, 40)
        return mobile["pageRevision"]

    with start_app(executable, data, primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        file, = owner.files(root, "?view=all")["items"]
        content, series = file["contentId"], file["seriesKey"]
        base = f"{LIBRARY_ROOTS}/{root}/series/{series}"
        cover_url = base + "/cover"
        thumbnail_url = cover_url + "?thumbnail=true"
        review_url = f"{base}/release-layouts/page-review/{content}?file={file['id']}"
        web_url = f"/api/reader/{content}?root={root}&series={series}&file={file['id']}"
        mobile_url = f"/api/yomi/v1/chapters/{root}/{content}"
        put(owner, base + "/metadata", {"title": "Counted Chapter", "kind": "manga"})
        original = owner.request(cover_url, 200)
        original_tag = owner.headers["ETag"]
        thumbnail = owner.request(thumbnail_url, 200)
        thumbnail_tag = owner.headers["ETag"]
        assert webp_dimensions(thumbnail) == (341, 512) and len(thumbnail) < len(original)
        assert thumbnail_tag != original_tag
        assert not owner.request(thumbnail_url, 304, headers={"If-None-Match": thumbnail_tag})
        assert owner.request(cover_url, 200, headers={"If-None-Match": thumbnail_tag}) == original
        with closing(sqlite3.connect(data / "cover-cache.sqlite")) as cache:
            assert cache.execute("SELECT length(thumbnail_data) FROM image WHERE thumbnail_etag = ?", (thumbnail_tag.strip('"'),)).fetchone() == (len(thumbnail),)

        review = get(owner, review_url)["review"]
        saved = put(owner, review_url, {"manifest": review["manifest"], "revision": review["revision"], "marks": [
            {"index": 1, "hidden": True}, {"index": 2, "extrasEnd": 3}, {"index": 3, "hidden": True},
        ]})
        put(owner, f"/api/reader/{content}/progress", {"pageIndex": 4, "baseRevision": 0, "updateId": str(uuid4())})
        mobile_revision = check_counts(owner)
        owner.request(base + "/cover-upload?published=true", 204, method="PUT", token=owner.csrf(),
                      body=synthetic_png(240, 160, 80, 900, 1350))
        new_thumbnail = owner.request(thumbnail_url, 200, headers={"If-None-Match": thumbnail_tag})
        new_tag = owner.headers["ETag"]
        assert new_thumbnail != thumbnail and webp_dimensions(new_thumbnail) == (341, 512)

    with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
        physical = database.execute("SELECT page_index, page_count, revision FROM reading_progress").fetchall()
        target_schema, = database.execute("SELECT MAX(version) FROM schema_migration").fetchone()
        drop_reader_visibility_schema(database)
        database.execute("DELETE FROM schema_migration WHERE version > 106")
    with closing(sqlite3.connect(data / "cover-cache.sqlite")) as cache, cache:
        cache.execute("ALTER TABLE image DROP COLUMN thumbnail_data")
        cache.execute("ALTER TABLE image DROP COLUMN thumbnail_etag")

    run_migrations(executable, data)
    verified_snapshot(data, 106, target_schema)
    with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
        assert database.execute("SELECT page_index, page_count, revision FROM reading_progress").fetchall() == physical
        assert database.execute("SELECT physical_count, visible_count FROM reader_review_projection").fetchall() == [(6, 3)]
        assert database.execute("SELECT first_page, last_page FROM reader_review_hidden_range").fetchall() == [(1, 3)]
    with start_app(executable, data, primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        assert check_counts(owner) == mobile_revision
        assert get(owner, review_url)["review"] == saved
        assert owner.request(thumbnail_url, 200) == new_thumbnail and owner.headers["ETag"] == new_tag
        put(owner, review_url, {"manifest": saved["manifest"], "revision": saved["revision"], "marks": []})
        assert get(owner, f"{base}/chapters?published=true")["items"][0]["pageCount"] == 6
        assert get(owner, web_url)["progress"]["pageIndex"] == 4
    print("Visibility backfill retained saved reading positions and mobile revision. Cover renditions survived upgrades and revalidated independently.")


def verify_atomic_review_renumber(executable, fixture):
    primary = fixture / "media" / "primary"
    folder = primary / "Reviewed Numbers"
    folder.mkdir(parents=True)
    for volume in (1, 2):
        write_archive(folder / f"Reviewed Numbers Vol.0{volume}.cbz", [(f"0{page}.png", volume * 10 + page) for page in range(4)])
    password = uuid4().hex
    with start_app(executable, fixture / "data", primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        first, second = sorted(owner.files(root, "?view=all")["items"], key=lambda file: file["relativePath"])
        base = f"{LIBRARY_ROOTS}/{root}/series/{first['seriesKey']}"
        reviews = base + "/release-layouts/page-review"

        def get(path):
            return json.loads(owner.request(path, 200))

        def put(path, body, status=200):
            return json.loads(owner.request(path, status, method="PUT", token=owner.csrf(), body=body))

        put(base + "/metadata", {"title": "Reviewed Numbers", "kind": "manga"})
        for file, marks in ((first, [{"index": 0, "chapter": "0"}, {"index": 1, "chapter": "0.5"}, {"index": 2, "chapter": "1", "chapterEnd": 3}]),
                            (second, [{"index": 0, "chapter": "1.5"}, {"index": 1, "hidden": True}, {"index": 2, "chapter": "2", "chapterEnd": 3}])):
            path = f"{reviews}/{file['contentId']}?file={file['id']}"
            initial = get(path)["review"]
            put(path, {"manifest": initial["manifest"], "revision": initial["revision"], "marks": marks})
        initial = get(reviews + "?revisions=true")

        def edit(file, labels):
            content = file["contentId"]
            return {"file": file["id"], "content": content, "manifest": initial[content]["manifest"],
                    "revision": initial[content]["revision"], "chapters": [{"index": index, "label": label} for index, label in labels]}

        put(reviews + "/chapter-numbers", [edit(first, [(0, "1")])], 400)
        first_edit = edit(first, [(0, "1"), (1, "1.5"), (2, "2")])
        second_edit = edit(second, [(0, "2.5"), (2, "3")])
        put(reviews + "/chapter-numbers", [first_edit, dict(second_edit, revision="0" * 64)], 409)
        assert get(reviews + "?revisions=true") == initial
        changed = put(reviews + "/chapter-numbers", [first_edit, second_edit])
        assert get(reviews + "?revisions=true") == changed
        assert [mark["chapter"] for mark in changed[first['contentId']]["marks"]] == ["1", "1.5", "2"]
        assert changed[second['contentId']]["marks"][1] == initial[second['contentId']]["marks"][1]
        assert changed[second['contentId']]["marks"][2]["chapterEnd"] == 3
        chapters = get(base + "/chapters?published=true")["items"]
        assert [chapter["chapter"] for chapter in chapters] == ["1", "1.5", "2", "2.5", "3"]
        assert chapters[-1]["pageCount"] == 2
        put(reviews + "/chapter-numbers", [first_edit, second_edit], 409)

        first_review = f"{reviews}/{first['contentId']}?file={first['id']}"
        initial = {**changed, first['contentId']: put(first_review, {
            "manifest": changed[first['contentId']]["manifest"], "revision": changed[first['contentId']]["revision"],
            "marks": [{"index": 0, "chapter": "6"}, {"index": 1, "chapter": "7"}, {"index": 3, "chapter": "8"}],
        })}
        shifted = put(reviews + "/chapter-numbers", [edit(first, [(1, "6.5"), (3, "7")])])[first['contentId']]
        assert shifted["marks"][1]["chapterEnd"] == 2
        reader = f"/api/reader/{first['contentId']}?root={root}&series={first['seriesKey']}&file={first['id']}&bounded=true&chapter=6.5&volume=1"
        assert get(reader)["pageCount"] == 2
        put(first_review, {"manifest": shifted["manifest"], "revision": shifted["revision"],
                           "marks": [*shifted["marks"], {"index": 2, "hidden": True}]})
        assert get(reader)["pageCount"] == 1

        # The editable Volume 1 default can be renamed and saved with later changes in one transaction.
        for source in (first, second):
            path = f"{reviews}/{source['contentId']}?file={source['id']}"
            prior = get(path)["review"]
            put(path, {"manifest": prior["manifest"], "revision": prior["revision"], "marks": []})
        fresh = {source["contentId"]: get(f"{reviews}/{source['contentId']}?file={source['id']}")["review"] for source in (first, second)}
        def add_start(source):
            snapshot = fresh[source["contentId"]]
            return {"file": source["id"], "content": source["contentId"], "manifest": snapshot["manifest"],
                    "revision": snapshot["revision"], "chapters": [{"index": 0, "label": "0", "addStart": True}]}

        put(reviews + "/chapter-numbers", [add_start(second)], 409)
        new = put(reviews + "/chapter-numbers", [add_start(first)])[first["contentId"]]
        assert [(mark["index"], mark["chapter"]) for mark in new["marks"]] == [(0, "0")]
        put(reviews + "/chapter-numbers", [dict(add_start(first), revision=new["revision"])], 409)
    print("Simple mapping renumbered reviewed chapters atomically across files and rejected stale or duplicate changes.")


def verify_simple_continuation(executable, fixture):
    primary = fixture / "media" / "primary"
    folder = primary / "Continuous Story"
    folder.mkdir(parents=True)
    for volume in (1, 2):
        write_archive(folder / f"Continuous Story Vol.0{volume}.cbz", [(f"{page:02}.png", volume * 10 + page) for page in range(5)])
    password = uuid4().hex
    data = fixture / "data"

    def get(path, token=None):
        return json.loads(owner.request(path, 200, bearer=token))

    def save(file, marks):
        path = f"{reviews}/{file['contentId']}?file={file['id']}"
        previous = get(path)["review"]
        return json.loads(owner.request(path, 200, method="PUT", token=owner.csrf(), body={
            "manifest": previous["manifest"], "revision": previous["revision"], "marks": marks,
        }))

    def web_reader():
        return get(f"/api/reader/{first['contentId']}?root={root}&series={series}&file={first['id']}&bounded=true&chapter=3&volume=1")

    def verify_bytes(window, route, expected):
        for index, value in enumerate(expected):
            assert owner.request(route(index), 200) == synthetic_png(value, 30, 40), window

    with start_app(executable, data, primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        first, second = sorted(owner.files(root, "?view=all")["items"], key=lambda file: file["relativePath"])
        series = first["seriesKey"]
        base = f"{LIBRARY_ROOTS}/{root}/series/{series}"
        reviews = base + "/release-layouts/page-review"
        owner.request(base + "/metadata", 200, method="PUT", token=owner.csrf(), body={"title": "Continuous Story", "kind": "manga"})
        save(first, [{"index": 0, "chapter": "2"}, {"index": 3, "chapter": "3"}])
        assert get(reviews + "/mapping")["joins"] == []
        save(second, [{"index": 0, "chapter": "4"}, {"index": 2, "chapter": "5", "chapterEnd": 4}])
        assert web_reader()["pageCount"] == 2

        third_path = folder / "Continuous Story Vol.03.cbz"
        write_archive(third_path, [("Ch.1/01.png", 31), ("Ch.1/02.png", 32), ("Ch.2/01.png", 33), ("Ch.2/02.png", 34)])
        owner.scan(root)
        third = next(file for file in owner.files(root, "?view=all")["items"] if Path(file["relativePath"]).name == third_path.name)
        owner.request(base + "/association", 204, method="POST", token=owner.csrf(),
                      body={"fileId": third["id"], "contentId": third["contentId"]})

        second_marks = [{"index": 0, "skippedStart": True}, {"index": 1, "hidden": True},
                        {"index": 2, "chapter": "4", "chapterEnd": 4}]
        assert save(second, second_marks)["marks"][0]["skippedStart"]
        mapping = get(reviews + "/mapping")
        join, = mapping["joins"]
        assert (join["start"]["chapter"], join["next"]["chapter"], join["visibleCount"], join["files"]) == (
            "3", "4", 3, [first["id"], second["id"]]), mapping
        assert [(start["chapter"], start["absolute"], start["relative"]) for start in mapping["starts"]
                if start["file"] == third["id"]] == [("1", "5", "1"), ("2", "6", "2")], mapping
        save(third, [{"index": 0, "chapter": "5", "chapterEnd": 1}])
        mapping = get(reviews + "/mapping")
        assert [(start["chapter"], start["absolute"], start["relative"]) for start in mapping["starts"]
                if start["file"] == third["id"]] == [("5", "5", "1"), ("2", "6", "2")], mapping
        third_chapter = get(f"/api/reader/{third['contentId']}?root={root}&series={series}&file={third['id']}&bounded=true&chapter=2&volume=3")
        assert third_chapter["pageCount"] == 2 and third_chapter["mapping"]["chapter"] == "2", third_chapter
        counts = get(base + "/chapters?published=true")["items"]
        assert next(chapter for chapter in counts if chapter["chapter"] == "3")["pageCount"] == 3, counts
        web = web_reader()
        assert web["pageCount"] == 3 and web["mapping"]["chapter"] == "3", web
        verify_bytes(web, lambda index: web["mapping"]["endpoint"] + f"/pages/{index}" + web["mapping"]["query"], [13, 14, 20])
        # Publishing a rebuilt plan can change its scoped revision without changing the catalog generation.
        old_page = web["mapping"]["endpoint"] + "/pages/2" + web["mapping"]["query"]
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            plan, = database.execute("SELECT plan FROM simple_chapter_mapping WHERE series_key = ?", (series,)).fetchone()
            with database:
                database.execute("""UPDATE simple_chapter_mapping SET plan = json_set(plan, '$.joins', json('[]')), revision = revision + 1
                    WHERE series_key = ?""", (series,))
            owner.request(old_page, 409)
            with database:
                database.execute("UPDATE simple_chapter_mapping SET plan = ?, revision = revision + 1 WHERE series_key = ?", (plan, series))
        assert owner.request(old_page, 200) == synthetic_png(20, 30, 40)
        next_route = get(web["mapping"]["endpoint"] + "/ending" + web["mapping"]["query"])["next"]
        assert next_route["contentId"] == second["contentId"] and next_route["chapter"] == "4", next_route

        token = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
        catalog = f"/api/yomi/v1/series/{root}/{series}"
        mobile_chapters = get(catalog, token)["chapters"]
        assert any(chapter["chapter"] == "6" for chapter in mobile_chapters), mobile_chapters
        item = next(chapter for chapter in mobile_chapters if chapter["chapter"] == "3")
        mobile = f"/api/yomi/v1/chapters/{root}/{item['contentId']}"
        manifest = get(mobile, token)
        assert manifest["pageCount"] == 3
        for index, value in enumerate((13, 14, 20)):
            assert owner.request(mobile + f"/pages/{index}?revision={manifest['pageRevision']}", 200, bearer=token) == synthetic_png(value, 30, 40)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            assert database.execute("SELECT dirty, json_array_length(plan, '$.joins') FROM simple_chapter_mapping WHERE series_key = ?",
                                    (series,)).fetchone() == (0, 1)

    with start_app(executable, data, primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        assert get(reviews + "/mapping") == mapping
        assert get(mobile, token) == manifest
        save(first, [{"index": 0, "chapter": "2"}, {"index": 3, "chapter": "3", "chapterEnd": 4}])
        assert get(reviews + "/mapping")["joins"] == []
        assert web_reader()["pageCount"] == 2
        owner.request(mobile + f"/pages/2?revision={manifest['pageRevision']}", 409, bearer=token)
    print("Simple mapping persisted a cross-volume chapter, honored a removed start and ending, and shared exact pages with Web and Yomi.")


def verify_shared_release_editor(executable, fixture):
    primary = fixture / "media" / "primary"
    folder = primary / "Shared Story"
    folder.mkdir(parents=True)
    for volume in (1, 2):
        write_archive(folder / f"Shared Story Vol.0{volume}.cbz", [(f"{page:02}.png", volume * 10 + page) for page in range(5)])
    password = uuid4().hex
    with start_app(executable, fixture / "data", primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        first, second = sorted(owner.files(root, "?view=all")["items"], key=lambda file: file["relativePath"])
        series = first["seriesKey"]
        base = f"{LIBRARY_ROOTS}/{root}/series/{series}"
        endpoint = base + "/release-layouts"

        def get(route):
            return json.loads(owner.request(route, 200))

        def write(route, data, method="PUT", status=200):
            result = owner.request(route, status, method=method, token=owner.csrf(), body=data)
            return json.loads(result) if result else None

        def tag(file, edition, language):
            path = f"/api/releases/{root}/files/{file['id']}"
            write(path, {"contentId": file["contentId"], "edition": edition, "language": language,
                         "revision": get(path)["tags"]["revision"]}, status=204)

        def review(file, marks):
            path = f"{endpoint}/page-review/{file['contentId']}?file={file['id']}"
            data = get(path)["review"]
            write(path, {"manifest": data["manifest"], "revision": data["revision"], "marks": marks})
            return data["manifest"]

        write(base + "/metadata", {"title": "Shared Story", "kind": "manga"})
        tag(first, "Regular", "en")
        tag(second, "Deluxe", "ja")
        first_manifest = review(first, [{"index": 0, "chapter": "2"}, {"index": 3, "chapter": "3"}])
        second_manifest = review(second, [{"index": 0, "skippedStart": True}, {"index": 2, "chapter": "4", "chapterEnd": 4}])
        assert get(endpoint + "/page-review/mapping")["joins"] == []

        release = get(endpoint)[0]["id"]
        route = f"{endpoint}/{release}"
        draft = get(route)["layout"]
        second_start = next(item for item in draft["items"] if item.get("label") == "4" and item["kind"] == "chapter")

        def simple(layout, file, manifest, action, index, **options):
            return write(route + "/simple-edit", {"layout": layout, "file": file["id"], "content": file["contentId"],
                                                  "manifest": manifest, "action": action, "index": index, **options}, "POST")

        assert {"volume": "1", "chapter": "3", "startOnly": True} in get(route + "/file-coverage")[first["contentId"]]
        # Removing a boundary in the draft must never silently merge Deluxe pages into Regular.
        removed = simple(draft, second, second_manifest, "remove", 2)
        assert all(item.get("parentId") != second_start["id"] for item in removed["items"])
        regular_start = next(item for item in removed["items"] if item.get("label") == "3" and item["kind"] == "chapter")
        assert all(item["page"]["contentId"] == first["contentId"] for item in removed["items"] if item.get("parentId") == regular_start["id"])
        assert get(route)["revision"] == 0

        tag(second, "Regular", "en")
        # Saving a mark makes the legacy resolution current and simulates an existing reviewed library.
        review(second, [{"index": 0, "skippedStart": True}, {"index": 2, "chapter": "4", "chapterEnd": 4}])
        assert len(get(endpoint + "/page-review/mapping")["joins"]) == 1
        old_reader = f"/api/reader/{first['contentId']}?root={root}&series={series}&file={first['id']}"
        legacy = get(old_reader + "&bounded=true&chapter=3&volume=1")
        assert legacy["pageCount"] == 4
        write(legacy["mapping"]["endpoint"] + "/progress" + legacy["mapping"]["query"],
              {"pageIndex": 2, "baseRevision": 0, "updateId": str(uuid4()), "scrollOffset": 13})
        draft = get(route)["layout"]
        chapter = next(item["id"] for item in draft["items"] if item.get("label") == "3" and item["kind"] == "chapter")
        coverage = get(route + "/file-coverage")
        assert {"volume": "1", "chapter": "3", "startOnly": False} in coverage[second["contentId"]], coverage
        edited = simple(draft, first, first_manifest, "hide", 4)
        saved = write(route, {"layout": edited, "revision": 0})
        saved_layout = get(route)["layout"]
        assert saved["revision"] == 1 and len(saved_layout["items"]) == len(draft["items"])
        assert any(item.get("extra") and item.get("page", {}).get("index") == 4 and
                   item["page"]["contentId"] == first["contentId"] for item in saved_layout["items"])
        assert get(route + "/file-coverage")[second["contentId"]] == coverage[second["contentId"]]
        # The physical page at the old offset survives a hidden page and the change of layout identity.
        projected = get(old_reader + f"&release={release}&node={chapter}")
        assert projected["pageCount"] == 3 and projected["progress"]["pageIndex"] == 1, projected
        assert projected["progress"]["scrollOffset"] == 13, projected
        alternate = f"{endpoint}/{uuid4().hex}"
        alternate_volume, alternate_page = uuid4().hex, uuid4().hex
        write(alternate, {"revision": 0, "layout": {"name": "Alternate", "items": [
            {"id": alternate_volume, "kind": "volume", "label": "2"},
            {"id": alternate_page, "kind": "page", "parentId": alternate_volume,
             "page": {"contentId": second["contentId"], "manifest": second_manifest, "index": 0}},
        ]}})
        row, = get(alternate + "/file-coverage")[second["contentId"]]
        assert row["volume"] == "2" and row.get("chapter") is None and not row["startOnly"], row
        write(base + "/coverage?published=true", {"contentId": second["contentId"], "volume": "2", "chapters": ["4", "5"]}, status=204)
        write(base + "/edition-volumes?published=true", {"edition": "Regular", "volume": "2", "chapters": ["4", "5", "6"],
                                                        "contentIds": [second["contentId"]]}, status=204)
        verified = get(alternate + "/file-coverage")[second["contentId"]]
        assert {row["chapter"] for row in verified if row.get("verifiedVolume")} == {"4", "5"}, verified
        # An unconfirmed chapter start stays visible in the editor. The reader groups its page with the rest of the volume.
        open_chapter = uuid4().hex
        alternate_layout = get(alternate)["layout"]
        alternate_layout["items"] += [{"id": open_chapter, "kind": "chapter", "label": "7", "open": True,
                                        "parentId": alternate_volume},
                                       *({"id": uuid4().hex, "kind": "page", "parentId": open_chapter if index == 1 else alternate_volume,
                                          "page": {"contentId": second["contentId"], "manifest": second_manifest, "index": index}}
                                         for index in range(1, 5))]
        write(alternate, {"revision": 1, "layout": alternate_layout})
        alternate_id = alternate.split("/")[-1]
        reading = get(f"/api/reader/{second['contentId']}?root={root}&series={series}&file={second['id']}&release={alternate_id}")
        assert reading["pageCount"] == 5 and reading["mapping"].get("chapter") is None, reading
        assert {"volume": "2", "chapter": "7", "startOnly": True} in get(alternate + "/file-coverage")[second["contentId"]]
        assert get(route)["revision"] == 1

        # Split a saved chapter in an archive with no volume in the layout.
        standalone_id = uuid4().hex
        standalone = f"{endpoint}/{standalone_id}"
        source_pages = [
            {"id": uuid4().hex, "kind": "page", "page": {"contentId": first["contentId"], "manifest": first_manifest, "index": index}}
            for index in range(5)
        ]
        edit_source = {"file": first["id"], "content": first["contentId"], "manifest": first_manifest, "action": "start"}
        one_chapter = write(standalone + "/simple-edit", {
            **edit_source, "layout": {"name": "Chapters only", "items": source_pages}, "index": 0, "label": "1", "last": 4,
        }, method="POST")
        one_chapter = write(standalone, {"layout": one_chapter, "revision": 0})["layout"]
        first_chapter = next(item for item in one_chapter["items"] if item["kind"] == "chapter")
        original_reader = get(old_reader + f"&release={standalone_id}&node={first_chapter['id']}")
        write(original_reader["mapping"]["endpoint"] + "/progress" + original_reader["mapping"]["query"],
              {"pageIndex": 1, "baseRevision": 0, "updateId": str(uuid4())})
        two_chapters = write(standalone + "/simple-edit", {
            **edit_source, "layout": one_chapter, "index": 2, "label": "2",
        }, method="POST")
        chapters = [item for item in two_chapters["items"] if item["kind"] == "chapter"]
        assert [(item["label"], item.get("parentId")) for item in chapters] == [("1", None), ("2", None)], chapters
        assert chapters[0]["id"] == first_chapter["id"]
        pages = [item for item in two_chapters["items"] if item["kind"] == "page"]
        assert [item["id"] for item in pages] == [item["id"] for item in source_pages]
        assert [item["parentId"] for item in pages] == [chapters[0]["id"]] * 2 + [chapters[1]["id"]] * 3
        write(standalone, {"layout": two_chapters, "revision": 1})
        assert get(old_reader + f"&release={standalone_id}&node={first_chapter['id']}")["progress"]["pageIndex"] == 1
        chapter_two = get(old_reader + f"&release={standalone_id}&node={chapters[1]['id']}")
        assert chapter_two["pageCount"] == 3, chapter_two
        mapping = chapter_two["mapping"]
        assert owner.request(mapping["endpoint"] + "/pages/0" + mapping["query"], 200) == synthetic_png(12, 30, 40)
        insert = {**edit_source, "layout": get(standalone)["layout"], "index": 1, "label": "2"}
        duplicate = write(standalone + "/simple-edit", insert, method="POST", status=400)
        assert duplicate["code"] == "chapter-number-conflict", duplicate
        with_decimal = write(standalone + "/simple-edit", {**insert, "label": "1.5"}, method="POST")
        chapter_numbers = [item["label"] for item in with_decimal["items"] if item["kind"] == "chapter"]
        assert chapter_numbers == ["1", "1.5", "2"], chapter_numbers
    print("Shared release edits preserve legacy physical progress and block automatic joins across editions.")


def verify_mobile_volume_catalog(executable, fixture):
    primary = fixture / "media" / "primary"
    primary.mkdir(parents=True)
    for volume in (1, 2, 10):
        write_archive(primary / f"Mobile Order Vol.{volume:02}.cbz", [(f"{page:02}.png", volume * 10 + page) for page in range(4)])
    write_archive(primary / "Other Mobile Series Vol.01.cbz", [("01.png", 99)])
    password = uuid4().hex
    data = fixture / "data"
    with start_app(executable, data, primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        files = owner.files(root, "?view=all")["items"]
        other, = (file for file in files if file["relativePath"].startswith("Other"))
        first, middle, last = sorted((file for file in files if file != other), key=lambda file: file["relativePath"])
        series = first["seriesKey"]
        base = f"{LIBRARY_ROOTS}/{root}/series/{series}"
        catalog = f"/api/yomi/v1/series/{root}/{series}"
        layouts = base + "/release-layouts"
        mobile = Browser(url)

        def write(address, payload, method="PUT"):
            return json.loads(owner.request(address, 200, method=method, token=owner.csrf(), body=payload))

        def entries(titles):
            app = json.loads(owner.request(catalog, 200))["chapters"]
            extension = json.loads(mobile.request(catalog, 200, bearer=token))["chapters"]
            assert app == extension and [entry["title"] for entry in app] == titles, (app, extension)
            return app

        def review(file, marks):
            route = f"{layouts}/page-review/{file['contentId']}?file={file['id']}"
            previous = json.loads(owner.request(route, 200))["review"]
            return write(route, {"manifest": previous["manifest"], "revision": previous["revision"], "marks": marks})

        def reader(entry):
            route = f"/api/yomi/v1/chapters/{root}/{entry['contentId']}"
            manifest = json.loads(mobile.request(route, 200, bearer=token))
            return manifest["pageCount"], route + f"/pages/0?revision={manifest['pageRevision']}"

        write(base + "/metadata", {"title": "Mobile Order", "kind": "manga"})
        token = write("/api/yomi/reader-token", None, method="POST")["token"]
        original = entries(["Volume 10", "Volume 2", "Volume 1"])
        full_count, original_route = reader(original[-1])
        assert full_count == 4
        original_last = reader(original[0])
        owner.request(base + "/edition-volumes?published=true", 204, method="PUT", token=owner.csrf(),
                      body={"edition": "Digital", "volume": "10", "chapters": ["6-8", "8", "9.5", "11"],
                            "contentIds": [last["contentId"]], "fullVolumeContentId": last["contentId"], "absoluteNumbering": True})
        last_title = "Volume 10 · Chapters 6–8, 9.5, 11"
        with_coverage = entries([last_title, "Volume 2", "Volume 1"])
        assert with_coverage[0]["chapter"] is None and reader(with_coverage[0]) == original_last
        starts = [{"index": 0, "chapter": "1"}, {"index": 2, "chapter": "2"}]
        review(first, starts)
        partial = entries([last_title, "Volume 2", "Volume 1 · Chapters 1–2"])
        assert partial[-1]["chapter"] is None and reader(partial[-1]) == (full_count, original_route)

        unrelated = other["seriesKey"]
        write(f"{LIBRARY_ROOTS}/{root}/series/{unrelated}/metadata", {"title": "Other Mobile Series", "kind": "manga"})
        unrelated_url = f"/api/yomi/v1/series/{root}/{unrelated}"
        unrelated_catalog = mobile.request(unrelated_url, 200, bearer=token)
        entries([last_title, "Volume 2", "Volume 1 · Chapters 1–2"])
        review(first, [starts[0], {**starts[1], "chapterEnd": 3}])
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            assert database.execute("""
                SELECT projection.series_key FROM yomi_catalog_projection projection, yomi_catalog_epoch epoch
                WHERE projection.generation = epoch.generation - epoch.review_generation
                """).fetchall() == [(unrelated,)]
        assert mobile.request(unrelated_url, 200, bearer=token) == unrelated_catalog
        first_titles = ["Volume 1 · Chapter 2", "Volume 1 · Chapter 1"]
        complete_titles = [last_title, "Volume 2", *first_titles]
        complete = entries(complete_titles)
        count, old_chapter_route = reader(complete[-1])
        assert count == 2
        assert mobile.request(original_route, 200, bearer=token) == synthetic_png(10, 30, 40)

        # Rebuilding a stored old projection keeps both the archive and verified slice IDs.
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            with database:
                database.execute("UPDATE yomi_catalog_projection SET catalog_version = 2, chapters = '[]'")
        assert entries(complete_titles) == complete
        assert mobile.request(old_chapter_route, 200, bearer=token) == synthetic_png(10, 30, 40)

        # A draft saved by the Simple editor uses the same persisted layout as Advanced.
        release = json.loads(owner.request(layouts, 200))[0]["id"]
        route = f"{layouts}/{release}"
        draft = json.loads(owner.request(route, 200))["layout"]
        middle_manifest = next(item["page"]["manifest"] for item in draft["items"] if (item.get("page") or {}).get("contentId") == middle["contentId"])
        command = {"file": middle["id"], "content": middle["contentId"], "manifest": middle_manifest, "action": "start"}
        draft = write(route + "/simple-edit", {**command, "layout": draft, "index": 0, "label": "2.5"}, method="POST")
        draft = write(route, {"layout": draft, "revision": 0})["layout"]
        partial = entries([last_title, "Volume 2 · Chapter 2.5", *first_titles])
        assert partial[1]["chapter"] is None and reader(partial[1]) == reader(original[1])
        draft = write(route + "/simple-edit", {**command, "layout": draft, "index": 2, "label": "3", "last": 3}, method="POST")
        next(item for item in draft["items"] if item["kind"] == "chapter" and item["label"] == "3")["title"] = "A New Start"
        write(route, {"layout": draft, "revision": 1})
        updated_titles = [last_title, "Volume 2 · Chapter 3 — A New Start", "Volume 2 · Chapter 2.5", *first_titles]
        updated = entries(updated_titles)
        assert [entry["chapter"] for entry in updated] == [None, "3", "2.5", "2", "1"]
        assert updated[-2:] == complete[-2:]
        count, chapter_route = reader(updated[1])
        assert count == 2 and mobile.request(chapter_route, 200, bearer=token) == synthetic_png(22, 30, 40)
        assert owner.request(chapter_route, 200) == synthetic_png(22, 30, 40)
        assert mobile.request(original_route, 200, bearer=token) == synthetic_png(10, 30, 40)
        assert mobile.request(old_chapter_route, 200, bearer=token) == synthetic_png(10, 30, 40)

        standalone_path = primary / "Mobile Order Ch.26.cbz"
        write_archive(standalone_path, [("01.png", 26)])
        owner.scan(root)
        standalone = next(file for file in owner.files(root, "?view=all")["items"] if file["relativePath"] == standalone_path.name)
        owner.request(base + "/association", 204, method="POST", token=owner.csrf(),
                      body={"fileId": standalone["id"], "contentId": standalone["contentId"]})
        entries(["Chapter 26", *updated_titles])
    print("Both mobile catalogs verified volume fallback, complete chapter layouts, numeric ordering, cache refresh and old reading URLs.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="yomi-t18-") as directory:
        verify(str(args.app.resolve()), Path(directory) / "layout")
        verify_page_review(str(args.app.resolve()), Path(directory) / "page-review")
        verify_visible_counts_upgrade(str(args.app.resolve()), Path(directory) / "visible-counts")
        verify_atomic_review_renumber(str(args.app.resolve()), Path(directory) / "chapter-rename")
        verify_simple_continuation(str(args.app.resolve()), Path(directory) / "chapter-continuation")
        verify_shared_release_editor(str(args.app.resolve()), Path(directory) / "shared-release")
        verify_mobile_volume_catalog(str(args.app.resolve()), Path(directory) / "mobile-volume-catalog")
