"""Opt-in owner acceptance on disposable data and a packaged server only."""
import hashlib
import os
from pathlib import Path
import secrets
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error

from native_extension_repository_smoke import Client

URL = "https://raw.githubusercontent.com/keiyoushi/extensions/repo/index.pb"
SIGNER = "9add655a78e96c4ec7a53ef89dccb557cb5d767489fac5e785d671a5a75d4da2"
PACKAGE = "eu.kanade.tachiyomi.extension.all.peppercarrot"


def installed_factory(client, repo, test):
    package = "eu.kanade.tachiyomi.extension.all.mangadex"
    digest = "2861e4d1407dd697ba016af584b0a0b846a524e7d8f20948e2237bd87af55d04"
    client.write("/install", {"repositoryId": repo["id"], "packageName": package,
                              "versionCode": 106009, "signer": SIGNER})
    path = Path(test) / "native-extension-artifacts" / (digest + ".apk")
    if path.stat().st_size != 118194:
        raise ValueError("Unexpected installed factory size")
    apk = path.read_bytes()
    if hashlib.sha256(apk).hexdigest() != digest:
        raise ValueError("Installed factory revision changed")
    if sys.argv[2:] == ["--preview"]:
        preview(client, path)
        return
    if any(row["identity"]["package"] == package for row in client.state("/sources")["sources"]):
        raise ValueError("Unqualified factory exposed by packaged server")
    with Path("stock-inputs/installed.apk").open("xb") as target:
        target.write(apk)


def reject_replacement(client, path, request):
    original = path.read_bytes()
    changed = bytes([original[0] ^ 1]) + original[1:]
    try:
        path.write_bytes(changed)
        client.write("/browse", request, status=409)
    finally:
        path.write_bytes(original)


