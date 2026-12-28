"""Opt-in owner acceptance on disposable data and a packaged server only."""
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


def exercise(client, password):
    client.login(password)
    assert not client.state()["enabled"]
    client.write("/settings", {"enabled": True})
    info = client.write("/repositories/inspect", {"url": URL})
    assert info["signer"] == SIGNER and info["url"] == URL
    client.write("/repositories", {"url": URL, "signer": SIGNER})
    repo, = client.state()["repositories"]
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
    result = client.write("/browse", request)
    assert result["status"] == "Success", result["status"]
    assert [(h["remoteId"], h["title"], h["linked"]) for h in result["hits"]] == [
        ("en", "Pepper&Carrot", False), ("fr", "Pepper&Carrot (FR)", False)]
    english, french = result["hits"]
    assert english["language"] == "en" and french["language"] == "fr"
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
            exercise(client, password)
        finally:
            child.terminate()
            child.wait(timeout=15)
