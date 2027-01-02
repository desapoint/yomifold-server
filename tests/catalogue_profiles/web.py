"""Run only the disposable offline catalogue build and generated APKs."""
import os
import secrets
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from native_extension_repository_smoke import Client

app = Path(sys.argv[1]).resolve()
with tempfile.TemporaryDirectory(prefix="catalogue-") as tmp:
    base = Path(tmp)
    (base / "fixture.marker").touch()
    data = base / "data"
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        url = f"http://127.0.0.1:{sock.getsockname()[1]}"
    env = dict(os.environ, MANGA_ORGANIZER_BOOTSTRAP_PASSWORD=secrets.token_hex(20),
               MANGA_ORGANIZER_DATA_DIR=str(data), ASPNETCORE_URLS=url,
               CATALOGUE_STOCK_APK=str(Path(sys.argv[3] if len(sys.argv)>3 else "stock-inputs/tachiyomi-all.peppercarrot-v1.6.2.apk").resolve()),
               OFFLINE_CATALOGUES=str(Path(sys.argv[2]).resolve()))
    for phase in ("install", "english", "browse", "revoked", "unqualified"):
        if phase == "unqualified":
            # Corrupt only the stopped disposable server's installation records.
            with sqlite3.connect(data/"organizer.sqlite") as db:
                assert db.execute("UPDATE native_extension_installed SET signer=? WHERE name='Valley'", ("0"*64,)).rowcount == 1
                assert db.execute("UPDATE native_extension_installed SET version_code=version_code+1 WHERE name='Harbor'").rowcount == 1
            db.close()
        env["OFFLINE_CATALOGUE_LOCALE"] = "en-US" if phase == "english" else "fr-CA"
        log = (base/"server.log").open("w")
        server = subprocess.Popen([app], env=env, cwd=app.parent, stdout=log)
        try:
            client = Client(url)
            for _ in range(900):
                if server.poll() is not None:
                    raise RuntimeError("Startup failed")
                try:
                    client.csrf()
                    break
                except OSError:
                    time.sleep(0.2)
            else:
                raise TimeoutError()
            if phase == "install":
                subprocess.run(["node", Path(__file__).with_name("install.cjs")], env=env, check=True, timeout=150)
                continue
            client.login(env["MANGA_ORGANIZER_BOOTSTRAP_PASSWORD"])
            if phase == "unqualified":
                assert not client.state("/sources")["sources"]
                changed = [p for p in client.state()["installed"] if p["name"] in ("Valley", "Harbor")]
                assert len(changed) == 2
                for package in changed:
                    assert package.get("catalogue") is None
                    stale = dict(packageName=package["packageName"], token=reviews[package["packageName"]], action="discover")
                    client.request("/api/extensions/catalogue-consent", 409, method="POST", payload=stale, csrf=True)
                print("Changed signer and revision cannot use a previous review")
                continue
            if phase == "revoked":
                reviews = {p["packageName"]: p["catalogue"]["token"] for p in client.state()["installed"]}
                assert not client.state("/sources")["sources"]
                print("Revocation survived restart")
                continue
            state = client.state("/sources")
            items = state["sources"]
            if phase == "english":
                # Changing the runtime locale must invalidate discovery consent.
                assert len(items) == 3 and not any(s["name"] == "Pepper&Carrot" for s in items)
                package, = [p for p in client.state()["installed"] if not p["catalogue"]["active"]]
                client.write("/catalogue-consent", dict(packageName=package["packageName"],
                             token=package["catalogue"]["token"], action="discover"))
                english, = [s for s in client.state("/sources")["sources"] if s["name"] == "Pepper&Carrot"]
                grant = dict(identity=english["identity"], catalogueGrant=english["catalogueGrant"],
                             mode="popular", page=1, runIsolated=True)
                reply = client.write("/browse", grant)
                ids = [h["remoteId"] for h in reply["hits"]]
                print("Stock en-US Popular", reply["status"], ids, flush=True)
                assert reply["status"] == "Success" and not reply["hasNext"]
                assert len(ids) == 13 and ids[:2] == ["en", "miniFantasyTheater#en"] and "fr" not in ids
                continue
            if phase == "browse":
                client.write("/browse", grant, status=409)
                package, = [p for p in client.state()["installed"] if not p["catalogue"]["active"]]
                client.write("/catalogue-consent", dict(packageName=package["packageName"],
                             token=package["catalogue"]["token"], action="discover"))
                items = client.state("/sources")["sources"]
            assert len(items) == 4 and state["installed"] == 3, state
            stock, = [s for s in items if s["name"] == "Pepper&Carrot"]
            assert stock["identity"]["sourceId"] == "279282683217001983" and stock["language"] == "all"
            assert stock["modes"]["popular"] and not stock["modes"]["search"] and not stock["modes"]["latest"]
            stock_request = dict(identity=stock["identity"], catalogueGrant=stock["catalogueGrant"], mode="popular", page=1)
            client.write("/browse", stock_request, status=400)
            client.write("/browse", dict(stock_request, runIsolated=True, page=2), status=400)
            client.write("/browse", dict(stock_request, runIsolated=True, catalogueGrant="stale"), status=409)
            direct, = [s for s in items if s["name"] == "Valley"]
            assert not direct["modes"]["latest"] and direct["searchFilters"][0]["kind"] == "check"
            popular = dict(identity=direct["identity"], mode="popular", page=1,
                           catalogueGrant=direct["catalogueGrant"])
            client.write("/browse", popular, status=400)
            client.write("/browse", dict(popular, runIsolated=True, catalogueGrant="stale"), status=409)
            client.write("/browse", dict(popular, runIsolated=True, page=3), status=400)
            english_shelf, = [s for s in items if s["name"] == "Harbor" and s["language"] == "en"]
            escaped = dict(identity=english_shelf["identity"], catalogueGrant=english_shelf["catalogueGrant"],
                           runIsolated=True, mode="search", query="a & b", page=1)
            reply = client.write("/browse", escaped)
            assert reply["status"] == "Success" and reply["hasNext"], reply
            assert [h["title"] for h in reply["hits"]] == ["en escaped 1-0", "en escaped 1-1"]
            plain = client.write("/browse", dict(popular, mode="search", query="map", runIsolated=True))
            assert [h["title"] for h in plain["hits"]] == ["Valley map open 1"], plain
            fr, = [s for s in items if s["language"] == "fr"]
            assert [f["kind"] for f in fr["searchFilters"]] == ["select", "tri", "select"] + ["tri"] * 96
            assert fr["searchFilters"][-1]["label"] == "Theme / Tag 96"
            assert fr["searchFilters"][1]["label"] == "Details / Format / Illustrated"
            assert fr["searchFilters"][2]["values"] == [
                "Title (descending)", "Title (ascending)", "Year (descending)", "Year (ascending)"]
            request = dict(identity=fr["identity"], mode="search", page=1, query="map")
            client.write("/browse", dict(request, runIsolated=True), status=409)
            request["catalogueGrant"] = fr["catalogueGrant"]
            client.write("/browse", request, status=400)
            for invalid in ({"filter0":"Winter"}, {"filter2":"Include"}, {"filter3":"Yes"}, {"filter99":"Include"}, {f"filter{i}":"Include" for i in range(3,28)}):
                client.write("/browse", dict(request, runIsolated=True, filters=invalid), status=400)
            client.write("/browse", dict(request, runIsolated=True, page=3), status=400)
            client.write("/browse", dict(request, runIsolated=True, identity=dict(fr["identity"], packageSha256="0"*64)), status=409)
            denied = client.write("/browse", dict(identity=direct["identity"], catalogueGrant=direct["catalogueGrant"], runIsolated=True, page=1, mode="latest"))
            assert denied == dict(status="Unsupported", hasNext=False, hits=[])
            assert not any(item.get("metadataProvider") or item.get("directReading") for item in items)
            print("Discovery, revision, consent, filter and page controls passed",flush=True)
            subprocess.run(["node", Path(__file__).with_name("browse.cjs")], env=env, check=True, timeout=420)
            assert not client.state("/series")["items"]
            for package in client.state()["installed"]:
                path = "/api/extensions/catalogue-consent"
                decision = dict(packageName=package["packageName"], token=package["catalogue"]["token"], action="revoke")
                client.request(path, 400, method="POST", payload=decision)
                client.request(path, 409, method="POST", payload=dict(decision, token="stale"), csrf=True)
                client.request(path, 200, method="POST", payload=decision, csrf=True)
                client.request(path, 409, method="POST", payload=decision, csrf=True)
            client.write("/browse", dict(request, runIsolated=True), status=409)
            client.write("/browse", dict(popular, runIsolated=True), status=409)
            client.write("/browse", dict(stock_request, runIsolated=True), status=409)
            assert not client.state("/sources")["sources"]
        finally:
            server.terminate()
            server.wait(timeout=15)
            log.close()