def preview(client, path):
    rows = client.state("/sources")["sources"]
    sources = {row["language"]: row for row in rows}
    assert len(rows) == 2 and set(sources) == {"en", "fr"}
    for language, expected_id in (("en", "2499283573021220255"), ("fr", "4505830566611664829")):
        row = sources[language]
        assert row["preview"] and row["isolated"] and row["executionNotice"] and not row["directReading"]
        assert row["identity"]["sourceId"] == expected_id and row["statusOptions"] == ["ongoing", "completed"]
        title = "Yomifold" if language == "en" else "Yomifold caf\u00e9 & tea + 1"
        request = dict(identity=row["identity"], mode="search", query=title, status="ongoing", page=1)
        client.write("/browse", request, status=400)
        request["runIsolated"] = True
        reject_replacement(client, path, request)
        for field in ("signer", "sourceId", "packageSha256"):
            client.write("/browse", dict(request, identity={**row["identity"], field: "0"*64}), status=409)
        client.write("/browse", dict(request, status="unknown"), status=400)
        seen = set()
        for page in (1, 2):
            result = client.write("/browse", dict(request, page=page))
            assert result["status"] == "Success" and result["hasNext"] == (page == 1), result["status"]
            expected = [f"Sample {i:02d}" for i in range(20)] if page == 1 else ["Second page"]
            assert [hit["title"] for hit in result["hits"]] == expected
            for hit in result["hits"]:
                assert not hit["reviewable"] and hit["remoteId"] not in seen and hit["selection"] == "00000000-0000-0000-0000-000000000000"
                seen.add(hit["remoteId"])
        assert len(seen) == 21
        for mode in ("popular", "latest"):
            result = client.write("/browse", dict(identity=row["identity"], mode=mode, page=1, runIsolated=True))
            assert result["status"] == "Success" and result["hits"][0]["title"] == "Generated sample"
    generated = result["hits"][0]
    assert not generated["reviewable"]
    client.write("/review", {"selection": generated["selection"], "query": "Generated"}, status=409)
    client.write("/series", {"selection": generated["selection"], "confirmNew": True}, status=409)
    live = dict(identity=sources["en"]["identity"], mode="search", query="Ubunchu", page=1, runIsolated=True)
    empty = client.write("/browse", dict(live, status="ongoing"))
    assert empty["status"] == "Success" and not empty["hasNext"] and empty["hits"] == [], empty["status"]
    assert not client.state("/series")["items"]
    result = client.write("/browse", live)
    assert result["status"] == "Success" and not result["hasNext"]
    hit, = result["hits"]
    assert hit["title"] == "Ubunchu!" and hit["remoteId"] == "a6bfedbc-9846-4a97-9fcb-77a426d978e6"
    assert not client.state("/series")["items"]
    assert hit["reviewable"] and hit["metadata"]["originalLanguage"] == "ja"
    selection = hit["selection"]
    assert not client.write("/review", {"selection": selection, "query": hit["title"]})
    client.write("/series", {"selection": selection, "confirmNew": False}, status=400)
    assert not client.state("/series")["items"]
    review = {"selection": selection, "confirmNew": True,
              "edited": {"title": hit["title"], "kind": "manga", "summary": "Owner reviewed"}}
    work = client.write("/series", review)["workId"]
    client.write("/series", review, status=409)
    client.write("/link", {"selection": selection, "workId": work})
    item, = client.state("/series")["items"]
    assert (item["workId"], item["sourceId"], item["remoteId"]) == (work, live["identity"]["sourceId"], hit["remoteId"])
    french = dict(live, identity=sources["fr"]["identity"], status="completed")
    filtered = client.write("/browse", french)
    alternate, = filtered["hits"]
    assert filtered["status"] == "Success" and not filtered["hasNext"]
    assert alternate["reviewable"] and not alternate["linked"] and alternate["metadata"]["status"] == "completed"
    assert alternate["remoteId"] == hit["remoteId"] and alternate["selection"] != selection
    second = alternate["selection"]
    matches = client.write("/review", {"selection": second, "query": hit["title"]})
    assert [match["workId"] for match in matches] == [work]
    client.write("/series", dict(review, selection=second), status=409)
    for _ in range(2):
        client.write("/link", {"selection": second, "workId": work})
    links = client.state("/series")["items"]
    assert len(links) == 2 and {link["sourceId"] for link in links} == {row["identity"]["sourceId"] for row in rows}
    assert all(link["remoteId"] == hit["remoteId"] and link["workId"] == work for link in links)
    client.write("/settings", {"enabled": False})
    library = "/api/library/roots/00000000-0000-0000-0000-000000000000/series?view=library&linkedWorks=true"
    saved = client.request(library + "&search=Ubunchu")
    assert saved["total"] == 1 and saved["items"][0]["sourceWork"] == work
    assert client.state("/series?work=" + work)["summary"] == "Owner reviewed"
    print("Approved live review persisted exactly one canonical work. Generated hits rejected.")


