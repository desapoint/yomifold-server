#!/usr/bin/env python3
"""Verify canonical duplicate review and physical archive protection."""

import argparse
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4

from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, wait_for_server
from t08_reader_offsets import write_archive


def verify(app, workspace):
    media = workspace / "media"
    folder = media / "primary" / "Harbor Ledger"
    folder.mkdir(parents=True)
    paths = [folder / name for name in ("Harbor Ledger Vol.01.cbz", "Harbor Ledger Ch.06.cbz",
                                       "Harbor Ledger Ch.106.cbz")]
    write_archive(paths[0], [(f"{index:02}.png", 50 + index) for index in range(7)])
    for index, path in enumerate(paths[1:]):
        write_archive(path, [("01.png", 71 + index)])
    password = uuid4().hex

    with start_app(app, workspace / "data", media, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]
        owner.request(f"{LIBRARY_ROOTS}/{root['id']}", 200, method="PUT", token=owner.csrf(),
                      body={"path": root["path"], "kind": "both", "managed": True, "allowDeletion": True})
        owner.scan(root["id"])

        def get(path):
            return json.loads(owner.request(path, 200))

        def write(path, body, status=204, method="PUT"):
            response = owner.request(path, status, token=owner.csrf(), body=body, method=method)
            return json.loads(response) if response else None

        files = {Path(row["relativePath"]).name: row for row in owner.files(root["id"], "?view=all")["items"]}
        volume, single, alias = [files[path.name] for path in paths]
        assert len({row["seriesKey"] for row in (volume, single, alias)}) == 1, files
        series = volume["seriesKey"]
        base = f"{LIBRARY_ROOTS}/{root['id']}/series/{series}"
        write(base + "/metadata", {"title": "Harbor Ledger", "kind": "manga"}, 200)
        write(base + "/coverage?published=true", {"contentId": volume["contentId"], "volume": "1", "chapters": ["6", "6.5", "7"]})
        write(base + "/coverage?published=true", {"contentId": single["contentId"], "volume": "1", "chapters": ["6"]})
        model = base + "/chapter-model?published=true"
        rows = get(model)["items"]
        chapter = next(row for row in rows if row["label"] == "6")
        renamed = next(row for row in rows if row["label"] == "106" and row["resolution"] == "legacy alias")
        change = {"referenceId": renamed["id"], "expectedId": renamed["canonicalId"], "canonicalId": chapter["canonicalId"]}

        duplicates = f"/api/file-operations/duplicates/{root['id']}"
        review = duplicates + "/" + volume["id"]
        decision_url = duplicates + f"/series/{series}/decisions"
        before = get(decision_url)
        group = next(row for row in before["groups"] if row["kind"] == "chapter")
        write(decision_url + "/chapter", {"decision": "keep", "fingerprint": group["fingerprint"], "latest": group["latest"] or 0})
        assert alias["id"] not in {item["candidate"]["fileId"] for item in get(review)["comparisons"]}
        preview = write(base + "/chapter-model/preview?published=true", change, 200, "POST")
        write(model, {**change, "revision": preview["revision"]})

        comparison = next(item for item in get(review)["comparisons"] if item["candidate"]["fileId"] == alias["id"])
        assert comparison["kind"] == "overlap" and comparison["canQuarantine"] is False, comparison
        assert [item["canonicalId"] for item in comparison["shared"]] == [chapter["canonicalId"]]
        assert {item["chapter"] for item in comparison["sourceOnly"]} == {"6.5", "7"}
        assert not comparison["candidateOnly"], comparison
        assert alias["id"] in {item["fileId"] for item in get(duplicates + f"/series/{series}/queue?kind=chapter")["items"]}
        changed = next(row for row in get(decision_url)["groups"] if row["kind"] == "chapter")
        assert changed["status"] == "pending" and changed["fingerprint"] != group["fingerprint"]
        write("/api/file-operations/quarantine-preview",
              {"rootId": root["id"], "sourceFile": volume["id"], "keepFile": alias["id"]}, 409, "POST")

        chapter_starts = base + f"/chapter-starts/{volume['id']}?contentId={volume['contentId']}"
        starts = get(chapter_starts)
        write(chapter_starts, {"revision": starts["revision"], "starts": {
            row["chapterId"]: offset for row, offset in zip(starts["chapters"], [2, 4, 6], strict=True)
        }})
        evidence = get(review + "/archive")["coverage"]
        assert evidence["pageCount"] == 7 and evidence["unmappedPages"] == 1
        assert [(row["chapter"], row["firstPage"], row["lastPage"]) for row in evidence["ranges"]] == [
            ("6", 1, 2), ("6.5", 3, 4), ("7", 5, 6)
        ]
        deletion = write(f"/api/file-operations/deletion/{root['id']}/preview",
                         {"scope": "library-chapters", "seriesKey": series, "ids": ["1:6", "1:6.5", "1:7"]}, 200, "POST")
        assert all(Path(row["path"]).name != paths[0].name for row in deletion["items"])
        assert any(Path(row["path"]).name == paths[0].name and "share an archive" in row["reason"]
                   for row in deletion["exclusions"]), deletion
        assert all(path.is_file() for path in paths)

    print("T12 passed canonical duplicate matching, decision invalidation, exact archive range review, and protection of shared archives.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="yomi-t12-") as directory:
        verify(str(args.app.resolve()), Path(directory))
