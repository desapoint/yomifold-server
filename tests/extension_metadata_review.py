"""Run against a local built server executable with compiled WebUI and Playwright Chromium."""
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
import urllib.request
import uuid

app = Path(sys.argv[1]).resolve(strict=True)
with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        url = f"http://127.0.0.1:{probe.getsockname()[1]}"
    env = dict(os.environ, MANGA_ORGANIZER_DATA_DIR=tmp, ASPNETCORE_URLS=url,
               MANGA_ORGANIZER_BOOTSTRAP_PASSWORD=secrets.token_hex(20))
    env.pop("YOMIFOLD_NATIVE_REPOSITORIES_ENABLED", None)
    subprocess.run([app, "--migrate"], env=env, check=True, stdout=subprocess.DEVNULL)
    db = sqlite3.connect(Path(tmp) / "organizer.sqlite")
    try:
        work, metadata = uuid.uuid4().hex, uuid.uuid4().hex
        db.execute("PRAGMA foreign_keys=ON")
        db.execute("INSERT INTO series_metadata(id,series_key,title,kind,updated_at) VALUES (?,?,'Synthetic Series','manga',CURRENT_TIMESTAMP)",
                   (metadata, "extension/" + metadata))
        db.execute("INSERT INTO catalog_work(id,first_key) VALUES (?,?)", (work, metadata))
        db.execute("INSERT INTO catalog_work_alias(work_key,work_id) VALUES (?,?)", (metadata, work))
        db.execute("INSERT INTO extension_work_link(package_name,source_id,remote_id,signer,package_sha256,work_id,linked_at) "
                   "VALUES ('org.fixture.saved','1','original',?,?,?,CURRENT_TIMESTAMP)", ("a"*64, "b"*64, work))
        db.commit()
    finally:
        db.close()
    server = subprocess.Popen([app], cwd=app.parent, env=env, stdout=subprocess.DEVNULL)
    try:
        local = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        for _ in range(100):
            if server.poll() is not None:
                raise RuntimeError("Fixture exited")
            try:
                with local.open(url + "/healthz", timeout=1):
                    break
            except OSError:
                time.sleep(.2)
        else:
            raise TimeoutError("Fixture not ready")
        subprocess.run(["node", Path(__file__).with_suffix(".cjs")], env=env, check=True, timeout=140)
    finally:
        server.terminate()
        server.wait(timeout=15)
