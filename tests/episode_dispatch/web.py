"""Run against the disposable Web.targets publish with built WebUI, verifier and pinned APK."""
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
with tempfile.TemporaryDirectory(prefix="dispatch-") as tmp:
    base = Path(tmp)
    (base / "fixture.marker").touch()
    data = base / "data"
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        url = f"http://127.0.0.1:{sock.getsockname()[1]}"
    env = dict(os.environ, MANGA_ORGANIZER_BOOTSTRAP_PASSWORD=secrets.token_hex(20),
               MANGA_ORGANIZER_DATA_DIR=str(data), ASPNETCORE_URLS=url,
               OFFLINE_FIXTURE_APK=str(Path(sys.argv[2]).resolve()))
    if len(sys.argv) > 3:
        env["OFFLINE_READER_INPUTS"] = str(Path(sys.argv[3]).resolve())
    for phase, width in [("queue", "1440"), ("stage", "390")]:
        server = subprocess.Popen([app], env=env, cwd=app.parent, stdout=subprocess.DEVNULL)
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
            body = dict(action="publish", confirmation="00000000-0000-0000-0000-000000000001")
            path = "/api/extensions/episodes/intake"
            client.request(path, (401, 403), method="POST", payload=body, csrf=True)
            reader = "/api/extensions/direct/approval"
            forged = dict(offer=body["confirmation"], action="approve", feed=True, manifest=True, images=True,
                          release=dict(work=body["confirmation"], chapter=body["confirmation"], version=1,
                                       language="en", pages=2, source=dict(package="unknown", signer="unknown",
                                                                          sourceId="1", packageSha256="unknown")))
            client.request(reader, (401, 403), method="POST", payload=forged, csrf=True)
            client.login(env["MANGA_ORGANIZER_BOOTSTRAP_PASSWORD"])
            client.request(reader, 400, method="POST", payload=forged)
            client.request(reader, 409, method="POST", payload=forged, csrf=True)
            client.request(path, 400, method="POST", payload=body)
            client.request(path, 409, method="POST", payload=body, csrf=True)
            with sqlite3.connect(data / "organizer.sqlite") as current:
                work = current.execute("SELECT work_id FROM extension_work_link").fetchone()[0]
            current.close()
            inventory = client.state("/sources")
            catalog, = inventory["sources"]
            assert catalog["modes"]["popular"] and catalog["maxPage"] == 1
            assert "plan" not in catalog
            for mode, page in [("popular", 2), ("latest", 1), ("search", 1)]:
                client.write("/browse", dict(identity=catalog["identity"], mode=mode, page=page,
                                             runIsolated=True), status=400)
            if "OFFLINE_READER_INPUTS" in env:
                factory, = inventory["candidates"]
                assert factory["maxPage"] == 2 and factory["ownerSearch"] and "plan" not in factory
                assert factory["searchFilters"] == []
                client.write("/browse", dict(identity=factory["identity"], mode="search", page=1,
                                             filters={"status": "completed"}, runIsolated=True), status=400)
                for mode, page in [("popular", 1), ("latest", 1), ("search", 3)]:
                    client.write("/browse", dict(identity=factory["identity"], mode=mode,
                                                 page=page, runIsolated=True), status=400)
            details = client.state("/series?work=" + work)
            assert len(details["items"]) == (2 if "OFFLINE_READER_INPUTS" in env else 1)
            assert all(item["reader"] for item in details["items"]), details["items"]
            subprocess.run(["node", Path(__file__).with_name("review.cjs"), width, phase],
                           env=env, check=True, timeout=180)
            db = sqlite3.connect(data / "organizer.sqlite")
            try:
                for _ in range(100):
                    if db.execute("SELECT count(*) FROM library_file").fetchone()[0] == 1:
                        break
                    time.sleep(0.2)
                else:
                    raise TimeoutError("Scanner")
                assert len(list((base / "intake").iterdir())) == 1
                assert db.execute("SELECT remote_id FROM extension_archive_intent").fetchall() == [("fr",)]
                assert db.execute("SELECT count(*) FROM import_file_coverage").fetchone()[0] == int(phase == "stage")
                # An unreviewed Import candidate can have a provisional root/key.
                keys = db.execute("SELECT first_key FROM catalog_work ORDER BY first_key").fetchall()
                temporary = db.execute("SELECT lower(root_id)||'/'||series_key FROM library_file").fetchone()
                assert len(keys) == 2 and temporary in keys
                if phase == "queue":
                    before_restart = keys
                else:
                    assert keys == before_restart
                assert db.execute("SELECT count(*) FROM series_metadata").fetchone()[0] == 1
                assert db.execute("""SELECT count(DISTINCT c.id) FROM extension_work_link l
                    JOIN catalog_work w ON w.id=l.work_id JOIN catalog_work_alias a ON a.work_id=w.id
                    JOIN canonical_chapter c ON c.work_key=a.work_key WHERE c.label='3'""").fetchone()[0] == 1
                if "OFFLINE_READER_INPUTS" in env:
                    assert db.execute("SELECT count(*),count(DISTINCT work_id) FROM extension_work_link").fetchone() == (2, 1)
                assert not db.execute("PRAGMA foreign_key_check").fetchall()
            finally:
                db.close()
        finally:
            server.terminate()
            server.wait(timeout=20)
