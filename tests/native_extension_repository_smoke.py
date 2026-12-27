"""Controlled signed-APK / HTTPS repository qualification through actual Yomifold API.

No external stores, real source code or library data. APKs contain a dummy class,
not a runnable extension. This is specifically signed storage qualification, not
runtime activation. Requires official Android build-tools, platform android.jar,
Java, an ECJ compiler, openssl, Python and actual Debug Yomifold build.
"""
import argparse
import contextlib
import gzip
import io
import hashlib
import http.cookiejar
import http.server
import json
import os
from pathlib import Path
import re
import secrets
import socket
import sqlite3
import ssl
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile

PACKAGE = "org.yomifold.synthetic.fixture"
SOURCE_IDS = ["7200000000000000123", "7200000000000000124"]
BASE = "/api/extensions"
STATE = "verified-stored-runtime-unavailable"

def command(*argv, **kwargs):
    return subprocess.check_output([str(p) for p in argv], stderr=subprocess.STDOUT, timeout=90, **kwargs)

def sha(data):
    return hashlib.sha256(data).hexdigest()

def file_sha(path):
    return sha(path.read_bytes())

def build_apks(args, folder, *, source_fixture=False):
    folder.mkdir(parents=True, exist_ok=False)
    tool = args.tools.resolve()
    source = folder / "SyntheticSource.java"
    source.write_text("package org.yomifold.synthetic.fixture; public final class SyntheticSource { public static final String PURPOSE = \"signed storage testing only\"; }")
    classes = folder / "classes"
    classes.mkdir()
    if args.ecj:
        command("java", "-jar", args.ecj.resolve(), "-source", "8", "-target", "8", "-d", classes, source)
    else:
        command("javac", "--release", "8", "-d", classes, source)
    dex_folder = folder / "dex"
    dex_folder.mkdir()
    command(tool / "d8", "--lib", args.android_jar.resolve(), "--min-api", "26", "--output", dex_folder,
            classes / "org/yomifold/synthetic/fixture/SyntheticSource.class")
    password = secrets.token_hex(16)
    keys, signers = {}, {}
    for name in ("trusted", "other"):
        key = folder / (name + ".p12")
        command("keytool", "-genkeypair", "-keyalg", "RSA", "-keysize", "2048", "-validity", "7",
                "-dname", f"CN=Disposable Yomifold {name}", "-storetype", "PKCS12", "-keystore", key,
                "-alias", "fixture", "-storepass", password)
        cert = command("keytool", "-exportcert", "-keystore", key, "-alias", "fixture", "-storepass", password)
        keys[name], signers[name] = key, sha(cert)
    def apk(name, code, version, key="trusted", package=PACKAGE, extension=True, entry=True, native=False, signed_artifact=True):
        manifest = folder / f"{name}-manifest.xml"
        feature = '<uses-feature android:name="tachiyomi.extension"/>' if extension else ""
        metadata = '<meta-data android:name="tachiyomi.extension.class" android:value=".SyntheticSource"/>' if entry else ""
        manifest.write_text(f'''<manifest xmlns:android="http://schemas.android.com/apk/res/android" package="{package}" android:versionName="{version}" android:versionCode="{code}">{feature}<application android:label="Synthetic Store Fixture">{metadata}</application></manifest>''')
        unsigned, aligned, signed = [folder / f"{name}-{n}.apk" for n in ("unsigned", "aligned", "signed")]
        command(tool / "aapt2", "link", "--manifest", manifest, "--min-sdk-version", "26", "--target-sdk-version", "36", "-I", args.android_jar.resolve(), "-o", unsigned)
        with zipfile.ZipFile(unsigned, "a") as z:
            z.write((source_dex if name == "source" else dex_folder) / "classes.dex", "classes.dex")
            if native:
                z.writestr("lib/x86_64/libfixture.so", b"synthetic unsupported native library")
        if not signed_artifact:
            return unsigned.read_bytes()
        command(tool / "zipalign", "-f", "4", unsigned, aligned)
        command(tool / "apksigner", "sign", "--ks", keys[key], "--ks-pass", "pass:" + password, "--out", signed, aligned)
        verified = command(tool / "apksigner", "verify", "--verbose", "--print-certs", signed).decode()
        assert f"Signer #1 certificate SHA-256 digest: {signers[key]}" in verified
        assert "Verified using v2 scheme (APK Signature Scheme v2): true" in verified
        return signed.read_bytes()
    artifacts = {
        "v1.apk": apk("v1", 1, "1.4.1"),
        "v2.apk": apk("v2", 2, "1.4.2"),
        "wrong.apk": apk("wrong", 2, "1.4.2", "other"),
        "package.apk": apk("package", 2, "1.4.2", package="org.yomifold.synthetic.other"),
        "unsupported.apk": apk("unsupported", 3, "9.9.3"),
        "notextension.apk": apk("notextension", 2, "1.4.2", extension=False),
        "missingclass.apk": apk("missingclass", 2, "1.4.2", entry=False),
        "native.apk": apk("native", 2, "1.4.2", native=True),
        "unsigned.apk": apk("unsigned", 2, "1.4.2", signed_artifact=False),
    }
    if source_fixture:
        source_classes = folder / "source-classes"
        source_dex = folder / "source-dex"
        source_dex.mkdir()
        command(sys.executable, "prototypes/native-extension-worker/source_api.py", source_classes, args.android_jar.resolve())
        command(tool / "d8", "--lib", args.android_jar.resolve(), "--min-api", "26", "--output", source_dex,
                "--classpath", folder / "tachiyomix-classes.jar", "--classpath", folder / "kotlin-stdlib-2.2.21.jar",
                source_classes / "org/yomifold/synthetic/fixture/SyntheticSource.class",
                source_classes / "org/yomifold/synthetic/fixture/ReferenceCatalogue.class")
        artifacts["source.apk"] = apk("source", 1, "1.4.1")
    tampered = bytearray(artifacts["v2.apk"])
    tampered[len(tampered) // 3] ^= 1
    artifacts["tampered.apk"] = bytes(tampered)
    # Delete keys and intermediate material after signing; public signed fixture bytes
    # are retained in process only. Test artifacts and logs contain no private key.
    import shutil
    shutil.rmtree(folder)
    return artifacts, signers

def resource_fixtures():
    # Small generated archives exercise production limits without large downloads.
    cases = {}
    for kind in ("truncated", "manifest-limit", "entry-limit", "path-limit", "expanded-limit"):
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, "w", compression=zipfile.ZIP_DEFLATED) as z:
            z.writestr("AndroidManifest.xml", b"x" * (1048577 if kind == "manifest-limit" else 100))
            z.writestr("classes.dex", b"dummy")
            if kind == "entry-limit":
                for i in range(4095):
                    z.writestr(f"assets/{i}", b"")
            elif kind == "path-limit":
                z.writestr("assets/" + "x" * 512, b"")
            elif kind == "expanded-limit":
                chunk = bytes(1024 * 1024)
                for i in range(201):
                    z.writestr(f"assets/{i}", chunk)
        body = buffer.getvalue()
        assert len(body) < 512 * 1024
        cases[kind] = body[:-12] if kind == "truncated" else body
    return cases

