#!/usr/bin/env python3
"""Exercise staged Import release choices, acceptance, and scan reconciliation."""

import argparse
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4

from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, synthetic_png, wait_for_server
from t08_reader_offsets import write_archive


def verify(app, workspace):
    primary = workspace / "media" / "primary"
    alpha, beta = primary / "Northbound", primary / "Southbound"
    alpha.mkdir(parents=True)
    beta.mkdir()
    seed = alpha / "Northbound Vol.01.cbz"
    later = alpha / "Northbound Vol.02.cbz"
    selected_existing = alpha / "Northbound Vol.03.cbz"
    unnumbered = alpha / "Northbound.cbz"
    control = alpha / "Northbound Vol.04.cbz"
    southbound = beta / "Southbound Vol.01.cbz"
    ordinary = primary / "Quiet House.cbz"
    files = seed, later, selected_existing, unnumbered, control, southbound
    for index, path in enumerate((*files, ordinary), 1):
        write_archive(path, [("cover.png", index + 30), ("01.png", index + 60)])
    data = workspace / "data"
    password = uuid4().hex

    with start_app(app, data, primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]
        root_id = root["id"]
        owner.request(f"{LIBRARY_ROOTS}/{root_id}", 200, method="PUT", token=owner.csrf(),
                      body={"path": root["path"], "kind": "both", "managed": True})
        owner.scan(root_id)

        def inventory(view="all"):
            return {Path(row["relativePath"]).name: row for row in owner.files(root_id, f"?view={view}")["items"]}

        def get(path):
            return json.loads(owner.request(path, 200))

        def put(path, body, status=204):
            result = owner.request(path, status, method="PUT", token=owner.csrf(), body=body)
            return json.loads(result) if result else None

        def scope(file):
            return f"{LIBRARY_ROOTS}/{root_id}/series/{file['seriesKey']}"

        def release_url(file):
            return scope(file) + "/release-layouts"

        def review(file):
            return {"fileId": file["id"], "contentId": file["contentId"]}

        def confirm(file, title, selected, status=200):
            return put(scope(file) + "/metadata", {"title": title, "kind": "manga", "reviewFiles": [review(item) for item in selected]}, status)

        def stage(file, choices, status=204):
            put(scope(file) + "/intake-releases", {"choices": choices}, status)

        def named(file, name):
            return [release for release in get(release_url(file)) if release["name"] == name]

        initial = inventory()
        # Import accepts an archive with no coverage, release choice or manually mapped pages.
        plain = initial[ordinary.name]
        assert plain["chapter"] is None and plain["volume"] is None
        confirm(plain, "Quiet House", [plain])
        (incoming,) = owner.series(root_id, f"?view=all&seriesKey={plain['seriesKey']}")["items"]
        (published,) = owner.series(root_id, f"?view=library&seriesKey={plain['seriesKey']}")["items"]
        assert incoming["sourceFolders"] == [""]
        assert "sourceFolders" not in published
        details = get(scope(plain) + "/details?published=true")
        assert details["defaultInventoryView"] == "files"
        assert details["reading"]["contentId"] == plain["contentId"]
        (default_layout,) = get(release_url(plain))
        assert default_layout["isDefault"] and default_layout["revision"] == 0
        reader_url = f"/api/reader/{plain['contentId']}"
        assert get(reader_url)["pageCount"] == 2
        assert owner.request(reader_url + "/pages/1", 200) == synthetic_png(67, 30, 40)
        catalog_url = f"/api/yomi/v1/series/{root_id}/{plain['seriesKey']}"
        raw_entries = get(catalog_url)["chapters"]
        assert [entry["contentId"] for entry in raw_entries] == [plain["contentId"]]
        token = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
        mihon = Browser(url)
        assert json.loads(mihon.request(catalog_url, 200, bearer=token))["chapters"] == raw_entries
        mobile_url = f"/api/yomi/v1/chapters/{root_id}/{plain['contentId']}"
        mobile_manifest = json.loads(mihon.request(mobile_url, 200, bearer=token))
        assert mobile_manifest["pageCount"] == 2
        assert mihon.request(mobile_url + f"/pages/1?revision={mobile_manifest['pageRevision']}", 200,
                             bearer=token) == synthetic_png(67, 30, 40)

        # A previously selected layout can be emptied. Both clients fall back to the archive catalog.
        chosen = uuid4().hex
        chosen_url = f"{release_url(plain)}/{chosen}"
        layout = {"name": "Custom", "items": [{"id": uuid4().hex, "kind": "page",
                  "page": {"contentId": plain["contentId"], "manifest": get(reader_url)["manifestFingerprint"], "index": 0}}]}
        put(chosen_url, {"revision": 0, "layout": layout}, 200)
        preference = catalog_url + "/layout-reader"
        put(preference, {"releaseId": chosen})
        put(release_url(plain) + "/mihon", {"export": {"releaseId": chosen, "order": "layout", "numbering": "release"}})
        assert get(catalog_url + "?nativeLayouts=true")["nativeChapters"]
        assert json.loads(mihon.request(catalog_url, 200, bearer=token))["chapters"] != raw_entries
        put(chosen_url, {"revision": 1, "layout": {**layout, "items": []}}, 200)
        assert get(preference)["preferred"] is None
        assert get(catalog_url + "?nativeLayouts=true")["chapters"] == raw_entries
        assert json.loads(mihon.request(catalog_url, 200, bearer=token))["chapters"] == raw_entries
        assert get(reader_url + "?useReleasePreference=true")["pageCount"] == 2

        first, second, third, unknown, fourth, other = (initial[path.name] for path in files)
        assert len({row["seriesKey"] for row in (first, second, third, unknown, fourth)}) == 1, initial
        assert unknown["chapter"] is None and unknown["volume"] is None
        confirm(first, "Northbound", [first])

        other_intake = workspace / "media" / "other-intake"
        other_intake.mkdir()
        write_archive(other_intake / seed.name, [("cover.png", 201)])
        other_root = json.loads(owner.request(LIBRARY_ROOTS, 200, method="POST", token=owner.csrf(),
                                             body={"path": str(other_intake), "kind": "import"}))["id"]
        owner.scan(other_root)
        # The same series key in another Import folder must stay on that folder's page.
        other_page = owner.series(other_root, "?view=pending&search=bound&limit=1")
        assert other_page["total"] == 1
        (other_north,) = other_page["items"]
        assert other_north["key"] == first["seriesKey"] and other_north["rootId"] == other_root
        assert other_north["reviewFiles"][0]["fileId"] != first["id"]

        def pending_page(offset):
            return owner.series(root_id, f"?view=pending&search=bound&sort=title&limit=1&offset={offset}")

        first_page, second_page, empty_page = (pending_page(offset) for offset in range(3))
        assert [page["total"] for page in (first_page, second_page, empty_page)] == [2, 2, 2]
        north, = first_page["items"]
        south, = second_page["items"]
        assert (north["key"], south["key"]) == (first["seriesKey"], other["seriesKey"])
        assert empty_page["items"] == []
        pending_files = sorted((review(file) for file in (second, third, unknown, fourth)), key=lambda file: file["fileId"])
        assert north["fileCount"] == len(pending_files)
        assert north["reviewFiles"] == north["pendingMatchFiles"] == pending_files
        assert north["savedMetadata"]["title"] == "Northbound" and north["existingMatchId"]
        assert north["sourceFolders"] == ["Northbound"] and south["reviewFiles"] == [review(other)]

        custom_id = uuid4().hex
        first_manifest = get(f"/api/reader/{first['contentId']}")["manifestFingerprint"]
        archived = {"name": "Chronological", "items": [
            {"id": uuid4().hex, "kind": "page", "page": {"contentId": first["contentId"], "manifest": first_manifest, "index": index}}
            for index in (1, 0)]}
        put(release_url(first) + "/" + custom_id, {"revision": 0, "layout": archived}, 200)
        authority = get(release_url(first) + "/" + custom_id)
        assert authority["revision"] == 1

        choice_url = scope(first) + "/intake-releases"
        assert custom_id in {option["id"] for option in get(choice_url)["releases"]}
        default_choice = {**review(fourth), "choice": "default"}
        change = {"choices": [{**review(unknown), "choice": "new", "newName": "Alternate"}]}
        Browser(url).request(choice_url, 401, method="PUT", body=change)
        owner.request(choice_url, 400, method="PUT", body=change)
        stage(first, [{**review(third), "choice": "existing", "releaseId": "f" * 32}], 409)
        stage(first, [{**review(second), "choice": "new", "newName": "Alternate"},
                      {**review(unknown), "choice": "new", "newName": "Alternate"},
                      {**review(third), "choice": "existing", "releaseId": custom_id},
                      default_choice])
        stage(other, [{**review(other), "choice": "new", "newName": "Alternate"}])
        assert named(first, "Alternate") == []
        assert inventory()[unnumbered.name]["intakeRelease"] == "New · Alternate"
        assert not inventory()[unnumbered.name]["associationConfirmed"]

        # The first partial acceptance creates one release, even with unknown numbering.
        confirm(first, "Northbound", [unknown])
        alternate, = named(first, "Alternate")
        assert alternate["revision"] == 1 and alternate["pages"] == 0
        assert inventory("library")[unnumbered.name]["id"] == unknown["id"]
        read = get(f"/api/reader/{unknown['contentId']}")
        assert read["pageCount"] == 2
        assert owner.request(f"/api/reader/{unknown['contentId']}/pages/1", 200) == synthetic_png(64, 30, 40)
        coverage = get(release_url(first) + "/" + alternate["id"] + "/overview")
        assert coverage["sources"] == 1 and coverage["unassignedPages"] == 2 and coverage["availablePages"] == 0

        # Remaining rows from the same intent and a retried acceptance reuse the release.
        for _ in range(2):
            confirm(first, "Northbound", [second, third, fourth])
        assert named(first, "Alternate") == [alternate]
        assigned = get(release_url(first) + "/assigned-sources")
        assert {item["fileId"]: item["releaseId"] for item in assigned} == {
            unknown["id"]: alternate["id"], second["id"]: alternate["id"], third["id"]: custom_id,
            fourth["id"]: next(item["id"] for item in get(release_url(first)) if item["isDefault"]),
        }
        assert all(not item["mapped"] for item in assigned)
        assert get(release_url(first) + "/" + custom_id) == authority
        default = next(item for item in get(release_url(first)) if item["isDefault"])
        projected = get(release_url(first) + "/" + default["id"])
        assert {item["page"]["contentId"] for item in projected["layout"]["items"] if item.get("page")} == {
            first["contentId"], fourth["contentId"],
        }
        confirm(other, "Southbound", [other])
        south, = named(other, "Alternate")
        assert south["id"] != alternate["id"]

        # A published release draft does not change other revisions, even when scans learn new chapter evidence.
        coverage = scope(first) + "/coverage?published=true"
        put(coverage, {"contentId": second["contentId"], "volume": "7", "chapters": ["9.5"]})
        owner.scan(root_id)
        renamed_path = alpha / "Northbound Vol.02 (Digital).cbz"
        later.rename(renamed_path)
        owner.scan(root_id, full=True)
        renamed = inventory("library")[renamed_path.name]
        assert renamed["contentId"] == second["contentId"] and renamed["id"] != second["id"]
        assert renamed["chapter"] == "9.5"
        assert next(item for item in get(release_url(first) + "/assigned-sources") if item["fileId"] == renamed["id"])["releaseId"] == alternate["id"]
        assert get(release_url(first) + "/" + custom_id) == authority
        assert owner.request(release_url(first) + f"/{custom_id}/sequence/0?revision=1", 200) == synthetic_png(61, 30, 40)

        write_archive(renamed_path, [("01.png", 99), ("02.png", 100)])
        owner.scan(root_id)
        replaced = inventory()[renamed_path.name]
        assert replaced["contentId"] != second["contentId"]
        assert not any(item["fileId"] == replaced["id"] for item in get(release_url(first) + "/assigned-sources"))

        # An unavailable reviewed destination rolls back the whole confirmation, including any New release.
        late_path = alpha / "Northbound Vol.08.cbz"
        write_archive(late_path, [("01.png", 76)])
        owner.scan(root_id)
        late = inventory()[late_path.name]
        temporary = uuid4().hex
        put(release_url(first) + "/" + temporary, {"revision": 0, "layout": {"name": "Temporary", "items": []}}, 200)
        stage(first, [{**review(late), "choice": "existing", "releaseId": temporary},
                      {**review(replaced), "choice": "new", "newName": "Never accepted"}])
        owner.request(release_url(first) + f"/{temporary}?revision=1", 204, method="DELETE", token=owner.csrf())
        failure = confirm(first, "Northbound", [late, replaced], 409)
        assert "RELEASE_ASSIGNMENT_CHANGED" in failure["message"]
        assert not inventory()[late_path.name]["associationConfirmed"]
        assert not inventory()[renamed_path.name]["associationConfirmed"]
        assert named(first, "Never accepted") == []

        # The bulk UI submits groups separately. One batch still creates a single release for a shared destination work.
        extra_paths = [primary / "Additional Copies" / f"Additional Copy {letter}.cbz" for letter in ("A", "B")]
        extra_paths[0].parent.mkdir()
        for index, path in enumerate(extra_paths):
            write_archive(path, [("01.png", 101 + index)])
        state = owner.scan(root_id)
        target, = get("/api/file-associations/series?publishedOnly=true&search=Northbound")["items"]
        pending = [inventory()[path.name] for path in extra_paths]
        assert pending[0]["seriesKey"] != pending[1]["seriesKey"]
        batch = uuid4().hex
        for row in pending:
            put(scope(row) + "/intake-releases", {"metadataId": target["id"], "choices": [
                {**review(row), "choice": "new", "newName": "Collector's edition"},
            ]})
        assert named(first, "Collector's edition") == []
        for row in pending:
            owner.request(scope(row) + "/association/confirm-match", 204, method="POST", token=owner.csrf(),
                          body={"metadataId": target["id"], "reviewFiles": [review(row)], "selectLibraryWork": True,
                                "importRevision": state["importRevision"], "releaseBatch": batch})
        shared, = named(first, "Collector's edition")
        assert {item["fileId"] for item in get(release_url(first) + "/assigned-sources") if item["releaseId"] == shared["id"]} == {
            row["id"] for row in pending
        }

        # A release-only file can be transferred with its original file identity and assignment.
        destination_path = workspace / "media" / "target"
        destination_path.mkdir()
        destination = json.loads(owner.request(LIBRARY_ROOTS, 200, method="POST", token=owner.csrf(),
                                               body={"path": str(destination_path), "kind": "library", "managed": True}))
        put(f"{LIBRARY_ROOTS}/{root_id}/intake-target", {"targetRoot": destination["id"]})
        ready = owner.files(root_id, "?view=ready")["items"]
        assert any(row["id"] == unknown["id"] for row in ready)
        assert next(row for row in ready if row["id"] == plain["id"])["intakePath"] == ordinary.name
        plain_plan = json.loads(owner.request("/api/file-operations/preview", 200, method="POST", token=owner.csrf(), body={
            "sourceRoot": root_id, "targetRoot": destination["id"], "fileId": plain["id"],
            "targetPath": ordinary.name, "intakeTransfer": True,
        }))
        owner.request(f"/api/file-operations/{plain_plan['id']}/apply", 200, method="POST", token=owner.csrf())
        assert (destination_path / ordinary.name).is_file()
        assert owner.request(reader_url + "/pages/1", 200) == synthetic_png(67, 30, 40)
        owner.request(f"/api/file-operations/{plain_plan['id']}/restore", 200, method="POST", token=owner.csrf())
        assert ordinary.is_file()
        plan = json.loads(owner.request("/api/file-operations/preview", 200, method="POST", token=owner.csrf(), body={
            "sourceRoot": root_id, "targetRoot": destination["id"], "fileId": unknown["id"],
            "targetPath": unnumbered.name, "intakeTransfer": True,
        }))
        owner.request(f"/api/file-operations/{plan['id']}/apply", 200, method="POST", token=owner.csrf())
        moved, = owner.files(destination["id"], "?view=library")["items"]
        assert moved["id"] == unknown["id"] and moved["contentId"] == unknown["contentId"]
        moved_releases = f"{LIBRARY_ROOTS}/{destination['id']}/series/{moved['seriesKey']}/release-layouts"
        assert get(moved_releases + "/assigned-sources") == [
            {"fileId": unknown["id"], "releaseId": alternate["id"], "mapped": False},
        ]
        assert get(release_url(first) + "/" + custom_id) == authority

        shared_folder = primary / "Incoming" / "Batch"
        other_folder = primary / "Separate" / "Batch"
        shared_folder.mkdir(parents=True)
        other_folder.mkdir(parents=True)
        write_archive(shared_folder / "Starlit Lane.cbz", [("01.png", 70)])
        write_archive(shared_folder / "Quiet Meadow.cbz", [("01.png", 71)])
        write_archive(other_folder / "Forest Room.cbz", [("01.png", 72)])
        owner.scan(root_id)
        fresh = inventory("pending")
        shared, sibling, separate = (fresh[name]["seriesKey"] for name in ("Starlit Lane.cbz", "Quiet Meadow.cbz", "Forest Room.cbz"))
        assert len({shared, sibling, separate}) == 3
        groups = {item["key"]: item for item in owner.series(root_id, "?view=pending")["items"]}
        assert groups[shared]["sourceFolders"] == groups[sibling]["sourceFolders"] == ["Incoming/Batch"]
        assert groups[separate]["sourceFolders"] == ["Separate/Batch"]
        owner.request(f"{LIBRARY_ROOTS}/{root_id}/group-series", 204, method="POST", token=owner.csrf(), body={
            "seriesKeys": [shared, separate], "title": "Folder review fixture",
        })
        (multi_folder,) = owner.series(root_id, "?view=pending&search=Folder+review+fixture")["items"]
        assert multi_folder["sourceFolders"] == ["Incoming/Batch", "Separate/Batch"]

    print("T19 passed optional mapping, archive catalog fallback, staged choices, scan reconciliation, managed transfer, and source folders.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="yomi-t19-") as directory:
        verify(str(args.app.resolve()), Path(directory))
