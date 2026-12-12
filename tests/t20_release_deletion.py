#!/usr/bin/env python3
"""Check reviewed release retirement and cross-release recoverable deletion."""

import argparse
import json
import os
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4

from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, synthetic_png, wait_for_server
from t08_reader_offsets import write_archive


def verify(app, workspace):
    media = workspace / "primary"
    media.mkdir()
    volumes = [media / f"Northbound Vol.{number:02}.cbz" for number in range(1, 9)]
    for index, file in enumerate(volumes):
        write_archive(file, [("01.png", 40 + index), ("02.png", 60 + index)])
    outside_link = workspace / "outside.cbz"
    os.link(volumes[5], outside_link)
    duplicate = media / "Northbound Vol.09.cbz"
    duplicate.write_bytes(volumes[4].read_bytes())
    data = workspace / "data"
    password = uuid4().hex

    with start_app(app, data, workspace, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        folder = next(item for item in owner.roots() if Path(item["path"]) == media)
        root = folder["id"]

        def request(path, method="GET", body=None, status=200):
            response = owner.request(path, status, method=method, body=body, token=owner.csrf() if method != "GET" else None)
            return json.loads(response) if response else None

        def permission(enabled):
            request(f"{LIBRARY_ROOTS}/{root}", "PUT", {"path": folder["path"], "kind": "both", "allowDeletion": enabled})

        permission(True)
        owner.scan(root)
        files = {Path(row["relativePath"]).name: row for row in owner.files(root, "?view=all")["items"]}
        rows = [files[file.name] for file in volumes]
        series = rows[0]["seriesKey"]
        assert all(row["seriesKey"] == series for row in rows)
        scope = f"{LIBRARY_ROOTS}/{root}/series/{series}"
        layouts = scope + "/release-layouts"

        def source(row):
            return {"fileId": row["id"], "contentId": row["contentId"]}

        def accept(selected):
            request(scope + "/metadata", "PUT", {"title": "Northbound", "kind": "manga", "reviewFiles": [source(row) for row in selected]})

        def save(release_id, name, pages, revision=0):
            return request(layouts + "/" + release_id, "PUT", {"revision": revision, "layout": {"name": name, "items": pages}})

        def page(number, *, extra=False):
            content = rows[number - 1]["contentId"]
            manifest = request(f"/api/reader/{content}")["manifestFingerprint"]
            return {"id": uuid4().hex, "kind": "page", "extra": extra,
                    "page": {"contentId": content, "manifest": manifest, "index": 0}}

        accept(rows[:1])
        other_id = uuid4().hex
        save(other_id, "Other", [])
        request(scope + "/intake-releases", "PUT", {"choices": [
            {**source(row), "choice": "existing", "releaseId": other_id} if index == 6 else
            {**source(row), "choice": "new", "newName": "Selected for deletion"}
            for index, row in enumerate(rows[1:], start=1)
        ]}, 204)
        accept(rows[1:])
        target, = [item for item in request(layouts) if item["name"] == "Selected for deletion"]
        default, = [item for item in request(layouts) if item["isDefault"]]
        target_id = target["id"]
        target_url = layouts + "/" + target_id
        endpoint = target_url + "/deletion"
        save(target_id, target["name"], [page(number) for number in (1, 2, 3, 5, 6, 7, 8)], 1)
        other_page = page(3, extra=True)
        save(other_id, "Other", [other_page], 1)

        def apply(preview, remove=True, status=200):
            return request(endpoint, "POST", {"token": preview["token"], "removeFiles": remove}, status)

        Browser(url).request(endpoint, 401)
        owner.request(endpoint, 400, method="POST", body={"token": "0" * 64})
        request(layouts + "/" + default["id"] + "/deletion", status=404)
        preference_url = scope + "/chapter-preference?published=true"
        request(scope + "/coverage?published=true", "PUT", {"volume": "4", "chapters": ["4"],
                "contentId": rows[3]["contentId"]}, 204)
        preference = {"volume": "4", "chapter": "4", "contentId": rows[3]["contentId"]}
        request(preference_url, "PUT", preference, 204)
        preferred = next(item for item in request(endpoint)["files"] if Path(item["path"]).name == volumes[3].name)
        assert "preferred chapter source" in preferred["protection"]
        request(preference_url, "PUT", {**preference, "contentId": None}, 204)
        first = request(endpoint)
        by_file = {Path(row["path"]).name: row for row in first["files"]}
        assert first["revision"] == 2 and first["revisions"] == 2 and first["unavailable"] == 0
        assert first["virtualEntries"] > 0
        assert "Default" in by_file[volumes[0].name]["protection"]
        assert "another release" in by_file[volumes[2].name]["protection"]  # One page, in Extras only.
        assert "indexed path" in by_file[volumes[4].name]["protection"]
        assert "hardlink" in by_file[volumes[5].name]["protection"]
        assert "another release" in by_file[volumes[6].name]["protection"]  # Assignment with no mapped pages.
        assert {name for name, item in by_file.items() if item["protection"] is None} == {volumes[i].name for i in (1, 3, 7)}
        assert all(file.exists() for file in volumes)
        assert request(target_url)["revision"] == 2  # Viewing or cancelling does not retire the release.

        export = layouts + "/mihon"
        request(export, "PUT", {"export": {"releaseId": target_id, "order": "layout", "numbering": "sequential"}}, 204)
        exported = request(endpoint)
        assert exported["mihonExport"]
        assert "Mihon" in apply(exported, False, 409)["message"]
        request(export, "PUT", {"export": None}, 204)
        permission(False)
        blocked = request(endpoint)
        assert all(item["protection"] for item in blocked["files"])
        assert "eligible" in apply(blocked, True, 409)["message"]
        permission(True)

        # A newly referenced page invalidates the preview even though the target revision is unchanged.
        save(other_id, "Other", [other_page, page(8, extra=True)], 2)
        assert "fresh deletion preview" in apply(first, True, 409)["message"]
        assert request(target_url)["revision"] == 2 and all(file.exists() for file in volumes)
        refreshed = request(endpoint)
        assert refreshed["revision"] == first["revision"] and refreshed["token"] != first["token"]
        other_before = request(layouts + "/" + other_id)
        result = apply(refreshed)
        assert {Path(item["path"]).name for item in result["files"] if item["removed"]} == {volumes[1].name, volumes[3].name}
        assert len(result["skipped"]) == 6 and all(item["operationId"] for item in result["files"])
        assert all(file.exists() == (index not in (1, 3)) for index, file in enumerate(volumes))
        assert outside_link.exists() and duplicate.exists()
        assert request(layouts + "/" + other_id) == other_before
        assert owner.request(layouts + f"/{other_id}/sequence/0?revision=3&extras=true", 200) == synthetic_png(42, 30, 40)
        request(target_url, status=404)
        assert not any(row["releaseId"] == target_id for row in request(layouts + "/assigned-sources"))

        operations = "/api/file-operations"
        for item in result["files"]:
            request(f"{operations}/{item['operationId']}/restore", "POST")
        assert all(file.exists() for file in volumes)
        request(target_url, status=404)

        only_id = uuid4().hex
        save(only_id, "Keep files", [page(1)])
        only = layouts + "/" + only_id + "/deletion"
        request(scope + "/release-policy", "PUT", {"releaseId": only_id}, 204)
        permission(False)
        preview = request(only)
        assert preview["preferences"] == 1
        kept = request(only, "POST", {"token": preview["token"]})
        assert kept["files"] == [] and all(file.exists() for file in volumes)
        assert request(scope + "/release-policy")["releaseId"] is None
        request(layouts + "/" + only_id, status=404)

    print("T20 passed release-only deletion, shared Extras and assignment protection, stale preview, permissions, trash, and restore.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="yomi-t20-") as directory:
        verify(str(args.app.resolve()), Path(directory))