class FixtureRepository:
    def __init__(self, args, folder):
        cache = getattr(args, "fixture_cache", None)
        if cache and cache.exists():
            metadata = json.loads((cache / "public-fixture.json").read_text())
            self.artifacts = {name: (cache / name).read_bytes() for name in metadata["digests"]}
            assert all(sha(body) == metadata["digests"][name] for name, body in self.artifacts.items())
            self.signers = metadata["signers"]
        else:
            self.artifacts, self.signers = build_apks(args, folder / "apk-build")
            if cache:
                cache.mkdir(parents=True, exist_ok=False)
                for name, data in self.artifacts.items():
                    (cache / name).write_bytes(data)
                (cache / "public-fixture.json").write_text(json.dumps({"signers": self.signers,
                    "digests": {name: sha(data) for name, data in self.artifacts.items()}}, indent=2))
        self.invalid = resource_fixtures()
        self.key = folder / "tls-key.pem"
        self.cert = folder / "tls-cert.pem"
        command("openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1", "-subj",
                "/CN=Yomifold Synthetic TLS Fixture", "-addext", "subjectAltName=IP:127.0.0.1",
                "-keyout", self.key, "-out", self.cert)
        self.cert_sha256 = sha(ssl.PEM_cert_to_DER_cert(self.cert.read_text()))
        self.requests = []
        self.blocked = threading.Event()
        self.release = threading.Event()
        self.variant = "v1"
        self.responses = {}
        instance = self
        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                instance.requests.append(self.path)
                if instance.variant == "slow" and self.path == "/index.min.json":
                    instance.blocked.set()
                    instance.release.wait(timeout=20)
                data, kind, status = instance.responses.get(self.path, (b"", "text/plain", 404))
                self.send_response(status)
                if status == 302:
                    self.send_header("Location", data.decode())
                    self.end_headers()
                    return
                if kind == "oversize-metadata":
                    self.send_header("Content-Length", str(16 * 1024 * 1024 + 1))
                    self.end_headers()
                    return
                if kind == "oversize-apk":
                    self.send_header("Content-Length", str(50 * 1024 * 1024 + 1))
                    self.end_headers()
                    return
                self.send_header("Content-Type", kind)
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                try:
                    self.wfile.write(data)
                except (BrokenPipeError, ConnectionResetError, ssl.SSLError):
                    pass  # Expected when bounded client rejects declared oversized response.
            def log_message(self, *args):
                pass
        self.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        tls.load_cert_chain(self.cert, self.key)
        self.server.socket = tls.wrap_socket(self.server.socket, server_side=True)
        self.origin = f"https://127.0.0.1:{self.server.server_port}"
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        self.update("v1")
        # Avoid exposing a private TLS key in test output.
        self.key.unlink()
    def set_json(self, path, obj):
        self.responses[path] = (json.dumps(obj).encode(), "application/json", 200)
    def legacy_sources(self):
        return [{"id": int(i), "name": f"Synthetic {lang.upper()}", "lang": lang, "baseUrl": self.origin}
                for i, lang in zip(SOURCE_IDS, ("en", "fr"))]
    def update(self, variant):
        self.variant = variant
        code, version, filename = {
            "v1": (1, "1.4.1", "v1.apk"), "v2": (2, "1.4.2", "v2.apk"), "slow": (2, "1.4.2", "v2.apk"),
            "wrong": (2, "1.4.2", "wrong.apk"), "tampered": (2, "1.4.2", "tampered.apk"),
            "package": (2, "1.4.2", "package.apk"), "version": (2, "1.4.2", "v1.apk"),
            "notextension": (2, "1.4.2", "notextension.apk"),
            "missingclass": (2, "1.4.2", "missingclass.apk"), "native": (2, "1.4.2", "native.apk"),
            "unsigned": (2, "1.4.2", "unsigned.apk"), "unsupported": (3, "9.9.3", "unsupported.apk"),
            "redirect-apk": (2, "1.4.2", "redirect.apk"), "oversize-apk": (2, "1.4.2", "oversize.apk"), "outside-apk": (2, "1.4.2", "../outside.apk"),
        }.get(variant, (1, "1.4.1", "v1.apk"))
        if variant in self.invalid:
            code, version, filename = 2, "1.4.2", "resource.apk"
            self.responses["/apk/resource.apk"] = (self.invalid[variant], "application/octet-stream", 200)
        entries = [{"name": "Tachiyomi: Synthetic multilingual", "pkg": PACKAGE, "apk": filename,
                    "lang": "all", "code": code, "version": version, "nsfw": 0, "sources": self.legacy_sources()}]
        signer = self.signers["other"] if variant == "changed-signer" else self.signers["trusted"]
        for prefix, repo_name in (("", "Synthetic Legacy"), ("/other", "Other Synthetic Origin")):
            self.set_json(prefix + "/repo.json", {"index_v2": None,
                "meta": {"name": repo_name, "shortName": "Synthetic", "website": self.origin, "signingKeyFingerprint": signer}})
            self.set_json(prefix + "/index.min.json", entries)
            for name, body in self.artifacts.items():
                self.responses[prefix + "/apk/" + name] = (body, "application/vnd.android.package-archive", 200)
            self.responses[prefix + "/apk/oversize.apk"] = (b"", "oversize-apk", 200)
            self.responses[prefix + "/apk/redirect.apk"] = ((self.origin + prefix + "/apk/v2.apk").encode(), "text/plain", 302)
        import base64
        self.responses["/icon/fixture.png"] = (base64.b64decode(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="), "image/png", 200)
        self.set_json("/modern.json", {
            "name": "Synthetic Modern", "badgeLabel": "Test only", "signingKey": self.signers["trusted"],
            "contact": {"website": self.origin, "discord": None}, "iconUrl": None, "extensionListUrl": None,
            "extensionList": {"extensions": [{
                "name": "Synthetic multilingual", "packageName": PACKAGE,
                "resources": {"apkUrl": self.origin + "/apk/" + filename, "iconUrl": self.origin + "/icon/fixture.png"},
                "extensionLib": version.rsplit(".", 1)[0], "versionCode": code, "versionName": version,
                "contentWarning": "SAFE",
                "sources": [{"id": x["id"], "name": x["name"], "language": x["lang"], "homeUrl": x["baseUrl"], "mirrorUrls": []} for x in self.legacy_sources()],
            }]},
        })
        modern = json.loads(self.responses["/modern.json"][0])
        modern_list = modern["extensionList"]
        self.set_json("/modern-list.json", modern_list)
        modern["extensionList"] = None
        modern["extensionListUrl"] = self.origin + "/modern-list.json"
        self.set_json("/modern-external.json", modern)
        modern["extensionListUrl"] = "https://127.0.0.1:1/other.json"
        self.set_json("/modern-external-unsafe.json", modern)
        bad_resource = json.loads(self.responses["/modern.json"][0])
        bad_resource["extensionList"]["extensions"][0]["resources"]["apkUrl"] = "https://127.0.0.1:1/other.apk"
        self.set_json("/modern-resource-unsafe.json", bad_resource)
        self.set_json("/legacy-redirect/repo.json", {"index_v2": self.origin + "/modern.json",
            "meta": {"name": "Legacy redirected", "signingKeyFingerprint": self.signers["trusted"]}})
        self.set_json("/legacy-redirect/index.min.json", entries)
        if variant == "malformed":
            self.responses["/index.min.json"] = (b'[{"pkg":', "application/json", 200)
        if variant == "duplicate":
            self.set_json("/index.min.json", entries * 2)
        if variant == "duplicate-source":
            entries[0]["sources"] = entries[0]["sources"] * 2
            self.set_json("/index.min.json", entries)
        if variant == "duplicate-field":
            self.responses["/index.min.json"] = (b'[{"name":"first","name":"second"}]', "application/json", 200)
        if variant == "unavailable":
            self.responses["/index.min.json"] = (b"unavailable", "text/plain", 503)
        if variant == "oversize":
            self.responses["/index.min.json"] = (b"", "oversize-metadata", 200)
        self.responses["/redirect.json"] = ((self.origin + "/repo.json").encode(), "text/plain", 302)
    def close(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=5)

class Client:
    def __init__(self, base):
        self.base = base
        self.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    def request(self, path, status=200, *, method="GET", payload=None, csrf=False, bearer=None):
        headers = {"Authorization": "Bearer " + bearer} if bearer else {}
        if csrf:
            headers["X-CSRF-Token"] = self.csrf()
        if payload is not None:
            headers["Content-Type"] = "application/json"
        req = urllib.request.Request(self.base + path, data=json.dumps(payload).encode() if payload is not None else None, headers=headers, method=method)
        try:
            response = self.opener.open(req, timeout=120)
        except urllib.error.HTTPError as exc:
            response = exc
        with response:
            body = response.read()
            assert response.status in (status if isinstance(status, tuple) else (status,)), (method, path, response.status, status, body[:1000])
            return json.loads(body) if body and "json" in response.headers.get("Content-Type", "") else body
    def csrf(self):
        return self.request("/api/csrf")["token"]
    def login(self, password):
        self.request("/api/session", 204, method="POST", payload={"password": password}, csrf=True)
    def write(self, path, payload=None, method="POST", status=(200, 201, 204)):
        return self.request(BASE + path, status, method=method, payload=payload, csrf=True)
    def state(self, query=""):
        return self.request(BASE + query)

@contextlib.contextmanager
def host(args, fixture, folder, media, password, name, *, enabled=True, mode="Development", verifier=True, cert_pin=None):
    data = folder / "db"
    data.mkdir(exist_ok=True)
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
    url = f"http://127.0.0.1:{port}"
    env = {k: v for k, v in os.environ.items() if not k.startswith(("YOMIFOLD_", "MANGA_ORGANIZER_LIBRARY_ROOTS__"))}
    # Use the actual compiled package WebUI rather than source-tree dev manifest.
    env.update(ASPNETCORE_URLS=url, ASPNETCORE_ENVIRONMENT=mode,
               ASPNETCORE_STATICWEBASSETS=str(folder / "unused-source-static-assets.json"), MANGA_ORGANIZER_DATA_DIR=str(data),
               MANGA_ORGANIZER_BOOTSTRAP_PASSWORD=password, MANGA_ORGANIZER_LIBRARY_ROOTS__0=str(media),
               YOMIFOLD_NATIVE_REPOSITORIES_ENABLED=str(int(bool(enabled))),
               YOMIFOLD_EXTENSION_FIXTURE_ORIGIN=fixture.origin,
               YOMIFOLD_EXTENSION_FIXTURE_CA_SHA256=cert_pin or fixture.cert_sha256)
    if enabled is None:
        del env["YOMIFOLD_NATIVE_REPOSITORIES_ENABLED"]
    if verifier and not args.packaged_verifier:
        env["YOMIFOLD_APKSIGNER_PATH"] = str((args.tools / "apksigner").resolve())
        env["YOMIFOLD_AAPT2_PATH"] = str((args.tools / "aapt2").resolve())
    with (folder / (name + ".log")).open("wb") as log:
        binary = args.unverified_server if not verifier and args.packaged_verifier else args.server
        launch = [str(binary.resolve())] if binary.suffix.lower() != ".dll" else [str(args.dotnet.resolve()), str(binary.resolve())]
        proc = subprocess.Popen(launch, cwd=binary.resolve().parent,
                                env=env, stdout=log, stderr=log)
        try:
            client = Client(url)
            for _ in range(160):
                if proc.poll() is not None:
                    raise RuntimeError(f"Server exited; see {name}.log")
                try:
                    client.request("/healthz")
                    break
                except (OSError, urllib.error.URLError):
                    time.sleep(.25)
            else:
                raise RuntimeError(f"Server startup timeout; see {name}.log")
            yield client
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()

def media_fixture(folder):
    folder.mkdir()
    # Synthetic valid PNG, from standard-library zlib, no copyrighted content.
    import struct, zlib
    def chunk(name, value):
        return struct.pack(">I", len(value)) + name + value + struct.pack(">I", zlib.crc32(name + value))
    data = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 2, 2, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(b"\x00" + b"\x22\x55\x99"*2 + b"\x00" + b"\x99\x55\x22"*2)) + chunk(b"IEND", b"")
    file = folder / "Synthetic Local Chapter 001.cbz"
    with zipfile.ZipFile(file, "w") as z:
        z.writestr("001.png", data)
    return file

def installed(client, code=None):
    rows = client.state()["installed"]
    if code is None:
        assert not rows, rows
        return
    assert len(rows) == 1, rows
    row = rows[0]
    assert row["packageName"] == PACKAGE and int(row["versionCode"]) == code and row["state"] == STATE, row
    assert [x["id"] for x in row["sources"]] == SOURCE_IDS
    assert all(isinstance(x["id"], str) for x in row["sources"])
    return row

def inspect_and_add(client, fixture, path="/repo.json"):
    info = client.write("/repositories/inspect", {"url": fixture.origin + path})
    assert info["signer"] == fixture.signers["trusted"] and int(info["extensionCount"]) == 1, info
    client.write("/repositories", {"url": info["url"], "signer": info["signer"]})
    repo = next(r for r in client.state()["repositories"] if r["url"] == info["url"])
    assert repo["signer"] == info["signer"]
    return repo["id"]

def install(client, rid, fixture, code, status=(200,201,204), signer=None):
    return client.write("/install", {"repositoryId": rid, "packageName": PACKAGE, "versionCode": code,
                                     "signer": signer or fixture.signers["trusted"]}, status=status)

class CheckpointChecks(dict):
    """Save completed assertions promptly so interrupted tests never look complete."""
    def __init__(self, args, folder, fixture):
        super().__init__()
        self.folder = folder
        self.fixture = fixture
        self.server_digest = file_sha(args.server.resolve())

    def __setitem__(self, key, value):
        super().__setitem__(key, value)
        checkpoint = self.folder / "partial-result.json"
        temporary = checkpoint.with_suffix(".tmp")
        temporary.write_text(json.dumps({"complete":False, "serverDllSha256":self.server_digest,
            "checks":dict(self),"fixtureRequests":list(self.fixture.requests)}, indent=2))
        temporary.replace(checkpoint)
        print("PASS", key, value, flush=True)

def protobuf_fixture(fixture):
    def varint(n):
        return bytes([n]) if n < 128 else bytes([(n & 127) | 128]) + varint(n >> 7)
    def field(tag, value):
        if isinstance(value, int):
            return varint(tag << 3) + varint(value)
        if isinstance(value, str):
            value = value.encode()
        return varint(tag << 3 | 2) + varint(len(value)) + value
    entry = (field(1, "Synthetic protobuf") + field(2, PACKAGE) +
             field(3, field(1, fixture.origin + "/apk/v1.apk")) +
             field(4, "1.4") + field(5, 1) + field(6, "1.4.1"))
    for source_id, lang in zip(SOURCE_IDS, ("en", "other")):
        entry += field(8, field(1, int(source_id)) + field(2, "Test") + field(3, lang))
    return field(1, "Synthetic Store") + field(3, fixture.signers["trusted"]) + field(101, field(1, entry))

def run_tests(args, fixture, folder, media, local_file, password):
    checks = CheckpointChecks(args, folder, fixture)
    errors = (400, 409, 422, 502, 503)
    original_digest = file_sha(local_file)
    with host(args, fixture, folder, media, password, "disabled", enabled=False) as c:
        c.login(password)
        assert not c.state()["enabled"] and not c.state()["runtimeAvailable"]
        c.write("/repositories/inspect", {"url": fixture.origin + "/repo.json"}, status=403)
        c.write("/settings", {"enabled": True}, status=403)
        checks["defaultDisabled"] = True
    isolated = folder / "protobuf-test"
    isolated.mkdir()
    with host(args, fixture, isolated, media, password, "owner", enabled=None) as c:
        c.login(password)
        assert not c.state()["enabled"]
        c.request(BASE + "/settings", 400, method="POST", payload={"enabled":True})
        c.write("/settings", {"enabled":True})
        index = protobuf_fixture(fixture)
        zipped = gzip.compress(index)
        for body in (index[:-1], index + index, zipped[:-4], bytes([255])*14, zipped[:-4]+(17000000).to_bytes(4,"little")):
            fixture.responses["/bad.pb"] = (body, "application/octet-stream", 200)
            c.write("/repositories/inspect", {"url":fixture.origin + "/bad.pb"}, status=400)
        fixture.responses["/raw.pb"] = (index, "application/octet-stream", 200)
        assert c.write("/repositories/inspect", {"url":fixture.origin + "/raw.pb"})["extensionCount"] == 1
        fixture.responses["/index.pb"] = (zipped, "application/octet-stream", 200)
        proto_id = inspect_and_add(c, fixture, "/index.pb")
        install(c, proto_id, fixture, 1)
        installed(c, 1)
        c.write("/settings", {"enabled":False})
        assert not c.state()["enabled"]
        c.write("/repositories/inspect", {"url":fixture.origin + "/index.pb"}, status=403)
    with host(args, fixture, isolated, media, password, "restart", enabled=None) as c:
        c.login(password)
        assert not c.state()["enabled"]
        c.write("/settings", {"enabled":True})
        installed(c, 1)
    with host(args, fixture, isolated, media, password, "enabled-restart", enabled=None) as c:
        c.login(password)
        assert c.state()["enabled"] and c.state()["catalog"][0]["compatible"]
        checks["ownerOptInAndSignedProtobufRestart"] = True
    with host(args, fixture, folder, media, password, "production-loopback-denied", mode="Production") as c:
        c.login(password)
        c.write("/repositories/inspect", {"url": fixture.origin + "/repo.json"}, status=errors)
        checks["productionFixtureExceptionDenied"] = True
    with host(args, fixture, folder, media, password, "untrusted-tls", cert_pin="0"*64) as c:
        c.login(password)
        c.write("/repositories/inspect", {"url": fixture.origin + "/repo.json"}, status=errors)
        checks["wrongCertificatePinDenied"] = True
    with host(args, fixture, folder, media, password, "no-verifier", verifier=False) as c:
        c.login(password)
        assert c.state()["enabled"] and not c.state()["verificationAvailable"]
        no_verifier_rid = inspect_and_add(c, fixture)
        install(c, no_verifier_rid, fixture, 1, (409,503))
        installed(c)
        c.write(f"/repositories/{no_verifier_rid}", method="DELETE")
        checks["verifierUnavailableVisibleAndInstallBlocked"] = True
    with host(args, fixture, folder, media, password, "enabled") as c:
        c.request(BASE, 401)
        c.login(password)
        status = c.state()
        assert status["enabled"] and status["verificationAvailable"] and not status["runtimeAvailable"]
        c.request(BASE + "/repositories/inspect", 400, method="POST", payload={"url":fixture.origin + "/repo.json"})
        reader_token = c.request("/api/yomi/reader-token", 200, method="POST", csrf=True)["token"]
        Client(c.base).request(BASE, (401,403), bearer=reader_token)
        checks["ownerAuthCsrfAndReaderTokenDenied"] = True
        # Reject ordinary loopback, clear-text and redirects before accessing their destinations.
        before = len(fixture.requests)
        for u in ("http://127.0.0.1:1/repo.json", "https://127.0.0.1:1/repo.json", "https://[::1]/repo.json"):
            c.write("/repositories/inspect", {"url": u}, status=errors)
        assert len(fixture.requests) == before
        c.write("/repositories/inspect", {"url": fixture.origin + "/redirect.json"}, status=errors)
        assert fixture.requests[before:] == ["/redirect.json"], fixture.requests[before:]
        checks["cleartextLoopbackRedirectDenied"] = True
        c.write("/repositories", {"url": fixture.origin + "/repo.json", "signer": "0"*64}, status=errors)
        assert not c.state()["repositories"]
        external = c.write("/repositories/inspect", {"url": fixture.origin + "/modern-external.json"})
        assert external["extensionCount"] == 1
        for path in ("/modern-external-unsafe.json", "/modern-resource-unsafe.json", "/legacy-redirect/repo.json"):
            c.write("/repositories/inspect", {"url": fixture.origin + path}, status=errors)
        checks["sameOriginCurrentExternalListAndUnsafeUrls"] = True
        rid = inspect_and_add(c, fixture, "/index.min.json")
        mid = inspect_and_add(c, fixture, "/modern.json")
        state = c.state()
        assert len(state["catalog"]) == 2
        assert all(set(x["languages"]) == {"en","fr"} and [s["id"] for s in x["sources"]] == SOURCE_IDS for x in state["catalog"])
        assert len(c.state("?query=multilingual&language=fr&installed=false")["catalog"]) == 2
        assert not c.state("?query=no-match")["catalog"]
        assert not c.state("?language=ja")["catalog"]
        checks["legacyModernCatalogAndFilters"] = True
        assert "/icon/fixture.png" not in fixture.requests
        assert sum(x["hasIcon"] for x in state["catalog"]) == 1 and "iconUrl" not in json.dumps(state)
        icon = f"{BASE}/repositories/{mid}/icons/{PACKAGE}"
        Client(c.base).request(icon, (401,403))
        c.request(f"{BASE}/repositories/{rid}/icons/{PACKAGE}", 204)
        assert "/icon/fixture.png" not in fixture.requests
        png = c.request(icon)
        assert png.startswith(b"\x89PNG") and c.request(icon) == png
        assert fixture.requests.count("/icon/fixture.png") == 1
        checks["ownerOnlyLazyCachedIcons"] = True
        install(c, rid, fixture, 1, errors, signer="0"*64)
        installed(c)
        install(c, rid, fixture, 1)
        first = installed(c, 1)
        assert first["sha256"] == sha(fixture.artifacts["v1.apk"]) and first["repositoryId"] == rid
        artifact_folder = folder / "db" / "native-extension-artifacts"
        assert file_sha(artifact_folder / (first["sha256"] + ".apk")) == first["sha256"]
        checks["actualSignedV1StoredSha256"] = first["sha256"]
        assert any(x["repositoryId"] == rid for x in c.state("?installed=true")["catalog"])
        # Cached API reads and ordinary local library scan/series do not fetch extension repos.
        before = len(fixture.requests)
        roots = c.request("/api/library/roots")
        root = next(x for x in roots if Path(x["path"]).resolve() == media.resolve())
        root_id = root["id"]
        c.request(f"/api/library/roots/{root_id}/scan", 202, method="POST", csrf=True)
        for _ in range(160):
            item = next(x for x in c.request("/api/library/roots") if x["id"] == root_id)
            if item["state"] not in ("queued","scanning"):
                assert item["state"] == "complete", item
                break
            time.sleep(.25)
        else: raise AssertionError("local scan did not complete")
        local_before = c.request(f"/api/library/roots/{root_id}/files")
        assert local_before["items"]
        c.state()
        c.request(f"/api/library/roots/{root_id}/series")
        assert len(fixture.requests) == before, fixture.requests[before:]
        checks["ordinaryLibraryNoRepoNetwork"] = True
        c.write(f"/repositories/{mid}", method="DELETE")
        c.request(icon, 204)
        install(c, rid, fixture, 1, errors)
        installed(c, 1)
        # Actual signed but wrong signer/metadata, tampered, redirect and version mismatches
        # must not replace the known-good installed artifact.
        for name in ("wrong", "tampered", "package", "version", "notextension", "missingclass", "native", "unsigned", "redirect-apk", "oversize-apk"):
            fixture.update(name)
            c.write(f"/repositories/{rid}/refresh")
            install(c, rid, fixture, 2, errors)
            assert installed(c, 1)["sha256"] == first["sha256"], name
            assert file_sha(artifact_folder / (first["sha256"] + ".apk")) == first["sha256"], name
            assert [p.name for p in artifact_folder.glob("*.apk")] == [first["sha256"]+".apk"], name
        checks["invalidArtifactsPreserveInstallation"] = True
        bounded = {}
        for name in fixture.invalid:
            fixture.update(name)
            c.write(f"/repositories/{rid}/refresh")
            started = time.monotonic()
            install(c, rid, fixture, 2, 400)
            elapsed = time.monotonic() - started
            assert elapsed < 10 and installed(c, 1)["sha256"] == first["sha256"], name
            assert not list(artifact_folder.glob("*.part")), name
            bounded[name] = round(elapsed * 1000, 1)
        checks["malformedAndResourceRejectionsMs"] = bounded
        fixture.update("unsupported")
        c.write(f"/repositories/{rid}/refresh")
        item = c.state()["catalog"][0]
        assert not item["compatible"], item
        install(c, rid, fixture, 3, errors)
        assert installed(c, 1)["sha256"] == first["sha256"]
        checks["unsupportedLibraryFailsClosed"] = True
        # A same-signer but unrelated repository cannot replace the pinned provenance.
        fixture.update("v2")
        other = inspect_and_add(c, fixture, "/other/repo.json")
        install(c, other, fixture, 2, errors)
        assert installed(c, 1)["repositoryId"] == rid
        c.write(f"/repositories/{other}", method="DELETE")
        checks["repositoryOriginCannotSubstitute"] = True
        # A different package may not claim an installed source's full-width ID.
        collision = {"name":"Synthetic collision","pkg":"org.yomifold.synthetic.other","apk":"package.apk",
            "lang":"all","code":2,"version":"1.4.2","nsfw":0,"sources":fixture.legacy_sources()}
        fixture.set_json("/other/index.min.json", [collision])
        conflict = inspect_and_add(c, fixture, "/other/repo.json")
        before = len(fixture.requests)
        c.write("/install", {"repositoryId":conflict,"packageName":"org.yomifold.synthetic.other",
            "versionCode":2,"signer":fixture.signers["trusted"]}, status=409)
        assert len(fixture.requests)==before
        c.write(f"/repositories/{conflict}", method="DELETE")
        checks["claimedSourceCollisionDeniedBeforeDownload"] = True
        # A slow explicit repository refresh must not hold the Library route hostage.
        from concurrent.futures import ThreadPoolExecutor
        fixture.update("slow")
        fixture.blocked.clear()
        fixture.release.clear()
        refresh_client = Client(c.base)
        refresh_client.login(password)
        with ThreadPoolExecutor(1) as pool:
            future = pool.submit(refresh_client.write, f"/repositories/{rid}/refresh")
            try:
                assert fixture.blocked.wait(10), "refresh did not reach slow fixture"
                started=time.monotonic()
                assert c.request(f"/api/library/roots/{root_id}/files")["items"] == local_before["items"]
                checks["localReadWhileRepoRefreshBlockedMs"] = round((time.monotonic()-started)*1000, 1)
                assert not future.done(), "slow refresh should still be blocked"
                c.write("/repositories/inspect", {"url":fixture.origin+"/repo.json"}, status=409)
                assert not future.done(), "mutation gate should reject while refresh is blocked"
            finally:
                fixture.release.set()
            future.result()
        checks["catalogMutationGateAndLibraryReadIndependent"] = True
        # Refresh failures preserve last known catalog and installed hash.
        fixture.update("v2")
        c.write(f"/repositories/{rid}/refresh")
        assert c.state()["catalog"][0]["updateAvailable"]
        for name in ("malformed","duplicate","duplicate-source","duplicate-field","unavailable","changed-signer","outside-apk","oversize"):
            fixture.update(name)
            c.write(f"/repositories/{rid}/refresh", status=errors)
            assert int(c.state()["catalog"][0]["versionCode"]) == 2, name
            assert c.state()["repositories"][0]["status"]=="stale", name
            install(c, rid, fixture, 2, 409)
            assert installed(c, 1)["sha256"] == first["sha256"], name
        checks["refreshFailuresRetainCatalog"] = True
        fixture.update("v2")
        c.write(f"/repositories/{rid}/refresh")
        install(c, rid, fixture, 2)
        second = installed(c, 2)
        assert second["sha256"] == sha(fixture.artifacts["v2.apk"]) and second["signer"] == first["signer"]
        assert file_sha(artifact_folder / (second["sha256"] + ".apk")) == second["sha256"]
        checks["actualSignedV2UpdatedSha256"] = second["sha256"]
        assert not (artifact_folder / (first["sha256"] + ".apk")).exists()
        fixture.update("v1")
        c.write(f"/repositories/{rid}/refresh")
        install(c, rid, fixture, 1, errors)
        assert installed(c, 2)["sha256"] == second["sha256"]
        checks["sameSignerUpgradeAndDowngradeRejected"] = True
        assert c.request(f"/api/library/roots/{root_id}/files")["items"] == local_before["items"]
        assert file_sha(local_file) == original_digest
        checks["localLibraryUnchanged"] = True
        c.write(f"/repositories/{rid}", method="DELETE")
        assert not c.state()["repositories"] and not c.state()["catalog"]
        assert installed(c, 2)["sha256"] == second["sha256"]
        assert file_sha(artifact_folder / (second["sha256"] + ".apk")) == second["sha256"]
        checks["removePreservesInstall"] = True
    with host(args, fixture, folder, media, password, "restart") as c:
        c.login(password)
        assert not c.state()["repositories"] and not c.state()["catalog"]
        assert installed(c, 2)["sha256"] == second["sha256"]
        assert c.request(f"/api/library/roots/{root_id}/files")["items"] == local_before["items"]
        assert inspect_and_add(c, fixture) == rid
        c.write("/installed/" + PACKAGE, method="DELETE")
        installed(c)
        install(c, rid, fixture, 1, 409)  # History prevents downgrade after uninstall.
        c.write(f"/repositories/{rid}", method="DELETE")
        assert not list(artifact_folder.glob("*.apk"))
        checks["restartPersistsAndUninstall"] = True
    # No raw DB or credentials delivered: only schema integrity result.
    dbs = list((folder / "db").rglob("*.db")) + list((folder / "db").rglob("*.sqlite")) + list((folder / "db").rglob("*.sqlite3"))
    history = None
    for db in dbs:
        with sqlite3.connect(db) as conn:
            assert conn.execute("PRAGMA integrity_check").fetchone() == ("ok",)
            assert not conn.execute("PRAGMA foreign_key_check").fetchall()
            if conn.execute("SELECT 1 FROM sqlite_master WHERE name='native_extension_history'").fetchone():
                history = conn.execute("SELECT event,version_code,sha256,signer,repository_url,sources_json FROM native_extension_history ORDER BY id").fetchall()
                assert conn.execute("SELECT count(*) FROM native_extension_installed").fetchone() == (0,)
    assert dbs and history is not None, "no native extension database found"
    assert [(r[0],r[1],r[2]) for r in history] == [
        ("install",1,first["sha256"]),("update",2,second["sha256"]),("uninstall",2,second["sha256"])], history
    assert all(r[3]==fixture.signers["trusted"] and r[4]==fixture.origin+"/repo.json" for r in history)
    assert all([str(v.get("id",v.get("Id"))) for v in json.loads(r[5])]==SOURCE_IDS for r in history)
    checks["dbIntegrityAndProvenance"] = True
    return checks

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--dotnet", type=Path, required=True)
    p.add_argument("--server", type=Path, required=True)
    p.add_argument("--tools", type=Path, required=True)
    p.add_argument("--android-jar", type=Path, required=True)
    p.add_argument("--ecj", type=Path)
    p.add_argument("--fixture-cache", type=Path, help="Optional disposable cache of public signed synthetic APK bytes and signer fingerprints only; no keys.")
    p.add_argument("--out", type=Path, required=True)
    p.add_argument("--packaged-verifier", action="store_true", help="Test the private verifier without tool environment settings.")
    p.add_argument("--unverified-server", type=Path, help="Isolated negative-control build without a usable verifier.")
    p.add_argument("--serve", action="store_true", help="Hold disposable real server + TLS repo for browser test. stop file ends session.")
    p.add_argument("--serve-no-verifier", action="store_true", help="Use --serve with official verifier unavailable.")
    p.add_argument("--serve-disabled", action="store_true", help="Use --serve with experimental repository manager disabled.")
    args = p.parse_args()
    if (args.serve_no_verifier or args.serve_disabled) and not args.serve:
        p.error("--serve-no-verifier/--serve-disabled require --serve")
    if args.packaged_verifier and (not args.serve or args.serve_no_verifier) and not args.unverified_server:
        p.error("--packaged-verifier requires --unverified-server for the unavailable-verifier control")
    args.out = args.out.resolve()
    args.out.mkdir(parents=True, exist_ok=False)
    password = "Synthetic fixture " + secrets.token_hex(16)
    fixture_dir = args.out / "fixture"
    fixture_dir.mkdir()
    fixture = FixtureRepository(args, fixture_dir)
    media = args.out / "media"
    local_file = media_fixture(media)
    try:
        if args.serve:
            with host(args, fixture, args.out, media, password, "browser-host", verifier=not args.serve_no_verifier, enabled=None if args.serve_disabled or args.packaged_verifier else True) as c:
                (args.out / "ready.json").write_text(json.dumps({"enableInUi": args.packaged_verifier, "baseUrl": c.base, "repositoryUrl": fixture.origin + "/repo.json",
                    "signer": fixture.signers["trusted"], "password": password, "packageName": PACKAGE,
                    "modernUrl": fixture.origin + "/modern.json", "sourceIds": SOURCE_IDS}, indent=2))
                while not (args.out / "stop").exists():
                    variant_file = args.out / "variant"
                    if variant_file.exists():
                        desired = variant_file.read_text().strip()
                        if desired != fixture.variant:
                            fixture.update(desired)
                            (args.out / "variant-ready").write_text(desired)
                    time.sleep(.2)
        else:
            server_digest = file_sha(args.server.resolve())
            test_digest = file_sha(Path(__file__).resolve())
            checks = run_tests(args, fixture, args.out, media, local_file, password)
            assert file_sha(args.server.resolve()) == server_digest, "server binary changed during validation"
            assert file_sha(Path(__file__).resolve()) == test_digest, "test harness changed during validation"
            result = {"scope":"Actual Yomifold owner-authenticated repository API + signed storage only; no APK execution, no real sources.",
                      "complete":True, "serverDllSha256":server_digest, "testSha256":test_digest,
                      "checks":checks, "fixtureRequests":fixture.requests,
                      "artifactDigests":{name:sha(data) for name,data in fixture.artifacts.items()}}
            (args.out / "result.json").write_text(json.dumps(result, indent=2))
            print(json.dumps(result, indent=2))
    finally:
        fixture.close()

if __name__ == "__main__":
    main()
