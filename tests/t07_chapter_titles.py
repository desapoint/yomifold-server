"""Exercise chapter title review against the packaged server and scanned releases."""
import argparse
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4
from zipfile import ZipFile

from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, synthetic_png, wait_for_server


def write_release(path, seed, page_prefixes=(), comic_info=None):
    path.parent.mkdir(parents=True, exist_ok=True)
    with ZipFile(path, "w") as archive:
        for index, prefix in enumerate(page_prefixes or ("",)):
            for page in (1, 2):
                archive.writestr(f"{prefix}{page}.png", synthetic_png(seed + index, page, 32))
        if comic_info:
            archive.writestr("ComicInfo.xml", f"<ComicInfo>{comic_info}</ComicInfo>")


def verify_title_review(executable, fixture):
    media = fixture / "media"
    primary = media / "primary"
    first = "Tidal Steps/Tidal Steps Ch.01 - Arrival (en).cbz"
    translated = "Tidal Steps/Tidal Steps Ch.01 - 帰還 (ja).cbz"
    bundle = "Tidal Steps/Tidal Steps Vol.02 - Collected.cbz"
    edition = "Tidal Steps/Tidal Steps Vol.03.cbz"
    foreign = "Unrelated Coast/Unrelated Coast Ch.01 - Other work.cbz"
    write_release(primary / first, 11, comic_info="<Title>Arrival</Title><Number>1</Number>")
    write_release(primary / translated, 21, comic_info="<Title>Wrong number</Title><Number>2</Number>")
    write_release(primary / bundle, 31, ("Chapitre 011 Étape 1 — 日本語/", "Chapitre 012 Étape 2 — 日本語/", "Chapter 013 - Scene 00"),
                  "<Title>Whole-volume title</Title><Volume>2</Volume><Number>11</Number>")
    write_release(primary / edition, 36, ("Chapitre 021 Loin du rivage/", "Unassigned/"))
    write_release(primary / foreign, 41)
    password = uuid4().hex
    with start_app(executable, fixture / "data", media, password) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)

        def files():
            return {row["relativePath"]: row for row in owner.files(root, "?view=all")["items"]}

        rows = files()
        series = f"{LIBRARY_ROOTS}/{root}/series/{rows[first]['seriesKey']}"
        chapter = series + "/release-metadata?chapter=1"
        bundled_chapter = series + "/release-metadata?volume=2&chapter=11"

        def get(path):
            return json.loads(owner.request(path, 200))

        def put(path, data, status=204):
            owner.request(path, status, method="PUT", token=owner.csrf(), body=data)

        def preview(path):
            return get(path + "&includeTitleReview=true")

        def options(details):
            return {item["title"]: item["sources"] for item in details["titleReview"]["options"]}

        def choose(path, details, title, expected=204):
            review = details["titleReview"]
            index = next(i for i, option in enumerate(review["options"]) if option["title"] == title)
            put(path, {"summary": details["summary"], "titleSelection": {"option": index, "revision": review["revision"]}}, expected)

        owner.request(chapter + "&includeTitleReview=true", 404)
        put(series + "/metadata", {"title": "Tidal Steps", "kind": "manga"}, 200)
        put(series + "/coverage", {"contentId": rows[bundle]["contentId"], "volume": "2", "chapters": ["11", "12", "13"]})
        put(series + "/edition-volumes?published=true", {"edition": "Deluxe", "volume": "3", "chapters": ["21"],
                "contentIds": [rows[edition]["contentId"]]})
        first_review = preview(chapter)
        first_options = options(first_review)
        assert first_review["title"] is None and set(first_options) == {"Arrival", "帰還"}, first_review
        assert {source["kind"] for source in first_options["Arrival"]} == {"Filename", "ComicInfo"}, first_options
        assert first_options["帰還"][0]["language"] == "ja", first_options
        assert all(source["releasePath"] == first for source in first_options["Arrival"])
        volume_review = preview(bundled_chapter)
        assert set(options(volume_review)) == {"Étape 1 — 日本語"}, volume_review
        assert options(volume_review)["Étape 1 — 日本語"][0]["kind"] == "Archive folder"
        assert options(preview(series + "/release-metadata?volume=2&chapter=13")) == {}
        assert preview(series + "/release-metadata?volume=2").get("titleReview") is None
        Browser(address).request(chapter + "&includeTitleReview=true", 401)
        owner.request(chapter, 400, method="PUT", body={"titleSelection": {"revision": first_review["titleReview"]["revision"], "option": 0}})

        stored = {"title": "Owner translation", "summary": "Handwritten summary"}
        put(chapter, stored)
        choose(chapter, first_review, "Arrival", 409)
        assert get(chapter) == stored

        catalog = series + "/chapters?published=true"
        model = series + "/chapter-model?published=true"
        identities = get(model)
        edition_chapter = series + "/release-metadata?volume=3&chapter=21"
        edition_ids = [row for row in identities["items"] if row["label"] == "21"]
        assert len(edition_ids) == 1 and edition_ids[0]["edition"] == "Deluxe", edition_ids
        reader = f"/api/reader/{rows[first]['contentId']}"
        put(reader + "/progress", {"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1}, 200)
        before = get(reader)
        choose(chapter, preview(chapter), "Arrival")
        choose(bundled_chapter, volume_review, "Étape 1 — 日本語")
        choose(edition_chapter, preview(edition_chapter), "Loin du rivage")
        after = get(reader)
        assert after["series"]["releaseTitle"] == "Arrival", after
        assert after["progress"] == before["progress"] and after["pageCount"] == before["pageCount"]
        assert get(model) == identities
        assert {row["title"] for row in get(catalog)["items"] if row.get("title")} == {"Arrival", "Étape 1 — 日本語", "Loin du rivage"}
        assert get(chapter)["titleSources"] == first_options["Arrival"]

        pending = preview(chapter)
        new_release = "Tidal Steps/Tidal Steps Ch.01 - A New Shore.cbz"
        write_release(primary / new_release, 51)
        owner.scan(root, full=True)
        assert [row for row in get(model)["items"] if row["label"] == "21"] == edition_ids
        assert "A New Shore" not in options(preview(chapter))
        added = files()[new_release]
        owner.request(series + "/association", 204, method="POST", token=owner.csrf(),
                      body={"fileId": added["id"], "contentId": added["contentId"]})
        choose(chapter, pending, "帰還", 409)
        assert get(chapter)["title"] == "Arrival"
        assert "A New Shore" in options(preview(chapter))
        put(chapter, {"title": "Arrival", "summary": "Updated summary only"})
        assert get(chapter)["titleSources"] == first_options["Arrival"]
        put(chapter, stored)
        owner.scan(root)
        assert get(chapter) == stored
        put(chapter, {"title": "", "summary": stored["summary"]})
        owner.scan(root)
        assert get(chapter) == {"title": None, "summary": stored["summary"]}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="yomifold-t07-") as temporary:
        verify_title_review(args.app.resolve(), Path(temporary))
    print("T07 chapter title review passed")
