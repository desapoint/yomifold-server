"""Exercise T06 with real CBZ scans and the owner chapter map endpoints."""
import argparse
import json
from pathlib import Path
import tempfile
from uuid import uuid4
from zipfile import ZipFile

from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, synthetic_png, wait_for_server


def write_release(path, chapters=(), comic_info=None):
    path.parent.mkdir(parents=True, exist_ok=True)
    with ZipFile(path, "w") as archive:
        archive.comment = path.name.encode()
        for chapter in chapters or (None,):
            prefix = f"Ch.{chapter:02}/" if chapter is not None else ""
            for page in (1, 2):
                archive.writestr(f"{prefix}{page}.png", synthetic_png(chapter or 40, page, 32))
        if comic_info is not None:
            archive.writestr("ComicInfo.xml", comic_info)


def verify_numbering_review(executable, fixture):
    media = fixture / "numbering-media"
    primary, intake = media / "primary", media / "archive"
    intake.mkdir(parents=True)
    password = uuid4().hex

    def volume(title, number, chapters, xml=None):
        write_release(primary / title / f"{title} Vol.{number:02}.cbz", chapters, xml)

    volume("Reset Harbor", 1, range(1, 11))
    volume("Reset Harbor", 2, range(1, 11))
    volume("Continuous Harbor", 1, range(1, 11))
    volume("Continuous Harbor", 2, range(11, 21), "<ComicInfo><Count>999</Count></ComicInfo>")
    volume("Partial Harbor", 1, range(1, 11))
    volume("Partial Harbor", 2, range(12, 15))
    volume("Conflicting Harbor", 2, range(11, 21), "<ComicInfo><Volume>2</Volume><Number>1</Number></ComicInfo>")
    volume("Edition Harbor", 1, range(1, 11))
    volume("Edition Harbor", 2, range(11, 21))
    volume("Separate Harbor", 2, range(11, 21))
    write_release(intake / "Separate Harbor" / "Separate Harbor Vol.01.cbz", range(1, 11))

    with start_app(executable, fixture / "numbering-data", media, password) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        roots = {Path(item["path"]).name: item["id"] for item in owner.roots()}
        root = roots["primary"]
        owner.request(f"{LIBRARY_ROOTS}/{roots['archive']}", 200, method="PUT", token=owner.csrf(),
                      body={"path": str(intake), "kind": "import"})
        owner.scan(root)
        owner.scan(roots["archive"])

        def rows(root_id=root):
            return {row["relativePath"]: row for row in owner.files(root_id, "?view=all")["items"]}

        def endpoint(title, number=2, name=None, root_id=root, published=False):
            row = rows(root_id)[f"{title}/{name or f'{title} Vol.{number:02}.cbz'}"]
            base = f"{LIBRARY_ROOTS}/{root_id}/series/{row['seriesKey']}"
            return base, f"{base}/chapter-numbering/{row['id']}?published={str(published).lower()}"

        def review(route):
            return json.loads(owner.request(route, 200))

        def record(route, current, scheme, expected=204):
            data = {"revision": current["revision"], "operationId": current["operationId"], "scheme": scheme}
            owner.request(route, expected, method="PUT", token=owner.csrf(), body=data)
            return data

        _, reset = endpoint("Reset Harbor")
        _, first = endpoint("Reset Harbor", 1)
        assert review(first)["status"] == "volume-one"
        assert review(first)["revision"] is None
        reset_preview = review(reset)
        assert reset_preview["status"] == "volume-local"
        assert any(observation["labels"][:2] == ["01", "02"] for observation in reset_preview["observations"])
        record(reset, reset_preview, "volume-local")
        assert review(reset)["reviewedScheme"] == "volume-local"
        _, imported = endpoint("Separate Harbor", 1, root_id=roots["archive"])
        assert review(imported)["status"] == "volume-one"
        assert review(endpoint("Separate Harbor")[1])["status"] == "unresolved"
        assert review(endpoint("Partial Harbor")[1])["status"] == "unresolved"
        conflicting = review(endpoint("Conflicting Harbor")[1])
        assert conflicting["status"] == "conflict" and {"Archive pages", "ComicInfo declaration"} <= {
            observation["source"] for observation in conflicting["observations"]}, conflicting

        base, route = endpoint("Continuous Harbor")
        owner.request(endpoint("Continuous Harbor", published=True)[1], 404)
        owner.request(base + "/metadata", 200, method="PUT", token=owner.csrf(), body={"title": "Continuous Harbor", "kind": "manga"})
        owner.scan(root)
        assert review(endpoint("Continuous Harbor", published=True)[1])["status"] == "absolute"
        original = review(route)
        assert original["status"] == "absolute" and original["reviewedScheme"] is None, original
        assert any(source["volume"] == "1" for source in original["observations"])
        Browser(address).request(route, 401)
        owner.request(route.replace(root, roots["archive"], 1), 404)
        owner.request(route, 400, method="PUT", body={"revision": original["revision"], "operationId": original["operationId"], "scheme": "absolute"})
        model = base + "/chapter-model?published=true"
        chapter_ids = json.loads(owner.request(model, 200))
        assert chapter_ids["items"]
        content = rows()["Continuous Harbor/Continuous Harbor Vol.02.cbz"]["contentId"]
        progress = f"/api/reader/{content}/progress"
        resume = json.loads(owner.request(progress, 200, method="PUT", token=owner.csrf(),
            body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1}))
        saved = record(route, original, "absolute")
        owner.request(route, 204, method="PUT", token=owner.csrf(), body=saved)
        assert json.loads(owner.request(model, 200)) == chapter_ids
        assert json.loads(owner.request(f"/api/reader/{content}", 200))["progress"]["pageIndex"] == resume["pageIndex"] == 1

        owner.scan(root, full=True)
        previous = review(route)
        assert previous["reviewedScheme"] == "absolute" and not previous["reviewNeedsAttention"], previous
        write_release(primary / "Continuous Harbor" / "Continuous Harbor Vol.02 Ch.1.cbz")
        owner.scan(root)
        record(route, previous, "absolute", expected=409)
        updated = review(route)
        assert updated["status"] == "conflict" and updated["reviewedScheme"] == "absolute" and updated["reviewNeedsAttention"], updated
        assert any(source["labels"] == ["1"] and source["volume"] == "2" for source in updated["observations"])
        ids_after = {row["id"] for row in json.loads(owner.request(model, 200))["items"]}
        assert {row["id"] for row in chapter_ids["items"]} <= ids_after

        renamed = "Continuous Harbor Vol.2.cbz"
        (primary / "Continuous Harbor" / "Continuous Harbor Vol.02.cbz").rename(primary / "Continuous Harbor" / renamed)
        owner.scan(root)
        route = endpoint("Continuous Harbor", name=renamed)[1]
        moved = review(route)
        assert moved["reviewedScheme"] == "absolute" and moved["reviewNeedsAttention"], moved
        record(route, moved, None)
        assert review(route)["reviewedScheme"] is None

        edition_base, _ = endpoint("Edition Harbor")
        owner.request(edition_base + "/metadata", 200, method="PUT", token=owner.csrf(), body={"title": "Edition Harbor", "kind": "manga"})
        owner.scan(root)
        edition_url = edition_base + "/edition-volumes?published=true"
        for number, chapters in ((1, range(1, 11)), (2, range(11, 21))):
            content = rows()[f"Edition Harbor/Edition Harbor Vol.{number:02}.cbz"]["contentId"]
            owner.request(edition_url, 204, method="PUT", token=owner.csrf(), body={"edition": "Print", "volume": str(number),
                "chapters": list(map(str, chapters)), "contentIds": [content], "absoluteNumbering": True})
        manifests = json.loads(owner.request(edition_url, 200))
        verified_route = endpoint("Edition Harbor", published=True)[1]
        verified = review(verified_route)
        assert verified["edition"] == "Print" and verified["verifiedScheme"] == "absolute" and verified["status"] == "absolute", verified
        record(verified_route, verified, "volume-local")
        assert review(verified_route)["verifiedScheme"] == "absolute"
        assert json.loads(owner.request(edition_url, 200)) == manifests
    print("T06 passed: reset, continuation, partial and conflicting evidence, scoped review, stale rejection and history after scans and rename.", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", required=True, type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory:
        verify_numbering_review(str(args.app.resolve()), Path(directory))