def exercise(client, password, test):
    client.login(password)
    assert not client.state()["enabled"]
    client.write("/settings", {"enabled": True})
    info = client.write("/repositories/inspect", {"url": URL})
    assert info["signer"] == SIGNER and info["url"] == URL
    client.write("/repositories", {"url": URL, "signer": SIGNER})
    repo, = client.state()["repositories"]
    if sys.argv[2:] in (["--factory"], ["--preview"]):
        installed_factory(client, repo, test)
        return
    client.write("/install", {"repositoryId": repo["id"], "packageName": PACKAGE,
                               "versionCode": 106002, "signer": SIGNER})
    source, = client.state("/sources")["sources"]
    assert source["isolated"] and source["modes"]["popular"]
    assert not any(source["modes"][m] for m in ("latest", "search", "filters"))
    identity = source["identity"]
    assert identity["package"] == PACKAGE and identity["signer"] == SIGNER
    request = {"identity": identity, "mode": "popular", "page": 1}
    client.write("/browse", request, status=400)
    request["runIsolated"] = True
    for mode in ("latest", "search"):
        client.write("/browse", dict(request, mode=mode), status=400)
    for field in ("signer", "sourceId", "packageSha256"):
        client.write("/browse", dict(request, identity={**identity, field: "0"*64}), status=409)
    path = Path(test) / "native-extension-artifacts" / (identity["packageSha256"] + ".apk")
    reject_replacement(client, path, request)
    result = client.write("/browse", request)
    assert result["status"] == "Success", result["status"]
    assert [(h["remoteId"], h["title"], h["linked"]) for h in result["hits"]] == [
        ("en", "Pepper&Carrot", False), ("fr", "Pepper&Carrot (FR)", False)]
    english, french = result["hits"]
    assert english["language"] == "en" and french["language"] == "fr"
    # Read before review, with no caller-supplied path or destination.
    pick = {"selection": english["selection"]}
    client.request("/api/extensions/direct", 400, method="POST", payload=pick)
    rows = client.write("/direct", pick)["chapters"]
    assert 1 <= len(rows) <= 100 and "Potion of Flight" in rows[-1]["title"]
    chapter = rows[-1]["id"]
    client.write("/direct", {"selection": french["selection"], "chapter": chapter}, status=409)
    opened = client.write("/direct", dict(pick, chapter=chapter))
    assert len(opened["sizes"]) == 6 and all(0 < s["width"]*s["height"] <= 12000000 for s in opened["sizes"])
    session = "/api/extensions/direct/" + opened["session"]
    Client(client.base).request(session + "/0", 401)
    client.request(session + "/6", 410)
    assert client.request(session + "/0").startswith(bytes([255, 216]))
    assert not client.state("/series")["items"]
    review = {"selection": english["selection"], "confirmNew": True,
              "edited": {"title": english["title"], "kind": "manga", "summary": "Owner-reviewed metadata"}}
    created = client.write("/series", review)
    client.write("/series", review, status=409)
    matches = client.write("/review", {"selection": french["selection"], "query": english["title"]})
    assert [m["workId"] for m in matches] == [created["workId"]]
    link = {"selection": french["selection"], "workId": created["workId"]}
    client.write("/link", link)
    client.write("/link", link)
    assert len(client.state("/series")["items"]) == 2
    client.write("/settings", {"enabled": False})
    client.request(session + "/0", 410)
    library = "/api/library/roots/00000000-0000-0000-0000-000000000000/series?view=library&linkedWorks=true"
    saved = client.request(library + "&includeReading=true&search=Pepper")
    assert saved["total"] == 1 and saved["items"][0]["sourceWork"] == created["workId"]
    assert saved["items"][0]["fileCount"] == 0 and saved["items"][0]["title"] == english["title"]
    assert client.request(library + "&search=nonmatching")["total"] == 0
    assert client.request(library + "&coverOnly=true")["total"] == 0
    details = client.state("/series?work=" + created["workId"])
    assert len(details["items"]) == 2 and details["summary"] == "Owner-reviewed metadata"
    assert not client.state("/sources")["sources"]
    client.write("/browse", request, status=403)
    print("Packaged signed Popular passed with live metadata and owner consent, capability and revision controls.")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(dir=Path.cwd()) as test, socket.socket() as port:
        port.bind(("127.0.0.1", 0))
        url = f"http://127.0.0.1:{port.getsockname()[1]}"
        port.close()
        password = secrets.token_hex(24)
        env = dict(os.environ, ASPNETCORE_URLS=url, MANGA_ORGANIZER_BOOTSTRAP_PASSWORD=password,
                   MANGA_ORGANIZER_DATA_DIR=test)
        env.pop("YOMIFOLD_NATIVE_REPOSITORIES_ENABLED", None)
        server = Path(sys.argv[1]).resolve(strict=True)
        cmd = ["dotnet", server] if server.suffix == ".dll" else [server]
        child = subprocess.Popen(cmd, cwd=server.parent, env=env, stdout=subprocess.DEVNULL)
        try:
            client = Client(url)
            for _ in range(150):
                if child.poll() is not None:
                    raise RuntimeError("Candidate exited")
                try:
                    client.csrf()
                    break
                except urllib.error.URLError:
                    time.sleep(.2)
            else:
                raise TimeoutError()
            exercise(client, password, test)
        finally:
            child.terminate()
            child.wait(timeout=15)
