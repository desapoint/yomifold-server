"""Verify explicit cache maintenance, retention reporting and restart policy."""
import argparse
import datetime
import json
import sqlite3
import time
from contextlib import closing
from hashlib import sha256
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4

from foundation_smoke import Browser, start_app, wait_for_server


def snapshot(data, group, days):
    created = datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(days=days)
    path = data / group / (created.strftime("%Y%m%dT%H%M%S") + "000Z-schema-1-" + uuid4().hex)
    path.mkdir(parents=True)
    (path / "organizer.sqlite").write_bytes(b"retention fixture")
    (path / "manifest.json").write_text(json.dumps({"Format": 1, "Files": [{"Path": "organizer.sqlite"}]}), encoding="utf-8")
    return path


def verify_cache_cleanup(browser, data, orphan):
    preview_url = "/api/maintenance/cache/preview"
    action_url = "/api/maintenance/cache/maintain"
    token = browser.csrf()
    linked = bytes.fromhex("22" * 32)
    stale_archive = bytes.fromhex("33" * 32)
    root = str(uuid4()).upper()
    provider = ("anilist", "123", 1, json.dumps({"title": "Keep cached metadata"}))
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
        db.execute("ATTACH DATABASE ? AS artwork", (str(data / "cover-cache.sqlite"),))
        db.execute("INSERT INTO library_root(id, path_key, state) VALUES (?, ?, 'paused')", (root, str(data / "offline")))
        db.execute("INSERT INTO provider_listing_cache VALUES (?, ?, ?, ?)", provider)
        db.execute("INSERT INTO artwork.image(sha256, data, thumbnail_data) VALUES (?, ?, ?)", (linked, b"kept", b"small"))
        db.execute("UPDATE artwork.image SET thumbnail_data = ? WHERE sha256 = ?", (b"thumb", orphan))
        db.execute("INSERT INTO artwork.archive_cover VALUES (?, ?, '01.webp', 4)", (stale_archive, orphan))
    expected = {"images": 2, "imageBytes": 10, "thumbnailBytes": 10, "expiredProviderEntries": 0}
    blocked = json.loads(browser.request(preview_url, 200))
    assert browser.headers["Cache-Control"] == "no-store"
    assert blocked["eligible"] == expected and not blocked["canMaintain"]
    assert blocked["cacheBytes"] >= 20
    browser.request(action_url, 409, method="POST", token=token, body={})
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
        db.execute("ATTACH DATABASE ? AS artwork", (str(data / "cover-cache.sqlite"),))
        assert db.execute("SELECT COUNT(*) FROM artwork.archive_cover").fetchone() == (1,)
        assert db.execute("SELECT COUNT(*) FROM artwork.image").fetchone() == (2,)
        db.execute("UPDATE library_root SET state = 'offline' WHERE id = ?", (root,))
    ready = json.loads(browser.request(preview_url, 200))
    assert ready["eligible"] == expected and ready["canMaintain"]

    # A cover linked after preview is protected when cleanup rechecks eligibility.
    with closing(sqlite3.connect(data / "cover-cache.sqlite")) as artwork, artwork:
        artwork.execute("INSERT INTO folder_cover VALUES (?, ?, 'cover.webp', ?)", (root, "series", linked))
    result = json.loads(browser.request(action_url, 200, method="POST", token=token, body={}))
    assert result == {"images": 1, "imageBytes": 6, "thumbnailBytes": 5, "expiredProviderEntries": 0}, result
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
        db.execute("ATTACH DATABASE ? AS artwork", (str(data / "cover-cache.sqlite"),))
        assert db.execute("SELECT data, thumbnail_data FROM artwork.image WHERE sha256 = ?", (linked,)).fetchone() == (b"kept", b"small")
        assert db.execute("SELECT COUNT(*) FROM artwork.archive_cover").fetchone() == (0,)
        assert db.execute("SELECT COUNT(*) FROM artwork.image").fetchone() == (1,)
        assert db.execute("SELECT * FROM provider_listing_cache").fetchall() == [provider]
    empty = json.loads(browser.request(preview_url, 200))["eligible"]
    assert empty == {"images": 0, "imageBytes": 0, "thumbnailBytes": 0, "expiredProviderEntries": 0}
    assert json.loads(browser.request(action_url, 200, method="POST", token=token, body={})) == empty


def verify(app):
    with TemporaryDirectory(prefix="yomifold-maintenance-") as directory:
        data = Path(directory) / "data"
        data.mkdir()
        old = snapshot(data, "upgrade-backups", 90)
        latest = snapshot(data, "upgrade-backups", 60)
        protected = snapshot(data, "maintenance-backups", 120)
        modified = snapshot(data, "upgrade-backups", 100)
        (modified / "personal.txt").write_text("preserve")
        password = uuid4().hex
        orphan = bytes.fromhex("11" * 32)
        with start_app(app, data, None, password) as url:
            wait_for_server(url)
            browser = Browser(url)
            browser.request("/api/maintenance/storage", 401)
            browser.request("/api/maintenance/cache/preview", 401)
            browser.sign_in(password)
            report = json.loads(browser.request("/api/maintenance/storage", 200))
            assert report["keepDays"] == 0 and report["upgradeBackups"]["count"] == 2, report
            assert report["maintenanceBackups"]["count"] == 1
            assert old.exists() and latest.exists() and protected.exists()
            with closing(sqlite3.connect(data / "cover-cache.sqlite")) as artwork, artwork:
                artwork.execute("INSERT INTO image(sha256,data,encoder_version) VALUES (?, ?, 1)", (orphan, b"unused"))
            browser.request("/api/maintenance/cache/maintain", 400, method="POST", body={})
            browser.request("/api/maintenance/backup-retention", 400, method="POST", body={"keepDays": 30})
            browser.request("/api/maintenance/backup-retention", 400, method="POST", token=browser.csrf(), body={"keepDays": -1})
            browser.request("/api/maintenance/backup-retention", 200, method="POST", token=browser.csrf(), body={"keepDays": 30})
            assert old.exists(), "Saving settings must not immediately delete backups."
        with closing(sqlite3.connect(data / "cover-cache.sqlite")) as artwork, artwork:
            artwork.execute("ALTER TABLE image DROP COLUMN etag")
        with start_app(app, data, None, password) as url:
            wait_for_server(url)
            browser = Browser(url)
            browser.sign_in(password)
            for _ in range(60):
                if not old.exists():
                    break
                time.sleep(.1)
            assert not old.exists() and latest.exists() and protected.exists() and modified.exists()
            with closing(sqlite3.connect(data / "cover-cache.sqlite")) as artwork, artwork:
                restored = artwork.execute("SELECT data, etag FROM image WHERE sha256=?", (orphan,)).fetchone()
                assert restored == (b"unused", sha256(b"unused").hexdigest()), "Startup must preserve and backfill cached images."
            verify_cache_cleanup(browser, data, orphan)
            assert json.loads(browser.request("/api/maintenance/storage", 200))["keepDays"] == 30
    print("Passed explicit cache maintenance and opt-in backup retention.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", required=True)
    verify(str(Path(parser.parse_args().app).resolve()))
