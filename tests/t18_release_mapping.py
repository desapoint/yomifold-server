#!/usr/bin/env python3
"""Verify that Auto-map previews and saved drafts share the real publication layout contracts."""

import argparse
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4

from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, synthetic_png, wait_for_server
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


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="yomi-t18-") as directory:
        verify(str(args.app.resolve()), Path(directory))
