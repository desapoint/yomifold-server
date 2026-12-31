"""Opt-in owner acceptance on disposable data and a packaged server only."""
import hashlib
import os
from pathlib import Path
import secrets
import socket
import struct
import uuid
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import zipfile

from native_extension_repository_smoke import Client

URL = "https://raw.githubusercontent.com/keiyoushi/extensions/repo/index.pb"
SIGNER = "9add655a78e96c4ec7a53ef89dccb557cb5d767489fac5e785d671a5a75d4da2"
PACKAGE = "eu.kanade.tachiyomi.extension.all.peppercarrot"


def verify_search_package(root):
    stage = root / "apk-verifier"
    sources = Path(__file__).resolve().parents[1] / "prototypes/native-extension-worker/factory"
    with zipfile.ZipFile(stage / "worker-legal/sources.zip") as kit:
        for name in ("FactoryLoader", "FactorySearch", "BrokerSearch", "FactoryReader", "BrokerReader"):
            entry = f"factory/{name}.java"
            assert kit.namelist().count(entry) == 1
            assert kit.read(entry) == (sources / f"{name}.java").read_bytes()
        for name in ("FactoryProbe", "FactoryCheck"):
            assert f"factory/{name}.java" not in kit.namelist()
            assert not list(stage.rglob(f"{name}*.class"))
    assert (stage / "FactoryLoader.class").is_file()
    assert (stage / "FactoryReader.class").is_file()
    assert (stage / "api/fixture/BrokerReader.class").is_file()
    assert (stage / "FactorySearch.class").is_file()
    assert (stage / "api/fixture/BrokerSearch.class").is_file()
    assembly = (root / "MangaOrganizer.Server.dll").read_bytes()
    # The candidate refuses mixed stages by testing for this exact filename.
    guard = "FactoryProbe.class".encode("utf-16-le")
    assert assembly.count(guard) == 1
    assembly = assembly.replace(guard, b"")
    for marker in ("factory-preview-", "factory-en-", "factory-fr-", "FactoryProbe", "Generated sample"):
        assert marker.encode() not in assembly and marker.encode("utf-16-le") not in assembly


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
    if sys.argv[2:] == ["--paging"]:
        rows = client.state("/sources")["sources"]
        source, = [row for row in rows if row["language"] == "en" and row["identity"]["package"] == package]
        assert [r for r in rows if r["identity"]["package"] == package] == [source]
        assert source["statusOptions"] == ["ongoing"]
        assert source["modes"] == dict(popular=False, latest=False, search=True, filters=True)
        identity = source["identity"]
        assert source["isolated"] and source["preview"] and source["twoPagePreview"]
        assert identity["sourceId"] == "2499283573021220255" and identity["packageSha256"] == digest
        assert identity["signer"] == SIGNER and not source["directReading"]
        request = dict(identity=identity, mode="search", query="School", status="ongoing", page=1)
        client.write("/browse", request, status=400)
        for mismatch in (dict(page=3), dict(status="completed"), dict(status=None)):
            client.write("/browse", dict(request, **mismatch, runIsolated=True), status=400)
        client.write("/browse", dict(request, identity=dict(identity, sourceId="4505830566611664829"),
                                     runIsolated=True), status=409)
        decision = dict(identity=identity, scope=source["approvalScope"], action="approve", query="School")
        client.write("/browse", dict(request, runIsolated=True), status=409)
        client.write("/factory-approval", dict(decision, scope="stale"), status=409)
        revoked = client.write("/factory-approval", decision)["approval"]
        client.write("/factory-approval", dict(decision, action="revoke", approval=revoked))
        client.write("/browse", dict(request, runIsolated=True, approval=revoked), status=409)
        request["approval"] = client.write("/factory-approval", decision)["approval"]
        client.write("/browse", dict(request, runIsolated=True, page=2), status=409)
        seen = set()
        for page in (1, 2):
            result = client.write("/browse", dict(request, page=page, runIsolated=True))
            assert result["status"] == "Success" and len(result["hits"]) == 20, result["status"]
            assert result["hasNext"] or page == 2
            for hit in result["hits"]:
                assert hit["remoteId"] not in seen and hit["title"].strip()
                assert not hit.get("reviewable") and not hit["linked"] and not uuid.UUID(hit["selection"]).int
                seen.add(hit["remoteId"])
        client.write("/browse", dict(request, runIsolated=True), status=409)
        assert len(seen) == 40 and not client.state("/series")["items"]
        print("Signed search returned 40 distinct ordered read-only records.")
        return
    if sys.argv[2:] in (["--preview"], ["--broker-only"]):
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
    broker_only = sys.argv[2:] == ["--broker-only"]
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
        if broker_only:
            assert row["modes"] == dict(popular=False, latest=False, search=True, filters=True)
            for mode in ("popular", "latest"):
                unsupported = client.write("/browse", dict(identity=row["identity"], mode=mode, page=1, runIsolated=True))
                assert unsupported == dict(status="Unsupported", hasNext=False, hits=[])
            denied = client.write("/browse", request)
            assert denied["status"] == "Failed" and denied["hits"] == []
            continue
        descriptor, = row["searchFilters"]
        assert descriptor["key"] == "status" and descriptor["values"] == row["statusOptions"]
        client.write("/browse", dict(request, filters={"status": "ongoing"}), status=400)
        filtered = {key: value for key, value in request.items() if key != "status"}
        for invalid in ({"unknown": "ongoing"}, {"status": "unknown"}):
            client.write("/browse", dict(filtered, filters=invalid), status=400)
        seen = set()
        for page in (1, 2):
            # Exercise both the original wire format and the capability-driven selector.
            payload = request if language == "en" else dict(filtered, filters={"status": "ongoing"})
            result = client.write("/browse", dict(payload, page=page))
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
    if not broker_only:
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
    print("Approved live review persisted exactly one canonical work. Offline factory operations rejected." if broker_only else
          "Approved live review persisted exactly one canonical work. Generated hits rejected.")


