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
            result = json.loads(browser.request("/api/maintenance/cache/maintain", 200, method="POST", token=browser.csrf(), body={}))
            assert result["images"] == 1 and result["imageBytes"] == 6, result
            with closing(sqlite3.connect(data / "cover-cache.sqlite")) as artwork, artwork:
                assert artwork.execute("SELECT COUNT(*) FROM image WHERE sha256=?", (orphan,)).fetchone() == (0,)
            assert json.loads(browser.request("/api/maintenance/storage", 200))["keepDays"] == 30
    print("Passed explicit cache maintenance and opt-in backup retention.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", required=True)
    verify(str(Path(parser.parse_args().app).resolve()))
