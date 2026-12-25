"""Exercise metadata providers, Library matches, and background lookups through the web API."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from hashlib import sha256
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import sqlite3
from tempfile import TemporaryDirectory
import threading
import time
from urllib.parse import parse_qs, urlencode, urlsplit
from uuid import uuid4
from zipfile import ZipFile

from foundation_smoke import (
    Browser,
    LIBRARY_ROOTS,
    declare_chapter,
    run_with_ci_error_report,
    start_app,
    synthetic_png,
    timed_check,
    wait_for_server,
    webp_dimensions,
)


def reviewed_provider_values(browser, series_url, provider, identifier):
    proof = json.loads(browser.request(series_url + "/metadata/compose", 200, method="POST", token=browser.csrf(),
        body={"lead": {"provider": provider, "id": str(identifier)}, "candidates": [], "mode": "single"}))
    return {**proof["metadata"], "providerReview": proof["reference"]}


def provider_links(browser, series_url):
    return {link["provider"]: link["id"] for link in json.loads(browser.request(series_url + "/provider-links", 200))}


def verify_external_metadata(executable, fixture):
    media = fixture / "metadata-media"
    (media / "primary").mkdir(parents=True)
    (media / "archive").mkdir()
    (media / "primary" / "Issue 01.pdf").write_bytes(b"Unique synthetic issue for matching tests")
    (media / "primary" / "cover.png").write_bytes(synthetic_png(160, 40, 65, 80, 120))
    cover = "https://s4.anilist.co/file/anilistcdn/media/manga/cover/small/fixture.jpg"
    middle_cover = "https://s4.anilist.co/file/anilistcdn/media/manga/cover/medium/fixture.jpg"
    larger_cover = "https://s4.anilist.co/file/anilistcdn/media/manga/cover/large/fixture.jpg"
    media_result = {"id": 123, "title": {"english": "Synthetic provider title", "romaji": "Hon", "native": "本"},
                    "synonyms": ["Synthetic provider title", "Fixture Alias", "fixture alias", "Legacy Alternate"],
                    "description": "Metadata &amp; tags<br><br><i>Second paragraph</i>", "status": "FINISHED", "chapters": 12, "volumes": 3,
                    "format": "ONE_SHOT", "countryOfOrigin": "JP", "startDate": {"year": 2011},
                    "endDate": {"year": 2012}, "genres": ["Drama", "drama"],
                    "coverImage": {"medium": cover, "large": middle_cover, "extraLarge": larger_cover}, "staff": {"edges": [
                        {"role": "Story & Art", "node": {"name": {"full": "Fixture Author"}}}]},
                    "tags": [{"name": "Doujinshi"}, {"name": "Hidden outcome", "isMediaSpoiler": True}]}
    no_cover = {"id": 456, "title": {"romaji": "Cover fallback", "native": "表紙"}, "status": "FINISHED", "chapters": 1,
                "synonyms": ["One-shot alias", "Another one-shot title", "one-shot alias"],
                "staff": {"edges": [{"role": "Story & Art", "node": {"name": {"full": "One-shot creator"}}}]},
                "coverImage": {"medium": "https://s4.anilist.co.invalid/file/anilistcdn/media/manga/cover/fake.jpg"}}
    staff_edges = [{"role": "Story" if i == 1 else "Assistant", "node": {"name": {"full": f"Fixture credit {i}"}}}
                   for i in range(1, 53)]
    many_credits = {"id": 145, "title": {"english": "Credits Fixture"}, "format": "NOVEL", "tags": [],
                    "staff": {"edges": staff_edges[:50], "pageInfo": {"hasNextPage": True}}}

    shared_work = {"id": 789, "title": {"english": "Shared work fixture"}, "chapters": 4, "volumes": 2}
    shared_cover_work = {"id": 790, "title": {"english": "Linked cover fixture"}, "chapters": 26, "volumes": 1}
    grouping_work_ids = (191, 192, 193)
    bulk_works = {identifier: {"id": identifier, "title": {"english": f"Batch refresh fixture {label}"},
                              "description": "Provider description" if identifier == 142 else None}
                  for identifier, label in ((142, "North"), (143, "South"), (144, "Matched Local"))}
    release_progress = {"id": 123, "status": "FINISHED", "chapters": 15, "volumes": 4}
    cover_requests = []
    bulk_reads = []
    staff_pages = []
    intake_cover_requests = []
    cover_prefix = "/file/anilistcdn/media/manga/cover/"
    artwork = {cover_prefix + "large/fixture.jpg": synthetic_png(35, 65, 120)}
    intake_artwork = {cover_prefix + "large/intake.jpg": b"invalid image",
                      cover_prefix + "medium/intake.jpg": synthetic_png(190, 80, 42, 98, 160),
                      cover_prefix + "small/intake.jpg": synthetic_png(190, 80, 42, 20, 30)}
    reject_cover = threading.Event()

    class Provider(BaseHTTPRequestHandler):
        def do_GET(self):
            (intake_cover_requests if self.path in intake_artwork else cover_requests).append(self.path)
            data = intake_artwork.get(self.path) or artwork.get(self.path)
            if reject_cover.is_set() or data is None:
                self.send_error(404)
                return
            self.send_response(200)
            self.send_header("Content-Type", "image/png")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_POST(self):
            request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            variables = request["variables"]
            if variables == {"id": 123} and "{id status chapters volumes}" in request["query"]:
                response = {"data": {"Media": release_progress}}
            elif "ids" in variables:
                assert variables == {"ids": [145], "page": 2} and "pageInfo { hasNextPage }" in request["query"], request
                staff_pages.append(variables["page"])
                response = {"data": {"Page": {"media": [{"id": 145, "staff": {"edges": [staff_edges[49], *staff_edges[50:]],
                                                                            "pageInfo": {"hasNextPage": False}}}]}}}
            elif not all(field in request["query"] for field in ("coverImage", "genres", "isMediaSpoiler", "staff")):
                response = {"errors": [{"message": "Missing provider fields"}]}
            elif variables == {"title": "Issue 01"}:
                response = {"data": {"Page": {"media": [media_result, no_cover]}}}
            elif variables == {"title": "Credits Fixture"}:
                response = {"data": {"Page": {"media": [many_credits]}}}
            elif variables == {"title": "One Lucky Day"}:
                intake = {**no_cover, "coverImage": {"medium": "https://s4.anilist.co" + cover_prefix + "small/intake.jpg",
                                                    "large": "https://s4.anilist.co" + cover_prefix + "medium/intake.jpg",
                                                    "extraLarge": "https://s4.anilist.co" + cover_prefix + "large/intake.jpg"}}
                response = {"data": {"Page": {"media": [intake]}}}
            elif variables == {"id": 123}:
                response = {"data": {"Media": media_result}}
            elif variables == {"id": 456}:
                response = {"data": {"Media": no_cover}}
            elif variables == {"id": 145}:
                response = {"data": {"Media": many_credits}}
            elif variables == {"id": 789}:
                response = {"data": {"Media": shared_work}}
            elif variables == {"id": 790}:
                response = {"data": {"Media": shared_cover_work}}
            elif variables.get("id") in grouping_work_ids:
                identifier = variables["id"]
                response = {"data": {"Media": {"id": identifier, "title": {"english": f"Draft fixture {identifier}"},
                                                "coverImage": {"large": larger_cover}}}}
            elif variables.get("id") in bulk_works:
                bulk_reads.append(variables["id"])
                response = {"data": {"Media": bulk_works[variables["id"]]}}
            elif variables.get("title", "").endswith(" grouping fixture"):
                response = {"data": {"Page": {"media": []}}}
            else:
                response = {"errors": [{"message": "Unexpected test query"}]}
            data = json.dumps(response).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def log_message(self, _format, *_args):
            pass

    password = uuid4().hex
    with ThreadingHTTPServer(("127.0.0.1", 0), Provider) as service:
        server = threading.Thread(target=service.serve_forever, daemon=True)
        server.start()
        try:
            lookup = f"http://127.0.0.1:{service.server_port}/graphql"
            with start_app(executable, fixture / "metadata-data", media, password, metadata_service=lookup) as address:
                wait_for_server(address)
                browser = Browser(address)
                browser.sign_in(password)
                root_id = browser.roots()[0]["id"]
                browser.scan(root_id)
                for _ in range(50):
                    suggestions = json.loads(browser.request("/api/metadata-suggestions", 200))["items"]
                    if not any(row["queued"] for row in suggestions):
                        break
                    time.sleep(0.1)
                assert not any(row["queued"] for row in suggestions)
                (series,) = browser.series(root_id, "?search=Issue+01")["items"]
                url = f"{LIBRARY_ROOTS}/{root_id}/series/{series['key']}"
                local_cover = browser.request(url + "/cover", 200)
                search_url = "/api/providers/metadata/search?title=Issue+01&provider=anilist"
                primary_result, fallback_result = json.loads(browser.request(search_url, 200))["matches"]
                result, fallback = primary_result["metadata"], fallback_result["metadata"]
                assert primary_result["id"] == "123" and result["kind"] == "doujin" and result["totalChapters"] == 12
                assert primary_result["url"] == "https://anilist.co/manga/123"
                assert result["alternateTitle"] == "Hon"
                assert result["alternateTitles"] == ["Hon", "本", "Fixture Alias", "Legacy Alternate"]
                assert result["summary"] == "Metadata & tags\n\nSecond paragraph"
                assert result["summaryMarkup"] == media_result["description"]
                assert result["providerDetails"] == {
                    "coverUrl": cover, "coverLargeUrl": larger_cover, "coverIntermediateUrl": middle_cover, "format": "ONE_SHOT", "countryOfOrigin": "JP", "startYear": 2011, "endYear": 2012,
                    "genres": ["Drama"], "tags": [{"name": "Doujinshi", "spoiler": False}, {"name": "Hidden outcome", "spoiler": True}],
                    "credits": [{"name": "Fixture Author", "role": "Story & Art"}],
                }
                assert fallback["providerDetails"]["coverUrl"] is None and fallback["providerDetails"]["tags"] == []
                credits_url = "/api/providers/metadata/search?title=Credits+Fixture&provider=anilist"
                credits_result, = json.loads(browser.request(credits_url, 200))["matches"]
                expected_names = [f"Fixture credit {i}" for i in range(1, 53)]
                assert [staff["name"] for staff in credits_result["metadata"]["staff"]] == expected_names
                values_url = url + "/metadata/provider-values/anilist/145"
                refreshed = json.loads(browser.request(values_url + "/refresh", 200, method="POST", token=browser.csrf()))
                assert refreshed["origins"]["kind"]["source"] == "anilist"
                assert refreshed["metadata"]["providerDetails"]["format"] == "NOVEL"
                assert [staff["name"] for staff in refreshed["metadata"]["staff"]] == expected_names
                assert json.loads(browser.request(values_url, 200))["metadata"] == refreshed["metadata"]
                assert staff_pages == [2, 2]
                endpoint = f"{url}/metadata"
                reviewed = reviewed_provider_values(browser, url, "anilist", 123)
                cover_choice = {"kind": "provider", "source": "anilist", "id": "123"}
                browser.request(endpoint, 400, method="PUT", token=browser.csrf(),
                                body={**reviewed, "cover": {"kind": "anilist", "providerId": 123}})
                browser.request(endpoint, 409, method="PUT", token=browser.csrf(),
                                body={**reviewed, "cover": {"kind": "local", "candidateId": "0" * 64}})
                options = json.loads(browser.request(url + "/cover-options", 200))
                assert not options["hasMetadata"] and options["guessedCover"] is not None
                browser.request(endpoint, 409, method="PUT", token=browser.csrf(),
                                body={**reviewed, "cover": {**cover_choice, "id": "456"}})
                reject_cover.set()
                browser.request(endpoint, 502, method="PUT", token=browser.csrf(),
                                body={**reviewed, "cover": cover_choice})
                assert json.loads(browser.request(f"{url}/details", 200))["metadata"] is None
                assert cover_requests == ["/file/anilistcdn/media/manga/cover/large/fixture.jpg",
                                          "/file/anilistcdn/media/manga/cover/medium/fixture.jpg",
                                          "/file/anilistcdn/media/manga/cover/small/fixture.jpg"]
                reject_cover.clear()
                cover_requests.clear()
                saved = json.loads(browser.request(endpoint, 200, method="PUT", token=browser.csrf(),
                    body={**reviewed, "cover": cover_choice}))
                assert saved["title"] == result["title"] and provider_links(browser, url)["anilist"] == "123"
                assert json.loads(browser.request(f"{url}/details", 200))["metadata"] == saved
                assert saved["author"] == saved["artist"] == "Fixture Author"
                (provider_credit,) = saved["staff"]
                assert (provider_credit["name"], provider_credit["role"]) == ("Fixture Author", "Story & Art")
                assert provider_credit["origin"]["source"] == "anilist" and provider_credit["origin"]["observedAt"]
                assert json.loads(browser.request(url + "/cover-options", 200))["preferredLabel"] == "AniList cover"
                cached_cover = browser.request(url + "/cover", 200)
                assert cached_cover.startswith(b"RIFF") and cached_cover[8:12] == b"WEBP"
                assert browser.request(url + "/cover?highResolution=true", 200) == cached_cover
                assert browser.request(url + "/cover?localOnly=true", 200) == local_cover != cached_cover
                (imported,) = browser.series(root_id, "?view=all&search=Synthetic+provider+title")["items"]
                assert imported["hasLocalCover"] and any(link["provider"] == "anilist" and link["id"] == "123" for link in imported["savedProviderLinks"])
                provider_preview = "/api/providers/metadata/cover-preview?" + urlencode({"url": larger_cover})
                preview = browser.request(provider_preview, 200)
                provider_etag = browser.headers["ETag"]
                assert provider_etag == f'"{sha256(preview).hexdigest()}"'
                assert browser.request(provider_preview, 304, headers={"If-None-Match": provider_etag}) == b""
                assert cover_requests == ["/file/anilistcdn/media/manga/cover/large/fixture.jpg"]
                assert browser.series(root_id, "?view=library&search=fixture+alias")["total"] == 1
                assert browser.files(root_id, "?view=library&search=legacy+alternate")["total"] == 1
                aliases = ["Custom shorthand", "Different, local name"]
                edit = {"title": "My corrected title", "kind": "doujin", "totalChapters": 12,
                        "alternateTitles": [*aliases, "CUSTOM SHORTHAND"]}
                browser.request(f"{url}/metadata", 400, method="PUT", token=browser.csrf(),
                                body={**edit, "alternateTitles": [" "]})
                browser.request(f"{url}/metadata/anilist/123", 404)
                browser.request(f"{url}/metadata/search?title=Issue+01", 404)
                assert json.loads(browser.request("/api/providers/metadata/anilist/123", 200))["id"] == "123"
                corrected = json.loads(browser.request(f"{url}/metadata", 200, method="PUT", token=browser.csrf(),
                    body={**edit, "summary": result["summary"]}))
                assert corrected["title"] == edit["title"] and provider_links(browser, url)["anilist"] == "123"
                assert corrected["providerDetails"] == saved["providerDetails"] and corrected["summary"] == result["summary"]
                assert corrected["summaryMarkup"] == result["summaryMarkup"]
                assert corrected["alternateTitles"] == aliases and corrected["alternateTitle"] == aliases[0]
                assert browser.series(root_id, "?search=fixture+alias")["total"] == 0
                (association_target,) = json.loads(browser.request("/api/file-associations/series?search=different%2C+local", 200))["items"]
                assert association_target["alternateTitles"] == aliases
                assert any(link == {"provider": "anilist", "id": "123"} for link in association_target["providerLinks"])
                assert json.loads(browser.request(f"{url}/details", 200))["metadata"] == corrected
                browser.request(endpoint, 400, method="PUT", token=browser.csrf(), body={**edit, "staff": [{"name": " "}]})
                staff = [{"name": "Fixture Author", "role": "Story & Art"}, {"name": "Local letterer", "role": "Lettering"}]
                updated_staff = json.loads(browser.request(endpoint, 200, method="PUT", token=browser.csrf(),
                    body={**edit, "staff": staff}))["staff"]
                assert updated_staff[0] == provider_credit
                assert (updated_staff[1]["name"], updated_staff[1]["role"], updated_staff[1]["origin"]["source"]) == (
                    "Local letterer", "Lettering", "manual")
                assert json.loads(browser.request(f"{url}/details", 200))["metadata"]["staff"] == updated_staff
                collections = "/api/library/collections"
                assert json.loads(browser.request(f"{LIBRARY_ROOTS}/{root_id}/tags", 200)) == ["Doujinshi"]
                tagged = browser.series(root_id, "?includeTag=doujinshi")
                assert tagged["total"] == 1, tagged
                assert browser.series(root_id, "?includeTag=Doujinshi&includeTag=Adventure")["total"] == 0
                assert browser.series(root_id, "?search=My+corrected+title&excludeTag=Doujinshi")["total"] == 0
                personal_tags = [{"name": "Doujinshi", "spoiler": False},
                                 {"name": " Slow burn ", "spoiler": False},
                                 {"name": "Quiet ending", "spoiler": False},
                                 {"name": "quiet ending", "spoiler": True}]
                expected_tags = [{"name": "Doujinshi", "spoiler": False},
                                 {"name": "Slow burn", "spoiler": False},
                                 {"name": "Quiet ending", "spoiler": True}]
                original_tags = result["providerDetails"]["tags"]
                change = {**edit, "summary": result["summary"], "tags": personal_tags}
                browser.request(url + "/metadata", 400, method="PUT", body=change)
                browser.request(url + "/metadata", 400, method="PUT", token=browser.csrf(),
                                body={**edit, "tags": [{"name": " ", "spoiler": False}]})
                saved_tags = json.loads(browser.request(url + "/metadata", 200, method="PUT",
                                                       token=browser.csrf(), body=change))
                assert saved_tags["tags"] == expected_tags and saved_tags["hasManualTags"]
                assert saved_tags["providerDetails"]["tags"] == original_tags
                assert json.loads(browser.request(f"{LIBRARY_ROOTS}/{root_id}/tags", 200)) == ["Doujinshi", "Slow burn"]
                assert browser.series(root_id, "?includeTag=slow+burn&view=library")["total"] == 1
                assert browser.series(root_id, "?search=My+corrected+title&excludeTag=Slow+burn&view=library")["total"] == 0
                refreshed = json.loads(browser.request(url + "/metadata", 200, method="PUT", token=browser.csrf(),
                    body={**edit, "summary": result["summary"], "status": "RELEASING", "totalChapters": 13, "totalVolumes": 6}))
                assert refreshed["tags"] == expected_tags
                sync = url + "/metadata/refresh-progress?published=true"
                Browser(address).request(sync, 401, method="POST")
                browser.request(sync, 400, method="POST")
                review_id = json.loads(browser.request(sync, 202, method="POST", token=browser.csrf()))["reviewId"]
                published_review = f"{LIBRARY_ROOTS}/{root_id}/metadata-refresh"
                review = json.loads(browser.request(published_review, 200))
                assert review["id"] == review_id and review["state"] == "ready"
                fields = {field["key"]: field for field in review["rows"][0]["fields"]}
                for key in ("status", "chapters", "volumes"):
                    assert fields[key]["current"]["origin"]["source"] == "manual"
                    assert fields[key]["needsReview"] and fields[key]["recommended"] == "current"
                manual_details = json.loads(browser.request(url + "/details?published=true", 200))
                assert manual_details["metadata"] == refreshed
                assert manual_details["chapterSummary"]["reportedChapterSource"] == "manual"
                selection = {"seriesKey": series["key"], "fields": dict.fromkeys(fields, "anilist")}
                browser.request(f"{published_review}/{review_id}/apply", 202, method="POST", token=browser.csrf(),
                                body={"selections": [selection]})
                for _ in range(80):
                    review = json.loads(browser.request(published_review, 200))
                    if review["state"] == "complete":
                        break
                    time.sleep(0.05)
                assert review["state"] == "complete", review
                expected = {**refreshed, "status": "FINISHED", "totalChapters": 15, "totalVolumes": 4}
                provider_details = json.loads(browser.request(url + "/details?published=true", 200))
                assert provider_details["metadata"] == expected
                assert provider_details["chapterSummary"]["reportedChapterSource"] == "anilist"
                release_progress.update(chapters=None, volumes=None)
                browser.request(sync, 204, method="POST", token=browser.csrf())
                assert json.loads(browser.request(url + "/details?published=true", 200))["metadata"] == expected
                assert browser.request(url + "/cover?highResolution=true", 200) == cached_cover
                browser.request(f"{LIBRARY_ROOTS}/{root_id}/series?includeTag=Doujinshi&excludeTag=doujinshi", 400)
                Browser(address).request(collections, 401)
                browser.request(collections, 400, method="POST", body={"name": "Favorites"})
                manual = json.loads(browser.request(collections, 200, method="POST", token=browser.csrf(), body={"name": "Favorites"}))
                dynamic = json.loads(browser.request(collections, 200, method="POST", token=browser.csrf(), body={
                    "name": "Doujin saved search", "filters": {"includeTags": ["doujinshi"], "excludeTags": ["Adventure"]},
                }))
                member_path = f"{collections}/{manual['id']}/membership"
                membership = {"rootId": root_id, "seriesKey": series["key"], "included": True}
                browser.request(member_path, 204, method="PUT", token=browser.csrf(), body=membership)
                browser.request(member_path, 204, method="PUT", token=browser.csrf(), body=membership)
                browser.request(f"{collections}/{dynamic['id']}/membership", 404, method="PUT", token=browser.csrf(), body=membership)
                with ZipFile(media / "primary" / "One Lucky Day.cbz", "w") as archive:
                    archive.writestr("01.png", synthetic_png(45, 125, 60))
                browser.scan(root_id)
                (one_shot,) = browser.series(root_id, "?search=One+Lucky+Day")["items"]
                single = f"{LIBRARY_ROOTS}/{root_id}/series/{one_shot['key']}"
                assert json.loads(browser.request(single + "/chapters", 200))["total"] == 0
                for _ in range(80):
                    (proposal,) = json.loads(browser.request("/api/metadata-suggestions?search=One+Lucky+Day", 200))["items"]
                    if proposal.get("metadataSuggestions"):
                        break
                    time.sleep(0.1)
                assert proposal["metadataSuggestions"][0]["members"][0]["id"] == "456"
                confirmed = json.loads(browser.request(f"/api/metadata-suggestions/{root_id}/{one_shot['key']}", 200,
                    method="POST", token=browser.csrf(), body={"lead": {"provider": "anilist", "id": "456"}, "candidates": [], "mode": "single",
                                                               "revision": proposal["revision"], "cover": {"kind": "provider", "source": "anilist", "id": "456"}}))
                imported_titles = ["表紙", "One-shot alias", "Another one-shot title"]
                assert confirmed["alternateTitles"] == imported_titles
                (intake_credit,) = confirmed["staff"]
                assert confirmed["author"] == confirmed["artist"] == "One-shot creator"
                assert intake_credit["origin"]["source"] == "anilist" and intake_credit["origin"]["observedAt"]
                assert intake_cover_requests == [cover_prefix + "large/intake.jpg", cover_prefix + "medium/intake.jpg"]
                assert webp_dimensions(browser.request(single + "/cover", 200)) == (98, 160)
                with closing(sqlite3.connect(fixture / "metadata-data" / "organizer.sqlite")) as database:
                    stored_source = database.execute("""
                        SELECT preference.source_sha256 FROM series_cover_preference preference
                        JOIN series_metadata_provider link ON link.series_id = preference.series_id
                        WHERE link.provider = 'anilist' AND link.external_id = '456'
                        """).fetchone()
                    assert stored_source == (sha256(intake_artwork[cover_prefix + "medium/intake.jpg"]).digest(),)
                (item,) = json.loads(browser.request(single + "/chapters?published=true", 200))["items"]
                assert item["chapter"] == "1" and item["contentId"] and item["readableFiles"] == 1
                assert json.loads(browser.request(single + "/chapter-releases?chapter=1&published=true", 200))[0]["contentId"] == item["contentId"]
                verify_same_provider_group(browser, root_id, media / "primary")
                verify_linked_automatic_cover(browser, root_id, media / "primary", fixture / "metadata-data")
                root = next(root for root in browser.roots() if root["id"] == root_id)
                browser.request(f"{LIBRARY_ROOTS}/{root_id}", 200, method="PUT", token=browser.csrf(),
                                body={"path": root["path"], "kind": "both"})
                verify_grouped_provider_drafts(browser, root_id, media / "primary",
                                              fixture / "metadata-data" / "organizer.sqlite", grouping_work_ids)
                with ZipFile(media / "primary" / "Later grouping fixture Ch.4.cbz", "w") as archive:
                    archive.writestr("01.png", synthetic_png(110, 61, 169))
                browser.scan(root_id)
                (pending,) = browser.series(root_id, "?view=all&search=Later+grouping+fixture")["items"]
                pending_url = f"{LIBRARY_ROOTS}/{root_id}/series/{pending['key']}"
                proof = json.loads(browser.request(pending_url + "/metadata/compose", 200, method="POST",
                    token=browser.csrf(), body={"lead": {"provider": "anilist", "id": "789"}, "candidates": [], "mode": "single"}))
                reviewed = {"title": "Later grouping fixture reviewed", "summary": "Reviewed in Import",
                            "kind": "manga", "providerReview": proof["reference"],
                            "totalChapters": 4, "importRevision": root["importRevision"], "reviewFiles": pending["reviewFiles"]}
                draft_url = f"{LIBRARY_ROOTS}/{root_id}/import-drafts/{pending['key']}"
                source_key = "anilist/789/single/false"
                draft = {"selected": source_key, "drafts": {source_key: {"values": reviewed}}}
                draft_reply = json.loads(browser.request(draft_url, 200, method="PUT", token=browser.csrf(),
                    body={"importRevision": root["importRevision"], "draft": draft}))
                reviewed["draftRevision"] = draft_reply["revision"]
                conflict = json.loads(browser.request(pending_url + "/metadata", 409, method="PUT", token=browser.csrf(), body=reviewed))
                assert "PROVIDER_ID_CONFLICT" in conflict["message"] and "anilist ID 789" in conflict["message"], conflict
                assert "Shared work fixture revised" in conflict["message"] and "attach" in conflict["message"], conflict
                (shared,) = browser.series(root_id, "?view=library&search=Shared+work+fixture")["items"]
                assert shared["title"] == "Shared work fixture revised" and shared["fileCount"] == 3, shared
                reviewed.pop("providerReview")
                saved_review = json.loads(browser.request(pending_url + "/metadata", 200, method="PUT",
                                                          token=browser.csrf(), body=reviewed))
                assert saved_review["title"] == reviewed["title"] and saved_review["summary"] == reviewed["summary"]
                assert "providerId" not in saved_review
                with closing(sqlite3.connect(fixture / "metadata-data" / "organizer.sqlite")) as database:
                    (origins,) = database.execute("SELECT field_origins FROM series_metadata WHERE title = ?", (reviewed["title"],)).fetchone()
                    assert json.loads(origins)["title"]["Source"] == "manual"
            with start_app(executable, fixture / "metadata-data", media, None) as address:
                wait_for_server(address)
                browser = Browser(address)
                browser.sign_in(password)
                assert json.loads(browser.request(single + "/details?published=true", 200))["metadata"]["alternateTitles"] == imported_titles
                assert browser.series(root_id, "?view=library&search=Another+one-shot+title")["items"][0]["key"] == one_shot["key"]
                for collection in (manual, dynamic):
                    items = json.loads(browser.request(f"{collections}/{collection['id']}/series", 200))["items"]
                    assert [(item["rootId"], item["key"]) for item in items] == [(root_id, series["key"])]
                browser.request(member_path, 204, method="PUT", token=browser.csrf(), body=dict(membership, included=False))
                assert json.loads(browser.request(f"{collections}/{manual['id']}/series", 200))["total"] == 0
                browser.request(f"{collections}/{manual['id']}", 204, method="DELETE", token=browser.csrf())
                assert browser.series(root_id, "?includeTag=doujinshi")["total"] == 1
                stored = json.loads(browser.request(url + "/details?published=true", 200))["metadata"]
                assert stored["tags"] == expected_tags
                assert stored["alternateTitles"] == aliases
                assert browser.request(url + "/cover?highResolution=true", 200) == cached_cover
                assert len(cover_requests) == 1
                assert json.loads(browser.request(f"{collections}/tags", 200)) == ["Doujinshi", "Slow burn"]
                cleared = json.loads(browser.request(url + "/metadata?published=true", 200, method="PUT", token=browser.csrf(),
                    body={**edit, "tags": []}))
                assert cleared["tags"] == [] and cleared["hasManualTags"]
                restored = json.loads(browser.request(url + "/metadata?published=true", 200, method="PUT", token=browser.csrf(),
                    body={**edit, "useProviderTags": True}))
                assert restored["tags"] == original_tags and not restored.get("hasManualTags")
                status = {"chapter": "1", "completed": True}
                assert json.loads(browser.request(url + "/chapters?published=true&search=1", 200))["total"] == 0
                browser.request(url + "/chapter-progress?published=true", 404, method="PUT", token=browser.csrf(), body=status)
                declare_chapter(browser, url, "1")
                browser.request(url + "/chapter-progress?published=true", 204, method="PUT", token=browser.csrf(), body=status)
                links_url = url + "/provider-links"
                unlink = {"edits": [{"provider": "anilist", "id": None, "expected": "123"}]}
                browser.request(links_url, 400, method="PATCH", body=unlink)
                browser.request(links_url, 409, method="PATCH", token=browser.csrf(),
                                body={"edits": [{**unlink["edits"][0], "expected": "456"}]})
                browser.request(links_url, 200, method="PATCH", token=browser.csrf(), body=unlink)
                assert "anilist" not in provider_links(browser, url)
                removed = json.loads(browser.request(url + "/details", 200))["metadata"]
                assert removed == restored and removed["tags"] == original_tags
                browser.scan(root_id)
                (published,) = browser.series(root_id, "?view=library&search=My+corrected+title")["items"]
                assert published["fileCount"] == 1 and "aniList" not in published
                chapters = json.loads(browser.request(url + "/chapters?published=true", 200))["items"]
                assert chapters[0]["chapter"] == "1" and chapters[0]["completed"]
            with start_app(executable, fixture / "metadata-data", media, None, metadata_service=lookup) as address:
                wait_for_server(address)
                browser = Browser(address)
                browser.sign_in(password)
                verify_library_series_batch(browser, root_id, media / "primary", bulk_works, dynamic,
                                            fixture / "metadata-data" / "organizer.sqlite", bulk_reads, artwork, cover_requests)
            database_path = fixture / "metadata-data" / "organizer.sqlite"
            old_listing = int(time.time() * 1000) - 7 * 24 * 60 * 60 * 1000
            with closing(sqlite3.connect(database_path)) as database, database:
                database.execute("UPDATE provider_listing_cache SET fetched_at = ? WHERE provider = 'anilist' AND external_id = '142'", (old_listing,))
            with start_app(executable, fixture / "metadata-data", media, None) as address:
                wait_for_server(address)
                browser = Browser(address)
                browser.sign_in(password)
                browser.request("/api/maintenance/cache/maintain", 200, method="POST", token=browser.csrf(), body={})
                with closing(sqlite3.connect(database_path)) as database:
                    assert database.execute("SELECT fetched_at FROM provider_listing_cache WHERE provider = 'anilist' AND external_id = '142'").fetchone() == (old_listing,)
                    assert database.execute("SELECT COUNT(*) FROM provider_listing_cache WHERE external_id = '144'").fetchone() == (1,)
        finally:
            service.shutdown()
            server.join(timeout=5)


def verify_library_series_batch(browser, root, path, works, dynamic_collection, database_path, bulk_reads, artwork_assets, cover_requests):
    titles = ("Batch refresh fixture North", "Batch refresh fixture South", "Batch refresh fixture Local")
    for i, title in enumerate(titles):
        with ZipFile(path / f"{title} Ch.1.cbz", "w") as archive:
            archive.writestr("01.png", synthetic_png(20 + i, 16, 90))
            if i != 2:
                archive.writestr("ComicInfo.xml", f"<ComicInfo><Series>{title}</Series><Writer>Embedded writer</Writer>"
                                 "<Genre>Drama</Genre></ComicInfo>")
    browser.scan(root)
    entries = {item["title"]: item["key"] for item in browser.series(root, "?search=Batch+refresh+fixture")["items"]}
    assert set(entries) == set(titles), entries
    keys = [entries[title] for title in titles]
    base = f"{LIBRARY_ROOTS}/{root}"
    urls = [f"{base}/series/{key}" for key in keys]
    token = browser.csrf()
    for url, identifier in zip(urls, (142, 143)):
        browser.request(url + "/metadata", 200, method="PUT", token=token, body=reviewed_provider_values(browser, url, "anilist", identifier))
    browser.request(urls[2] + "/metadata", 200, method="PUT", token=token, body={"title": titles[2], "kind": "manga"})
    north_edit = {"title": "Reviewed northern title", "kind": "manga", "author": "Manual author",
                  "summary": "Reviewed synopsis", "tags": [{"name": "Local tag", "spoiler": False}]}
    browser.request(urls[0] + "/metadata?published=true", 200, method="PUT", token=token, body=north_edit)
    changed = {"staff": {"edges": [{"role": "Story", "node": {"name": {"full": "Provider author"}}},
                                  {"role": "Translator (English)", "node": {"name": {"full": "Provider translator"}}}]},
               "chapters": 8, "tags": [{"name": "New genre tag"}]}
    for identifier, work in works.items():
        works[identifier] = {**work, **changed}

    def details(index):
        return json.loads(browser.request(urls[index] + "/details?published=true", 200))["metadata"]

    refresh = base + "/metadata-refresh"
    Browser(browser.url).request(refresh, 401)
    browser.request(refresh, 204)
    assert {source["id"] for source in json.loads(browser.request(refresh + "/sources", 200))} == {
        "anilist", "comicinfo", "combined", "mangaupdates", "mangabaka", "mangadex"}
    preview_request = {"seriesKeys": keys, "mode": "missing", "sources": ["anilist", "comicinfo"]}
    browser.request(refresh, 400, method="POST", token=token, body={**preview_request, "sources": ["unknown"]})
    browser.request(refresh, 400, method="POST", body=preview_request)

    def wait_batch(state):
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline:
            batch = json.loads(browser.request(refresh, 200))
            if batch["state"] == state:
                return batch
            assert batch["state"] != "failed", batch
            time.sleep(0.08)
        raise AssertionError(batch)

    def preview(mode, refresh_providers=False):
        accepted = json.loads(browser.request(refresh, 202, method="POST", token=token,
            body={**preview_request, "mode": mode, "refreshProviders": refresh_providers, "waitForReview": True}))
        assert accepted["state"] == "checking" and accepted["progress"]["total"] == len(keys), accepted
        batch = wait_batch("ready")
        assert batch["id"] == accepted["id"]
        return batch

    def fields(row):
        return {field["key"]: field for field in row["fields"]}

    def choices(batch):
        return [{"seriesKey": row["seriesKey"], "link": any(link["pending"] for link in row.get("links") or []),
                 "fields": {field["key"]: field["recommended"] for field in row["fields"] if field["recommended"] != "current"}}
                for row in batch["rows"]]

    def apply(batch, selected):
        url = f"{refresh}/{batch['id']}/apply"
        browser.request(url, 202, method="POST", token=token, body={"selections": selected})
        result = wait_batch("complete")
        browser.request(url, 409, method="POST", token=token, body={"selections": selected})
        return result

    batch = preview("missing")
    assert [row["status"] for row in batch["rows"]] == ["ready", "ready", "skipped"], batch
    assert fields(batch["rows"][1])["author"]["needsReview"]
    assert fields(batch["rows"][1])["author"]["recommended"] == "current"
    assert set(fields(batch["rows"][1])["author"]["candidates"]) == {"anilist", "comicinfo"}
    cached_at = fields(batch["rows"][0])["chapters"]["candidates"]["anilist"]["origin"]["observedAt"]
    previous_calls = len(bulk_reads)
    batch = preview("missing")
    assert len(bulk_reads) == previous_calls
    assert fields(batch["rows"][0])["chapters"]["candidates"]["anilist"]["origin"]["observedAt"] == cached_at
    browser.request(f"{refresh}/{batch['id']}/sources/anilist/refresh", 202, method="POST", token=token)
    batch = wait_batch("ready")
    assert bulk_reads[previous_calls:] == [142, 143]
    assert fields(batch["rows"][0])["chapters"]["candidates"]["anilist"]["origin"]["observedAt"] != cached_at
    assert details(0)["totalChapters"] is None and details(1)["author"] is None
    selected = choices(batch)
    selected[1]["fields"]["author"] = "comicinfo"
    selected[0]["fields"].pop("genres")  # Keep this field while accepting the other recommendations.
    browser.request(f"{refresh}/{batch['id']}/apply", 409, method="POST", token=token,
                    body={"selections": [{"seriesKey": keys[0], "fields": {"unreviewed": "anilist"}}]})
    assert [row["status"] for row in apply(batch, selected)["rows"]] == ["updated", "updated", "skipped"]
    north = details(0)
    assert north["totalChapters"] == 8 and north["author"] == north_edit["author"] and north["tags"] == north_edit["tags"]
    assert not (north["providerDetails"] or {}).get("genres") and details(1)["author"] == "Embedded writer"
    assert {credit["role"]: credit["origin"]["source"] for credit in details(1)["staff"]} == {
        "Story": "comicinfo", "Translator (English)": "anilist"}

    works[143] = {**works[143], "chapters": 9}
    before = len(bulk_reads)
    preview("all")
    assert len(bulk_reads) == before
    batch = preview("all", refresh_providers=True)
    assert bulk_reads[before:] == [142, 143]
    north = fields(batch["rows"][0])
    south = fields(batch["rows"][1])
    assert north["author"]["current"]["origin"]["source"] == "manual" and north["title"]["recommended"] == "current"
    assert south["author"]["current"]["origin"]["source"] == "comicinfo" and south["author"]["current"]["origin"]["observedAt"]
    assert south["chapters"]["current"]["origin"]["source"] == "anilist" and south["chapters"]["recommended"] == "anilist"
    south_edit = {"title": "Newer manual title", "kind": "manga", "summary": "Keep local when provider omits it"}
    browser.request(urls[1] + "/metadata?published=true", 200, method="PUT", token=token, body=south_edit)
    selected = choices(batch)
    selected[0]["fields"].update({"title": "anilist", "author": "anilist", "tags": "anilist"})
    assert [row["status"] for row in apply(batch, selected)["rows"]] == ["updated", "failed", "skipped"]
    north = details(0)
    assert north["title"] == titles[0] and north["author"] == "Provider author" and not north.get("hasManualTags")
    assert {credit["role"]: credit["origin"]["source"] for credit in north["staff"]} == {
        "Story": "anilist", "Translator (English)": "anilist"}
    assert details(1)["title"] == south_edit["title"]

    batch = preview("all")
    match = f"{refresh}/{batch['id']}/series/{keys[2]}/match"
    browser.request(match, 202, method="POST", token=token, body={"provider": "anilist", "id": "142"})
    assert "already linked" in wait_batch("ready")["error"]
    browser.request(match, 202, method="POST", token=token, body={"provider": "anilist", "id": "144"})
    batch = wait_batch("ready")
    assert any(link["pending"] for link in batch["rows"][2]["links"]) and not provider_links(browser, urls[2])
    assert fields(batch["rows"][2])["title"]["candidates"]["anilist"]["text"] == works[144]["title"]["english"]
    selected = choices(batch)
    selected[2]["fields"] = {}  # Link the listing and keep all current values.
    assert apply(batch, selected)["rows"][2]["status"] == "updated"
    assert provider_links(browser, urls[2])["anilist"] == "144" and details(2)["title"] == titles[2]
    assert details(1)["summary"] == south_edit["summary"]
    before_unlink = details(1)
    browser.request(urls[1] + "/provider-links", 200, method="PATCH", token=token,
                    body={"edits": [{"provider": "anilist", "id": None, "expected": "143"}]})
    assert not provider_links(browser, urls[1]) and details(1) == before_unlink
    assert any(credit["origin"]["source"] == "comicinfo" for credit in details(1)["staff"])
    assert details(1)["providerDetails"]["genres"] == ["Drama"]
    browser.request(urls[1] + "/metadata?published=true", 200, method="PUT", token=token, body=south_edit)
    assert details(1)["author"] == "Embedded writer"

    artwork = "https://s4.anilist.co/file/anilistcdn/media/manga/cover/large/fixture.jpg"
    works[142] = {**works[142], "chapters": 15, "coverImage": {"medium": artwork}}
    cover_before = browser.request(urls[0] + "/cover", 200)
    unattended = {"seriesKeys": keys[:2], "mode": "all", "sources": ["anilist"], "unattended": True, "refreshProviders": True}
    browser.request(refresh, 202, method="POST", token=token, body=unattended)
    north_row, south_row = wait_batch("complete")["rows"]
    assert north_row["status"] == "updated" and north_row["fieldsUpdated"] == 1 and north_row["fieldsHeld"] == 1, north_row
    assert south_row["status"] == "skipped" and not provider_links(browser, urls[1])
    assert details(0)["totalChapters"] == 15 and details(0)["summary"] == north_edit["summary"]
    assert details(0)["providerDetails"]["coverUrl"] is None and browser.request(urls[0] + "/cover", 200) == cover_before

    resolved = {"seriesKeys": keys[:1], "mode": "missing", "sources": ["anilist"]}
    works[142] = {**works[142], "volumes": 2}
    provider_values = urls[0] + "/metadata/provider-values/anilist/142"
    with closing(sqlite3.connect(database_path)) as database, database:
        database.execute("UPDATE provider_listing_cache SET fetched_at = 1 WHERE provider = 'anilist' AND external_id = '142'")
    before = len(bulk_reads)
    cached = json.loads(browser.request(provider_values + "?published=true", 200))
    assert cached["metadata"]["totalChapters"] == 15 and cached["metadata"]["totalVolumes"] is None
    browser.request(provider_values + "/refresh?published=true", 400, method="POST")
    assert len(bulk_reads) == before
    refreshed = json.loads(browser.request(provider_values + "/refresh?published=true", 200, method="POST", token=token))
    assert bulk_reads[before:] == [142] and refreshed["metadata"]["totalVolumes"] == 2
    assert details(0)["totalVolumes"] is None
    assert json.loads(browser.request(provider_values + "?published=true", 200))["metadata"] == refreshed["metadata"]
    before = len(bulk_reads)
    browser.request(refresh, 202, method="POST", token=token, body={**resolved, "refreshProviders": True})
    batch = wait_batch("ready")
    assert bulk_reads[before:] == [142]
    (north_row,) = batch["rows"]
    volumes = fields(north_row)["volumes"]
    assert volumes["recommended"] == "anilist" and not volumes["needsReview"]
    assert details(0)["totalVolumes"] is None
    (north_row,) = apply(batch, choices(batch))["rows"]
    assert north_row["status"] == "updated" and north_row["fieldsUpdated"] == 1 and details(0)["totalVolumes"] == 2
    browser.request(refresh, 202, method="POST", token=token, body=resolved)
    batch = wait_batch("ready")
    assert not choices(batch)[0]["fields"] and details(0)["totalVolumes"] == 2, batch

    browser.request(refresh, 202, method="POST", token=token, body={**resolved, "mode": "all", "includeArtwork": True})
    batch = wait_batch("ready")
    cover_field = fields(batch["rows"][0])["cover"]
    assert cover_field["needsReview"] and cover_field["recommended"] == "current"
    assert cover_field["candidates"]["anilist"]["artwork"]["thumbnail"] == artwork
    requests_before = len(cover_requests)
    browser.request(refresh, 202, method="POST", token=token, body={**resolved, "mode": "all", "includeArtwork": True})
    batch = wait_batch("ready")
    assert len(cover_requests) == requests_before and fields(batch["rows"][0])["cover"]["needsReview"]
    assert apply(batch, [{"seriesKey": keys[0], "fields": {"cover": "anilist"}, "link": False}])["rows"][0]["fieldsUpdated"] == 1
    assert details(0)["providerDetails"]["coverUrl"] == artwork and browser.request(urls[0] + "/cover", 200) != cover_before

    moved_path = "/file/anilistcdn/media/manga/cover/large/fixture-moved.jpg"
    original_bytes = artwork_assets["/file/anilistcdn/media/manga/cover/large/fixture.jpg"]
    artwork_assets[moved_path] = original_bytes
    works[142] = {**works[142], "coverImage": {"medium": "https://s4.anilist.co" + moved_path}}
    request = {**resolved, "mode": "all", "includeArtwork": True}
    browser.request(refresh, 202, method="POST", token=token, body={**request, "refreshProviders": True})
    assert "cover" not in fields(wait_batch("ready")["rows"][0])
    artwork_assets[moved_path] = synthetic_png(35, 65, 120, 130, 200)
    requests_before = len(cover_requests)
    browser.request(refresh, 202, method="POST", token=token, body=request)
    batch = wait_batch("ready")
    assert "cover" not in fields(batch["rows"][0]) and len(cover_requests) == requests_before
    browser.request(f"{refresh}/{batch['id']}/sources/anilist/refresh", 202, method="POST", token=token)
    batch = wait_batch("ready")
    cover_field = fields(batch["rows"][0])["cover"]
    assert cover_field["needsReview"] and cover_field["candidates"]["anilist"]["artwork"]["width"] == 130
    artwork_assets[moved_path] = synthetic_png(75, 65, 120, 140, 210)
    assert apply(batch, [{"seriesKey": keys[0], "fields": {"cover": "anilist"}, "link": False}])["rows"][0]["status"] == "failed"

    cover_check = urls[0] + "/provider-covers/anilist/142/refresh"
    reviewed = browser.request(cover_check, 200, method="POST", token=token)
    assert webp_dimensions(reviewed) == (140, 210) and browser.headers["X-Cover-Matches"] == "false"
    choice = {"revision": browser.headers["X-Cover-Revision"], "digest": browser.headers["X-Cover-Digest"]}
    assert browser.request(urls[0] + "/cover", 200) != reviewed
    browser.request(cover_check, 204, method="PUT", token=token, body=choice)
    assert browser.request(urls[0] + "/cover", 200) == reviewed
    browser.request(cover_check, 409, method="PUT", token=token, body=choice)

    collections = "/api/library/collections"
    manual = json.loads(browser.request(collections, 200, method="POST", token=token, body={"name": "Batch collection fixture"}))
    request = {"rootId": root, "seriesKeys": keys[:2]}
    membership = f"{collections}/{manual['id']}/membership/batch"
    browser.request(f"{collections}/{dynamic_collection['id']}/membership/batch", 409, method="PUT", token=token, body=request)
    browser.request(membership, 400, method="PUT", body=request)
    browser.request(membership, 409, method="PUT", token=token, body={**request, "seriesKeys": [keys[0], "0" * 64]})
    collection_series = f"{collections}/{manual['id']}/series"
    assert json.loads(browser.request(collection_series, 200))["total"] == 0
    browser.request(membership, 204, method="PUT", token=token, body=request)
    members = json.loads(browser.request(collection_series, 200))["items"]
    assert {item["key"] for item in members} == set(keys[:2])

    # Isolate this regression from the earlier comparisons. A combined-only
    # preview must retain and revalidate embedded inputs even without a
    # standalone embedded comparison column or a linked remote listing.
    combined_title = "Combined embedded review fixture"
    combined_file = path / f"{combined_title} Ch.1.cbz"
    def write_combined_archive(writer):
        with ZipFile(combined_file, "w") as archive:
            archive.writestr("01.png", synthetic_png(151, 31, 47))
            archive.writestr("ComicInfo.xml", f"<ComicInfo><Series>{combined_title}</Series><Writer>{writer}</Writer>"
                             "<Genre>Drama</Genre></ComicInfo>")
    write_combined_archive("Combined writer")
    browser.scan(root)
    (combined_series,) = browser.series(root, "?search=Combined+embedded+review+fixture")["items"]
    combined_key = combined_series["key"]
    combined_url = f"{base}/series/{combined_key}"
    browser.request(combined_url + "/metadata", 200, method="PUT", token=token,
                    body={"title": combined_title, "kind": "manga"})
    combined_request = {"seriesKeys": [combined_key], "mode": "all", "sources": ["combined"]}
    browser.request(refresh, 202, method="POST", token=token, body=combined_request)
    batch = wait_batch("ready")
    assert "combined" in fields(batch["rows"][0])["genres"]["candidates"], batch
    assert apply(batch, [{"seriesKey": combined_key, "fields": {"genres": "combined"}, "link": False}])["rows"][0]["status"] == "updated"
    saved = json.loads(browser.request(combined_url + "/details?published=true", 200))["metadata"]
    assert saved["providerDetails"]["genres"] == ["Drama"] and not saved.get("author")

    browser.request(refresh, 202, method="POST", token=token, body=combined_request)
    batch = wait_batch("ready")
    assert "combined" in fields(batch["rows"][0])["author"]["candidates"], batch
    write_combined_archive("A different and longer writer name")
    result = apply(batch, [{"seriesKey": combined_key, "fields": {"author": "combined"}, "link": False}])
    assert result["rows"][0]["status"] == "failed", result
    assert not json.loads(browser.request(combined_url + "/details?published=true", 200))["metadata"].get("author")


def verify_same_provider_group(browser, root, path):
    first = "Western grouping fixture Ch.1.cbz"
    second = "Eastern grouping fixture Vol.2 Ch.2.cbz"
    for index, name in enumerate((first, second)):
        with ZipFile(path / name, "w") as archive:
            archive.writestr("01.png", synthetic_png(75 + index, 130, 100))
    browser.scan(root)
    indexed = {item["relativePath"]: item for item in browser.files(root, "?search=grouping+fixture")["items"]}
    keys = [indexed[name]["seriesKey"] for name in (first, second)]
    assert keys[0] != keys[1]
    urls = [f"{LIBRARY_ROOTS}/{root}/series/{key}" for key in keys]
    progress = {"chapter": "2", "volume": "2", "completed": True}
    browser.request(urls[1] + "/chapter-progress", 204, method="PUT", token=browser.csrf(), body=progress)
    browser.request(urls[0] + "/metadata", 200, method="PUT", token=browser.csrf(), body=reviewed_provider_values(browser, urls[0], "anilist", 789))
    customized = {"title": "Shared work fixture revised", "summary": "Preserved catalog description", "kind": "manga",
                  "totalChapters": 4, "totalVolumes": 2, "alternateTitles": ["Éclat d’archive", "海辺の物語"]}
    saved = json.loads(browser.request(urls[0] + "/metadata", 200, method="PUT", token=browser.csrf(), body=customized))
    attached = json.loads(browser.request(urls[1] + "/metadata", 200, method="PUT", token=browser.csrf(), body=reviewed_provider_values(browser, urls[1], "anilist", 789)))
    assert attached == saved and provider_links(browser, urls[1])["anilist"] == "789"
    picker = json.loads(browser.request("/api/file-associations/series?search=Shared+work+fixture&limit=1", 200))
    assert picker["total"] == 1 and picker["items"][0]["title"] == customized["title"]
    (card,) = browser.series(root, "?view=library&search=Shared+work+fixture")["items"]
    assert card["fileCount"] == 2 and card["key"] in keys and card["hasCover"]
    assert browser.series(root, "?view=library&search=Shared+work+fixture&reading=started")["items"] == [card]
    browser.request(f"{LIBRARY_ROOTS}/{root}/series/{card['coverSeriesKey']}/cover", 200)
    for alias in ("Eastern", "Western"):
        assert browser.series(root, "?view=library&search=" + alias)["items"] == [card]
    for alias in ("eclat+d%27archive", "%E6%B5%B7%E8%BE%BA"):
        query = f"?view=library&search={alias}&minAvailableChapters=2&limit=1"
        assert browser.series(root, query) == {"total": 1, "items": [card]}
        assert browser.series(root, query + "&offset=1") == {"total": 1, "items": []}
    assert browser.series(root, "?view=library&search=eclat+d%27archive&minAvailableChapters=3") == {"total": 0, "items": []}
    for key, url in zip(keys, urls):
        assert browser.series(root, "?view=library&seriesKey=" + key)["items"] == [card]
        files = browser.files(root, "?view=library&seriesKey=" + key)["items"]
        assert {file["relativePath"] for file in files} == {first, second}
        volume = browser.files(root, "?view=library&seriesKey=" + key + "&volume=2")["items"]
        assert [file["relativePath"] for file in volume] == [second]
        details = json.loads(browser.request(url + "/details?published=true", 200))
        assert details["availableChapters"] == 2 and details["readCatalogChapters"] == 1
        chapters = json.loads(browser.request(url + "/chapters?published=true", 200))["items"]
        assert {(row["chapter"], row["completed"]) for row in chapters if not row.get("missing")} == {("1", False), ("2", True)}
        releases = json.loads(browser.request(url + "/chapter-releases?volume=2&chapter=2&published=true", 200))
        assert [release["relativePath"] for release in releases] == [second]
    browser.request(urls[0] + "/chapter-progress?published=true", 204, method="PUT",
                    token=browser.csrf(), body={**progress, "completed": False})
    details = json.loads(browser.request(urls[1] + "/details?published=true", 200))
    assert details["readCatalogChapters"] == 0 and details["readChapters"] == 0
    assert browser.series(root, "?view=library&search=Shared+work+fixture&reading=not-started")["items"] == [card]

    other_file = next(file for file in indexed.values() if file["seriesKey"] != card["key"])
    canonical = f"{LIBRARY_ROOTS}/{root}/series/{card['key']}"
    identity = other_file["contentId"]
    coverage = canonical + "/coverage"
    browser.request(f"{coverage}?contentId={identity}", 404)
    assert json.loads(browser.request(f"{coverage}?contentId={identity}&published=true", 200)) == []
    change = {"contentId": identity, "volume": "7", "chapters": ["5", "5.5"]}
    browser.request(coverage + "?published=true", 400, method="PUT", body=change)
    browser.request(coverage + "?published=true", 204, method="PUT", token=browser.csrf(), body=change)
    (assigned,) = browser.files(root, f"?view=library&seriesKey={card['key']}&volume=7")["items"]
    assert assigned["contentId"] == identity and assigned["volume"] == "7"
    if other_file["volume"]:
        assert browser.files(root, f"?view=library&seriesKey={card['key']}&volume={other_file['volume']}")["total"] == 0
    volumes = json.loads(browser.request(canonical + "/volume-releases?published=true&volume=7", 200))
    assert [release["contentId"] for release in volumes] == [identity]
    for label in ("5", "5.5"):
        releases = json.loads(browser.request(canonical + f"/chapter-releases?published=true&volume=7&chapter={label}", 200))
        assert [release["contentId"] for release in releases] == [identity]

    chapter_url = "/release-metadata?volume=7&chapter=5.5"
    volume_url = "/release-metadata?volume=7"
    chapter_details = {"title": "The Turning Point", "summary": "Kept once for all releases."}
    volume_details = {"title": "Collected edition", "summary": None}
    browser.request(urls[0] + chapter_url, 400, method="PUT", body=chapter_details)
    browser.request(urls[0] + chapter_url, 204, method="PUT", token=browser.csrf(), body=chapter_details)
    browser.request(urls[1] + volume_url, 204, method="PUT", token=browser.csrf(), body=volume_details)
    assert json.loads(browser.request(urls[1] + chapter_url, 200)) == chapter_details
    assert json.loads(browser.request(urls[0] + volume_url, 200)) == volume_details
    matching = json.loads(browser.request(urls[1] + "/chapters?published=true&search=turning", 200))
    assert matching["total"] == 1 and matching["items"][0]["title"] == chapter_details["title"]
    details = json.loads(browser.request(urls[0] + "/details?published=true", 200))
    assert details["volumeTitles"] == {"7": volume_details["title"]}

    choices = json.loads(browser.request(canonical + "/cover-options?published=true&limit=1", 200))
    assert choices["total"] == 2 and len(choices["items"]) == 1
    page = json.loads(browser.request(canonical + "/cover-options?published=true&limit=1&offset=1", 200))
    chosen = page["items"][0]
    assert choices["items"][0]["id"] != chosen["id"]
    image_url = canonical + f"/cover-options/{chosen['id']}?published=true"
    selected = browser.request(image_url, 200)
    browser.request(canonical + "/cover-preference?published=true", 204, method="PUT", token=browser.csrf(),
                    body={"candidateId": chosen["id"]})
    assert all(browser.request(url + "/cover", 200) == selected for url in urls)
    browser.scan(root)
    assert browser.request(canonical + "/cover", 200) == selected
    upload = canonical + "/cover-upload?published=true"
    image = synthetic_png(68, 90, 150, width=31, height=47)
    browser.request(upload, 400, method="PUT", body=image)
    browser.request(upload, 400, method="PUT", token=browser.csrf(), body=b"Not an image" * 4)
    browser.request(upload, 204, method="PUT", token=browser.csrf(), body=image + b"\0" * (34 * 1024 * 1024))
    for url in urls:
        cached = browser.request(url + "/cover", 200)
        assert len(cached) < 64 * 1024 and webp_dimensions(cached) == (31, 47)
    browser.request("/api/maintenance/artwork-cache/clear", 200, method="POST", token=browser.csrf())
    assert webp_dimensions(browser.request(canonical + "/cover", 200)) == (31, 47)
    browser.scan(root)
    browser.request(canonical + "/cover-preference?published=true", 204, method="DELETE", token=browser.csrf())
    options = json.loads(browser.request(canonical + "/cover-options?published=true", 200))
    assert options["preferredLabel"] is None and webp_dimensions(browser.request(canonical + "/cover", 200)) != (31, 47)

    new = path / "Separate attachment fixture Ch.9.cbz"
    with ZipFile(new, "w") as archive:
        archive.writestr("01.png", synthetic_png(9, 90, 150))
    browser.scan(root)
    (new_file,) = browser.files(root, "?search=Separate+attachment+fixture")["items"]
    association = f"/api/file-associations/{root}/files/{new_file['id']}"
    args = {"contentId": new_file["contentId"], "seriesKey": new_file["seriesKey"], "metadataId": picker["items"][0]["id"]}
    preview = json.loads(browser.request(association + "/preview", 200, method="POST", token=browser.csrf(), body=args))
    browser.request(association, 204, method="PUT", token=browser.csrf(), body=dict(args, revision=preview["revision"]))
    browser.scan(root)
    (card,) = browser.series(root, "?view=library&search=Shared+work+fixture")["items"]
    assert card["fileCount"] == 3
    assert json.loads(browser.request(canonical + "/details?published=true", 200))["metadata"] == saved

    secondary = next(item["id"] for item in browser.roots() if item["id"] != root)
    name = "Remote folder fixture Ch.10.cbz"
    with ZipFile(path.parent / "archive" / name, "w") as archive:
        archive.writestr("01.png", synthetic_png(47, 90, 101))
    browser.scan(secondary)
    (peer,) = browser.series(secondary, "?search=Remote+folder+fixture")["items"]
    peer_url = f"{LIBRARY_ROOTS}/{secondary}/series/{peer['key']}"
    assert json.loads(browser.request(peer_url + "/metadata", 200, method="PUT", token=browser.csrf(),
                                      body=reviewed_provider_values(browser, peer_url, "anilist", 789))) == saved
    assert json.loads(browser.request(peer_url + chapter_url, 200)) == chapter_details
    gallery = json.loads(browser.request(canonical + "/cover-options?published=true", 200))
    (remote_cover,) = [item for item in gallery["items"] if item["label"] == name]
    browser.request(canonical + "/cover-preference?published=true", 204, method="PUT", token=browser.csrf(),
                    body={"candidateId": remote_cover["id"]})
    assert browser.request(canonical + "/cover", 200) == browser.request(peer_url + "/cover", 200)


def verify_linked_automatic_cover(browser, root, path, appdata):
    chapter, volume = "Blue Box Ch.026.cbz", "Aoi Canon v01.cbz"
    for filename, width, height in ((chapter, 19, 23), (volume, 29, 37)):
        with ZipFile(path / filename, "w") as archive:
            archive.writestr("001.png", synthetic_png(width, 90, 120, width=width, height=height))
    browser.scan(root)
    releases = {}
    for filename in (chapter, volume):
        result = browser.files(root, "?" + urlencode({"search": filename}))
        row, = result["items"]
        assert row["relativePath"] == filename
        releases[filename] = row
        series = f"{LIBRARY_ROOTS}/{root}/series/{row['seriesKey']}"
        image = browser.request(series + "/cover?localOnly=true", 200)
        browser.request(series + "/metadata", 200, method="PUT", token=browser.csrf(),
                        body=reviewed_provider_values(browser, series, "anilist", 790))
        assert browser.request(series + "/cover?localOnly=true", 200) == image

    work, = browser.series(root, "?view=library&search=Linked+cover+fixture")["items"]
    assert work["fileCount"] == 2 and work["key"] == releases[chapter]["seriesKey"], work
    assert releases[chapter]["seriesKey"] != releases[volume]["seriesKey"]
    series = f"{LIBRARY_ROOTS}/{root}/series/{work['key']}"
    cover_key = work["key"]
    with closing(sqlite3.connect(appdata / "organizer.sqlite")) as database:
        saved = database.execute("""
            SELECT member.series_key, chosen.relative_path FROM published_series_cover member JOIN published_series_cover chosen
                ON chosen.root_id = member.root_id AND chosen.series_key = member.canonical_key
            WHERE lower(chosen.root_id) = ? AND chosen.series_key = ?
            """, (root.lower(), cover_key)).fetchall()
        assert set(saved) == {(row["seriesKey"], volume) for row in releases.values()}, saved
        assert database.execute("SELECT * FROM published_cover_dirty").fetchall() == []
    options = json.loads(browser.request(series + "/cover-options?published=true", 200))
    assert options["guessedCover"] == options["items"][0] and options["guessedCover"]["label"] == volume, options
    chapter_cover = next(candidate for candidate in options["items"] if candidate["label"] == chapter)
    preference = series + "/cover-preference?published=true"
    browser.request(preference, 204, method="PUT", token=browser.csrf(), body={"candidateId": chapter_cover["id"]})
    assert webp_dimensions(browser.request(series + "/cover", 200)) == (19, 23)
    assert webp_dimensions(browser.request(series + "/cover?localOnly=true", 200)) == (29, 37)
    browser.request(preference, 204, method="DELETE", token=browser.csrf())
    browser.scan(root)
    for row in releases.values():
        alias = f"{LIBRARY_ROOTS}/{root}/series/{row['seriesKey']}"
        assert webp_dimensions(browser.request(alias + "/cover", 200)) == (29, 37)
    assert webp_dimensions(browser.request(f"/api/yomi/v1/series/{root}/{work['key']}/cover", 200)) == (29, 37)


def verify_grouped_provider_drafts(owner, root, path, database_path, provider_ids):
    cases = ("Fresh draft grouping", "Legacy draft grouping", "Conflicting draft grouping")
    for index, title in enumerate(cases):
        for side in ("north", "south"):
            with ZipFile(path / f"{title} {side}.cbz", "w") as book:
                book.writestr("001.png", synthetic_png(64 + index, 35, 60 if side == "north" else 90))
    owner.scan(root)
    base = f"{LIBRARY_ROOTS}/{root}"
    drafts = base + "/import-drafts"

    def import_revision():
        return next(folder["importRevision"] for folder in owner.roots() if folder["id"] == root)

    for index, (title, identifier) in enumerate(zip(cases, provider_ids, strict=True)):
        query = "?" + urlencode({"search": title, "view": "pending"})
        north, south = sorted(owner.series(root, query)["items"], key=lambda item: item["title"])
        source_url = base + "/series/" + north["key"]
        proof = reviewed_provider_values(owner, source_url, "anilist", identifier)["providerReview"]
        key = f"anilist/{identifier}/single/false"
        cover = {"kind": "provider", "sourceKey": key, "source": "anilist", "id": str(identifier)}
        link = {"provider": "anilist", "id": str(identifier), "review": proof}
        values = {"title": f"Reviewed {title}", "kind": "manga", "summary": "Manual notes for the grouped edition",
                  "providerReview": proof, "providerLinks": [link], "fieldReviews": {"genres": [proof]}}
        selected = {"providerReview": proof, "values": values, "reviewFiles": north["reviewFiles"], "cover": cover,
                    "snapshot": {"linkEdits": [link], "fieldReviews": {"genres": [proof]}}}
        document = {"selected": key, "cover": cover, "drafts": {key: selected}}
        owner.request(drafts, 200)
        before = owner.headers["ETag"]
        assert not owner.request(drafts, 304, headers={"If-None-Match": before})
        source = json.loads(owner.request(drafts + "/" + north["key"], 200, method="PUT", token=owner.csrf(),
                                          body={"importRevision": import_revision(), "draft": document}))
        listing = json.loads(owner.request(drafts, 200, headers={"If-None-Match": before}))
        tag = owner.headers["ETag"]
        assert tag != before and listing[north["key"]] == source
        owner.request(drafts + "/" + north["key"], 409, method="PUT", token=owner.csrf(),
                      body={"importRevision": import_revision(), "revision": "0" * 32, "draft": document})
        assert not owner.request(drafts, 304, headers={"If-None-Match": tag})
        request = {"seriesKeys": [north["key"], south["key"]], "title": title, "numbering": [],
                   "reviewFiles": [{"seriesKey": item["key"], **file} for item in (north, south) for file in item["reviewFiles"]]}
        if index == 2:
            owner.request(drafts + "/" + south["key"], 200, method="PUT", token=owner.csrf(),
                          body={"importRevision": import_revision(), "draft": {"selected": "local", "drafts": {
                              "local": {"values": {"title": "Different draft"}, "reviewFiles": south["reviewFiles"]}}}})
            assert "Choose which metadata draft" in json.loads(owner.request(base + "/group-series", 409,
                method="POST", token=owner.csrf(), body=request))["message"]
            request["draftSource"] = {"seriesKey": north["key"], "revision": "0" * 32}
            owner.request(base + "/group-series", 409, method="POST", token=owner.csrf(), body=request)
            request["draftSource"]["revision"] = source["revision"]
        owner.request(base + "/group-series", 204, method="POST", token=owner.csrf(), body=request)
        (group,) = owner.series(root, query)["items"]
        assert len(group["reviewFiles"]) == 2 and group["key"] not in request["seriesKeys"]
        if index == 1:
            # Recreate an already grouped draft stored by the previous implementation.
            with closing(sqlite3.connect(database_path)) as database, database:
                database.execute("UPDATE import_series_draft SET draft = ? WHERE series_key = ?",
                                 (json.dumps(document), group["key"]))
        listing = json.loads(owner.request(drafts, 200, headers={"If-None-Match": tag}))
        assert north["key"] not in listing and south["key"] not in listing
        if index == 1:
            assert owner.headers["ETag"] is None  # The legacy review was repaired after the read snapshot.
        saved = listing[group["key"]]
        assert saved["draft"]["cover"] == cover and saved["draft"]["selected"] == key
        chosen = saved["draft"]["drafts"][key]
        assert {tuple(sorted(item.items())) for item in chosen["reviewFiles"]} == {
            tuple(sorted(item.items())) for item in group["reviewFiles"]}, (chosen["reviewFiles"], group["reviewFiles"])
        assert chosen["providerReview"] != proof
        assert chosen["snapshot"]["linkEdits"][0]["review"] == chosen["providerReview"]
        assert chosen["snapshot"]["fieldReviews"]["genres"] == [chosen["providerReview"]]
        confirm = {**chosen["values"], "cover": cover, "reviewFiles": chosen["reviewFiles"],
                   "draftRevision": saved["revision"], "importRevision": import_revision()}
        endpoint = base + "/series/" + group["key"]
        published = json.loads(owner.request(endpoint + "/metadata", 200, method="PUT", token=owner.csrf(), body=confirm))
        assert published["title"] == values["title"] and published["summary"] == values["summary"]
        assert provider_links(owner, endpoint) == {"anilist": str(identifier)}
        assert owner.series(root, "?" + urlencode({"search": values["title"], "view": "library"}))["items"][0]["fileCount"] == 2


def verify_metadata_queue(executable, fixture):
    media = fixture / "queue-media"
    (media / "primary").mkdir(parents=True)
    (media / "archive").mkdir()
    for index, name in enumerate(("Alpha Shelf Vol.01", "Alpha Shelf Vol.02", "Beta Shelf Vol.01", "Gamma Shelf Vol.01")):
        (media / "primary" / f"{name}.pdf").write_bytes(f"Queue fixture {index}".encode())
    alpha_archive = media / "primary" / "Alpha Shelf Vol.01.cbz"
    alpha_archive.with_suffix(".pdf").unlink()
    with ZipFile(alpha_archive, "w") as archive:
        archive.writestr("01.png", synthetic_png(10, 20, 30))
    calls = []
    page_started = threading.Event()
    release_page = threading.Event()

    class Provider(BaseHTTPRequestHandler):
        def do_POST(self):
            variables = json.loads(self.rfile.read(int(self.headers["Content-Length"])))["variables"]
            title = variables.get("title")
            calls.append((title, time.monotonic()))
            if title and title.startswith("Page Window") and not page_started.is_set():
                page_started.set()
                release_page.wait(timeout=8)
            if title == "Rate Shelf" and sum(name == title for name, _ in calls) == 1:
                self.send_response(429)
                self.send_header("Retry-After", "4")
                self.end_headers()
                return
            matches = {
                "Alpha Shelf": [{"id": 21, "title": {"english": "Alpha release", "native": "Alpha Shelf"}}],
                "Beta Shelf": [{"id": 22, "title": {"english": "Beta Shelf"}}, {"id": 23, "title": {"romaji": "Beta Shelf"}}],
                "Rate Shelf": [{"id": 24, "title": {"english": "Rate Shelf"}}],
                "Lantern Evening": [{"id": 25, "title": {"english": "Lantern Evening"}}],
                "Moonlit Notes": [{"id": 26, "title": {"english": "Moonlit Notes"}}],
            }
            result = json.dumps({"data": {"Page": {"media": matches.get(title, [])}}}).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(result)))
            self.end_headers()
            self.wfile.write(result)

        def log_message(self, *_args):
            pass

    queue = "/api/metadata-suggestions"
    data = fixture / "queue-data"
    password = uuid4().hex

    def settled(browser, count):
        for _ in range(120):
            rows = json.loads(browser.request(queue, 200))["items"]
            if len(rows) == count and all(row["lookupComplete"] and not row["queued"] for row in rows):
                return {row["title"]: row for row in rows}
            time.sleep(0.25)
        raise AssertionError(f"Queue did not settle: {rows}")

    with ThreadingHTTPServer(("127.0.0.1", 0), Provider) as service:
        thread = threading.Thread(target=service.serve_forever, daemon=True)
        thread.start()
        try:
            lookup = f"http://127.0.0.1:{service.server_port}/graphql"
            with start_app(executable, data, media, password, metadata_service=lookup) as address:
                wait_for_server(address)
                Browser(address).request(queue, 401)
                browser = Browser(address)
                browser.sign_in(password)
                root = browser.roots()[0]["id"]
                browser.scan(root)
                rows = settled(browser, 3)
                assert browser.roots()[0]["metadataProgress"] == {"total": 3, "completed": 3}
                assert sorted(name for name, _ in calls) == ["Alpha Shelf", "Beta Shelf", "Gamma Shelf"]
                alpha = rows["Alpha Shelf"]
                assert alpha["metadataSuggestions"][0]["members"][0]["id"] == "21"
                assert len(rows["Beta Shelf"]["metadataSuggestions"]) == 2 and not rows["Gamma Shelf"].get("metadataSuggestions")
                beta = browser.series(root, "?view=all&search=Beta+Shelf")["items"][0]
                assert [group["members"][0]["id"] for group in beta["metadataSuggestions"]] == ["22", "23"]
                assert not beta["metadataSuggestions"][0].get("close")
                assert beta["metadataSuggestionRevision"] == rows["Beta Shelf"]["revision"]
                close = browser.series(root, "?view=close&limit=1")
                assert close["total"] == 1 and close["items"][0]["title"] == "Alpha Shelf"
                assert close["items"][0]["automaticSuggestion"]["close"]
                assert close["items"][0]["automaticSuggestion"]["members"][0]["id"] == "21"
                endpoint = "/api/providers/metadata/settings"
                original = json.loads(browser.request(endpoint, 200))["providers"]
                preferences = [{"id": provider["id"], "usage": provider["usage"]} for provider in original]
                disabled = [{**provider, "usage": "disabled"} if provider["id"] == "anilist" else provider
                            for provider in preferences]
                browser.request(endpoint, 200, method="PUT", token=browser.csrf(), body={"providers": disabled})
                assert browser.series(root, "?view=close")["total"] == 0
                assert browser.files(root, "?view=close")["total"] == 0
                browser.request(endpoint, 200, method="PUT", token=browser.csrf(), body={"providers": preferences})
                assert browser.series(root, "?view=close")["items"][0]["metadataSuggestionRevision"] == alpha["revision"]
                assert not browser.files(root, "?view=library")["total"] and len(calls) == 3
                browser.scan(root)
                assert settled(browser, 3) == rows
                page = json.loads(browser.request(queue + "?limit=1", 200))
                assert page["total"] == 3 and page["items"] == [alpha]
                assert len(calls) == 3

            with start_app(executable, data, media, None, metadata_service=lookup) as address:
                wait_for_server(address)
                browser = Browser(address)
                browser.sign_in(password)
                assert settled(browser, 3) == rows
                visible = [{"rootId": item["rootId"], "seriesKey": item["seriesKey"]} for item in page["items"]]
                browser.request(queue + "/refresh", 400, method="POST", body={"items": visible})
                result = json.loads(browser.request(queue + "/refresh", 202, method="POST", token=browser.csrf(), body={"items": visible}))
                assert result == {"queued": 1}
                refreshed = settled(browser, 3)
                assert [name for name, _ in calls][3:] == ["Alpha Shelf"]
                assert refreshed["Alpha Shelf"]["revision"] != alpha["revision"]
                for title in ("Beta Shelf", "Gamma Shelf"):
                    assert refreshed[title] == rows[title]

                target = f"{queue}/{root}/{alpha['seriesKey']}"
                match = {"lead": {"provider": "anilist", "id": "21"}, "candidates": [], "mode": "single", "revision": alpha["revision"]}
                browser.request(target, 409, method="POST", token=browser.csrf(), body=match)
                match["revision"] = refreshed["Alpha Shelf"]["revision"]
                match["reviewFiles"] = alpha["reviewFiles"]
                assert len(match["reviewFiles"]) == 2 and close["items"][0]["reviewFiles"] == match["reviewFiles"]
                primary = media / "primary"
                newcomer = primary / "Alpha Shelf Vol.03.pdf"
                copy = primary / "Alpha Shelf Vol.04.cbz"
                newcomer.write_bytes(b"Unreviewed third volume")
                copy.write_bytes(alpha_archive.read_bytes())
                browser.scan(root)
                rescanned = settled(browser, 3)["Alpha Shelf"]
                updated = browser.series(root, f"?view=all&seriesKey={alpha['seriesKey']}")["items"][0]
                assert len(updated["reviewFiles"]) == 4 and updated["metadataSuggestionRevision"] == rescanned["revision"]
                # The added archive changes embedded evidence, which invalidates the old suggestion.
                assert rescanned["revision"] != match["revision"]
                browser.request(target, 409, method="POST", token=browser.csrf(), body=match)
                match["revision"] = rescanned["revision"]
                alpha_url = f"{LIBRARY_ROOTS}/{root}/series/{alpha['seriesKey']}"
                first_file = next(file for file in browser.files(root, "?search=Alpha+Shelf")["items"] if file["relativePath"] == alpha_archive.name)
                options = json.loads(browser.request(alpha_url + f"/cover-options?fileId={first_file['id']}", 200))
                chosen_cover = options["releaseCover"]
                assert chosen_cover and chosen_cover == options["guessedCover"]
                token = browser.csrf()
                browser.request(target, 409, method="POST", token=token,
                                body={**match, "cover": {"kind": "local", "candidateId": "0" * 64}})
                assert not browser.files(root, "?view=library")["total"]
                match["cover"] = {"kind": "local", "candidateId": chosen_cover["id"]}
                with closing(sqlite3.connect(data / "organizer.sqlite")) as publisher, publisher:
                    publisher.execute("BEGIN IMMEDIATE")
                    busy = json.loads(browser.request(target, 503, method="POST", token=token, body=match))
                    assert "Try confirming again" in busy["message"]
                generic_match = dict(match)
                generic_match.update(lead={"provider": "anilist", "id": "21"}, candidates=[], mode="single")
                saved = json.loads(browser.request(target, 200, method="POST", token=token, body=generic_match))
                assert saved["title"] == "Alpha release" and provider_links(browser, alpha_url)["anilist"] == "21"
                choices = json.loads(browser.request(alpha_url + "/cover-options", 200))
                assert choices["preferredCandidateId"] == chosen_cover["id"] and choices["preferredLabel"] != "AniList cover"
                assert browser.request(alpha_url + "/cover", 200) == browser.request(alpha_url + "/cover-options/" + chosen_cover["id"], 200)
                published = browser.files(root, f"?view=library&seriesKey={alpha['seriesKey']}")
                assert published["total"] == 2 and all(file["associationConfirmed"] for file in published["items"])
                pending = browser.files(root, f"?view=association&seriesKey={alpha['seriesKey']}")["items"]
                assert {file["relativePath"] for file in pending} == {newcomer.name, copy.name}
                assert all(file["hasSeriesMetadata"] and not file["associationConfirmed"] for file in pending)
                assert browser.series(root, f"?view=close&seriesKey={alpha['seriesKey']}")["total"] == 0
                original = primary / "Alpha Shelf Vol.02.pdf"
                moved = original.with_name("Alpha Shelf Vol.02 [Archived].pdf")
                original.rename(moved)
                browser.scan(root)
                published = browser.files(root, f"?view=library&seriesKey={alpha['seriesKey']}")
                assert {file["relativePath"] for file in published["items"]} == {alpha_archive.name, moved.name}
                (duplicate,) = [file for file in pending if file["relativePath"] == copy.name]
                browser.request(f"{LIBRARY_ROOTS}/{root}/series/{alpha['seriesKey']}/association", 204,
                                method="POST", token=browser.csrf(), body={"fileId": duplicate["id"], "contentId": duplicate["contentId"]})
                assert browser.files(root, f"?view=library&seriesKey={alpha['seriesKey']}")["total"] == 3
                browser.request(target, 409, method="POST", token=browser.csrf(), body=match)
                assert [name for name, _ in calls][3:] == ["Alpha Shelf"]
                assert json.loads(browser.request(queue + "?limit=1", 200))["total"] == 2

                (media / "primary" / "Rate Shelf Vol.01.pdf").write_bytes(b"Newly arrived")
                browser.scan(root)
                rows = settled(browser, 3)
                assert rows["Rate Shelf"]["metadataSuggestions"][0]["members"][0]["id"] == "24"
                assert [name for name, _ in calls][4:] == ["Rate Shelf", "Rate Shelf"]
                assert calls[-1][1] - calls[-2][1] >= 3.5

                archive = next(folder["id"] for folder in browser.roots() if folder["id"] != root)
                (media / "archive" / "Beta Shelf Vol.03.pdf").write_bytes(b"Different release, same normalized title")
                browser.scan(archive)
                archive_beta = json.loads(browser.request(f"{queue}?root={archive}&limit=1", 200))["items"][0]
                assert archive_beta["metadataSuggestions"] == rows["Beta Shelf"]["metadataSuggestions"] and not archive_beta["queued"]
                assert len(calls) == 6

                identity_title = "Recovered Identity Shelf"
                identity_path = f"{identity_title} Vol.01.pdf"
                (media / "primary" / identity_path).write_bytes(b"Identity becomes available on the next scan")
                # Reproduce a published path whose previous scan could not hash its contents.
                with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
                    database.execute("""
                        INSERT INTO library_file(root_id, relative_path, extension, size, modified_at, series_key, series_title)
                            SELECT root_id, ?, 'pdf', 10, modified_at, ?, ?
                            FROM library_file WHERE lower(root_id) = ? LIMIT 1
                        """, (identity_path, sha256(b"series\0recovered identity shelf").hexdigest(), identity_title, root))
                browser.scan(root)
                assert not settled(browser, 5)[identity_title].get("metadataSuggestions")
                assert [name for name, _ in calls][6:] == [identity_title]

                priority_titles = {"Page Window Apple", "Page Window Birch", "Page Window Cedar"}
                for title in priority_titles:
                    (media / "primary" / f"{title} Vol.01.pdf").write_bytes(title.encode())
                browser.scan(root)
                assert page_started.wait(timeout=8)
                assert browser.roots()[0]["metadataProgress"] == {"total": 3, "completed": 0}
                running, started_at = calls[-1]
                wanted = max(priority_titles - {running}, key=lambda title: sha256(("series\0" + title.lower()).encode()).digest())
                page = json.loads(browser.request(queue + "?" + urlencode({"search": wanted, "limit": 1}), 200))
                (row,) = page["items"]
                assert row["title"] == wanted and row["queued"] and not row["pagePriority"]
                visible = {"items": [{"rootId": row["rootId"], "seriesKey": row["seriesKey"], "alreadyQueued": True}]}

                def prioritize():
                    return json.loads(browser.request(queue + "/refresh", 202, method="POST", token=browser.csrf(), body=visible))

                assert prioritize() == {"queued": 1}
                assert prioritize() == {"queued": 0}
                assert json.loads(browser.request(queue + "?" + urlencode({"search": wanted}), 200))["items"][0]["pagePriority"]
                # Keep the first lookup in flight until AniList's three-second request slot has
                # reopened. Otherwise the prioritized job can be selected first, defer to the
                # provider's pacing, and reach the mock after another job becomes due.
                time.sleep(max(0, started_at + 3 - time.monotonic()))
                release_page.set()
                settled(browser, 8)
                observed = [name for name, _ in calls][7:]
                expected = [running, wanted, *(priority_titles - {running, wanted})]
                assert observed == expected, f"Queue order {observed!r}, expected {expected!r}"
                # A browser with an outdated queued row can only prioritize it, so completion wins this race.
                assert prioritize() == {"queued": 0}

            with start_app(executable, data, media, None, metadata_service=lookup) as address:
                wait_for_server(address)

                def manual_search(query):
                    browser = Browser(address)
                    browser.sign_in(password)
                    url = "/api/providers/metadata/search?"
                    assert json.loads(browser.request(url + urlencode({"title": query, "provider": "anilist"}), 200))["matches"] == []

                with ThreadPoolExecutor(max_workers=2) as requests:
                    list(requests.map(manual_search, ["User Lookup One", "User Lookup Two"]))
                assert {name for name, _ in calls[-2:]} == {"User Lookup One", "User Lookup Two"}
                assert calls[-1][1] - calls[-2][1] >= 2.8

                browser = Browser(address)
                browser.sign_in(password)
                prefix = "(SC2018 Summer) [Studio (Artist)] "
                note = " & [English] [Translator]"
                old_title = prefix + "Lantern Evening" + note
                old_key = sha256(old_title.encode()).hexdigest()
                old_path = old_title + ".pdf"
                (media / "primary" / old_path).write_bytes(b"Previously indexed raw convention title")
                same_key_title = "Moonlit Notes"
                same_key = sha256(b"series\0moonlit notes").hexdigest()
                second_path = "(C103) [Studio (Artist)] " + same_key_title + note + ".pdf"
                (media / "primary" / second_path).write_bytes(b"Previously indexed bare title with a separator")
                with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
                    for key, title, path in ((old_key, old_title, old_path), (same_key, same_key_title + " &", second_path)):
                        digest = sha256((media / "primary" / path).read_bytes()).digest()
                        content = database.execute("INSERT INTO library_content(sha256) VALUES (?) RETURNING id", (digest,)).fetchone()[0]
                        database.execute("""
                            INSERT INTO library_file(root_id, relative_path, extension, size, modified_at, series_key, series_title, content_id)
                            SELECT root_id, ?, 'pdf', 10, modified_at, ?, ?, ?
                            FROM library_file WHERE lower(root_id) = ? LIMIT 1
                            """, (path, key, title, content, root))
                        database.execute("""
                            INSERT INTO metadata_suggestion(series_key, title, revision, queued, requested_at, candidates)
                            VALUES (?, ?, lower(hex(randomblob(16))), 0, unixepoch(), '[]')
                            """, (key, title))

                before = len(calls)
                (legacy,) = browser.series(root, f"?view=all&seriesKey={old_key}")["items"]
                assert legacy["title"] == legacy["lookupTitle"] == "Lantern Evening"
                (file,) = browser.files(root, f"?view=all&seriesKey={old_key}")["items"]
                assert file["relativePath"] == old_path and file["lookupTitle"] == "Lantern Evening"
                (row,) = json.loads(browser.request(queue + "?search=Lantern+Evening", 200))["items"]
                assert row["lookupTitle"] == "Lantern Evening" and not row.get("metadataSuggestions")
                lantern_etag = browser.headers["ETag"]
                assert not browser.request(queue + "?search=Lantern+Evening", 304, headers={"If-None-Match": lantern_etag})
                browser.request(queue + "/refresh", 202, method="POST", token=browser.csrf(),
                                body={"items": [{"rootId": root, "seriesKey": old_key}]})
                legacy_result = settled(browser, 10)[old_title]
                assert legacy_result["metadataSuggestions"][0]["members"][0]["id"] == "25"
                (updated,) = json.loads(browser.request(queue + "?search=Lantern+Evening", 200,
                    headers={"If-None-Match": lantern_etag}))["items"]
                assert updated == legacy_result and browser.headers["ETag"] != lantern_etag
                assert [name for name, _ in calls[before:]] == ["Lantern Evening"]
                browser.request(f"{queue}/{root}/{old_key}", 200, method="POST", token=browser.csrf(),
                                body={"revision": legacy_result["revision"], "lead": {"provider": "anilist", "id": "25"}, "mode": "single", "candidates": []})

                browser.scan(root)
                rescanned = settled(browser, 9)[same_key_title]
                assert rescanned["seriesKey"] == same_key and rescanned["metadataSuggestions"][0]["close"]
                assert browser.files(root, f"?view=library&seriesKey={old_key}")["items"][0]["associationConfirmed"]
                assert [name for name, _ in calls[before:]] == ["Lantern Evening", same_key_title]

                root_url = f"{LIBRARY_ROOTS}/{root}"
                folder = next(item for item in browser.roots() if item["id"] == root)
                token = browser.csrf()
                browser.request(root_url, 200, method="PUT", token=token,
                                body={"path": folder["path"], "name": folder["name"], "kind": "both"})
                moon_url = f"{LIBRARY_ROOTS}/{root}/series/{same_key}"
                proof = json.loads(browser.request(moon_url + "/metadata/compose?published=false", 200, method="POST", token=token,
                    body={"lead": {"provider": "anilist", "id": "26"}, "candidates": [], "mode": "single",
                          "suggestionRevision": rescanned["revision"]}))
                reviewed = {"title": proof["metadata"]["title"], "kind": proof["metadata"]["kind"],
                            "providerReview": proof["reference"], "confirmSuggestion": True}
                folder = next(item for item in browser.roots() if item["id"] == root)
                draft = json.loads(browser.request(f"{LIBRARY_ROOTS}/{root}/import-drafts/{same_key}", 200, method="PUT", token=token,
                    body={"importRevision": folder["importRevision"], "draft": {"selected": "anilist/26",
                          "drafts": {"anilist/26": {"values": reviewed, "reviewFiles": rescanned["reviewFiles"]}}}}))
                with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
                    database.execute("UPDATE metadata_suggestion SET revision = ?, candidates = '[]' WHERE series_key = ?", (uuid4().hex, same_key))
                reads = len(calls)
                reviewed["reviewFiles"] = rescanned["reviewFiles"]
                browser.request(moon_url + "/metadata", 409, method="PUT", token=token, body=reviewed)
                published = json.loads(browser.request(moon_url + "/metadata", 200, method="PUT", token=token,
                    body={**reviewed, "draftRevision": draft["revision"], "importRevision": folder["importRevision"]}))
                assert published["title"] == reviewed["title"] and len(calls) == reads

                beta_key = rows["Beta Shelf"]["seriesKey"]
                gamma_key = rows["Gamma Shelf"]["seriesKey"]
                match = {"revision": rows["Beta Shelf"]["revision"], "reference": {"provider": "anilist", "id": "23"}}
                group = {"seriesKeys": [beta_key, gamma_key], "targetSeriesKey": beta_key, "pendingMatch": match}
                browser.request(root_url + "/group-series", 400, method="POST", token=token, body={**group, "confirm": True})
                browser.request(root_url + "/group-series", 409, method="POST", token=token,
                                body={**group, "pendingMatch": {**match, "revision": uuid4().hex}})
                browser.request(root_url + "/group-series", 204, method="POST", token=token, body=group)
                browser.scan(root)
                (pending,) = browser.series(root, f"?view=pending&seriesKey={beta_key}")["items"]
                assert pending["fileCount"] == 2 and not pending["hasMetadata"] and pending["metadataSuggestionRevision"] == match["revision"]
                assert browser.series(root, f"?view=all&seriesKey={gamma_key}")["total"] == 0
                browser.request(f"{queue}/{root}/{beta_key}", 200, method="POST", token=token,
                                body={**match, "lead": match["reference"], "mode": "single", "candidates": [], "reviewFiles": pending["reviewFiles"], "cover": {"kind": "automatic"}})
                linked = browser.files(root, f"?view=library&seriesKey={beta_key}")["items"]
                assert {file["relativePath"] for file in linked} == {"Beta Shelf Vol.01.pdf", "Gamma Shelf Vol.01.pdf"}
        finally:
            release_page.set()
            service.shutdown()
            thread.join()


def verify_metadata_queue_wake(executable, fixture):
    media = fixture / "queue-wake-media"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    titles = [f"Embedded Queue Work {letter}" for letter in "ABCDEFGH"]
    for title in titles:
        with ZipFile(primary / f"{title} Vol.01.cbz", "w") as archive:
            archive.writestr("01.png", synthetic_png(10, 20, 30))
            archive.writestr("ComicInfo.xml", f"<ComicInfo><Series>{title}</Series><Writer>Fixture Writer</Writer></ComicInfo>")

    password = uuid4().hex
    queue = "/api/metadata-suggestions"
    with start_app(executable, fixture / "queue-wake-data", media, password) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        settings = "/api/providers/metadata/settings"
        preferences = json.loads(owner.request(settings, 200))["providers"]
        owner.request(settings, 200, method="PUT", token=owner.csrf(), body={"providers": [
            {"id": provider["id"], "usage": "automatic" if provider["id"] == "comicinfo" else "disabled"}
            for provider in preferences
        ]})
        root = next(folder["id"] for folder in owner.roots() if Path(folder["path"]).name == "primary")
        assert json.loads(owner.request(queue, 200))["total"] == 0

        def wait_for_queue(revisions=None):
            started = time.monotonic()
            while time.monotonic() - started < 10:
                rows = json.loads(owner.request(queue, 200))["items"]
                if {row["title"] for row in rows} == set(titles) and all(
                        row["lookupComplete"] and not row["queued"] and
                        (revisions is None or row["revision"] != revisions[row["seriesKey"]]) for row in rows):
                    assert all(row["metadataSuggestions"][0]["members"][0]["provider"] == "comicinfo" for row in rows)
                    return rows, time.monotonic() - started
                time.sleep(0.1)
            raise AssertionError(f"Embedded metadata queue did not finish within 10 seconds: {rows}")

        owner.scan(root)
        scanned, scan_seconds = wait_for_queue()
        items = [{"rootId": root, "seriesKey": row["seriesKey"]} for row in scanned]
        revisions = {row["seriesKey"]: row["revision"] for row in scanned}
        result = json.loads(owner.request(queue + "/refresh", 202, method="POST", token=owner.csrf(), body={"items": items}))
        assert result == {"queued": len(titles)}
        _, refresh_seconds = wait_for_queue(revisions)
        print(f"Embedded queue drained {len(titles)} jobs in {scan_seconds:.2f}s after scan and {refresh_seconds:.2f}s after refresh.", flush=True)


def verify_metadata_providers(executable, fixture):
    """Exercise the new API without fetching provider data or relying on Internet access."""
    endpoint = "/api/providers/metadata"
    settings_endpoint = endpoint + "/settings"
    search = endpoint + "/search"
    primary = fixture / "provider-media" / "primary"
    primary.mkdir(parents=True)
    (primary.parent / "archive").mkdir()
    with ZipFile(primary / "Fixture Match Ch.01.cbz", "w") as archive:
        archive.writestr("01.png", synthetic_png(90, 167, 200))
        archive.writestr("ComicInfo.xml", "<ComicInfo><Series>Fixture Match</Series><Writer>Local Writer</Writer></ComicInfo>")
    data = fixture / "provider-data"
    password = uuid4().hex
    mu_id = 17360452316
    # Keep search hits independent from the third listing linked by MangaDex.
    linked_mu_slug = "53olqck"
    linked_mu_id = int(linked_mu_slug, 36)
    mu = {"series_id": mu_id, "title": "Fixture Match", "associated": [{"title": "Alternate"}],
          "description": "Fixture summary", "completed": True, "type": "Manga",
          "authors": [{"name": "Fixture Artist", "type": "Artist"}],
          "image": {"url": {"thumb": "https://example.test/thumbnail.jpg", "original": "https://example.test/full.jpg"}}}
    baka = {"id": 23, "title": "Another Title", "titles": [{"title": "Fixture Match", "is_primary": True}],
            "total_chapters": "12", "final_volume": "2", "status": "completed", "canonical_url": "https://mangabaka.org/manga/23/Another-Title",
            "cover": {"x250": {"x1": "https://cdn.mangabaka.dev/baka.jpg"}, "raw": {"url": "https://example.test/baka-full.jpg"}},
            "tags_v2": [{"name": "Fantasy", "is_genre": True}], "source": {
                "anilist": {"id": 42, "url": "https://anilist.co/manga/42"}, "my_anime_list": {"id": 99},
                "anime_planet": {"id": "fixture-entry"}}}
    dex_id = "617fe3c7-26e2-4258-afeb-ae6a66a04ed2"
    chapter_id = "9c4ef3a4-8cf5-4c91-a862-49f2c7d00192"
    gallery_url = "https://e-hentai.org/g/41/012345abcd/"
    dex_cover_id = "1b4b22a4-44b6-4552-927d-c7209ea9c03b"
    dex_filename = "centaur-cover_01.jpg"
    dex = {"id": dex_id, "type": "manga", "attributes": {"title": {"en": "Fixture Match"},
           "altTitles": [{"ja-ro": "Alternate Dex"}], "description": {"en": "Fixture series"},
           "status": "ongoing", "lastChapter": "5.5", "lastVolume": "3",
           "links": {"al": "42", "mu": linked_mu_slug, "bw": "fixture-edition", "future": "future-entry"},
           "tags": [{"attributes": {"name": {"en": "Adventure"}, "group": "genre"}},
                    {"attributes": {"name": {"en": "fantasy"}, "group": "genre"}}]},
           "relationships": [{"type": "artist", "attributes": {"name": "Dex Artist"}},
                             {"type": "cover_art", "id": dex_cover_id, "attributes": {"fileName": dex_filename}}]}
    calls = []
    dex_reads = []
    anilist_reads = []
    baka_reads = []
    summary_reads = []
    dex_cover_lookups = []
    credentials = {"username": "fixture-user", "password": "fixture-password",
                   "client_id": "fixture-client", "client_secret": "fixture-secret"}
    grants = []
    lean_search_reads = []
    grant_times = []
    dex_request_times = []
    cover_reads = []
    artwork_state = {"dex": synthetic_png(123, 180, 70, 1120, 2200),
                     "dex_thumb": synthetic_png(123, 180, 70), "baka": synthetic_png(40, 120, 180)}

    class ProviderFixture(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def respond(self, body, code=200, headers=None):
            payload = json.dumps(body).encode()
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            for key, value in (headers or {}).items():
                self.send_header(key, value)
            self.end_headers()
            self.wfile.write(payload)

        def do_POST(self):
            raw = self.rfile.read(int(self.headers["Content-Length"]))
            if self.path == "/realms/mangadex/protocol/openid-connect/token":
                form = parse_qs(raw.decode())
                grant, = form["grant_type"]
                assert form["client_id"] == [credentials["client_id"]]
                assert form["client_secret"] == [credentials["client_secret"]]
                if grant == "password":
                    assert form["username"] == [credentials["username"]]
                    assert form["password"] == [credentials["password"]]
                else:
                    assert grant == "refresh_token" and form["refresh_token"] == ["fixture-refresh"]
                grants.append(grant)
                grant_times.append(time.monotonic())
                self.respond({"access_token": "fixture-a" if grant == "password" else "fixture-b",
                              "refresh_token": "fixture-refresh", "expires_in": 900})
                return
            body = json.loads(raw)
            if self.path == "/v1/series/search" and body.get("search") == "Unavailable":
                # Exercise the cooldown without blocking unrelated later fixture lookups.
                self.respond({}, 503, {"Retry-After": "3"})
            elif self.path == "/v1/series/search" and body.get("search") == "Fixture Match":
                calls.append("mangaupdates")
                assert body == {"search": "Fixture Match", "perpage": 8}, body
                self.respond({"results": [{"record": {**mu, "series_id": 5, "title": "Related Title"},
                                                   "hit_title": "Fixture Match"}, {"record": mu}]})
            elif self.path == "/v1/series/search":
                self.respond({"results": []})
            elif self.path == "/graphql":
                if "id" in body["variables"]:
                    assert "idMal" in body["query"] and body["variables"]["id"] == 42, body
                    anilist_reads.append(42)
                    self.respond({"data": {"Media": {"id": 42, "idMal": 17, "title": {"english": "Fixture Match"}}}})
                else:
                    self.respond({"data": {"Page": {"media": []}}})
            elif self.path == "/api.php":
                calls.append("e-hentai")
                assert body == {"method": "gdata", "gidlist": [[41, "012345abcd"]], "namespace": 1}, body
                self.respond({"gmetadata": [{"gid": 41, "token": "012345abcd", "title": "Fixture Gallery",
                    "title_jpn": "Alternate Gallery", "category": "Doujinshi",
                    "tags": ["parody:Example Work", "parody:original", "character:Example Hero", "artist:Example Artist",
                             "group:Example Circle", "language:english"], "torrents": [{"name": "Fixture only"}]}]})
            else:
                self.respond({}, 404)

        def do_GET(self):
            target = urlsplit(self.path)
            query = parse_qs(target.query)
            if target.path.startswith(("/manga", "/cover/")):
                auth = self.headers.get("Authorization")
                assert auth in ("Bearer fixture-a", "Bearer fixture-b"), auth
                if target.path == f"/manga/{dex_id}":
                    dex_request_times.append((auth, time.monotonic()))
                if target.path == f"/manga/{dex_id}" and auth == "Bearer fixture-a":
                    self.respond({}, 401)
                    return
            if target.path.startswith("/covers/") or target.path in ("/baka.jpg", "/baka-other.jpg"):
                assert self.headers.get("Authorization") is None
                cover_reads.append(target.path)
                if target.path == f"/covers/{dex_id}/busy.jpg":
                    self.respond({}, 429, {"Retry-After": "60"})
                    return
                key = ("baka" if target.path in ("/baka.jpg", "/baka-other.jpg")
                       else "dex_thumb" if target.path.endswith(".256.jpg") else "dex")
                artwork = artwork_state[key]
                self.send_response(200)
                self.send_header("Content-Type", "image/png")
                self.send_header("Content-Length", str(len(artwork)))
                self.end_headers()
                self.wfile.write(artwork)
            elif target.path == "/manga" and query.get("title") == ["Fixture Match"]:
                calls.append("mangadex")
                self.respond({"data": [dex]})
            elif target.path == "/manga" and query.get("title") == ["No inline artwork"]:
                lean_search_reads.append(time.monotonic())
                time.sleep(0.2)
                self.respond({"data": [{**dex, "relationships": [*dex["relationships"][:-1],
                    {"type": "cover_art", "id": dex_cover_id}]}]})
            elif target.path == f"/manga/{dex_id}":
                if not query:
                    summary_reads.append("mangadex")
                    # No title or expanded cover needed to read publication status.
                    self.respond({"data": {"id": dex_id, "type": "manga",
                        "attributes": {key: dex["attributes"][key] for key in ("status", "lastChapter", "lastVolume")}}})
                else:
                    dex_reads.append(dex_id)
                    self.respond({"data": {**dex, "relationships": [*dex["relationships"][:-1],
                        {"type": "cover_art", "id": dex_cover_id}]}})
            elif target.path == f"/cover/{dex_cover_id}":
                dex_cover_lookups.append(dex_cover_id)
                self.respond({"data": {"type": "cover_art", "id": dex_cover_id, "attributes": {"fileName": dex_filename}}})
            elif self.path == "/v2/series/search?limit=8&q=Fixture%20Match":
                calls.append("mangabaka")
                self.respond({"data": [baka]})
            elif self.path == f"/v1/series/{linked_mu_id}":
                summary_reads.append("mangaupdates")
                # The cross-linked record has a publication status but no artwork or totals.
                self.respond({"series_id": linked_mu_id, "title": "Fixture Match", "completed": True})
            elif self.path == f"/v1/series/{mu_id}":
                self.respond(mu)
            elif self.path == "/v1/series/5":
                self.respond({**mu, "series_id": 5, "title": "Related Title"})
            elif self.path == "/v2/series/23?schema=full":
                baka_reads.append(23)
                self.respond({"data": baka})
            elif self.path == "/v2/series/23":
                summary_reads.append("mangabaka")
                # The lightweight record does not contain full metadata.
                self.respond({"data": {key: baka[key] for key in ("id", "status", "total_chapters", "final_volume", "canonical_url")}})
            elif self.path == "/v2/series/search?limit=8&q=Unavailable":
                self.respond({}, 429, {"Retry-After": "4"})
            else:
                self.respond({}, 404)

    with ThreadingHTTPServer(("127.0.0.1", 0), ProviderFixture) as provider:
        thread = threading.Thread(target=provider.serve_forever, daemon=True)
        thread.start()
        provider_url = f"http://127.0.0.1:{provider.server_port}"
        try:
            with start_app(executable, data, primary.parent, password, metadata_service=provider_url + "/graphql",
                           provider_service=provider_url, mangadex_credentials=credentials) as url:
                wait_for_server(url)
                owner = Browser(url)
                owner.request(settings_endpoint, 401)
                owner.request(search + "?title=Fixture", 401)
                owner.request("/api/providers", 401)
                owner.request("/api/providers/mangaupdates", 401)
                owner.sign_in(password)

                # Every module registers its actual metadata capabilities and
                # shared dependencies. Discovery must not contact any upstream service.
                registry = json.loads(owner.request("/api/providers", 200))["providers"]
                module = next(item for item in registry if item["descriptor"]["id"] == "mangaupdates")
                assert module["descriptor"] == {
                    "id": "mangaupdates", "label": "MangaUpdates",
                    "website": "https://www.mangaupdates.com/",
                    "terms": "https://mangaupdates.apidocumentation.com/"}
                assert module["capabilities"] == [{
                    "id": "metadata", "features": ["title-search", "id-lookup", "refresh", "series-cover-urls", "publication-summary-refresh"]}]
                assert json.loads(owner.request("/api/providers/mangaupdates", 200)) == module
                baka_module = next(item for item in registry if item["descriptor"]["id"] == "mangabaka")
                assert baka_module["capabilities"] == module["capabilities"]
                assert json.loads(owner.request("/api/providers/mangabaka", 200)) == baka_module
                dex_module = next(item for item in registry if item["descriptor"]["id"] == "mangadex")
                assert dex_module["capabilities"] == module["capabilities"]
                assert json.loads(owner.request("/api/providers/mangadex", 200)) == dex_module
                anilist_module = next(item for item in registry if item["descriptor"]["id"] == "anilist")
                assert anilist_module["capabilities"] == module["capabilities"]
                assert json.loads(owner.request("/api/providers/anilist", 200)) == anilist_module
                comicinfo_module = next(item for item in registry if item["descriptor"]["id"] == "comicinfo")
                assert comicinfo_module["capabilities"] == [{"id": "metadata", "features": ["embedded-metadata"]}]
                assert json.loads(owner.request("/api/providers/comicinfo", 200)) == comicinfo_module
                gallery_module = next(item for item in registry if item["descriptor"]["id"] == "e-hentai")
                assert gallery_module["capabilities"] == [{"id": "metadata", "features": ["gallery-url-lookup"]}]
                assert json.loads(owner.request("/api/providers/e-hentai", 200)) == gallery_module
                assert {item["descriptor"]["id"] for item in registry} == {
                    "anilist", "mangaupdates", "mangabaka", "comicinfo", "mangadex", "e-hentai"}
                owner.request("/api/providers/unknown-provider", 404)
                presentation = {item["id"]: item for item in json.loads(owner.request("/api/server", 200))["metadataProviders"]}
                for item in registry:
                    descriptor = presentation[item["descriptor"]["id"]]
                    assert descriptor["label"] == item["descriptor"]["label"]
                    assert descriptor["features"] == item["capabilities"][0]["features"]
                assert presentation["anilist"]["listingUrlTemplate"] == "https://anilist.co/manga/{id}"
                assert presentation["mangadex"]["listingUrlTemplate"] == "https://mangadex.org/title/{id}"
                assert presentation["bookwalker"]["alternateIdPrefix"] == "de"
                assert not presentation["myanimelist"].get("features")
                assert not calls
                # The retired provider endpoints must not remain live aliases.
                owner.request("/api/metadata/providers", 404)
                owner.request("/api/metadata/providers/search?title=Fixture", 404)
                owner.request(f"/api/metadata/providers/mangaupdates/{mu_id}", 404)
                owner.request(f"{endpoint}/mangaupdates/gallery", 404, method="POST",
                              token=owner.csrf(), body={"url": gallery_url})
                assert not calls
                settings = json.loads(owner.request(settings_endpoint, 200))
                assert {entry["id"] for entry in settings["providers"]} == {
                    item["descriptor"]["id"] for item in registry}
                assert settings["mainProvider"] == "anilist"
                assert all(entry["features"] == presentation[entry["id"]]["features"] for entry in settings["providers"])
                assert {item["id"]: item["usage"] for item in settings["providers"]} == {
                    "anilist": "automatic", "comicinfo": "automatic", "mangaupdates": "disabled",
                    "mangabaka": "disabled", "mangadex": "disabled", "e-hentai": "disabled"}
                assert [(entry["id"], entry["enabled"]) for entry in settings["providers"]] == [
                    ("anilist", True), ("mangaupdates", False), ("mangabaka", False), ("comicinfo", True),
                    ("mangadex", False), ("e-hentai", False)]
                owner.request(f"{endpoint}/mangaupdates/{mu_id}", 404)
                owner.request(f"{endpoint}/mangadex/{dex_id}", 404)
                chapters = f"{endpoint}/mangadex/{dex_id}/chapters"
                gallery = f"{endpoint}/e-hentai/gallery"
                owner.request(chapters, 404)
                owner.request(gallery, 404, method="POST", token=owner.csrf(), body={"url": gallery_url})
                assert not calls

                ids = ["e-hentai", "comicinfo", "mangabaka", "mangadex", "mangaupdates", "anilist"]
                entries = [{"id": provider_id, "enabled": provider_id != "anilist"} for provider_id in ids]
                owner.request(settings_endpoint, 400, method="PUT", body={"providers": entries})
                owner.request(settings_endpoint, 400, method="PUT", token=owner.csrf(), body={"providers": entries[:-1] + [entries[0]]})
                usage = [{**entry, "usage": "manual"} if entry["id"] == "mangaupdates" else entry for entry in entries]
                owner.request(settings_endpoint, 400, method="PUT", token=owner.csrf(),
                              body={"providers": [{**entry, "usage": "invalid"} for entry in entries]})
                saved = json.loads(owner.request(settings_endpoint, 200, method="PUT", token=owner.csrf(), body={"providers": usage, "mode": "single", "combineLists": True}))
                assert next(entry for entry in saved["providers"] if entry["id"] == "mangaupdates")["usage"] == "manual"
                assert saved["mode"] == "single" and saved["combineLists"] is True
                assert saved["mainProvider"] == "comicinfo"
                assert [entry["id"] for entry in saved["providers"]] == ids

                def relay(cover_url):
                    return endpoint + "/cover-preview?" + urlencode({"url": cover_url})

                dex_cover_url = f"https://uploads.mangadex.org/covers/{dex_id}/{dex_filename}"
                dex_full = relay(dex_cover_url)
                dex_thumb = relay(dex_cover_url + ".256.jpg")
                baka_thumb = relay("https://cdn.mangabaka.dev/baka.jpg")
                Browser(url).request(dex_thumb, 401)
                owner.request(relay("https://example.test/image.png"), 400)
                owner.request(relay(f"https://uploads.mangadex.org/{dex_filename}"), 400)
                for path, dimensions in ((dex_thumb, (12, 18)), (dex_full, (1120, 2200)), (baka_thumb, (12, 18))):
                    count = len(cover_reads)
                    cover_bytes = owner.request(path, 200)
                    assert webp_dimensions(cover_bytes) == dimensions
                    assert owner.request(path, 200) == cover_bytes
                    assert len(cover_reads) == count + 1, cover_reads
                cached_thumb = owner.request(dex_thumb, 200)
                assert not grants, grants

                root = next(root for root in owner.roots() if Path(root["path"]).name == primary.name)
                root_id = root["id"]
                owner.scan(root_id)
                series, = owner.series(root_id, "?view=all")["items"]
                query = urlencode({"title": "Fixture Match", "root": root_id, "seriesKey": series["key"]})
                result = json.loads(owner.request(search + "?" + query, 200))
                assert result["failures"] == [], result
                for candidate in result["matches"]:
                    assert {"provider", "id", "metadata", "origin"} <= candidate.keys(), candidate
                    assert {"title", "kind", "status", "totalChapters", "totalVolumes", "providerDetails"} <= candidate["metadata"].keys(), candidate
                    assert candidate["origin"]["source"] == candidate["provider"], candidate
                local, manga_baka, manga_dex, *updates = result["matches"]
                manga_updates = next(match for match in updates if match["id"] == str(mu_id))
                related = next(match for match in updates if match["id"] == "5")
                assert [(match["provider"], match["id"]) for match in result["matches"][:3]] == [
                    ("comicinfo", None), ("mangabaka", "23"), ("mangadex", dex_id)]
                assert {match["id"] for match in updates} == {str(mu_id), "5"}
                assert manga_dex["upstream"]["anilist"]["id"] == "42" and manga_dex["upstream"]["manga_updates"]["id"] == linked_mu_slug
                assert manga_dex["metadata"]["artist"] == "Dex Artist" and manga_dex["metadata"]["totalChapters"] is None
                assert manga_dex["metadata"]["totalVolumes"] is None
                assert local["metadata"]["author"] == "Local Writer" and local["origin"]["source"] == "comicinfo"
                assert manga_baka["upstream"]["anilist"]["id"] == "42" and manga_baka["metadata"]["totalChapters"] == 12
                assert manga_baka["metadata"]["totalVolumes"] is None
                assert manga_baka["metadata"]["providerDetails"]["finalVolumeLabel"] == "2"
                assert manga_updates["metadata"]["artist"] == "Fixture Artist" and manga_updates["metadata"]["status"] == "FINISHED"
                assert manga_updates["metadata"]["totalChapters"] is None and manga_updates["metadata"]["totalVolumes"] is None
                assert related["metadata"]["title"] == "Related Title" and "Fixture Match" in related["metadata"]["alternateTitles"]
                assert manga_baka["url"] == baka["canonical_url"]
                assert manga_baka["metadata"]["providerDetails"]["coverLargeUrl"] == "https://example.test/baka-full.jpg"
                assert manga_baka["metadata"]["providerDetails"]["genres"] == ["Fantasy"]
                assert sorted(calls) == ["mangabaka", "mangadex", "mangaupdates"], calls
                owner.request(search + "?" + query, 200)
                assert len(calls) == 3, calls
                snapshots = [json.loads(line) for line in owner.request(search + "?" + query + "&stream=true", 200).splitlines()]
                assert snapshots[0]["result"]["matches"] == [] and len(snapshots[0]["pending"]) == 4, snapshots
                assert [len(item["pending"]) for item in snapshots] == [4, 3, 2, 1, 0], snapshots
                # Embedded readings are freshly observed each time. Compare the
                # payload and grouping without the intentionally different timestamps.
                def without_observation(value):
                    if isinstance(value, dict):
                        return {k: without_observation(v) for k, v in value.items() if k != "observedAt"}
                    if isinstance(value, list):
                        return [without_observation(item) for item in value]
                    return value
                assert without_observation(snapshots[-1]["result"]) == without_observation(result), snapshots
                assert len(calls) == 3, calls
                owner.request(f"{endpoint}/mangaupdates/invalid", 400)
                assert json.loads(owner.request(f"{endpoint}/mangaupdates/{mu_id}", 200))["id"] == str(mu_id)
                assert json.loads(owner.request(f"{endpoint}/mangabaka/23", 200))["id"] == "23"
                before_optional = len(dex_cover_lookups)
                lean_path = search + "?" + urlencode({"title": "No inline artwork", "provider": "mangadex"})
                with ThreadPoolExecutor(max_workers=2) as pool:
                    lean_results = list(pool.map(lambda _: json.loads(Browser(url, owner.cookies).request(lean_path, 200)), range(2)))
                assert len(lean_search_reads) == 1, lean_search_reads
                assert lean_results[0] == lean_results[1]
                assert lean_results[0]["matches"][0]["id"] == dex_id
                assert len(dex_cover_lookups) == before_optional
                assert json.loads(owner.request(f"{endpoint}/mangadex/{dex_id}", 200))["id"] == dex_id
                assert len(dex_cover_lookups) == before_optional + 1
                exact_snapshots = [json.loads(line) for line in owner.request(search + "?" + urlencode(
                    {"title": "mangadex:" + dex_id, "stream": "true"}), 200).splitlines()]
                assert [item["pending"] for item in exact_snapshots] == [["mangadex"], []]
                assert exact_snapshots[-1]["result"]["matches"][0]["id"] == dex_id
                assert grants == ["password", "refresh_token"], grants
                assert grant_times[1] - grant_times[0] >= 2.8, grant_times
                rejected_at = next(at for auth, at in dex_request_times if auth == "Bearer fixture-a")
                retried_at = next(at for auth, at in dex_request_times if auth == "Bearer fixture-b")
                assert retried_at - rejected_at >= 2.8, dex_request_times
                owner.request(search + "?title=23", 400)
                for params, expected in (
                    ({"title": "23", "provider": "mangabaka"}, ("mangabaka", "23")),
                    ({"title": "mangadex:" + dex_id}, ("mangadex", dex_id)),
                    ({"provider": "mangaupdates", "id": str(mu_id)}, ("mangaupdates", str(mu_id))),
                ):
                    exact, = json.loads(owner.request(search + "?" + urlencode(params), 200))["matches"]
                    assert (exact["provider"], exact["id"]) == expected, exact
                owner.request(search + "?title=anilist:42", 400)
                owner.request(chapters, 404)
                owner.request(gallery, 400, method="POST", body={"url": gallery_url})
                owner.request(gallery, 400, method="POST", token=owner.csrf(),
                              body={"url": gallery_url.replace("e-hentai.org", "e-hentai.org.example.test")})
                assert "e-hentai" not in calls
                preview = json.loads(owner.request(gallery, 200, method="POST", token=owner.csrf(), body={"url": gallery_url}))
                assert preview == {"title": "Fixture Gallery", "alternateTitle": "Alternate Gallery", "category": "Doujinshi",
                    "tags": ["Parody: Example Work", "Character: Example Hero", "Artist: Example Artist",
                             "Group: Example Circle", "language:english"]}

                for _ in range(80):
                    cached, = owner.series(root_id, "?view=all")["items"]
                    if cached.get("metadataSuggestions") and not cached.get("lookupQueued"):
                        break
                    time.sleep(0.25)
                else:
                    raise AssertionError(f"Provider suggestions were not queued by Import: {cached}")
                assert cached["automaticSuggestion"]["members"][0]["provider"] == "comicinfo", cached
                assert owner.series(root_id, "?view=close")["total"] == 0, "Independent exact groups must not count as one close match"
                # Keep embedded data available manually, but exclude it from automatic close-match selection.
                remote_auto = [{**entry, "usage": "manual"} if entry["id"] == "comicinfo" else entry for entry in usage]
                owner.request(settings_endpoint, 200, method="PUT", token=owner.csrf(),
                              body={"providers": remote_auto, "mode": "combined", "combineLists": False})
                close, = owner.series(root_id, "?view=close")["items"]
                assert owner.files(root_id, "?view=close")["total"] == 1
                group = close["automaticSuggestion"]
                assert group["close"] and [item["provider"] for item in group["members"]] == ["mangabaka", "mangadex"], group
                assert group["preview"]["metadata"]["title"] == "Fixture Match"
                assert group["preview"]["metadata"]["summary"] == "Fixture series"
                assert group["preview"]["metadata"]["providerDetails"]["genres"] == ["Fantasy"], group
                cached_compose = f"{LIBRARY_ROOTS}/{root_id}/series/{series['key']}/metadata/compose"
                lead_ref = {"provider": "mangabaka", "id": "23"}
                cached_request = {"lead": lead_ref, "candidates": [{"provider": "mangadex", "id": dex_id}],
                                  "suggestionRevision": close["metadataSuggestionRevision"], "automaticOnly": True}
                owner.request(cached_compose, 409, method="POST", token=owner.csrf(),
                              body={**cached_request, "suggestionRevision": "0" * 32})
                reviewed_group = json.loads(owner.request(cached_compose, 200, method="POST", token=owner.csrf(), body=cached_request))
                assert reviewed_group["metadata"] == group["preview"]["metadata"]
                assert [cover["provider"] for cover in reviewed_group["covers"]] == ["mangabaka", "mangadex"]
                owner.request(settings_endpoint, 200, method="PUT", token=owner.csrf(),
                              body={"providers": usage, "mode": "single", "combineLists": True})
                assert not any(member["provider"] == "mangaupdates"
                               for group in cached["metadataSuggestions"] for member in group["members"]), cached
                owner.request("/api/metadata-suggestions/refresh", 202, method="POST", token=owner.csrf(),
                              body={"items": [{"rootId": root_id, "seriesKey": series["key"]}]})
                for _ in range(80):
                    refreshed, = owner.series(root_id, "?view=all")["items"]
                    if any(member["provider"] == "mangaupdates"
                           for group in refreshed.get("metadataSuggestions", []) for member in group["members"]):
                        break
                    time.sleep(0.25)
                else:
                    raise AssertionError(f"Manual refresh missed the Manual provider: {refreshed}")


                grouped = [[member["provider"] for member in group["members"]] for group in result["groups"]]
                assert grouped == [["comicinfo"], ["mangabaka", "mangadex"], ["mangaupdates"], ["mangaupdates"]], grouped

                compose = f"{LIBRARY_ROOTS}/{root_id}/series/{series['key']}/metadata/compose"
                lead = {"provider": "mangabaka", "id": "23"}
                dex_ref = {"provider": "mangadex", "id": dex_id}
                local_ref = {"provider": "comicinfo"}
                request = {"lead": lead, "candidates": [dex_ref, local_ref]}
                single = json.loads(owner.request(compose, 200, method="POST", token=owner.csrf(), body=request))
                assert single["metadata"]["title"] == "Another Title" and single["metadata"]["summary"] is None, single
                assert [(cover["provider"], cover["id"]) for cover in single["covers"]] == [("mangabaka", "23"), ("mangadex", dex_id)]
                assert single["covers"][0]["thumbnail"] == "https://cdn.mangabaka.dev/baka.jpg"
                assert single["covers"][0]["large"] is None
                combined = json.loads(owner.request(compose, 200, method="POST", token=owner.csrf(),
                    body={**request, "mode": "combined"}))
                assert combined["metadata"]["title"] == "Fixture Match" and combined["metadata"]["totalChapters"] == 12, combined
                assert combined["metadata"]["summary"] == "Fixture series" and combined["metadata"]["author"] == "Local Writer", combined
                assert combined["origins"]["title"]["source"] == "mangadex" and combined["origins"]["summary"]["source"] == "mangadex"
                assert combined["metadata"]["providerDetails"]["genres"] == ["Fantasy", "Adventure"], combined
                assert {"Another Title", "Alternate Dex"} <= set(combined["metadata"]["alternateTitles"]), combined
                assert any(item["title"] == "Alternate Dex" and item["romanized"] for item in combined["metadata"]["titleVariants"])
                first_only = json.loads(owner.request(compose, 200, method="POST", token=owner.csrf(),
                    body={**request, "mode": "combined", "combineLists": False}))
                assert first_only["metadata"]["providerDetails"]["genres"] == ["Fantasy"], first_only
                owner.request(compose, 409, method="POST", token=owner.csrf(),
                              body={"lead": lead, "candidates": [dex_ref, {"provider": "mangaupdates", "id": "5"}], "mode": "combined"})
                manual = {"lead": lead, "candidates": [{"provider": "mangaupdates", "id": "5"}],
                          "mode": "combined", "ordered": True, "combineLists": True}
                chosen = json.loads(owner.request(compose, 200, method="POST", token=owner.csrf(), body=manual))
                assert chosen["metadata"]["title"] == "Another Title" and chosen["metadata"]["artist"] == "Fixture Artist"
                owner.request(compose, 409, method="POST", token=owner.csrf(),
                              body={**manual, "candidates": [dex_ref, *manual["candidates"]]})

                partial = json.loads(owner.request(search + "?" + urlencode({"title": "Unavailable", "root": root_id,
                    "seriesKey": series["key"]}), 200))
                assert partial["matches"][0]["provider"] == "comicinfo"
                assert any(failure["provider"] == "mangabaka" and failure["retryAt"] for failure in partial["failures"])
                retry_query = {"title": "Unavailable", "root": root_id, "seriesKey": series["key"], "stream": "true"}
                original_frames = [json.loads(line) for line in owner.request(search + "?" + urlencode(retry_query), 200).splitlines()]
                continuation = original_frames[-1]["continuation"]
                retry_frames = [json.loads(line) for line in owner.request(search + "?" + urlencode(
                    {**retry_query, "provider": "mangabaka", "resume": continuation}), 200).splitlines()]
                assert [frame["pending"] for frame in retry_frames] == [["mangabaka"], []]
                assert retry_frames[0]["result"]["matches"] == original_frames[-1]["result"]["matches"]
                assert retry_frames[-1]["result"]["matches"] == original_frames[-1]["result"]["matches"]
                assert any(item["provider"] == "mangabaka" for item in retry_frames[-1]["result"]["failures"])
                owner.request(search + "?" + urlencode({**retry_query, "title": "Different query",
                    "provider": "mangabaka", "resume": continuation}), 409)
                owner.request(f"{endpoint}/mangabaka/99", 502)
                owner.request(search + "?title=Fixture&root=" + root_id, 400)
                time.sleep(4.1)

                series_url = f"{LIBRARY_ROOTS}/{root_id}/series/{series['key']}"
                links = series_url + "/provider-links"
                owner.request(links, 404)
                local_title = series_url + "/metadata/local-title"
                assert json.loads(owner.request(local_title, 200))["title"] == "Fixture Match"
                owner.request(local_title + "?published=true", 404)
                owner.request("/api/providers/metadata/anilist/42", 404)
                owner.request(series_url + "/metadata/search?title=Fixture", 404)
                owner.request(series_url + "/metadata/anilist/42", 404)
                refresh = f"{LIBRARY_ROOTS}/{root_id}/metadata-refresh"
                owner.request(refresh, 400, method="POST", token=owner.csrf(),
                              body={"mode": "all", "seriesKeys": [series["key"]], "sources": ["anilist"]})
                owner.request(settings_endpoint, 200, method="PUT", token=owner.csrf(),
                              body={"providers": [{**entry, "usage": "manual"} if entry["id"] == "anilist" else entry for entry in usage]})
                owner.request(f"{LIBRARY_ROOTS}/{root_id}", 200, method="PUT", token=owner.csrf(),
                              body={"path": root["path"], "kind": "both"})
                folder = next(item for item in owner.roots() if item["id"] == root_id)
                draft_url = f"{LIBRARY_ROOTS}/{root_id}/import-drafts"
                legacy = {"selected": "42", "drafts": {"42": {"values": {"providerId": 42, "title": "Fixture Match"}}}}
                owner.request(draft_url + "/" + series["key"], 400, method="PUT", token=owner.csrf(),
                              body={"importRevision": folder["importRevision"], "draft": legacy})
                review = json.loads(owner.request(compose, 200, method="POST", token=owner.csrf(),
                    body={"lead": {"provider": "anilist", "id": "42"}, "candidates": [], "mode": "single"}))
                values = {"title": "Fixture Match", "kind": "manga", "providerReview": review["reference"]}
                source_key = "anilist/42/single/false"
                draft = {"selected": source_key, "drafts": {source_key: {"values": values}}}
                staged = json.loads(owner.request(draft_url + "/" + series["key"], 200, method="PUT", token=owner.csrf(),
                    body={"importRevision": folder["importRevision"], "draft": draft}))
                assert json.loads(owner.request(draft_url, 200))[series["key"]] == staged
                owner.request(series_url + "/metadata", 200, method="PUT", token=owner.csrf(),
                    body={**values, "importRevision": folder["importRevision"], "draftRevision": staged["revision"],
                          "reviewFiles": series["reviewFiles"]})
                owner.request(settings_endpoint, 200, method="PUT", token=owner.csrf(), body={"providers": usage})
                def link_map(result):
                    return {link["provider"]: link["id"] for link in result}
                assert link_map(json.loads(owner.request(links, 200))) == {"anilist": "42", "myanimelist": "17"}
                details = json.loads(owner.request(series_url + "/details?published=true", 200))
                assert any(link == {"provider": "anilist", "id": "42"} for link in details["providerLinks"])
                previous_reads = (len(anilist_reads), len(baka_reads), len(dex_reads))
                link_review = series_url + "/metadata/review-provider-links?published=true"
                dex_reference = {"provider": "mangadex", "id": dex_id}
                proof = json.loads(owner.request(link_review, 200, method="POST", token=owner.csrf(),
                    body={"lead": dex_reference, "candidates": [dex_reference]}))
                assert proof["links"] == [dex_reference]
                assert (len(anilist_reads), len(baka_reads), len(dex_reads)) == (*previous_reads[:2], previous_reads[2] + 1)
                cached = json.loads(owner.request(series_url + f"/metadata/provider-values/mangadex/{dex_id}?published=true", 200))
                assert cached["metadata"] == proof["metadata"] and len(dex_reads) == previous_reads[2] + 1
                cached_values = series_url + "/metadata/provider-values"
                owner.request(settings_endpoint, 200, method="PUT", token=owner.csrf(), body={
                    "providers": [{**entry, "usage": "manual"} if entry["id"] == "anilist" else entry for entry in usage]})
                ani = json.loads(owner.request(cached_values + "/anilist/42/refresh?published=true", 200,
                    method="POST", token=owner.csrf()))
                batch_values_url = cached_values + f"?published=true&link=anilist/42&link=mangadex/{dex_id}&link=anilist/99999&link=anilist/42"
                counts = (len(anilist_reads), len(baka_reads), len(dex_reads))
                cached_values_batch = json.loads(owner.request(batch_values_url, 200))
                assert set(cached_values_batch) == {"anilist/42", f"mangadex/{dex_id}"}
                for key, expected in (("anilist/42", ani), (f"mangadex/{dex_id}", cached)):
                    entry = cached_values_batch[key]
                    assert entry.pop("reference") and expected.pop("reference")
                    assert entry == expected, key
                owner.request(cached_values + "?published=true&link=anilist", 400)
                assert counts == (len(anilist_reads), len(baka_reads), len(dex_reads))
                owner.request(settings_endpoint, 200, method="PUT", token=owner.csrf(), body={"providers": usage})
                owner.request(links, 400, method="POST", body={"provider": "mangadex", "id": dex_id})
                dex_links = json.loads(owner.request(links, 200, method="POST", token=owner.csrf(),
                    body={"provider": "mangadex", "id": dex_id}))
                assert dex_links["conflicts"] == []
                expected_ids = {"anilist": "42", "myanimelist": "17", "mangadex": dex_id,
                    "mangaupdates": str(linked_mu_id), "bookwalker": "fixture-edition", "mangadexfuture": "future-entry"}
                assert link_map(dex_links["links"]) == expected_ids
                owner.request(links, 200, method="PATCH", token=owner.csrf(),
                              body={"edits": [{"provider": "mangadex", "expected": dex_id, "id": None}]})
                owner.request(settings_endpoint, 200, method="PUT", token=owner.csrf(), body={
                    "providers": [{**entry, "usage": "disabled"} if entry["id"] == "anilist" else entry for entry in usage]})
                assert list(json.loads(owner.request(batch_values_url, 200))) == [f"mangadex/{dex_id}"]
                batch_request = {"seriesKeys": [series["key"]], "mode": "all", "sources": ["mangadex", "mangabaka", "combined"],
                                 "includeArtwork": True, "unattended": False}

                def wait_for_provider_batch(state):
                    deadline = time.monotonic() + 20
                    while time.monotonic() < deadline:
                        batch = json.loads(owner.request(refresh, 200))
                        if batch["state"] == state:
                            return batch
                        assert batch["state"] != "failed", batch
                        time.sleep(0.08)
                    raise AssertionError(batch)

                owner.request(refresh, 202, method="POST", token=owner.csrf(), body=batch_request)
                batch = wait_for_provider_batch("ready")
                assert [source["id"] for source in batch["sources"]] == batch_request["sources"]
                assert {source["id"] for source in batch["matchSources"]} == {"mangadex", "mangabaka"}
                match_url = f"{refresh}/{batch['id']}/series/{series['key']}/match"
                owner.request(match_url, 202, method="POST", token=owner.csrf(), body=dex_ref)
                batch = wait_for_provider_batch("ready")
                row, = batch["rows"]
                match = next(link for link in row["links"] if link["provider"] == "mangadex")
                assert match["id"] == dex_id and match["pending"]
                assert match["artwork"]["thumbnail"].endswith(f"/{dex_filename}.256.jpg")
                assert "mangadex" not in link_map(json.loads(owner.request(links, 200)))
                cover_field = next(field for field in row["fields"] if field["key"] == "cover")
                assert cover_field["recommended"] == "current" and cover_field["needsReview"]
                assert set(cover_field["candidates"]) == {"mangadex", "combined"}
                assert cover_field["candidates"]["combined"]["origin"]["source"] == "mangadex"
                apply_url = f"{refresh}/{batch['id']}/apply"
                selection = {"seriesKey": series["key"], "fields": {"cover": "combined"}}
                owner.request(apply_url, 409, method="POST", token=owner.csrf(), body={"selections": [selection]})
                for reference, pending in ((lead, {"mangadex", "mangabaka"}),
                                           ({**dex_ref, "id": None}, {"mangabaka"}),
                                           (dex_ref, {"mangadex", "mangabaka"})):
                    owner.request(match_url, 202, method="POST", token=owner.csrf(), body=reference)
                    staged_batch = wait_for_provider_batch("ready")
                    row, = staged_batch["rows"]
                    assert {link["provider"] for link in row["links"] if link["pending"]} == pending, staged_batch.get("error") or row
                    assert not pending.intersection(link_map(json.loads(owner.request(links, 200))))
                selection["fields"] = {"cover": "mangadex"}
                owner.request(apply_url, 202, method="POST", token=owner.csrf(), body={"selections": [{**selection, "link": True}]})
                row, = wait_for_provider_batch("complete")["rows"]
                assert row["status"] == "updated" and row["linksUpdated"] == 2 and row["fieldsUpdated"] == 1, row
                assert link_map(json.loads(owner.request(links, 200))) == {**expected_ids, "mangabaka": "23"}
                before_cover = json.loads(owner.request(series_url + "/cover-options?published=true", 200))
                assert before_cover["preferredLabel"] == "MangaDex cover"
                owner.request(links, 200, method="PATCH", token=owner.csrf(),
                              body={"edits": [{"provider": "mangadex", "expected": dex_id, "id": None},
                                              {"provider": "mangabaka", "expected": "23", "id": None}]})
                owner.request(settings_endpoint, 200, method="PUT", token=owner.csrf(), body={"providers": usage})

                artwork_review = json.loads(owner.request(compose + "?published=true", 200, method="POST",
                    token=owner.csrf(), body={"lead": dex_ref, "candidates": []}))
                staged_cover = {"title": "Fixture Match", "alternateTitles": ["fixture  match", "Different", "DIFFERENT"], "providerLinks": [
                    {"provider": "mangadex", "expected": None, "id": dex_id, "review": artwork_review["reference"]}],
                    "cover": {"kind": "provider", "source": "mangadex", "id": dex_id}}
                owner.request(series_url + "/metadata?published=true", 409, method="PUT", token=owner.csrf(),
                              body={**staged_cover, "cover": {**staged_cover["cover"], "id": chapter_id}})
                staged_result = json.loads(owner.request(series_url + "/metadata?published=true", 200,
                    method="PUT", token=owner.csrf(), body=staged_cover))
                assert staged_result["alternateTitles"] == ["Different"], staged_result
                assert link_map(json.loads(owner.request(links, 200))) == expected_ids
                cover_options = json.loads(owner.request(series_url + "/cover-options?published=true", 200))
                assert cover_options["preferredLabel"] == "MangaDex cover"
                provider_covers = series_url + "/provider-covers"
                artwork, = json.loads(owner.request(provider_covers, 200))
                assert (artwork["provider"], artwork["id"]) == ("mangadex", dex_id)
                owner.request(provider_covers, 404, method="PUT", token=owner.csrf(),
                              body={"provider": "mangadex", "id": chapter_id})
                owner.request(provider_covers, 204, method="PUT", token=owner.csrf(),
                              body={"provider": "mangadex", "id": dex_id})
                choices = json.loads(owner.request(series_url + "/cover-options?published=true", 200))
                assert choices["preferredLabel"] == "MangaDex cover", choices
                cover_check = provider_covers + f"/mangadex/{dex_id}/refresh"
                owner.request(cover_check, 400, method="POST")
                owner.request(provider_covers + f"/mangadex/{chapter_id}/refresh", 404, method="POST", token=owner.csrf())
                original_cover = owner.request(series_url + "/cover?published=true", 200)
                owner.request(cover_check, 200, method="POST", token=owner.csrf())
                assert owner.headers["X-Cover-Matches"] == "true"
                artwork_state["dex"] = synthetic_png(20, 180, 70, 1120, 2200)
                artwork_state["dex_thumb"] = synthetic_png(20, 180, 70)
                preview_cover = owner.request(cover_check, 200, method="POST", token=owner.csrf())
                approval = {"revision": owner.headers["X-Cover-Revision"], "digest": owner.headers["X-Cover-Digest"]}
                assert owner.headers["X-Cover-Matches"] == "false" and preview_cover != original_cover
                assert owner.request(dex_full, 200) == preview_cover
                assert owner.request(dex_thumb, 200) != cached_thumb
                assert owner.request(series_url + "/cover?published=true", 200) == original_cover
                artwork_state["dex"] = synthetic_png(50, 180, 70, 1120, 2200)
                owner.request(cover_check, 409, method="PUT", token=owner.csrf(), body=approval)
                latest_cover = owner.request(cover_check, 200, method="POST", token=owner.csrf())
                approval = {"revision": owner.headers["X-Cover-Revision"], "digest": owner.headers["X-Cover-Digest"]}
                owner.request(cover_check, 204, method="PUT", token=owner.csrf(), body=approval)
                assert owner.request(series_url + "/cover?published=true", 200) == latest_cover
                assert webp_dimensions(latest_cover) == (1120, 2200)
                owner.request(cover_check, 409, method="PUT", token=owner.csrf(), body=approval)
                unlinked_only = json.loads(owner.request(search + "?title=Fixture+Match&exclude=mangadex,mangaupdates", 200))
                assert [match["provider"] for match in unlinked_only["matches"]] == ["mangabaka"]

                # A shared ID keeps the previously linked work canonical, even during another review.
                # The MangaBaka read after a 429 uses the earlier cached result.
                baka_links = json.loads(owner.request(links, 200, method="POST", token=owner.csrf(),
                    body={"provider": "mangabaka", "id": "23"}))
                expected_ids.update(mangabaka="23", animeplanet="fixture-entry")
                assert link_map(baka_links["links"]) == expected_ids
                assert baka_links["conflicts"] == [{"provider": "myanimelist", "id": "99"}]
                before_progress = json.loads(owner.request(series_url + "/details?published=true", 200))
                assert before_progress["canRefreshPublicationProgress"]
                release_refresh = series_url + "/metadata/refresh-progress?published=true"
                owner.request(release_refresh, 400, method="POST")
                first_review = json.loads(owner.request(release_refresh, 202, method="POST", token=owner.csrf()))
                progress_review = json.loads(owner.request(release_refresh, 202, method="POST", token=owner.csrf()))
                assert first_review["reviewId"] != progress_review["reviewId"]
                assert json.loads(owner.request(series_url + "/details?published=true", 200))["metadata"] == before_progress["metadata"]
                batch = wait_for_provider_batch("ready")
                assert batch["id"] == progress_review["reviewId"]
                row, = batch["rows"]
                fields = {field["key"]: field for field in row["fields"]}
                assert fields.keys() <= {"status", "chapters", "volumes"}, fields
                assert {"mangabaka", "mangadex", "mangaupdates"} <= fields["status"]["candidates"].keys(), fields
                assert "volumes" not in fields, fields
                if "chapters" in fields:
                    assert set(fields["chapters"]["candidates"]) == {"mangabaka"}, fields
                assert fields["status"]["recommended"] == "current"
                selection = {"seriesKey": series["key"],
                             "fields": {key: "mangabaka" for key, field in fields.items() if "mangabaka" in field["candidates"]}}
                owner.request(f"{refresh}/{batch['id']}/apply", 202, method="POST", token=owner.csrf(),
                              body={"selections": [selection]})
                wait_for_provider_batch("complete")
                after_details = json.loads(owner.request(series_url + "/details?published=true", 200))
                after_progress = after_details["metadata"]
                assert after_progress["totalChapters"] == 12
                assert after_details["chapterSummary"]["reportedChapterCount"] == 12
                assert after_details["chapterSummary"]["reportedChapterSource"] == "mangabaka"
                assert after_progress["totalVolumes"] == before_progress["metadata"]["totalVolumes"]
                assert after_progress["status"] == "FINISHED"
                assert all(after_progress[key] == value for key, value in before_progress["metadata"].items()
                           if key not in {"totalChapters", "totalVolumes", "status"})
                assert owner.request(series_url + "/cover?published=true", 200) == latest_cover

                cache_request = {"seriesKeys": [series["key"]], "mode": "all", "sources": ["mangadex"]}
                owner.request(refresh, 202, method="POST", token=owner.csrf(), body=cache_request)
                wait_for_provider_batch("ready")
                reads = len(dex_reads)
                with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
                    cached_at, = database.execute("""
                        SELECT fetched_at FROM provider_listing_cache
                        WHERE provider = 'mangadex' AND external_id = ?
                        """, (dex_id,)).fetchone()
                owner.request(refresh, 202, method="POST", token=owner.csrf(), body=cache_request)
                batch = wait_for_provider_batch("ready")
                assert len(dex_reads) == reads
                owner.request(refresh, 202, method="POST", token=owner.csrf(), body={**cache_request, "refreshProviders": True})
                batch = wait_for_provider_batch("ready")
                assert len(dex_reads) == reads + 1
                owner.request(f"{refresh}/{batch['id']}/sources/mangadex/refresh", 202, method="POST", token=owner.csrf())
                wait_for_provider_batch("ready")
                assert len(dex_reads) == reads + 2
                disabled_dex = [{**entry, "usage": "disabled"} if entry["id"] == "mangadex" else entry for entry in usage]
                owner.request(settings_endpoint, 200, method="PUT", token=owner.csrf(), body={"providers": disabled_dex})
                disabled_review = json.loads(owner.request(refresh, 200))
                assert not disabled_review["matchSources"], disabled_review
                owner.request(f"{refresh}/{batch['id']}/sources/mangadex/refresh", 409, method="POST", token=owner.csrf())
                owner.request(refresh, 400, method="POST", token=owner.csrf(), body=cache_request)
                assert len(dex_reads) == reads + 2
                owner.request(settings_endpoint, 200, method="PUT", token=owner.csrf(), body={"providers": usage})
                with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
                    refreshed_at, = database.execute("""
                        SELECT fetched_at FROM provider_listing_cache
                        WHERE provider = 'mangadex' AND external_id = ?
                        """, (dex_id,)).fetchone()
                    assert refreshed_at > cached_at
                with ZipFile(primary / "Other Work Ch.02.cbz", "w") as archive:
                    archive.writestr("01.png", synthetic_png(91, 167, 200))
                owner.scan(root_id)
                other, = owner.series(root_id, "?view=all&search=Other+Work")["items"]
                other_url = f"{LIBRARY_ROOTS}/{root_id}/series/{other['key']}"
                owner.request(other_url + "/metadata", 200, method="PUT", token=owner.csrf(), body={"title": "Other Work"})
                other_links = other_url + "/provider-links"
                conflict = json.loads(owner.request(other_links, 409, method="POST", token=owner.csrf(), body={"provider": "mangadex", "id": dex_id}))
                assert "PROVIDER_ID_CONFLICT" in conflict["message"] and dex_id in conflict["message"], conflict
                assert json.loads(owner.request(other_links, 200)) == []
                other_review = json.loads(owner.request(other_url + "/metadata/compose?published=true", 200,
                    method="POST", token=owner.csrf(), body={"lead": {"provider": "mangaupdates", "id": "5"}, "candidates": []}))
                edited = {"providerReview": other_review["reference"], "title": "Edited local title", "kind": "manga",
                          "summary": other_review["metadata"]["summary"],
                          "staff": [{"name": "Fixture Artist", "role": "Artist"}, {"name": "Manual Writer", "role": "Story"}]}
                owner.request(series_url + "/metadata?published=true", 400, method="PUT", token=owner.csrf(), body=edited)
                other_saved = json.loads(owner.request(other_url + "/metadata?published=true", 200,
                    method="PUT", token=owner.csrf(), body=edited))
                assert other_saved["title"] == "Edited local title" and "providerId" not in other_saved
                assert {credit["name"]: credit["origin"]["source"] for credit in other_saved["staff"]} == {
                    "Fixture Artist": "mangaupdates", "Manual Writer": "manual"}
                assert link_map(json.loads(owner.request(other_links, 200))) == {"mangaupdates": "5"}
                (association_match,) = json.loads(owner.request(
                    "/api/file-associations/series?search=Edited+local+title", 200))["items"]
                assert association_match["providerLinks"] == [{"provider": "mangaupdates", "id": "5"}]
                with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
                    identities, = database.execute("SELECT field_origins FROM series_metadata WHERE title = 'Edited local title'").fetchone()
                    fields = json.loads(identities)
                    assert fields["title"]["Source"] == "manual" and fields["summary"]["Source"] == "mangaupdates", fields


                genre_items = combined["origins"]["genres"]["items"]
                assert {item["value"]: [source["source"] for source in item["sources"]] for item in genre_items} == {
                    "Fantasy": ["mangabaka", "mangadex"], "Adventure": ["mangadex"]}, genre_items
                body = {"edits": [{"provider": "mangaupdates", "id": None, "expected": "42"}]}
                owner.request(other_links, 409, method="PATCH", token=owner.csrf(), body=body)
                body["edits"][0]["expected"] = "5"
                assert json.loads(owner.request(other_links, 200, method="PATCH", token=owner.csrf(), body=body)) == []
                after_unlink = json.loads(owner.request(other_url + "/details?published=true", 200))["metadata"]
                assert after_unlink["summary"] == "Fixture summary" and len(after_unlink["staff"]) == 2
                body = {"edits": [{"provider": "mangaupdates", "id": "5", "expected": None,
                                     "review": other_review["reference"]}]}
                assert link_map(json.loads(owner.request(other_links, 200, method="PATCH", token=owner.csrf(), body=body))) == {"mangaupdates": "5"}
                owner.request(other_url + "/metadata?published=true", 200, method="PUT", token=owner.csrf(),
                              body={"title": "Updated metadata", "publicationFacts": {"format": "MANGA", "country": "JP", "startYear": 2024}})
                present = json.loads(owner.request(other_url + "/details?published=true", 200))["metadata"]
                assert present["providerDetails"]["startYear"] == 2024 and present["providerDetails"]["countryOfOrigin"] == "JP"
                original = json.loads(owner.request(other_url + "/metadata/local-title?published=true", 200))["title"]
                assert original == "Other Work"
                owner.request(other_url + "/metadata?published=true", 200, method="PUT", token=owner.csrf(),
                              body={"title": original, "clearMetadata": True})
                cleared = json.loads(owner.request(other_url + "/details?published=true", 200))["metadata"]
                assert cleared["title"] == original and cleared["summary"] is None and cleared["staff"] == []
                assert cleared["providerDetails"]["startYear"] is None and cleared["providerDetails"]["countryOfOrigin"] is None
                assert link_map(json.loads(owner.request(other_links, 200))) == {"mangaupdates": "5"}

                # A status-only source participates in publication-summary refresh
                # without replacing any other metadata or inventing counts.
                owner.request(other_url + "/metadata?published=true", 200, method="PUT", token=owner.csrf(),
                              body={"title": original, "status": "RELEASING", "totalChapters": 19, "totalVolumes": 4})
                before_summary = json.loads(owner.request(other_url + "/details?published=true", 200))["metadata"]
                owner.request(other_url + "/metadata/refresh-progress?published=true", 409, method="POST", token=owner.csrf())
                active_review = wait_for_provider_batch("ready")
                (active_row,) = active_review["rows"]
                assert active_row["seriesKey"] == series["key"]
                owner.request(f"{refresh}/{active_review['id']}/apply", 202, method="POST", token=owner.csrf(),
                              body={"selections": [{"seriesKey": series["key"], "fields": {"status": "mangadex"}}]})
                wait_for_provider_batch("complete")
                summary_review = json.loads(owner.request(other_url + "/metadata/refresh-progress?published=true", 202,
                                                         method="POST", token=owner.csrf()))
                batch = wait_for_provider_batch("ready")
                assert batch["id"] == summary_review["reviewId"]
                (status_field,) = batch["rows"][0]["fields"]
                assert status_field["key"] == "status" and status_field["current"]["origin"]["source"] == "manual"
                assert status_field["recommended"] == "current" and status_field["needsReview"]
                assert json.loads(owner.request(other_url + "/details?published=true", 200))["metadata"] == before_summary
                owner.request(f"{refresh}/{batch['id']}/apply", 202, method="POST", token=owner.csrf(),
                              body={"selections": [{"seriesKey": other["key"], "fields": {"status": "mangaupdates"}}]})
                wait_for_provider_batch("complete")
                after_summary = json.loads(owner.request(other_url + "/details?published=true", 200))["metadata"]
                assert after_summary["status"] == "FINISHED"
                assert after_summary["totalChapters"] == 19 and after_summary["totalVolumes"] == 4
                assert after_summary["title"] == before_summary["title"]
                assert after_summary["summary"] == before_summary["summary"]

            with start_app(executable, data, primary.parent, password, metadata_service=provider_url + "/graphql",
                           provider_service=provider_url, mangadex_credentials=credentials) as url:
                wait_for_server(url)
                owner = Browser(url)
                owner.sign_in(password)
                assert json.loads(owner.request(settings_endpoint, 200)) == saved
                assert link_map(json.loads(owner.request(links, 200))) == expected_ids

                # New process: no in-memory full listing cache. Publication
                # summaries use the smaller Baka and Dex paths and the linked
                # MangaUpdates listing; none of them fetch artwork.
                summary_reads.clear()
                before_cover_lookups = len(dex_cover_lookups)
                before_artwork_reads = len(cover_reads)
                before_summary = json.loads(owner.request(series_url + "/details?published=true", 200))["metadata"]
                cold_review = json.loads(owner.request(release_refresh, 202, method="POST", token=owner.csrf()))
                assert sorted(summary_reads) == ["mangabaka", "mangadex", "mangaupdates"], summary_reads
                assert len(dex_cover_lookups) == before_cover_lookups
                assert len(cover_reads) == before_artwork_reads
                cold_batch = wait_for_provider_batch("ready")
                assert cold_batch["id"] == cold_review["reviewId"]
                assert all(field["key"] in {"status", "chapters", "volumes"} for row in cold_batch["rows"] for field in row["fields"])
                assert json.loads(owner.request(series_url + "/details?published=true", 200))["metadata"] == before_summary

                all_covers_url = provider_covers + "/refresh"
                owner.request(all_covers_url, 400, method="POST")
                artwork_state["baka"] = synthetic_png(30, 150, 185, 100, 150)
                updated_covers = json.loads(owner.request(all_covers_url, 200, method="POST", token=owner.csrf()))
                assert updated_covers["unavailable"] == ["mangaupdates"], updated_covers
                refreshed_baka, refreshed_dex = updated_covers["covers"]
                assert refreshed_baka["cover"]["provider"] == "mangabaka" and not refreshed_baka["matches"]
                assert refreshed_dex["cover"]["provider"] == "mangadex" and refreshed_dex["matches"]
                assert webp_dimensions(owner.request(baka_thumb, 200)) == (100, 150)
                assert owner.request(series_url + "/cover?published=true", 200) == latest_cover
                approval = {key: refreshed_baka[key] for key in ("revision", "digest")}
                owner.request(provider_covers + "/mangabaka/23/refresh", 204, method="PUT", token=owner.csrf(), body=approval)
                assert owner.request(series_url + "/cover?published=true", 200) == owner.request(baka_thumb, 200)

                # A CDN cooldown must not consume cached artwork or block another host.
                warm = owner.request(dex_thumb, 200)
                before = len(cover_reads)
                assert owner.request(dex_thumb + "&action=true", 200) == warm
                assert len(cover_reads) == before
                busy_cover = relay(f"https://uploads.mangadex.org/covers/{dex_id}/busy.jpg")
                blocked_cover = relay(f"https://uploads.mangadex.org/covers/{dex_id}/blocked.jpg")
                failure = json.loads(owner.request(busy_cover + "&action=true", 502))
                assert failure["kind"] == "rate-limited" and failure["retryAt"], failure
                assert owner.headers["Retry-After"] and owner.headers["Cache-Control"] == "no-store"
                count = len(cover_reads)
                failure = json.loads(owner.request(blocked_cover, 502))
                assert failure["kind"] == "rate-limited" and failure["retryAt"], failure
                assert len(cover_reads) == count, cover_reads
                assert owner.request(dex_thumb, 200) == warm
                owner.request(relay("https://cdn.mangabaka.dev/baka-other.jpg"), 200)
                assert len(cover_reads) == count + 1, cover_reads

            legacy = [entry for entry in entries if entry["id"] in {"anilist", "comicinfo", "mangabaka", "mangaupdates"}]
            with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
                database.execute("UPDATE library_settings SET metadata_providers = ? WHERE singleton = 1;",
                                 (json.dumps([{"Id": entry["id"], "Enabled": entry["enabled"]} for entry in legacy]),))
                database.commit()
            with start_app(executable, data, primary.parent, password, provider_service=provider_url) as url:
                wait_for_server(url)
                owner = Browser(url)
                owner.sign_in(password)
                upgraded = json.loads(owner.request(settings_endpoint, 200))["providers"]
                assert [(entry["id"], entry["enabled"]) for entry in upgraded] == [
                    *((entry["id"], entry["enabled"]) for entry in legacy), ("mangadex", False), ("e-hentai", False)]
        finally:
            provider.shutdown()
            thread.join()


def verify_existing_intake_match(executable, fixture):
    media = fixture / "existing-match-media"
    series_folder = media / "primary" / "Existing Match"
    series_folder.mkdir(parents=True)
    (media / "archive").mkdir()
    with ZipFile(series_folder / "Existing Match Ch.1.cbz", "w") as book:
        book.writestr("001.png", synthetic_png(1, 30, 40))

    data = fixture / "existing-match-data"
    password = uuid4().hex
    with start_app(executable, data, media, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        folder = next(folder for folder in owner.roots() if Path(folder["path"]).samefile(media / "primary"))
        root = folder["id"]
        owner.request(f"{LIBRARY_ROOTS}/{root}", 200, method="PUT", token=owner.csrf(),
                      body={"path": folder["path"], "kind": "both"})
        settings = "/api/providers/metadata/settings"
        providers = json.loads(owner.request(settings, 200))["providers"]
        owner.request(settings, 200, method="PUT", token=owner.csrf(),
                      body={"providers": [{"id": provider["id"], "usage": "disabled"} for provider in providers]})
        owner.scan(root)
        (series,) = owner.series(root, "?view=pending")["items"]
        key = series["key"]
        base = f"{LIBRARY_ROOTS}/{root}/series/{key}"
        owner.request(base + "/metadata", 200, method="PUT", token=owner.csrf(),
                      body={"reviewFiles": series["reviewFiles"], "title": "Saved Title", "summary": "Saved summary",
                            "alternateTitles": ["Saved Alias", "Another Alias", "Embedded Title Missing", "Embedded Title Conflict"], "kind": "manga"})
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
            (work,) = database.execute("SELECT id FROM series_metadata WHERE title = 'Saved Title'").fetchone()
            database.execute("INSERT INTO series_metadata_provider (series_id, provider, external_id) VALUES (?, 'anilist', '934')", (work,))

        for chapter in (2, 3):
            loose = series_folder / f"Chapter {chapter}"
            loose.mkdir()
            for page in range(2):
                (loose / f"{page:03}.png").write_bytes(synthetic_png(chapter * 2 + page, 30, 40))
        scanned = owner.scan(root)
        (pending,) = owner.series(root, "?view=pending")["items"]
        assert pending["hasMetadata"] and pending["existingMatchId"] == work, pending
        assert pending["savedProviderLinks"] == [{"provider": "anilist", "id": "934"}], pending
        assert len(pending["pendingMatchFiles"]) == 2, pending
        request = {"metadataId": work, "reviewFiles": pending["pendingMatchFiles"], "importRevision": scanned["importRevision"]}
        endpoint = base + "/association/confirm-match"
        mixed = request["reviewFiles"] + [{"fileId": uuid4().hex, "contentId": uuid4().hex}]
        error = json.loads(owner.request(endpoint, 409, method="POST", token=owner.csrf(), body=dict(request, reviewFiles=mixed)))
        assert "REVIEWED_FILES_CHANGED" in error["message"] and mixed[-1]["fileId"] in error["message"], error
        assert owner.files(root, "?view=library")["total"] == 1
        owner.request(endpoint, 204, method="POST", token=owner.csrf(), body=request)
        published = owner.files(root, "?view=library")["items"]
        assert len(published) == 3 and sum(file["extension"] == "images" for file in published) == 2, published
        assert owner.series(root, "?view=pending")["total"] == 0
        details = json.loads(owner.request(base + "/details?published=true", 200))
        assert (details["metadata"]["title"], details["metadata"]["summary"]) == ("Saved Title", "Saved summary")
        assert json.loads(owner.request(base + "/provider-links?published=true", 200))[0]["id"] == "934"

        # A differently named chapter/volume group in a different root must
        # suggest the saved work, not a provider candidate or a new series.
        archive_folder = next(folder for folder in owner.roots() if Path(folder["path"]).samefile(media / "archive"))
        archive_root = archive_folder["id"]
        archive_url = f"{LIBRARY_ROOTS}/{archive_root}"
        owner.request(archive_url, 200, method="PUT", token=owner.csrf(),
                      body={"path": archive_folder["path"], "kind": "both"})
        alias_folder = media / "archive" / "Saved Alias"
        alias_folder.mkdir()
        for index, name in enumerate(("Saved Alias Ch.4.cbz", "Saved Alias Vol.2.cbz")):
            with ZipFile(alias_folder / name, "w") as book:
                book.writestr("001.png", synthetic_png(40 + index, 31, 47))
        archive_scan = owner.scan(archive_root)
        (alias,) = owner.series(archive_root, "?view=pending")["items"]
        assert not alias["hasMetadata"] and alias["existingMatchId"] == work, alias
        assert len(alias["reviewFiles"]) == 2, alias
        assert alias["libraryMatches"][0]["id"] == work and alias["libraryMatches"][0]["preferred"], alias
        assert alias["libraryMatches"][0]["rootId"] == root
        assert owner.files(archive_root, "?view=library")["total"] == 0
        queue_url = f"/api/metadata-suggestions?root={archive_root}"
        queued = json.loads(owner.request(queue_url, 200))
        (queued_alias,) = [item for item in queued["items"] if item["seriesKey"] == alias["key"]]
        assert queued_alias["libraryMatches"][0]["id"] == work
        assert not queued_alias["queued"], queued_alias
        tag = owner.headers["ETag"]
        assert not owner.request(queue_url, 304, headers={"If-None-Match": tag})
        assert owner.headers["ETag"] == tag
        Browser(url).request(queue_url, 401, headers={"If-None-Match": tag})
        filtered = json.loads(owner.request(queue_url + "&search=unrelated-filter", 200, headers={"If-None-Match": tag}))
        assert filtered["total"] == 0
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
            database.execute("UPDATE series_metadata SET title = 'Revised Library Title' WHERE id = ?", (work,))
        (renamed,) = json.loads(owner.request(queue_url, 200, headers={"If-None-Match": tag}))["items"]
        assert renamed["libraryMatches"][0]["title"] == "Revised Library Title"
        renamed_tag = owner.headers["ETag"]
        assert renamed_tag != tag and renamed["revision"] == queued_alias["revision"]
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
            database.execute("UPDATE series_metadata SET title = 'Saved Title' WHERE id = ?", (work,))
        assert not owner.request(queue_url, 304, headers={"If-None-Match": tag})
        search = json.loads(owner.request("/api/file-associations/series?publishedOnly=true&search=anilist%3A934", 200))
        assert search["total"] == 1 and search["items"][0]["id"] == work, search

        alias_url = archive_url + "/series/" + alias["key"]
        def validate(url, published, ids):
            return json.loads(owner.request(url + "/provider-links/validate?published=" + str(published).lower(), 200,
                                            method="POST", token=owner.csrf(),
                                            body=[{"provider": "anilist", "id": value} for value in ids]))
        statuses = validate(alias_url, False, ["934", "935"])
        statuses = {item["id"]: item for item in statuses}
        assert statuses["934"]["status"] == "ownedElsewhere", statuses
        assert statuses["934"]["ownerId"] == work and statuses["934"]["ownerTitle"] == "Saved Title"
        assert statuses["934"]["ownerLocation"].startswith("Library")
        assert statuses["935"]["status"] == "available"
        assert {item["id"]: item["status"] for item in validate(base, True, ["934", "935"])} == {
            "934": "linked", "935": "replacement"}

        # Select only one file. A stale or missing draft revision must not
        # publish either file or consume the newly created draft.
        draft_url = archive_url + "/import-drafts/" + alias["key"]
        draft = json.loads(owner.request(draft_url, 200, method="PUT", token=owner.csrf(),
            body={"importRevision": archive_scan["importRevision"],
                  "draft": {"selected": None, "drafts": {}}}))
        (draft_row,) = json.loads(owner.request(queue_url, 200, headers={"If-None-Match": tag}))["items"]
        assert draft_row["draftRevision"] == draft["revision"]
        request = {"metadataId": work, "reviewFiles": alias["reviewFiles"][:1],
                   "importRevision": archive_scan["importRevision"], "selectLibraryWork": True}
        endpoint = alias_url + "/association/confirm-match"
        error = json.loads(owner.request(endpoint, 409, method="POST", token=owner.csrf(), body=request))
        assert "DRAFT_REVISION_CHANGED" in error["message"], error
        request["draftRevision"] = draft["revision"]
        error = json.loads(owner.request(endpoint, 409, method="POST", token=owner.csrf(),
            body=dict(request, importRevision=request["importRevision"] - 1)))
        assert "IMPORT_REVISION_CHANGED" in error["message"], error
        assert owner.files(archive_root, "?view=library")["total"] == 0

        owner.request(base + "/cover-upload?published=true", 204, method="PUT", token=owner.csrf(),
                      body=synthetic_png(75, 31, 47))
        cover_before = owner.request(base + "/cover", 200)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            saved_before = database.execute("SELECT * FROM series_metadata WHERE id = ?", (work,)).fetchone()
            links_before = database.execute("SELECT * FROM series_metadata_provider WHERE series_id = ?", (work,)).fetchall()
        owner.request(endpoint, 204, method="POST", token=owner.csrf(), body=request)
        assert owner.files(archive_root, "?view=library")["total"] == 1
        (remaining,) = owner.series(archive_root, "?view=pending")["items"]
        assert remaining["existingMatchId"] == work and len(remaining["pendingMatchFiles"]) == 1, remaining
        revision = next(folder["importRevision"] for folder in owner.roots() if folder["id"] == archive_root)
        owner.request(endpoint, 204, method="POST", token=owner.csrf(),
            body={"metadataId": work, "reviewFiles": remaining["pendingMatchFiles"], "importRevision": revision})
        assert owner.files(archive_root, "?view=library")["total"] == 2
        assert owner.series(archive_root, "?view=pending")["total"] == 0

        # Grouping uses the same attachment operation after file/numbering review.
        for index, name in enumerate(("Another Alias Ch.8.cbz", "Unrelated Label Ch.9.cbz")):
            with ZipFile(media / "archive" / name, "w") as book:
                book.writestr("001.png", synthetic_png(80 + index, 31, 47))
        owner.scan(archive_root)
        groups = owner.series(archive_root, "?view=pending")["items"]
        assert len(groups) == 2, groups
        owner.request(archive_url + "/group-series", 204, method="POST", token=owner.csrf(), body={
            "seriesKeys": [item["key"] for item in groups], "title": "Saved Title", "kind": "manga",
            "libraryWorkId": work, "confirm": True,
            "reviewFiles": [{"seriesKey": item["key"], **file} for item in groups for file in item["reviewFiles"]]})
        assert owner.files(archive_root, "?view=library")["total"] == 4
        assert owner.series(archive_root, "?view=pending")["total"] == 0
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
            assert database.execute("SELECT * FROM series_metadata WHERE id = ?", (work,)).fetchone() == saved_before
            assert database.execute("SELECT * FROM series_metadata_provider WHERE series_id = ?", (work,)).fetchall() == links_before
        assert owner.request(base + "/cover", 200) == cover_before

        # Embedded creator evidence without a series title is neutral. A real
        # conflicting title must still prevent an automatic preferred match.
        owner.request(settings, 200, method="PUT", token=owner.csrf(),
                      body={"providers": [{"id": provider["id"], "usage": "automatic" if provider["id"] == "comicinfo" else "disabled"}
                                          for provider in providers]})
        for index, (name, embedded) in enumerate((
            ("Embedded Title Missing", "<Writer>Local Writer</Writer>"),
            ("Embedded Title Conflict", "<Series>Unrelated Embedded Work</Series><Writer>Local Writer</Writer>"),
        )):
            with ZipFile(media / "archive" / f"{name} Ch.1.cbz", "w") as book:
                book.writestr("001.png", synthetic_png(110 + index, 31, 47))
                book.writestr("ComicInfo.xml", "<ComicInfo>" + embedded + "</ComicInfo>")
        owner.scan(archive_root)
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            rows = json.loads(owner.request(f"/api/metadata-suggestions?root={archive_root}", 200))["items"]
            if len(rows) == 2 and all(row["lookupComplete"] and not row["queued"] for row in rows):
                break
            time.sleep(0.25)
        else:
            raise AssertionError(f"Embedded metadata queue did not settle: {rows}")
        by_title = {row["title"]: row for row in rows}
        missing = by_title["Embedded Title Missing"]
        conflict = by_title["Embedded Title Conflict"]
        assert missing["libraryMatches"][0]["id"] == work and missing["libraryMatches"][0]["preferred"], missing
        assert conflict["libraryMatches"][0]["id"] == work and not conflict["libraryMatches"][0]["preferred"], conflict
        import_matches = {item["title"]: item["libraryMatches"] for item in owner.series(archive_root, "?view=pending")["items"]}
        assert import_matches == {item["title"]: item["libraryMatches"] for item in rows}
        assert owner.files(archive_root, "?view=library")["total"] == 4

        def set_match_providers(automatic):
            owner.request(settings, 200, method="PUT", token=owner.csrf(),
                          body={"providers": [{"id": provider["id"], "usage": "automatic" if provider["id"] == automatic else "disabled"}
                                              for provider in providers]})

        # A one-row Import page still needs matches from other roots, including
        # canonical aliases and ownership conflicts with unpublished works.
        set_match_providers(None)
        alias_title, sibling_title, canonical_title, conflict_title = (
            "Page Match Alias", "Page Match Alias Sibling", "Page Match Canonical", "Page Match Conflict")
        for index, title in enumerate((alias_title, sibling_title, canonical_title, conflict_title)):
            with ZipFile(media / "archive" / f"{title} Ch.1.cbz", "w") as book:
                book.writestr("001.png", synthetic_png(150 + index, 31, 47))
        owner.scan(archive_root)

        def match_page(offset):
            page = owner.series(archive_root, f"?view=pending&search=Page+Match&limit=1&offset={offset}")
            assert page["total"] == 4, page
            item, = page["items"]
            return item

        import_keys = {row["title"]: row["key"] for row in (match_page(i) for i in range(4))}
        set_match_providers("anilist")
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
            # Only the minimum title of the published file group is its alias.
            database.execute("UPDATE library_file SET series_title = ? WHERE root_id = ? AND series_key = ?",
                             (alias_title, root.upper(), key))
            database.execute("UPDATE library_file SET series_title = ? WHERE id = ?", (sibling_title, published[0]["id"]))
            canonical = database.execute("SELECT work_id FROM catalog_work_alias WHERE work_key = ?", (work,)).fetchone()
            if canonical is None:
                canonical = (uuid4().hex,)
                database.execute("INSERT INTO catalog_work(id, first_key) VALUES (?, ?)", (canonical[0], work))
                database.execute("INSERT INTO catalog_work_alias(work_key, work_id) VALUES (?, ?)", (work, canonical[0]))
            database.execute("""INSERT INTO catalog_work_alias(work_key, work_id) VALUES (?, ?)
                                ON CONFLICT(work_key) DO UPDATE SET work_id = excluded.work_id""",
                             (archive_root.lower() + "/" + import_keys[canonical_title], canonical[0]))
            unpublished = uuid4().hex
            database.execute("""INSERT INTO series_metadata(id, series_key, title, kind, updated_at)
                                VALUES (?, ?, 'Unpublished owner', 'manga', '2026-12-15')""", (unpublished, unpublished))
            database.execute("""INSERT INTO series_metadata_provider(series_id, provider, external_id)
                                VALUES (?, 'mangaupdates', '565555')""", (unpublished,))
            proposal = [{"RankedMatch": {"Provider": "anilist", "Id": "934", "Metadata": {"Title": conflict_title, "Kind": "manga"},
                                        "Origin": {"Source": "anilist"}, "Upstream": {"mangaupdates": {"Id": "565555"}}}}]
            database.execute("""INSERT INTO metadata_suggestion(series_key, title, revision, queued, requested_at, candidates)
                                VALUES (?, ?, ?, 0, 0, ?) ON CONFLICT(series_key) DO UPDATE
                                SET queued = 0, candidates = excluded.candidates, lookup_failed = 0""",
                             (import_keys[conflict_title], conflict_title, uuid4().hex, json.dumps(proposal)))

        found_alias, ignored_sibling, found_canonical, found_conflict = (match_page(i) for i in range(4))
        assert found_alias["existingMatchId"] == work and found_alias["libraryMatches"][0]["evidence"] == "Matching saved or local title"
        assert not ignored_sibling.get("libraryMatches"), ignored_sibling
        assert found_canonical["existingMatchId"] == work and found_canonical["libraryMatches"][0]["evidence"] == "Known work identity"
        assert found_conflict["libraryMatches"][0]["id"] == work and not found_conflict["libraryMatches"][0]["preferred"], found_conflict
        assert "existingMatchId" not in found_conflict
        with closing(sqlite3.connect(data / "organizer.sqlite")) as database, database:
            database.execute("DELETE FROM series_metadata_provider WHERE series_id = ?", (unpublished,))
        resolved = match_page(3)
        assert resolved["existingMatchId"] == work and resolved["libraryMatches"][0]["evidence"] == "Matching provider identity", resolved


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", required=True, type=Path, help="published executable")
    executable = str(parser.parse_args().app.resolve())
    with TemporaryDirectory(prefix="yomifold-metadata-") as directory:
        fixture = Path(directory)
        for check in (
            verify_external_metadata,
            verify_metadata_providers,
            verify_existing_intake_match,
            verify_metadata_queue,
            verify_metadata_queue_wake,
        ):
            timed_check(check.__name__, check, executable, fixture)
    print("Passed metadata editing, provider lookups, Library matches, and the metadata queue")


if __name__ == "__main__":
    run_with_ci_error_report(main)