def episode_consent(client, session, linked, folder):
    def episode(action, status=200, **kwargs):
        return client.write("/episodes", dict(session=session, action=action, **kwargs), status=status)

    client.request("/api/extensions/episodes", 400, method="POST", payload=dict(session=session, action="save"))
    fields = ("workId", "package", "sourceId", "remoteId")
    links = {row["remoteId"]: {field: row[field] for field in fields} for row in linked}
    def chapters(language):
        return client.state("/chapters?" + urllib.parse.urlencode(links[language]))

    assert not chapters("en")["feed"]["releases"]
    root = "/api/library/roots"
    config = dict(path=str(folder), kind="import", managed=True, allowDeletion=False)
    saved = client.request(root, 200, method="POST", payload=config, csrf=True)
    plan = episode("inspect")
    assert not plan["saved"] and not plan.get("decision")
    choice, = plan["folders"]
    assert Path(choice["path"]) == folder
    key = choice["key"]
    episode("approve", 409, folder=key)
    saved_episode = episode("save")
    assert saved_episode["saved"] and not saved_episode.get("decision")
    snapshot = chapters("en")
    assert snapshot["currentPackage"] and not snapshot["canRefresh"]
    release, = snapshot["feed"]["releases"]
    assert release["pages"] == 6 and release["language"] == "en"
    assert uuid.UUID(release["id"]).version == 8 and release["id"] == plan["releaseId"]
    assert not chapters("fr")["feed"]["releases"]
    assert episode("save") == saved_episode and snapshot == chapters("en")
    client.write("/chapters/refresh", links["en"], status=409)
    episode("approve", 409, folder=str(folder))
    collision = folder / plan["fileName"]
    collision.write_bytes(b"preserve")
    episode("approve", 409, folder=key)
    assert collision.read_bytes() == b"preserve"
    collision.unlink()
    approved = episode("approve", folder=key)
    assert approved["approvedFolder"] == key and episode("inspect") == approved
    # Replace only our disposable test directory, keeping the same configured path.
    with tempfile.TemporaryDirectory(dir=folder.parent) as container:
        parked = Path(container) / "original"
        folder.rename(parked)
        try:
            folder.mkdir()
            replacement = episode("inspect")
            assert not replacement.get("approvedFolder") and replacement["folders"][0]["key"] != key
            episode("approve", 409, folder=key, expected=approved["decision"])
        finally:
            folder.rmdir()
            parked.rename(folder)
    assert episode("inspect") == approved
    episode("revoke", 409, expected=str(uuid.uuid4()))
    assert not episode("revoke", expected=approved["decision"]).get("decision")
    consent = episode("approve", folder=key)
    decision = consent["decision"]
    assert chapters("en")["destinationDecisions"] == {release["id"]: decision}
    assert not chapters("fr").get("destinationDecisions")
    revoke = dict(link=links["en"], releaseId=release["id"], decision=decision)
    for wrong in (dict(link=links["fr"]), dict(decision=approved["decision"]), dict(releaseId=str(uuid.uuid4()))):
        client.write("/episodes/revoke", {**revoke, **wrong}, status=409)
    assert episode("inspect") == consent
    client.write("/episodes/revoke", revoke, status=204)
    client.write("/episodes/revoke", revoke, status=409)
    assert not episode("inspect").get("decision") and chapters("en") == snapshot
    episode("approve", folder=key)
    client.request(root + "/" + saved["id"], 200, method="PUT", payload=dict(config, managed=False), csrf=True)
    revoked = episode("inspect")
    assert not revoked["folders"] and not revoked.get("decision") and not list(folder.iterdir())
    print("Linked episode snapshot, explicit folder consent, collision and revocation checks passed.")
    return release


def exercise(client, password, test):
    client.login(password)
    assert not client.state()["enabled"]
    client.write("/settings", {"enabled": True})
    info = client.write("/repositories/inspect", {"url": URL})
    assert info["signer"] == SIGNER and info["url"] == URL
    client.write("/repositories", {"url": URL, "signer": SIGNER})
    repo, = client.state()["repositories"]
    if sys.argv[2:] in (["--factory"], ["--preview"], ["--broker-only"], ["--paging"]):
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
    client.write("/episodes", dict(session=opened["session"], action="save"), status=409)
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
    linked = client.state("/series?work=" + created["workId"])["items"]
    tickets = {row["remoteId"]: row["reader"] for row in linked}
    assert set(tickets) == {"en", "fr"} and tickets["en"] != tickets["fr"]
    linked_pick = {"selection": tickets["en"]}
    linked_rows = client.write("/direct", linked_pick)["chapters"]
    assert linked_rows[-1]["title"] == rows[-1]["title"]
    episode = linked_rows[-1]["id"]
    client.write("/direct", dict(selection=tickets["fr"], chapter=episode), status=409)
    linked_open = client.write("/direct", dict(linked_pick, chapter=episode))
    assert linked_open["sizes"] == opened["sizes"]
    session = "/api/extensions/direct/" + linked_open["session"]
    assert client.request(session + "/0").startswith(bytes([255, 216]))
    with tempfile.TemporaryDirectory(dir=Path.cwd()) as folder:
        release = episode_consent(client, linked_open["session"], linked, Path(folder))
    if sys.argv[2:] == ["--linked-intake"]:
        # Keep signed-session page bytes off disk except inside the temporary intake rehearsal.
        packet = bytearray.fromhex(identity["packageSha256"])
        packet.extend(uuid.UUID(created["workId"]).bytes)
        packet.extend(uuid.UUID(linked_open["session"]).bytes)
        packet.extend(uuid.UUID(release["id"]).bytes)
        path = release["episodePath"].encode("ascii")
        assert 1 <= len(path) <= 128
        packet.extend(bytes([len(path)]) + path)
        for index in range(6):
            image = client.request(session + "/" + str(index))
            assert 24 <= len(image) <= 8 * 1024 * 1024
            packet.extend(struct.pack("<I", len(image)))
            packet.extend(image)
        suite = Path(__file__).resolve().parent / "publication_evidence/bin/Release/net10.0/PublicationEvidenceSmoke.dll"
        subprocess.run(["dotnet", suite, "--linked-intake"], input=packet, check=True, timeout=75)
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


def check_owner_registration(client):
    inventory = client.state("/sources")
    assert not inventory["sources"]
    source, = inventory["candidates"]
    identity = source["identity"]
    assert identity["sourceId"] == "2499283573021220255" and identity["signer"] == SIGNER
    assert identity["packageSha256"] == "2861e4d1407dd697ba016af584b0a0b846a524e7d8f20948e2237bd87af55d04"
    assert source["ownerSearch"] and source["isolated"] and source["preview"] and not source["directReading"]
    assert source["language"] == "en" and source["statusOptions"] == ["ongoing"]
    assert source["modes"] == dict(popular=False, latest=False, search=True, filters=True)
    decision = dict(identity=identity, scope=source["approvalScope"], action="approve", query="School")
    request = dict(identity=identity, mode="search", query="School", page=1, status="ongoing", runIsolated=True)
    client.write("/browse", request, status=409)
    client.write("/factory-approval", dict(decision, query=" "), status=400)
    approval = client.write("/factory-approval", decision)["approval"]
    client.write("/browse", dict(request, approval=approval, page=2), status=409)
    client.write("/factory-approval", dict(decision, approval=approval, action="revoke"))
    client.write("/browse", dict(request, approval=approval), status=409)
    assert not client.state("/series")["items"]
    print("Release package offered only inactive English search and denied unapproved operations.")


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
        if sys.argv[2:] in (["--broker-only"], ["--paging"]):
            verify_search_package(server.parent)
        builds = [server]
        if sys.argv[2:] == ["--paging"]:
            builds.append((Path.cwd() / "candidate/MangaOrganizer.Server.dll").resolve(strict=True))
        for registration, server in enumerate(builds):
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
                if registration:
                    client.login(password)
                    check_owner_registration(client)
                else:
                    exercise(client, password, test)
            finally:
                child.terminate()
                child.wait(timeout=15)
