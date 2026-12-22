"""Exercise the published server through its browser-facing HTTP API."""

import argparse
from base64 import b64decode
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, contextmanager
from hashlib import sha256
from http.cookiejar import CookieJar
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import json
import lzma
import os
import re
from shutil import copytree, rmtree
import socket
import sqlite3
import struct
import subprocess
import tempfile
import threading
import time
import traceback
from urllib.error import HTTPError, URLError
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.request import HTTPCookieProcessor, Request, build_opener
from uuid import UUID, uuid4
from zipfile import ZIP_DEFLATED, ZipFile
import zlib


BOOTSTRAP_VARIABLE = "MANGA_ORGANIZER_BOOTSTRAP_PASSWORD"
LIBRARY_ROOTS = "/api/library/roots"


class Browser:
    def __init__(self, url, cookies=None):
        self.url = url
        self.cookies = CookieJar() if cookies is None else cookies
        self.opener = build_opener(HTTPCookieProcessor(self.cookies))
        self.headers = None

    def request(self, path, expected, *, method="GET", body=None, token=None, setup_token=None, bearer=None, headers=None):
        headers = dict(headers or {})
        if setup_token is not None:
            headers["X-Setup-Token"] = setup_token
        if token is not None:
            headers["X-CSRF-Token"] = token
        if bearer is not None:
            headers["Authorization"] = "Bearer " + bearer
        if isinstance(body, bytes):
            headers["Content-Type"] = "application/octet-stream"
        elif body is not None:
            headers["Content-Type"] = "application/json"
            body = json.dumps(body).encode()
        request = Request(self.url + path, data=body, headers=headers, method=method)
        try:
            # Allow scan polling and provider pacing on hosted Windows runners.
            response = self.opener.open(request, timeout=15)
        except HTTPError as error:
            response = error
        with response:
            detail = response.read(1024).decode(errors="replace") if (
                response.status != expected and response.status == 409 and path.startswith("/api/file-operations/")
            ) else ""
            assert response.status == expected, (method, path, response.status, expected, detail)
            self.headers = response.headers
            return response.read()

    def csrf(self):
        return json.loads(self.request("/api/csrf", 200))["token"]

    def sign_in(self, password, expected=204):
        self.request("/api/session", expected, method="POST", body={"password": password}, token=self.csrf())

    def server_id(self):
        return UUID(json.loads(self.request("/api/server", 200))["id"])

    def roots(self):
        return json.loads(self.request(LIBRARY_ROOTS, 200))

    def files(self, root_id, query=""):
        return json.loads(self.request(f"{LIBRARY_ROOTS}/{root_id}/files{query}", 200))

    def series(self, root_id, query=""):
        return json.loads(self.request(f"{LIBRARY_ROOTS}/{root_id}/series{query}", 200))

    def scan(self, root_id, expected_state="complete", *, full=False):
        path = f"{LIBRARY_ROOTS}/{root_id}/scan" + ("?full=true" if full else "")
        self.request(path, 202, method="POST", token=self.csrf())
        deadline = time.monotonic() + 45
        while True:
            root = next(root for root in self.roots() if root["id"] == root_id)
            if root["state"] not in {"queued", "scanning"}:
                assert root["state"] == expected_state, root
                return root
            if time.monotonic() >= deadline:
                raise AssertionError(f"Scan did not complete within 45 seconds: {root}")
            time.sleep(0.25)


def drop_simple_chapter_mapping_schema(database):
    triggers = database.execute("SELECT name FROM sqlite_schema WHERE type = 'trigger' AND "
                                "(name GLOB 'simple_chapter_mapping_*' OR name GLOB 'yomi_catalog_epoch_release_layout_*' "
                                "OR name GLOB 'yomi_catalog_epoch_reader_*')").fetchall()
    for (trigger,) in triggers:
        database.execute(f'DROP TRIGGER "{trigger}"')
    database.execute("DROP TABLE IF EXISTS simple_chapter_mapping")
    for table, column in (("reader_page_review", "skipped_start"), ("yomi_virtual_chapter", "sequence_revision")):
        if column in {row[1] for row in database.execute(f"PRAGMA table_info({table})")}:
            database.execute(f"ALTER TABLE {table} DROP COLUMN {column}")


def drop_metadata_polling_schema(database):
    triggers = database.execute(
        """SELECT name FROM sqlite_schema WHERE type = 'trigger'
            AND (name GLOB 'import_draft_poll_*' OR name GLOB 'metadata_queue_poll_*')"""
    ).fetchall()
    for (trigger,) in triggers:
        database.execute(f'DROP TRIGGER "{trigger}"')
    database.execute("DROP TABLE IF EXISTS metadata_queue_revision")
    if any(row[1] == "import_draft_revision" for row in database.execute("PRAGMA table_info(library_folder)")):
        database.execute("ALTER TABLE library_folder DROP COLUMN import_draft_revision")


def drop_reader_visibility_schema(database):
    drop_metadata_polling_schema(database)
    drop_simple_chapter_mapping_schema(database)
    if any(row[1] == "review_generation" for row in database.execute("PRAGMA table_info(yomi_catalog_epoch)")):
        for action in ("INSERT", "UPDATE", "DELETE"):
            trigger = "yomi_catalog_epoch_page_review_" + action.lower()
            database.execute(f"DROP TRIGGER {trigger}")
            database.execute(f"CREATE TRIGGER {trigger} AFTER {action} ON reader_page_review "
                             "BEGIN UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1; END")
        database.execute("DROP TRIGGER yomi_catalog_projection_delete")
        database.execute("DROP TABLE yomi_catalog_projection_content")
        database.execute("ALTER TABLE yomi_catalog_epoch DROP COLUMN review_generation")
    if any(row[1] == "catalog_version" for row in database.execute("PRAGMA table_info(yomi_catalog_projection)")):
        database.execute("ALTER TABLE yomi_catalog_projection DROP COLUMN catalog_version")
    database.execute("DROP VIEW IF EXISTS active_reader_review_chapters")
    database.execute("DROP VIEW IF EXISTS active_reader_review_projection")
    database.execute("DROP TABLE IF EXISTS reader_review_chapter_count")
    database.execute("DROP TABLE IF EXISTS reader_review_hidden_range")
    database.execute("DROP TABLE IF EXISTS reader_review_projection")
    columns = {row[1] for row in database.execute("PRAGMA table_info(series_cover_preference)")}
    for column in {"thumbnail_data", "thumbnail_etag"}.intersection(columns):
        database.execute(f"ALTER TABLE series_cover_preference DROP COLUMN {column}")


def drop_yomi_registry_schema(database):
    # Synthetic downgrades through version 99 also remove the later release tables.
    drop_reader_visibility_schema(database)
    database.execute("DROP VIEW IF EXISTS reader_review_excluded_ranges")
    database.execute("DROP VIEW IF EXISTS reader_review_chapter_ranges")
    database.execute("DROP VIEW IF EXISTS active_reader_page_review")
    database.execute("DROP TABLE IF EXISTS reader_page_review")
    database.execute("DROP TABLE IF EXISTS volume_file_preference")
    database.execute("DROP TABLE IF EXISTS provisional_chapter_read")
    database.execute("DROP INDEX IF EXISTS library_file_mobile_source")
    database.execute("DROP TABLE IF EXISTS provisional_chapter_number")
    database.execute("DROP TABLE IF EXISTS reader_release_policy")
    database.execute("DROP TABLE IF EXISTS publication_release_assignment")
    database.execute("DROP TABLE IF EXISTS import_publication_release_draft")
    triggers = database.execute("SELECT name FROM sqlite_schema WHERE type = 'trigger' AND name GLOB 'yomi_catalog_epoch_*'").fetchall()
    for (trigger,) in triggers:
        database.execute(f'DROP TRIGGER "{trigger}"')
    for table in ("yomi_catalog_projection", "yomi_virtual_chapter", "yomi_catalog_epoch"):
        database.execute(f"DROP TABLE IF EXISTS {table}")


def drop_published_cover_schema(database):
    drop_yomi_registry_schema(database)
    database.execute("DROP TABLE IF EXISTS reader_mapped_progress_event")
    database.execute("DROP TABLE IF EXISTS reader_mapped_progress")
    for table in ("mihon_release_entry", "mihon_release_export", "publication_release_page", "publication_release_source", "publication_release_revision", "publication_release"):
        database.execute(f"DROP TABLE IF EXISTS {table}")
    database.execute("DROP INDEX IF EXISTS yomi_chapter_slice_content")
    database.execute("DROP TABLE IF EXISTS reader_page_manifest")
    if any(column[1] == "etag" for column in database.execute("PRAGMA table_info(series_cover_preference)")):
        database.execute("ALTER TABLE series_cover_preference DROP COLUMN etag")
    triggers = database.execute("SELECT name FROM sqlite_schema WHERE type = 'trigger' AND name GLOB 'published_cover_*'").fetchall()
    for (trigger,) in triggers:
        database.execute(f'DROP TRIGGER "{trigger}"')
    database.execute("DROP TABLE IF EXISTS published_cover_dirty")
    database.execute("DROP TABLE IF EXISTS published_series_cover")


def drop_structure_source_schema(database):
    drop_published_cover_schema(database)
    # Only for synthetic fixtures deliberately restoring an earlier schema.
    database.execute("DROP TABLE IF EXISTS reader_chapter_starts")
    for table, columns in (("reader_chapter_alignment", ("chapter_manifest", "release_manifest")),
                           ("yomi_chapter_slice", ("manifest",)), ("reading_progress", ("manifest",))):
        installed = {column[1] for column in database.execute(f"PRAGMA table_info({table})")}
        for column in columns:
            if column in installed:
                database.execute(f"ALTER TABLE {table} DROP COLUMN {column}")
    database.execute("DROP TABLE IF EXISTS canonical_chapter_title")
    if any(column[1] == "title_source" for column in database.execute("PRAGMA table_info(series_release_metadata)")):
        database.execute("ALTER TABLE series_release_metadata DROP COLUMN title_source")
        database.execute("DROP VIEW IF EXISTS existing_chapter_labels")
        database.execute("""
            CREATE VIEW existing_chapter_labels AS
                SELECT work_key, '' AS source, volume, chapter AS label FROM canonical_legacy_coverage
                UNION SELECT series_id, '', volume, chapter FROM series_release_metadata WHERE chapter <> ''
                UNION SELECT edition.work_key, edition.edition, edition.volume, label.value
                FROM edition_volume_manifest edition, json_each(edition.chapters) label;
            """)
    database.execute("DROP TABLE IF EXISTS structure_candidate_review")
    database.execute("DROP TABLE IF EXISTS structure_candidate_lookup")
    database.execute("DROP TABLE IF EXISTS structure_candidate_group")
    database.execute("DROP TABLE IF EXISTS structure_archive_extraction")
    database.execute("DROP VIEW IF EXISTS structure_current_path_snapshot")
    database.execute("DROP TABLE IF EXISTS structure_path_snapshot")
    database.execute("DROP TABLE IF EXISTS structure_folder_context")


def drop_chapter_availability_schema(database):
    drop_structure_source_schema(database)
    triggers = database.execute("SELECT name FROM sqlite_schema WHERE type = 'trigger' AND name GLOB 'chapter_availability_*'").fetchall()
    for (trigger,) in triggers:
        database.execute(f'DROP TRIGGER "{trigger}"')
    database.execute("DROP TABLE IF EXISTS chapter_availability_dependency")
    database.execute("DROP TABLE IF EXISTS chapter_availability_summary")


def drop_reading_summary_schema(database):
    drop_chapter_availability_schema(database)
    triggers = database.execute("""
        SELECT name FROM sqlite_schema WHERE type = 'trigger' AND name GLOB 'cover_reading_*'
        """).fetchall()
    for (trigger,) in triggers:
        database.execute(f'DROP TRIGGER "{trigger}"')
    database.executescript("""
        DROP VIEW cover_reading_invalidate;
        DROP VIEW cover_reading_content_work;
        DROP TABLE cover_reading_dependency;
        DROP TABLE cover_reading_summary;
        """)


@contextmanager
def start_app(executable, data_dir, media, password, *, expect_setup=False, metadata_service=None, provider_service=None, mangadex_credentials=None):
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        url = f"http://127.0.0.1:{listener.getsockname()[1]}"
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith("MANGA_ORGANIZER_LIBRARY_ROOTS__")}
    env.update(ASPNETCORE_URLS=url, MANGA_ORGANIZER_DATA_DIR=str(data_dir))
    if media is not None:
        env["MANGA_ORGANIZER_LIBRARY_ROOTS__0"] = str(media / "primary")
        env["MANGA_ORGANIZER_LIBRARY_ROOTS__1"] = str(media / "archive")
    env.pop(BOOTSTRAP_VARIABLE, None)
    if password is not None:
        env[BOOTSTRAP_VARIABLE] = password
    env["MANGA_ORGANIZER_METADATA_SERVICE_URL"] = metadata_service or "http://127.0.0.1:1/graphql"
    if provider_service is not None:
        env["MANGA_ORGANIZER_MANGAUPDATES_SERVICE_URL"] = provider_service
        env["MANGA_ORGANIZER_MANGABAKA_SERVICE_URL"] = provider_service
        env["MANGA_ORGANIZER_MANGADEX_SERVICE_URL"] = provider_service
        env["MANGA_ORGANIZER_GALLERY_SERVICE_URL"] = provider_service
    if mangadex_credentials is not None:
        env.update({f"MANGA_ORGANIZER_MANGADEX_{key.upper()}": value for key, value in mangadex_credentials.items()})
    log_path = data_dir.parent / f"server-{uuid4().hex}.log"
    with log_path.open("wb") as log, subprocess.Popen([executable], env=env, stdout=log, stderr=log) as process:
        try:
            if expect_setup:
                pattern = re.compile(rf"{re.escape(url)}/setup#setup=([A-F0-9]{{64}})")
                for _ in range(60):
                    if match := pattern.search(log_path.read_text(errors="replace")):
                        break
                    time.sleep(0.25)
                else:
                    raise RuntimeError("The server did not print a first-launch link")
                yield url, match[1]
            else:
                yield url
        except Exception:
            print(re.sub(r"#setup=[A-F0-9]{64}", "#setup=[redacted]", log_path.read_text(errors="replace")))
            raise
        finally:
            process.terminate()
            process.wait(timeout=15)


@contextmanager
def start_container(image, volume, media, password, *, readonly=True):
    name = f"manga-smoke-{uuid4().hex}"
    command = ["docker", "run", "--detach", "--name", name, "-p", "127.0.0.1::8787",
               "--mount", f"type=volume,source={volume},target=/config",
               "--mount", f"type=bind,source={media},target=/media" + (",readonly" if readonly else ""),
               "--env", "MANGA_ORGANIZER_METADATA_SERVICE_URL=http://127.0.0.1:1/graphql",
               "--env", "MANGA_ORGANIZER_LIBRARY_ROOTS__0=/media/primary",
               "--env", "MANGA_ORGANIZER_LIBRARY_ROOTS__1=/media/archive"]
    env = os.environ.copy()
    env.pop(BOOTSTRAP_VARIABLE, None)
    if password is not None:
        command.extend(["--env", BOOTSTRAP_VARIABLE])
        env[BOOTSTRAP_VARIABLE] = password
    subprocess.run([*command, image], env=env, check=True, stdout=subprocess.DEVNULL)
    try:
        address = subprocess.check_output(["docker", "port", name, "8787/tcp"], text=True).strip()
        yield f"http://{address}"
        container_uid = subprocess.check_output(["docker", "exec", name, "id", "-u"], text=True).strip()
        assert container_uid != "0", "The container must run without root."
    except Exception:
        subprocess.run(["docker", "logs", name], check=False)
        raise
    finally:
        subprocess.run(["docker", "rm", "-f", name], check=True, stdout=subprocess.DEVNULL)


def wait_for_server(url):
    opener = build_opener()
    for _ in range(60):
        try:
            with opener.open(f"{url}/healthz", timeout=5) as response:
                assert response.status == 200
                return
        except HTTPError as error:
            if error.code != 404:
                raise
        except (URLError, ConnectionError):
            pass
        time.sleep(0.25)
    raise RuntimeError("Server did not start")


def verify_web_setup(executable, fixture, media):
    appdata = fixture / "first-run-data"
    env = dict(os.environ, ASPNETCORE_URLS="http://0.0.0.0:0", MANGA_ORGANIZER_DATA_DIR=str(appdata))
    env.pop(BOOTSTRAP_VARIABLE, None)
    unattended = subprocess.run([executable], env=env, capture_output=True, text=True, timeout=15)
    assert unattended.returncode == 1 and BOOTSTRAP_VARIABLE in unattended.stderr
    assert "Unhandled exception" not in unattended.stderr

    password = uuid4().hex
    setup = {"password": password, "confirmPassword": password, "libraryPath": str(media / "primary")}
    with start_app(executable, appdata, None, None, expect_setup=True) as (url, old_token):
        browser = Browser(url)
        assert browser.request("/setup", 200) == browser.request("/", 200)
        assert json.loads(browser.request("/api/setup", 200)) == {"libraryConfigured": False}
        assert json.loads(browser.request("/api/appearance", 200)) == {"theme": "yomi", "accent": "default"}
        browser.request("/api/server", 401)
        browser.request(LIBRARY_ROOTS, 404)
        browser.request("/healthz", 404)
        browser.request("/api/setup", 403, method="POST", body=setup)
        browser.request("/api/setup/folders", 403)
        location = urlencode({"path": str(media)})
        folders = json.loads(browser.request(f"/api/setup/folders?{location}", 200, setup_token=old_token))
        assert "primary" in {folder["name"] for folder in folders["folders"]}
        assert folders["breadcrumbs"][-1]["path"] == folders["path"]

    with start_app(executable, appdata, None, None, expect_setup=True) as (url, token):
        browser = Browser(url)
        assert token != old_token
        browser.request("/api/setup", 403, method="POST", body=setup, setup_token=old_token)
        browser.request("/api/setup", 400, method="POST", body=dict(setup, confirmPassword="different password"), setup_token=token)
        browser.request("/api/setup", 400, method="POST", body=dict(setup, libraryPath=str(appdata)), setup_token=token)
        browser.request("/api/setup", 204, method="POST", body=setup, setup_token=token)
        wait_for_server(url)
        browser.request("/api/setup", 404, method="POST", body=setup, setup_token=token)
        browser.sign_in(password)
        identity = browser.server_id()
        (root,) = browser.roots()
        assert Path(root["path"]).samefile(media / "primary"), root["path"]
        browser.scan(root["id"])
        original = browser.files(root["id"], "?limit=100")
        original_series = browser.series(root["id"], "?limit=100")

    # Restore the schema used before content identities were added, keeping the previous inventory.
    with closing(sqlite3.connect(appdata / "organizer.sqlite")) as database:
        drop_reading_summary_schema(database)
        database.executescript("""
            DROP TABLE yomi_chapter_slice;
            DROP TABLE reader_chapter_alignment;
            DROP TABLE reader_page_delivery;
            DROP TABLE import_release_draft;
            DROP TABLE import_file_coverage;
            DROP TABLE import_series_draft;
            DROP TABLE schema_migration;
            DROP VIEW chapter_edition_member;
            DROP VIEW chapter_reference;
            DROP TABLE chapter_publication_declaration;
            DROP TABLE canonical_chapter_state;
            DROP TABLE chapter_mapping_history;
            DROP TABLE chapter_mapping_exclusion;
            DROP TABLE chapter_automatic_mapping;
            DROP TABLE catalog_work_redirect;
            DROP TABLE catalog_work_alias;
            DROP TABLE catalog_work;
            ALTER TABLE edition_volume_manifest DROP COLUMN absolute_numbering;
            DROP TABLE intake_review_queue;
            DROP TABLE volume_completion;
            DROP TABLE chapter_volume_link;
            DROP VIEW existing_chapter_labels;
            DROP VIEW canonical_legacy_coverage;
            DROP VIEW chapter_location_work;
            DROP TABLE canonical_chapter_mapping;
            DROP TABLE canonical_chapter;
            DROP TABLE library_intake_rule;
            DROP TABLE library_intake_naming;
            DROP TABLE library_addition;
            DROP TABLE release_alternative;
            DROP TABLE managed_trash_entry;
            DROP TABLE file_association_review;
            DROP TABLE library_scan_metadata;
            DROP TABLE library_scan_checkpoint;
            DROP TABLE library_sidecar_stamp;
            ALTER TABLE library_file DROP COLUMN scan_stamp;
            ALTER TABLE library_file DROP COLUMN scan_chapters;
            ALTER TABLE library_file DROP COLUMN scan_chapter_source;
            ALTER TABLE library_file DROP COLUMN refresh_import_evidence;
            ALTER TABLE library_file DROP COLUMN indexed_at;
            ALTER TABLE library_settings DROP COLUMN cover_columns;
            ALTER TABLE library_settings DROP COLUMN page_size;
            ALTER TABLE library_settings DROP COLUMN update_channel;
            ALTER TABLE library_settings DROP COLUMN theme;
            ALTER TABLE library_settings DROP COLUMN accent;
            ALTER TABLE library_settings DROP COLUMN metadata_providers;
            ALTER TABLE library_root DROP COLUMN last_scan;
            DROP TABLE series_cover_preference;
            DROP TABLE yomi_reader_token;
            DROP TABLE series_release_metadata;
            DROP TABLE series_identity_alias;
            DROP TABLE reader_preference;
            DROP TABLE reader_series_profile;
            DROP TABLE reader_profile_detection;
            DROP VIEW library_file_numbered;
            DROP VIEW active_inferred_volume_chapters;
            DROP TABLE import_file_split;
            DROP TABLE metadata_suggestion;
            DROP TABLE release_tag;
            DROP TABLE maintenance_reset;
            DROP TABLE duplicate_review_decision;
            DROP TABLE library_intake_target;
            DROP TABLE edition_volume_release;
            DROP TABLE edition_volume_manifest;
            DROP TABLE IF EXISTS preferred_chapter_release;
            DROP TABLE IF EXISTS chapter_completion;
            DROP TABLE inferred_volume_chapters;
            DROP TABLE series_collection_item;
            DROP TABLE series_collection;
            DROP TABLE file_operation;
            DROP TABLE reading_progress_event;
            DROP TABLE reading_progress;
            DROP TABLE content_chapter;
            DROP TABLE content_metadata;
            DROP TABLE series_metadata_binding;
            DROP TABLE series_metadata_provider;
            DROP TABLE provider_metadata_cache;
            DROP TABLE provider_listing_cache;
            DROP TABLE series_metadata;
            DROP INDEX library_file_content;
            DROP INDEX library_file_series;
            DROP INDEX library_file_series_lookup;
            ALTER TABLE library_file DROP COLUMN content_id;
            ALTER TABLE library_file DROP COLUMN series_key;
            ALTER TABLE library_file DROP COLUMN series_title;
            ALTER TABLE library_file DROP COLUMN volume_hint;
            ALTER TABLE library_file DROP COLUMN chapter_hint;
            DROP TABLE library_content;
            ALTER TABLE library_folder RENAME TO current_library_folder;
            CREATE TABLE library_folder (
                root_id TEXT NOT NULL PRIMARY KEY REFERENCES library_root(id),
                path TEXT NOT NULL,
                name TEXT,
                kind TEXT NOT NULL CHECK (kind IN ('library', 'import'))
            );
            INSERT INTO library_folder SELECT root_id, path, name, kind FROM current_library_folder ORDER BY rowid;
            DROP TABLE current_library_folder;
            UPDATE library_root SET state = 'scanning';
        """)

    with start_app(executable, appdata, None, None) as url:
        wait_for_server(url)
        browser = Browser(url)
        browser.request("/api/setup", 404)
        browser.sign_in(password)
        assert browser.server_id() == identity
        assert [configured["id"] for configured in browser.roots()] == [root["id"]]
        assert browser.roots()[0]["state"] == "interrupted"
        migrated = browser.files(root["id"], "?limit=100")
        assert migrated["total"] == original["total"]
        for current, previous in zip(migrated["items"], original["items"], strict=True):
            expected = dict(previous, contentId=None, sha256=None, indexedLocations=None)
            expected.pop("pageCount", None)
            assert current == expected, (current, expected)
        assert browser.series(root["id"], "?limit=100") == original_series
        dual = {"path": root["path"], "name": root["name"], "kind": "both"}
        saved = json.loads(browser.request(f"{LIBRARY_ROOTS}/{root['id']}", 200, method="PUT", token=browser.csrf(), body=dual))
        assert saved["id"] == root["id"] and browser.roots()[0]["kind"] == "both"
        browser.scan(root["id"])
        backfilled = browser.files(root["id"], "?limit=100")
        assert [(row["id"], row["sha256"]) for row in backfilled["items"]] == [
            (row["id"], row["sha256"]) for row in original["items"]
        ]
        assert all(row["contentId"] for row in backfilled["items"])


def verify_folder_settings(owner, media, data_directory):
    primary, archive = owner.roots()
    assert not primary["allowDeletion"] and not archive["allowDeletion"]
    server_media = Path(primary["path"]).parent
    folders = json.loads(owner.request("/api/library/folders", 200))
    assert folders["folders"], "No server disks or mounts appeared in the picker"
    assert folders["breadcrumbs"] == []
    location = urlencode({"path": str(server_media)})
    browse = json.loads(owner.request(f"/api/library/folders?{location}", 200))
    assert {"extra", "intake", "primary", "archive"} <= {folder["name"] for folder in browse["folders"]}
    assert [folder["path"] for folder in browse["breadcrumbs"][-2:]] == [browse["parent"], browse["path"]]
    owner.request("/api/library/folders?path=relative", 400)
    if os.name != "nt":
        link = urlencode({"path": str(server_media / "primary" / "linked-folder")})
        owner.request(f"/api/library/folders?{link}", 400)

    extra = {"path": str(server_media / "extra"), "name": "Extras", "kind": "library"}
    owner.request(LIBRARY_ROOTS, 400, method="POST", body=extra)
    owner.request(LIBRARY_ROOTS, 400, method="POST", token=owner.csrf(), body=dict(extra, path=primary["path"]))
    saved = json.loads(owner.request(LIBRARY_ROOTS, 200, method="POST", token=owner.csrf(), body=extra))
    assert not saved["allowDeletion"]
    folder_url = f"{LIBRARY_ROOTS}/{saved['id']}"
    enabled = json.loads(owner.request(folder_url, 200, method="PUT", token=owner.csrf(), body=dict(extra, allowDeletion=True)))
    assert enabled["allowDeletion"] and not enabled["managed"]
    changed = json.loads(owner.request(folder_url, 200, method="PUT", token=owner.csrf(), body=dict(extra, name="Reference Manga")))
    assert changed["id"] == saved["id"] and changed["name"] == "Reference Manga" and changed["allowDeletion"]
    assert {folder["id"] for folder in owner.roots() if folder["allowDeletion"]} == {saved["id"]}
    moved_binding = json.loads(owner.request(folder_url, 200, method="PUT", token=owner.csrf(),
                                             body=dict(extra, path=str(server_media / "spare"))))
    assert moved_binding["id"] != saved["id"] and not moved_binding["allowDeletion"]
    owner.request(f"{folder_url}/files", 404)
    owner.request(f"{LIBRARY_ROOTS}/{moved_binding['id']}", 204, method="DELETE", token=owner.csrf())

    intake = {"path": str(server_media / "intake"), "name": "Incoming Manga", "kind": "import"}
    added_intake = json.loads(owner.request(LIBRARY_ROOTS, 200, method="POST", token=owner.csrf(), body=intake))
    owner.scan(added_intake["id"])
    (incoming,) = owner.files(added_intake["id"])["items"]
    assert incoming["relativePath"] == "Unmatched.cbz"
    shared = json.loads(owner.request(f"{LIBRARY_ROOTS}/{added_intake['id']}", 200, method="PUT", token=owner.csrf(),
                                      body=dict(intake, kind="both")))
    assert shared["id"] == added_intake["id"] and shared["kind"] == "both"
    assert [root["id"] for root in owner.roots()].count(shared["id"]) == 1
    assert owner.files(shared["id"])["items"] == [incoming]
    verify_series_groups(owner, shared["id"], media / "intake")
    verify_cover_art(owner, shared["id"], media / "intake")
    verify_lowest_owned_cover(owner, shared["id"], media / "intake")
    verify_live_scan(owner, shared["id"], media / "intake")
    verify_series_metadata(owner, shared["id"], media / "intake")
    verify_coverage_suggestions(owner, shared["id"], media / "intake")
    verify_folder_chapters(owner, shared["id"], media / "intake")
    verify_year_qualified_chapter_groups(owner, shared["id"], media / "intake")
    verify_numbered_archive_pages(owner, shared["id"], media / "intake")
    verify_filename_release_evidence(owner, shared["id"], media / "intake")
    owner.request(f"{LIBRARY_ROOTS}/{archive['id']}", 204, method="DELETE", token=owner.csrf())
    assert (media / "archive" / "Volume.epub").exists()
    assert (media / "intake" / "Unmatched.cbz").exists()
    assert (media / "extra" / "Keep.cbz").exists()
    return owner.roots()


def verify_series_groups(owner, root_id, path):
    series_title = "A Story About a Knight"
    fixtures = [f"{series_title}/{series_title} v{volume:02}.cbz" for volume in range(1, 53)]
    fixtures += [f"{series_title} v53 [Group A] [Ongoing].cbz", "Northbound [Ongoing]/Vol.02/001.cbz",
                 "Northbound [Ongoing]/Ch. 1.5.cbz", "Northbound [Ongoing]/Northbound 03.cbz",
                 "[Group B] Northbound Chapter 04.cbz", "Northbound/Tome 03/Ch. 15.5 — A chapter title/001.cbz",
                 "Northbound/[Group B] Ch. 16 - 1984 (2022) (Digital).cbz",
                 "Incoming/001.cbz", "Incoming/002.cbz", "Incoming/Ch.004 - Unknown story.cbz",
                 "Chapters/Ch.004 - Unknown story.cbz", "Undead Unluck/Another Series v01.cbz",
                 "Different Title 2.cbz", "Different Title 3.cbz", "Different Title 2 (2022).cbz"]
    numbered_releases = {
        "A Kiss with a Cat": [f"A Kiss with a Cat v{n:02} ({2022 if n < 5 else 2023}) (Digital) (1r0n).cbz"
                             for n in range(1, 6)],
        "Akumetsu": [f"Akumetsu - Tome {n:02} [CBR] [Scan DP] [FR] [1500x1200].cbr" for n in range(1, 8)],
        "Undead Unluck": [f"Undead Unluck {n} (2022) (Digital) (1r0n).cbz" for n in range(107, 119)],
        "TSF Monogatari Append": ["TSF Monogatari Append/Ch.0003 (en).cbz",
                                 "TSF Monogatari Append/Vol.02/Vol.02 Ch.0004 (en).cbz"],
        "12 Years Apart": [f"12 Years Apart (2021-2022)/12 Years Apart {n:03} (2021) (Digital) (1r0n).cbz"
                           for n in range(1, 4)],
    }
    chapter_titles = [
        (1, "Undead and Unluck"), (4, "Comment utiliser mon unluck"), (5, "Tu es qui, toi"),
        (6, "Tu n'as pas du tout changé"), (7, "Le changement, c'est maintenant"),
        (8, "Aimes-tu ma façon de changer"), (9, "Unis par nos ennemis"), (10, "C'est le costume que je souhaite"),
    ]
    numbered_releases["Undead Unluck"].extend(
        f"Undead Unluck/Vol.{1 if chapter < 8 else 2:02} Ch.{chapter:04} - {title} (fr) [Unexpected Team].cbz"
        for chapter, title in chapter_titles
    )
    numbered_releases["Akumetsu"].extend([
        "Akumetsu - Integral 18 Tomes/Akumetsu - Tome 18 [CBR] [Scan DP] [FR] [1500x1200] Fin.cbr",
        "Akumetsu - Integral 18 Tomes/Akumetsu Chapitre 19 Provider AA22D44D 1500x1200.cbz",
        "Akumetsu Page 001 ArchiveSource high resolution.cbz",
    ])
    for releases in numbered_releases.values():
        fixtures.extend(releases)
    doujin_releases = {
        "A Rainy Festival 4": "(2021-03 Akihabara Chou Doujinsai) [Studio (Artist)] A Rainy Festival 4 (Fixture Franchise) [English].cbz",
        "Town on a Hill": "(Air Comiket 3) [Studio(Artist)] Town on a Hill.cbz",
        "Side Story 22.0": "(C101) [Studio (Artist)] Side Story 22.0 (Original) [English] [Digital].cbz",
        "Archive Route 2": "(C103) [Studio (Artist)] Archive Route 2 — The Archive Arc (Fixture Franchise) [English] =Imari=.cbz",
        "Pet's Great Escape": "(C104) [Studio (Artist)]Pet's Great Escape [English] {Translator}.cbz",
        "Evening Study": "(COMITIA101) [Studio (Artist)] Evening Study & [English] [TL].cbz",
        "Blue Notebook": "(COMITIA118) [Studio (Artist)] Blue Notebook [English].cbz",
        "Spring Sketches": "(COMITIA124) [Studio (Artist)] Spring Sketches [English] =Translators=.cbz",
        "Garden Route": "(COMITIA130) [Studio (Artist)] Garden Route 1-3 - The Garden Path 1-3 [English].cbz",
        "Kitto Haru Comes in Spring": "(COMITIA137) [Studio (Artist)] Kitto Haru Comes in Spring (English) (Translator).cbz",
        "Tea Time - At Dawn": "(COMIKET104) [Studio] Tea Time - At Dawn [English].cbz",
        "Koi no Silver Himitsu": "(COMITIA137) [Studio (Artist)] Koi no Silver Himitsu The Secret of Silver (English).cbz",
        "Haru no Tabiji The Animation": "(COMITIA142) [Studio] Haru no Tabiji The Animation (English).cbz",
        "Hoshi no Machi 2": "(CR31) [Studio (Artist)] Hoshi no Machi 2 - Star Town 2 [English] =Translator=.cbz",
        "Little Lantern": "(Doujinshi) [Studio (Artist)] Little Lantern + Omake.cbz",
        "Ore no Harbor": "(Puniket 15) [Studio (Artist)] Ore no Harbor (Fixture Franchise) [English].cbz",
        "Night Flight!": "(SC2018 Summer) [Studio (Artist)] Night Flight! _Yoru no Hiko_ [English] [Translator].cbz",
        "A Quiet Workshop": "(SC61) [Studio (Artist)] A Quiet Workshop (Fixture Franchise) [English] {Translator}.cbz",
        "Mountain Post": "01. [Artist] Mountain Post (Publisher) [English] [Translator].cbz",
        "Paper Lamps": "(Local Book Fair 9) [Studio] Paper Lamps [English].cbz",
        "A Small Lighthouse": "[Studio] A Small Lighthouse [English] [Digital].cbz",
        "Cloud Atlas": "[Studio West]Cloud Atlas[oneshot].cbz",
        "Night at the Museum": "[Artist] Night at the Museum.cbz",
    }
    folder_named_release = "(SC61) [Studio] Bright Harbor (Guidebook) [English]/001.cbz"
    fixtures.extend(doujin_releases.values())
    fixtures.append(folder_named_release)
    for relative in fixtures:
        file = path / relative
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(relative.encode("utf-8"))

    assert owner.scan(root_id)["fileCount"] == len(fixtures) + 1
    groups = owner.series(root_id)
    by_title = {group["title"]: group for group in groups["items"]}
    for title, releases in numbered_releases.items():
        group = by_title[title]
        assert group["fileCount"] == len(releases)
        files = owner.files(root_id, f"?{urlencode({'seriesKey': group['key']})}")
        assert {row["relativePath"] for row in files["items"]} == set(releases)
        if title == "12 Years Apart":
            assert [(row["volume"], row["chapter"]) for row in files["items"]] == [(None, "1"), (None, "2"), (None, "3")]
    expected_group_count = 17 + len(doujin_releases)
    assert groups["total"] == len(by_title) == expected_group_count
    for title, filename in doujin_releases.items():
        path_query = urlencode({"seriesKey": by_title[title]["key"], "view": "all"})
        (entry,) = owner.files(root_id, "?" + path_query)["items"]
        assert entry["relativePath"] == filename and entry["filenameEvidence"]["title"] == title
        assert entry["filenameEvidence"]["creator"]
        if filename.startswith("("):
            assert entry["filenameEvidence"]["event"]
        elif filename.startswith("01."):
            assert entry["filenameEvidence"]["event"] is None and "01." in entry["filenameEvidence"]["notes"]
        else:
            assert entry["filenameEvidence"]["event"] is None
            (group,) = owner.series(root_id, "?" + urlencode({"view": "all", "seriesKey": by_title[title]["key"]}))["items"]
            assert group["title"] == title and group.get("lookupTitle") in (None, title)
        assert not entry["associationConfirmed"]
    arc = owner.files(root_id, "?seriesKey=" + by_title["Archive Route 2"]["key"])["items"][0]["filenameEvidence"]
    assert arc["alternateTitle"] == "The Archive Arc" and "Fixture Franchise" in arc["notes"]
    garden = owner.files(root_id, "?seriesKey=" + by_title["Garden Route"]["key"])["items"][0]["filenameEvidence"]
    assert garden["alternateTitle"] == "The Garden Path" and "1-3" in garden["notes"]
    assert garden["event"] == "COMITIA130" and garden["creator"] == "Studio (Artist)"
    bilingual = owner.files(root_id, "?seriesKey=" + by_title["Koi no Silver Himitsu"]["key"])["items"][0]["filenameEvidence"]
    assert bilingual["alternateTitle"] == "The Secret of Silver"
    for title, alternate in [("Hoshi no Machi 2", "Star Town 2"), ("Night Flight!", "Yoru no Hiko")]:
        (version,) = owner.files(root_id, "?seriesKey=" + by_title[title]["key"])["items"]
        assert version["filenameEvidence"]["alternateTitle"] == alternate
    (extra,) = owner.files(root_id, "?seriesKey=" + by_title["Little Lantern"]["key"])["items"]
    assert "Omake" in extra["filenameEvidence"]["notes"]
    (from_folder,) = owner.files(root_id, "?seriesKey=" + by_title["Bright Harbor"]["key"])["items"]
    assert from_folder["relativePath"] == folder_named_release
    assert from_folder["seriesTitle"] == "Bright Harbor"
    unidentified = owner.series(root_id, "?view=all&search=Incoming%2F001.cbz")["items"][0]
    assert unidentified["lookupTitle"] == "" and unidentified["title"] == "Unidentified series"
    assert by_title[series_title]["fileCount"] == 53
    assert by_title["Northbound"]["fileCount"] == 6
    assert by_title["Incoming/001.cbz"]["fileCount"] == by_title["Incoming/002.cbz"]["fileCount"] == 1
    assert by_title["Incoming/Ch.004 - Unknown story.cbz"]["fileCount"] == 1
    assert by_title["Chapters/Ch.004 - Unknown story.cbz"]["fileCount"] == 1
    assert by_title["Another Series"]["fileCount"] == 1
    assert by_title["Different Title 2"]["key"] != by_title["Different Title 3"]["key"]
    assert by_title["Different Title 2 (2022)"]["fileCount"] == 1
    assert owner.series(root_id, "?limit=1") == {"total": expected_group_count, "items": groups["items"][:1]}
    query = urlencode({"seriesKey": by_title[series_title]["key"], "limit": 50})
    first = owner.files(root_id, f"?{query}")
    second = owner.files(root_id, f"?{query}&offset=50")
    assert first["total"] == second["total"] == 53
    assert {row["relativePath"] for row in first["items"] + second["items"]} == set(fixtures[:53])
    owner.request(f"{LIBRARY_ROOTS}/{root_id}/series?offset=-1", 400)
    owner.request(f"{LIBRARY_ROOTS}/{root_id}/files?seriesKey=invalid", 400)


def verify_coverage_suggestions(owner, root, path):
    name = "Harbor Serial 002.cbz"
    (path / name).write_bytes(b"Numbered file whose filename uses a series alias")
    owner.scan(root)
    (entry,) = owner.files(root, "?search=Harbor+Serial+002")["items"]
    assert entry["chapter"] is None
    url = f"{LIBRARY_ROOTS}/{root}"
    series = f"{url}/series/{entry['seriesKey']}"
    owner.request(series + "/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": "Harbor Chronicles", "alternateTitles": ["Harbor Serial"], "kind": "manga"})

    def coverage(published, suggested):
        params = urlencode({"seriesKey": entry["seriesKey"], "view": "library" if published else "all",
                            "includeCoverage": "true", "suggestCoverage": str(suggested).lower()})
        return owner.files(root, "?" + params)["items"][0]["coverage"]

    before = coverage(True, False)
    assert "suggestion" not in before and before["chapters"] == []
    for published in [False, True]:
        result = coverage(published, True)
        assert result["evidence"] == result["suggestion"] == {"volume": None, "chapters": ["2"]}
        assert result["chapters"] == [] and result["revision"] == before["revision"]

    assert coverage(True, False) == before
    change = {"fileId": entry["id"], "contentId": entry["contentId"], "seriesKey": entry["seriesKey"],
              "revision": before["revision"], "volume": "", "chapters": ["4-5"]}
    owner.request(url + "/file-coverage?published=true", 204, method="PUT", token=owner.csrf(), body={"changes": [change]})
    after = coverage(True, True)
    assert after["chapters"] == ["4", "5"] and "suggestion" not in after
    assert after["reviewed"] and after["evidence"] == {"volume": None, "chapters": ["2"]}


def verify_folder_chapters(owner, root, path):
    folder = path / "Numbered editions"
    folder.mkdir()
    names = [
        ("[Studio (Artist)] Streaming Series (x3200) [Publisher].zip", None),
        ("[Studio (Artist)] Streaming Series 2 (x3200) [Publisher].zip", "2"),
        ("[Studio (Artist)] With Explicit First (x3200) [Publisher].zip", None),
        ("[Studio (Artist)] With Explicit First 2 (x3200) [Publisher].zip", "2"),
        ("[Studio (Artist)] With Explicit First Ch.01 (x3200) [Publisher].zip", "1"),
        ("Unrelated Title 7.cbz", None),
        ("Plain Release.cbz", None),
        ("Plain Release 3.cbz", "3"),
        ("Plain Release T.2.cbz", None),
    ]
    for name, _ in names:
        (folder / name).write_bytes(name.encode("utf-8"))
    (path / "Unrelated Title.cbz").write_bytes(b"A different folder")
    owner.scan(root)
    files = {row["relativePath"].split("/")[-1]: row for row in owner.files(root, "?search=Numbered+editions")["items"]}
    for name, expected in names:
        assert files[name]["chapter"] == expected, files[name]
    assert files[names[0][0]]["seriesKey"] == files[names[1][0]]["seriesKey"]
    assert files[names[8][0]]["volume"] == "2"
    (folder / "Plain Release C.01.cbz").write_bytes(b"An explicitly numbered chapter 1")
    owner.scan(root)
    for row in owner.files(root, "?search=Plain+Release")["items"]:
        if row["relativePath"].endswith("/Plain Release.cbz"):
            assert row["chapter"] is None, row

    (folder / "Plain Release C.01.cbz").unlink()
    (file,) = owner.files(root, "?search=Plain+Release+3&includeCoverage=true")["items"]
    change = {"fileId": file["id"], "contentId": file["contentId"], "seriesKey": file["seriesKey"],
              "revision": file["coverage"]["revision"], "volume": "", "chapters": ["1"]}
    owner.request(f"{LIBRARY_ROOTS}/{root}/file-coverage", 204, method="PUT", token=owner.csrf(), body={"changes": [change]})
    owner.scan(root)
    for row in owner.files(root, "?search=Plain+Release&includeCoverage=true")["items"]:
        if row["relativePath"].endswith("/Plain Release.cbz"):
            assert row["coverage"]["chapters"] == [], row
        if row["relativePath"].endswith("/Plain Release 3.cbz"):
            assert row["coverage"]["chapters"] == ["1"], row

    rmtree(folder)
    (path / "Unrelated Title.cbz").unlink()
    owner.scan(root)


def verify_year_qualified_chapter_groups(owner, root, path):
    root_url = f"{LIBRARY_ROOTS}/{root}"
    title = "Three Digit Trail"
    first_year = path / f"{title} (2021)"
    second_year = path / f"{title} (2023)"
    reviewed_folder = path / "Already Reviewed Trail (2020)"
    manual_folder = path / "Manually Grouped Trail (2019)"
    numbered_title = path / "Route 66 (2021)"
    isolated = path / "Single Trail (2021)"
    folders = (first_year, second_year, reviewed_folder, manual_folder, numbered_title, isolated)
    for folder in folders:
        folder.mkdir()

    def release(folder, name):
        file = folder / (name + ".cbz")
        with ZipFile(file, "w") as archive:
            archive.writestr("001.png", synthetic_png(84, 121, 149))
            archive.comment = file.relative_to(path).as_posix().encode()
        return file.relative_to(path).as_posix()

    def files(search):
        return {item["relativePath"]: item for item in owner.files(root,
            "?" + urlencode({"search": search, "includeCoverage": "true"}))["items"]}

    first_files = [release(first_year, f"{title} {chapter:03d}") for chapter in (98, 99, 100, 104)]
    second_files = [release(second_year, f"{title} {chapter:03d}") for chapter in (99, 100)]
    numbered_files = [release(numbered_title, f"Route 66 {chapter:03d}") for chapter in (99, 100)]
    title_only = release(numbered_title, "Route 66")
    unmatched = release(first_year, "Different Trail 104")
    single = release(isolated, "Single Trail 104")
    reviewed = release(reviewed_folder, "Already Reviewed Trail 099")
    manual = release(manual_folder, "Manually Grouped Trail 099")
    companion = release(path, "Manually Grouped Trail Companion Ch.001")
    owner.scan(root)

    dated = files(title)
    first_keys = {dated[name]["seriesKey"] for name in first_files}
    second_keys = {dated[name]["seriesKey"] for name in second_files}
    assert len(first_keys) == len(second_keys) == 1 and first_keys.isdisjoint(second_keys), dated
    assert [dated[name]["chapter"] for name in first_files] == ["98", "99", "100", "104"]
    assert [dated[name]["chapter"] for name in second_files] == ["99", "100"]
    groups = owner.series(root, "?" + urlencode({"search": title, "view": "pending"}))["items"]
    assert {group["key"]: group["fileCount"] for group in groups} == {next(iter(first_keys)): 4, next(iter(second_keys)): 2}
    assert files("Different Trail")[unmatched]["seriesKey"] not in first_keys | second_keys
    assert files("Single Trail")[single]["seriesTitle"] == "Single Trail 104"
    route = files("Route 66")
    assert len({route[name]["seriesKey"] for name in numbered_files}) == 1
    assert all(route[name]["seriesTitle"] == "Route 66" for name in numbered_files)
    assert route[title_only]["chapter"] is None

    assigned = files("Already Reviewed Trail")[reviewed]
    reviewed_series = assigned["seriesKey"]
    owner.request(f"{root_url}/series/{reviewed_series}/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": "My Reviewed Trail", "kind": "manga"})
    current = files("Already Reviewed Trail")[reviewed]
    owner.request(root_url + "/file-coverage", 204, method="PUT", token=owner.csrf(), body={"changes": [{
        "fileId": current["id"], "contentId": current["contentId"], "seriesKey": reviewed_series,
        "revision": current["coverage"]["revision"], "volume": "", "chapters": ["7.5"],
    }]})
    manual_files = files("Manually Grouped Trail")
    owner.request(root_url + "/group-series", 204, method="POST", token=owner.csrf(), body={
        "seriesKeys": [manual_files[name]["seriesKey"] for name in (manual, companion)], "title": "My Manual Trail",
    })
    manual_series = files("Manually Grouped Trail")[manual]["seriesKey"]

    new_reviewed = release(reviewed_folder, "Already Reviewed Trail 100")
    new_manual = release(manual_folder, "Manually Grouped Trail 100")
    owner.scan(root)
    dated = files(title)
    assert {dated[name]["seriesKey"] for name in first_files} == first_keys
    assert {dated[name]["seriesKey"] for name in second_files} == second_keys
    reviewed_files = files("Already Reviewed Trail")
    assert reviewed_files[reviewed]["seriesKey"] == reviewed_series
    assert reviewed_files[reviewed]["associationConfirmed"]
    assert reviewed_files[reviewed]["coverage"]["chapters"] == ["7.5"]
    assert reviewed_files[new_reviewed]["seriesKey"] != reviewed_series
    manual_files = files("Manually Grouped Trail")
    assert {manual_files[name]["seriesKey"] for name in (manual, companion)} == {manual_series}
    assert manual_files[new_manual]["seriesKey"] != manual_series

    for folder in folders:
        rmtree(folder)
    (path / companion).unlink()
    owner.scan(root)


def verify_numbered_archive_pages(owner, root, path):
    from io import BytesIO
    from PIL import Image

    # A synthetic solid blue 16 x 24 JPEG XL codestream.
    jpeg_xl = b64decode("/woFwgATiAIAzAC1nyAAABUqo4wbvJzr+fJDh8W0jesMbbVtYQljs70wSEg4YoyLH24ODwBnADIUcQCoJAE=")
    zero_png = synthetic_png(3, 24, 72, 23, 37)
    page_one = synthetic_png(129, 34, 82, 21, 39)
    cases = [
        ("Zero padded PNG", "000.png", zero_png, []),
        ("Single zero PNG", "0.png", zero_png, []),
        ("Double zero PNG", "00.png", zero_png, []),
        ("Numbered JPEG XL", "000.jxl", jpeg_xl, []),
        ("Named archive cover", "cover.png", zero_png, [("ComicInfo.xml", b"<ComicInfo><Title>Fixture</Title></ComicInfo>")]),
        ("Numbered archive cover", "images/COVER-02.PNG", zero_png, []),
        ("Archive front cover", "images/front_cover.png", zero_png, []),
    ]
    for title, cover_name, cover_image, metadata in cases:
        with ZipFile(path / (title + ".cbz"), "w") as archive:
            folder = cover_name.rpartition("/")[0]
            archive.writestr(f"{folder}/001.png" if folder else "001.png", page_one)
            archive.writestr(cover_name, cover_image)
            for metadata_name, metadata_bytes in metadata:
                archive.writestr(metadata_name, metadata_bytes)
    owner.scan(root)
    for title, cover_name, cover_image, _ in cases:
        (file,) = owner.files(root, "?" + urlencode({"search": title}))["items"]
        before = (path / (title + ".cbz")).read_bytes()
        reader = "/api/reader/" + file["contentId"]
        cover = owner.request(f"{LIBRARY_ROOTS}/{root}/files/{file['id']}/cover", 200)
        cover_type = owner.headers.get_content_type()
        assert file["pageCount"] == json.loads(owner.request(reader, 200))["pageCount"] == 2
        first = owner.request(reader + "/pages/0", 200)
        first_type = owner.headers.get_content_type()
        if cover_name.endswith(".jxl"):
            assert first_type == cover_type == "image/jpeg"
            assert first == cover and first.startswith(b"\xff\xd8") and first.endswith(b"\xff\xd9")
            with Image.open(BytesIO(first)) as decoded:
                assert decoded.size == (16, 24)
                colors = decoded.convert("RGB").get_flattened_data()
                assert all(blue > 200 and red < 30 and green < 30 for red, green, blue in colors), "JPEG XL pixel colors changed"
        else:
            assert first == cover_image and cover_type == "image/webp" and webp_dimensions(cover) == (23, 37)
        assert owner.request(reader + "/pages/1", 200) == page_one
        assert (path / (title + ".cbz")).read_bytes() == before
        (path / (title + ".cbz")).unlink()
    owner.scan(root)


def verify_filename_release_evidence(owner, root, path):
    directory = path / "Release Evidence Fixture"
    directory.mkdir()
    blue_box = [f"Blue Box (Digital) (1r0n)/Blue Box {number:03} (2021) (Digital) (1r0n).cbz" for number in (26, 27)]
    bracket_example = "[Maker Circle] Harbor Sketch 2nd [English] [Collector Label] [JXL] [1920x1080] {example.com}.zip"
    patterns = {
        bracket_example: {("language", "en")},
        "Harbor Sketch 2 (ENG) [Decensored].pdf": {("language", "en"), ("censorship", "decensored")},
        "Harbor Sketch 3 [English v1.1] [AI Decensored].pdf": {("language", "en"), ("censorship", "decensored")},
        "Harbor Sketch 4 (Digital Color) (FableTeam) [v02].pdf": {
            ("sourceType", "digital"), ("color", "full-color"),
        },
        "[Maker Circle (Artist Name)] Harbor Sketch 5 (x3200) [Example Comics].pdf": set(),
        "Uncensored Diary Vol.01 [RAW].pdf": set(),
        "Harbor Sketch Vol.06 - Censored.pdf": set(),
        "Harbor Sketch 7 (Print Scan) (B&W) 【Français】.pdf": {
            ("sourceType", "scan"), ("color", "black-and-white"), ("language", "fr"),
        },
        "Harbor Sketch 8 [English + FR] [Glasswork Scans] [Omnibus Edition].pdf": {
            ("language", "en"), ("language", "fr"), ("group", "Glasswork Scans"), ("edition", "Omnibus"),
        },
        "Harbor Sketch 9 [pt_BR] [Partially Censored] [Scan FableTeam].pdf": {
            ("language", "pt-br"), ("censorship", "mixed"), ("group", "FableTeam"),
        },
        "Harbor Sketch 10 [ENG MTL] [Group - FableTeam].pdf": {("language", "en"), ("group", "FableTeam")},
        "[FableTeam] Harbor Sketch - Vol.11 (English).pdf": {("language", "en")},
        "Harbor Sketch 12 (Digital) (x3200).pdf": {("sourceType", "digital")},
        "Harbor Sketch 13 (Digital) (Example Press).pdf": {("sourceType", "digital")},
        "Harbor Sketch 14 (Digital) (First Impression).pdf": {("sourceType", "digital")},
        "Harbor Sketch 15 [A Letter, Decensored].pdf": set(),
        "Harbor Sketch 16 [Censored].pdf": {("censorship", "censored")},
        "Harbor Sketch 17 [RAW+ENG].pdf": {("language", "en")},
        "English/Harbor Sketch Ch.18.pdf": set(),
        "Harbor Sketch [Uncensored]/Vol.03/Ch.19.pdf": set(),
        "Language - French/[Uncensored]/Vol.02/Ch.20.pdf": {("language", "fr"), ("censorship", "uncensored")},
        "[FR]/Release group - FableTeam/Harbor Sketch 21 [ENG].pdf": {
            ("language", "en"), ("language", "fr"), ("group", "FableTeam"),
        },
        "Source - Print Scan/Harbor Sketch Ch.22 [Group - Digital] [Omnibus Edition].pdf": {
            ("sourceType", "scan"), ("edition", "Omnibus"),
        },
        "[Digital] Harbor Sketch - Vol.23 (English).pdf": {("sourceType", "digital"), ("language", "en")},
        **{name: {("sourceType", "digital")} for name in blue_box},
    }
    for name in patterns:
        file = directory / name
        file.parent.mkdir(parents=True, exist_ok=True)
        if name in blue_box:
            with ZipFile(file, "w") as archive:
                archive.writestr("001.png", synthetic_png(16, 20, 26 + blue_box.index(name)))
                archive.writestr("ComicInfo.xml",
                                 "<ComicInfo><Format>Digital</Format><ScanlationGroup>Digital</ScanlationGroup>"
                                 "<ScanInformation>Scan Digital</ScanInformation></ComicInfo>")
        else:
            file.write_bytes(name.encode())
    owner.scan(root)
    rows = owner.files(root, "?search=Release+Evidence+Fixture")["items"]
    assert len(rows) == len(patterns)
    locations = {}
    file_ids = {}
    for row in rows:
        name = row["relativePath"].split("/", 1)[1]
        url = f"/api/versions/{root}/files/{row['id']}"
        locations[name] = url
        file_ids[name] = row["id"]
        before = json.loads(owner.request(url, 200))
        observations = json.loads(owner.request(url + "/evidence", 200))
        confirmed = {(item["field"], item["value"]) for item in observations if not item.get("requiresReview")}
        assert confirmed == patterns[name], (name, observations)
        unassigned = {(item["field"], item["value"]) for item in observations if item.get("requiresReview")}
        assert all(item["source"] == "ComicInfo" or item["source"] in {"Filename", "Folder"} and item["marker"]
                   for item in observations)
        if name == bracket_example:
            assert unassigned == {(field, label) for field in ("edition", "group")
                                  for label in ("Maker Circle", "Collector Label")}
        if "First Impression" in name:
            assert unassigned == {("edition", "First Impression"), ("group", "First Impression")}
        if name.startswith("Language - French/"):
            assert row["chapter"] == "20" and row["volume"] == "2"
            assert {item["source"] for item in observations} == {"Folder"}
        if name in blue_box:
            assert row["chapter"] == str(26 + blue_box.index(name)), row
            assert before["tags"]["sourceType"] == "unknown" and before["tags"]["group"] is None
            assert {item["source"] for item in observations if item["field"] == "sourceType"} == {"Filename", "Folder", "ComicInfo"}
            assert unassigned == {("edition", "1r0n"), ("group", "1r0n")}
        assert before["tags"]["revision"] == 0 and json.loads(owner.request(url, 200)) == before
    known = locations["Harbor Sketch 10 [ENG MTL] [Group - FableTeam].pdf"]
    release = json.loads(owner.request(known, 200))
    owner.request(known, 204, method="PUT", token=owner.csrf(),
                  body={"contentId": release["contentId"], "revision": 0, "group": "FableTeam"})
    for name in ("Harbor Sketch 4 (Digital Color) (FableTeam) [v02].pdf", "[FableTeam] Harbor Sketch - Vol.11 (English).pdf"):
        observed = json.loads(owner.request(locations[name] + "/evidence", 200))
        assert {value["value"] for value in observed if value["field"] == "group" and not value.get("requiresReview")} == {"FableTeam"}
    first_blue_box = locations[blue_box[0]]
    release = json.loads(owner.request(first_blue_box, 200))
    owner.request(first_blue_box, 204, method="PUT", token=owner.csrf(),
                  body={"contentId": release["contentId"], "revision": 0, "language": "fr", "group": "Previous credit"})
    batch = f"/api/versions/{root}/batch"
    preview = json.loads(owner.request(batch + "-preview", 200, method="POST", token=owner.csrf(),
                                      body={"fileIds": [file_ids[name] for name in blue_box], "includeEvidence": True}))
    assert [file["tags"]["group"] for file in preview] == ["Previous credit", None]
    assert all({(item["field"], item["value"], item.get("requiresReview", False)) for item in file["evidence"]} ==
               {("sourceType", "digital", False), ("group", "1r0n", True), ("edition", "1r0n", True)} for file in preview)
    targets = [{key: file[key] for key in ("fileId", "contentId", "relativePath")} | {"revision": file["tags"]["revision"]}
               for file in preview]
    owner.request(batch, 204, method="PUT", token=owner.csrf(),
                  body={"targets": targets, "changes": {"sourceType": "digital", "group": "1r0n"}, "recordEvidence": True})
    for index, name in enumerate(blue_box):
        saved = json.loads(owner.request(locations[name], 200))
        assert saved["tags"]["sourceType"] == "digital" and saved["tags"]["group"] == "1r0n"
        assert saved["tags"]["language"] == ("fr" if index == 0 else None)
        assert saved["tags"]["edition"] is None and saved["sourceEvidence"]
        observed = json.loads(owner.request(locations[name] + "/evidence", 200))
        assert {(item["field"], item["value"]) for item in observed if not item.get("requiresReview")} == {
            ("sourceType", "digital"), ("group", "1r0n"),
        }
    rmtree(directory)
    owner.scan(root)


def verify_reviewed_deletion(owner, root, path, *, shared_permissions=False):
    exclusive = path / "Deletion Harbor"
    shared = path / "Shared Cover Deletion"
    exclusive.mkdir()
    shared.mkdir()
    if shared_permissions:
        exclusive.chmod(0o777)
        shared.chmod(0o777)
    chapter, volume = exclusive / "Chapter 1.cbz", exclusive / "Chapter 2.cbz"
    selected, survivor = shared / "Select Ferry Ch.01.cbz", shared / "Keep Hill Ch.01.cbz"
    second_series = shared / "Second Voyage Ch.01.cbz"
    cover, second_cover, shared_cover = exclusive / "cover.png", exclusive / "cover-2.png", shared / "cover.png"
    for index, comic in enumerate((chapter, volume, selected, survivor, second_series)):
        with ZipFile(comic, "w") as archive:
            archive.writestr("001.png", synthetic_png(120, 31 + index, 80))
    for index, art in enumerate((cover, second_cover, shared_cover)):
        art.write_bytes(synthetic_png(16 + index, 90, 26))
    owner.scan(root)
    folder = next(item for item in owner.roots() if item["id"] == root)
    assert not folder["allowDeletion"] and folder["kind"] == "both"
    root_url = f"{LIBRARY_ROOTS}/{root}"
    deletion = f"/api/file-operations/deletion/{root}"
    token = owner.csrf()
    rows = owner.files(root, "?search=Deletion+Harbor")["items"] + owner.files(root, "?search=Shared+Cover+Deletion")["items"]
    files = {row["relativePath"]: row for row in rows}
    key = files["Deletion Harbor/Chapter 1.cbz"]["seriesKey"]
    chapter_id = files["Deletion Harbor/Chapter 1.cbz"]["id"]
    first = {"scope": "import-files", "ids": [chapter_id]}
    owner.request(deletion + "/preview", 400, method="POST", body=first)
    owner.request(deletion + "/preview", 409, method="POST", token=token, body=first)

    def permission(enabled):
        result = json.loads(owner.request(root_url, 200, method="PUT", token=token,
                            body={"path": folder["path"], "kind": folder["kind"], "name": folder["name"],
                                  "managed": False, "allowDeletion": enabled}))
        assert result["allowDeletion"] == enabled and not result["managed"]

    def preview(selection):
        return json.loads(owner.request(deletion + "/preview", 200, method="POST", token=token, body=selection))

    def apply(selection, plan, status=200):
        return json.loads(owner.request(deletion + "/apply", status, method="POST", token=token,
                          body={**selection, "revision": plan["revision"]}))

    def paths(items):
        return {item["path"] for item in items}

    def write_volume(data):
        # Windows readers can briefly hold the fixture open after metadata is saved.
        deadline = time.monotonic() + 5
        while True:
            try:
                volume.write_bytes(data)
                return
            except PermissionError:
                if os.name != "nt" or time.monotonic() >= deadline:
                    raise
                time.sleep(0.1)

    permission(True)
    owner.request(deletion + "/preview", 400, method="POST", token=token, body={**first, "ids": [chapter_id, key]})
    plan = preview(first)
    assert paths(plan["items"]) == {"Deletion Harbor/Chapter 1.cbz"}
    assert chapter.exists() and cover.exists()
    assert all(item["removed"] for item in apply(first, plan))
    assert not chapter.exists() and volume.exists() and cover.exists() and second_cover.exists()

    mixed = {"scope": "import-series", "ids": [files["Shared Cover Deletion/Select Ferry Ch.01.cbz"]["seriesKey"]]}
    plan = preview(mixed)
    assert paths(plan["items"]) == {"Shared Cover Deletion/Select Ferry Ch.01.cbz"}
    assert all(item["removed"] for item in apply(mixed, plan))
    assert not selected.exists() and survivor.exists() and shared_cover.exists()

    series = f"{root_url}/series/{key}"
    owner.request(series + "/metadata", 200, method="PUT", token=token, body={"title": "Deletion Harbor", "kind": "manga"})
    owner.request(series + "/cover-upload", 204, method="PUT", token=token, body=synthetic_png(68, 90, 150))
    group = {"scope": "library-series", "ids": [key]}
    plan = preview(group)
    assert paths(plan["items"]) == {"Deletion Harbor/Chapter 2.cbz", "Deletion Harbor/cover.png", "Deletion Harbor/cover-2.png"}
    assert sum(item["cover"] for item in plan["items"]) == 2
    foreign = exclusive / "New unindexed file.cbz"
    foreign.write_bytes(b"An unindexed file sharing the folder")
    apply(group, plan, 409)
    assert volume.exists() and cover.exists() and foreign.exists()
    foreign.unlink()
    original = volume.read_bytes()
    write_volume(original + b"changed")
    apply(group, plan, 409)
    assert volume.exists() and cover.exists()
    write_volume(original)
    permission(False)
    apply(group, plan, 409)
    assert volume.exists() and cover.exists()
    permission(True)
    assert all(item["removed"] for item in apply(group, preview(group)))
    assert not any(file.exists() for file in (volume, cover, second_cover))
    assert owner.series(root, f"?view=library&seriesKey={key}")["total"] == 0
    owner.request(series + "/cover", 404)
    owner.request(deletion + "/preview", 409, method="POST", token=token, body=group)

    second_key = files[f"{shared.name}/{second_series.name}"]["seriesKey"]
    survivor_key = files[f"{shared.name}/{survivor.name}"]["seriesKey"]
    for series_key, title in ((second_key, "Second Voyage"), (survivor_key, "Keep Hill")):
        owner.request(f"{root_url}/series/{series_key}/metadata", 200, method="PUT", token=token,
                      body={"title": title, "kind": "manga"})
    batch = {"scope": "library-series", "ids": [second_key, survivor_key]}
    batch_plan = preview(batch)
    assert set(batch_plan["series"]) == {"Second Voyage", "Keep Hill"}
    assert paths(batch_plan["items"]) == {f"{shared.name}/{file.name}" for file in (second_series, survivor)}, batch_plan
    apply({**batch, "ids": [second_key]}, batch_plan, 409)
    assert second_series.exists() and survivor.exists() and shared_cover.exists()
    assert all(item["removed"] for item in apply(batch, batch_plan))
    assert not second_series.exists() and not survivor.exists() and shared_cover.exists()

    trash = "/api/file-operations/trash"
    entries = json.loads(owner.request(trash, 200))["items"]
    server_root = Path(folder["path"])
    deleted = [entry for entry in entries if Path(entry["originalPath"]).parent == server_root / exclusive.name]
    def trash_path(entry):
        return path / Path(entry["trashPath"]).relative_to(server_root)
    assert {Path(entry["originalPath"]).name for entry in deleted} == {item.name for item in (chapter, volume, cover, second_cover)}
    assert all(trash_path(entry).is_file() for entry in deleted)
    assert (next(trash_path(entry).read_bytes() for entry in deleted if Path(entry["originalPath"]).name == volume.name)) == original
    restored = json.loads(owner.request(trash + "/restore", 200, method="POST", token=token, body={"ids": [entry["id"] for entry in deleted]}))
    assert all(item["result"]["state"] == "restored" for item in restored), restored
    assert not list(exclusive.glob("*.recovery"))
    assert volume.read_bytes() == original and cover.exists() and second_cover.exists() and chapter.exists()
    owner.scan(root)
    assert owner.files(root, "?search=Deletion+Harbor")["total"] == 2
    assert json.loads(owner.request(series + "/cover-options", 200))["preferredLabel"] is None
    rmtree(exclusive)
    rmtree(shared)
    owner.request(root_url, 200, method="PUT", token=token, body={
        "path": folder["path"], "name": folder["name"], "kind": folder["kind"],
        "allowDeletion": False, "managed": folder["managed"],
    })
    owner.scan(root)


def synthetic_png(red, green, blue, width=12, height=18):
    def chunk(tag, body):
        return struct.pack(">I", len(body)) + tag + body + struct.pack(">I", zlib.crc32(tag + body))

    header = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    pixels = (b"\0" + bytes((red, green, blue)) * width) * height
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(pixels)) + chunk(b"IEND", b"")


def fixed_size_png(image, size):
    # Pad within a valid ancillary chunk and keep the PNG end marker last.
    text = b"Note\0" + b"x" * (size - len(image) - 17)
    tag = b"tEXt"
    return image[:-12] + struct.pack(">I", len(text)) + tag + text + struct.pack(">I", zlib.crc32(tag + text)) + image[-12:]

def webp_dimensions(image):
    assert image[:4] == b"RIFF" and image[8:12] == b"WEBP"
    if image[12:16] == b"VP8X":
        return 1 + int.from_bytes(image[24:27], "little"), 1 + int.from_bytes(image[27:30], "little")
    if image[12:16] == b"VP8L":
        bits = int.from_bytes(image[21:25], "little")
        return 1 + (bits & 0x3fff), 1 + ((bits >> 14) & 0x3fff)
    assert image[12:16] == b"VP8 " and image[23:26] == b"\x9d\x01\x2a"
    width, height = struct.unpack_from("<HH", image, 26)
    return width & 0x3fff, height & 0x3fff


def stored_rar(entries, *, rar5=False, solid=False):
    """Build a single-volume RAR fixture from synthetic entries without an external encoder."""
    if not rar5:
        def block(header):
            return struct.pack("<H", zlib.crc32(header) & 0xffff) + header

        data = b"Rar!\x1a\x07\0" + block(struct.pack("<BHH", 0x73, 8 if solid else 0, 13) + bytes(6))
        for name, body in entries:
            name = name.encode("ascii")
            header = struct.pack("<BHHIIBIIBBHI", 0x74, 0x8000, 32 + len(name), len(body), len(body), 3,
                                 zlib.crc32(body), 0x00210000, 20, 0x30, len(name), 0o100644)
            data += block(header + name) + body
        return data + block(struct.pack("<BHH", 0x7b, 0, 7))

    def vint(value):
        result = bytearray()
        while value >= 128:
            result.append((value & 127) | 128)
            value >>= 7
        result.append(value)
        return bytes(result)

    def block(header):
        sized = vint(len(header)) + header
        return struct.pack("<I", zlib.crc32(sized)) + sized

    data = b"Rar!\x1a\x07\x01\0" + block(bytes((1, 0, 4 if solid else 0)))
    for name, body in entries:
        name = name.encode("ascii")
        header = bytes((2, 2)) + vint(len(body)) + bytes((4,)) + vint(len(body)) + bytes((0,))
        header += struct.pack("<I", zlib.crc32(body)) + bytes((0, 0)) + vint(len(name)) + name
        data += block(header) + body
    return data + block(bytes((5, 0, 0)))


def verify_lowest_owned_cover(owner, root_id, path):
    early, late, page = synthetic_png(14, 90, 180, 19, 33), synthetic_png(80, 120, 20, 23, 38), synthetic_png(10, 12, 65)

    def book(relative, image):
        file = path / relative
        file.parent.mkdir(parents=True, exist_ok=True)
        with ZipFile(file, "w") as archive:
            archive.comment = relative.encode()
            archive.writestr("1.png", image)

    book("Chapter order/Chapter 10.cbz", late)
    book("Chapter order/Chapter 2.5.cbz", early)
    (path / "Chapter order" / "Chapter 1.cbr").write_bytes(b"An unusable archive")
    book("Volume order/Tome 10/Chapter 1.cbz", late)
    book("Volume order/Tome 2/Chapter 10.cbz", late)
    book("Volume order/Tome 2/Chapter 3.cbz", early)
    book("Bare order/Bare order 10 (2022) (Digital).cbz", late)
    book("Bare order/Bare order 2 (2022) (Digital).cbz", early)
    book("Mixed opening/Mixed opening v00000001 (2022) (Digital) (Fixture Credit).cbz", early)
    book("Mixed opening/Mixed opening 026 (2021) (Digital) (Fixture Credit).cbz", synthetic_png(60, 70, 35, 23, 38))
    book("Mixed opening/Chapter 0.cbz", late)
    book("Unknown volume opening/Vol.02.cbz", late)
    book("Unknown volume opening/Chapter 10.cbz", early)
    book("Mapped volume opening/Vol.00000002 Ch.00000005-00000008.cbz", early)
    book("Mapped volume opening/Chapter 00000010.cbz", late)
    book("Mapped chapter opening/Vol.02 Ch.8-12.cbz", late)
    book("Mapped chapter opening/Chapter 3.cbz", early)
    book("Reviewed cover opening/Vol.02.cbz", late)
    book("Reviewed cover opening/Chapter 10.cbz", early)
    large_path = path / "Large page fixture Ch.01.zip"
    large_cover = fixed_size_png(early, 17 * 1024 * 1024) + b"\0" * 32
    large_page = synthetic_png(12, 24, 36, 6000, 5000)
    with ZipFile(large_path, "w", compression=ZIP_DEFLATED) as archive:
        archive.writestr(r"pages\00000010.png", page)
        archive.writestr(r"pages\00000001.PNG", late)
        archive.writestr(r"pages\00000000.png", large_cover)
        archive.writestr(r"pages\002.png", large_page)
        archive.writestr(r"pages\..\unsafe.png", page)
    for rar5 in (False, True):
        folder = path / ("Archive coverage Five" if rar5 else "Archive coverage Four")
        folder.mkdir()
        cover_meta = b'<ComicInfo><Pages><Page Image="1" Type="FrontCover"/></Pages></ComicInfo>'
        (folder / "Chapter 2.cbr").write_bytes(stored_rar([
            ("pages/1.png", page), ("pages/2.png", early), ("pages/front-cover.png", late), ("ComicInfo.xml", cover_meta),
        ], rar5=rar5))

    opening_fixtures = ("Mixed opening", "Unknown volume opening", "Mapped volume opening", "Mapped chapter opening",
                        "Reviewed cover opening")
    owner.scan(root_id)
    for name in ("Chapter order", "Volume order", "Bare order", "Archive coverage Five", "Archive coverage Four", *opening_fixtures):
        (series,) = owner.series(root_id, "?" + urlencode({"search": name}))["items"]
        assert series["title"] == name and series["hasCover"]
        listing = owner.series(root_id, "?" + urlencode({"seriesKey": series["key"]}))
        assert listing == {"total": 1, "items": [series]}
        series_url = f"{LIBRARY_ROOTS}/{root_id}/series/{series['key']}/cover"
        assert webp_dimensions(owner.request(series_url, 200)) == (19, 33)
        files = owner.files(root_id, "?" + urlencode({"seriesKey": series["key"]}))["items"]
        assert all(item["seriesCoverKey"] == series["key"] for item in files)
        if name == "Mixed opening":
            volume = next(file for file in files if " v00000001 " in file["relativePath"])
            assert volume["volume"] == "1" and volume["chapter"] is None
            group_url = series_url.removesuffix("/cover")
            refresh = group_url + "/refresh-automatic-cover"
            owner.request(refresh, 400, method="POST")
            owner.request(refresh, 204, method="POST", token=owner.csrf())
            assert webp_dimensions(owner.request(series_url, 200)) == (19, 33)
            owner.scan(root_id)
            options = json.loads(owner.request(group_url + "/cover-options", 200))
            assert " v00000001 " in options["guessedCover"]["label"]
            assert options["items"][0] == options["guessedCover"]
            metadata = {"title": name, "kind": "manga", "cover": {"kind": "automatic"}}
            owner.request(group_url + "/metadata", 200, method="PUT", token=owner.csrf(), body=metadata)
            chapter = next(candidate for candidate in options["items"] if " 026 " in candidate["label"])
            preference = group_url + "/cover-preference"
            owner.request(preference, 204, method="PUT", token=owner.csrf(), body={"candidateId": chapter["id"]})
            assert webp_dimensions(owner.request(series_url, 200)) == (23, 38)
            owner.request(group_url + "/metadata", 200, method="PUT", token=owner.csrf(), body=metadata)
            assert webp_dimensions(owner.request(series_url, 200)) == (19, 33)
            owner.request(preference, 204, method="PUT", token=owner.csrf(), body={"candidateId": chapter["id"]})
            owner.request(preference, 204, method="DELETE", token=owner.csrf())
            assert webp_dimensions(owner.request(series_url, 200)) == (19, 33)
        if name == "Mapped volume opening":
            assert next(file for file in files if "/Chapter" in file["relativePath"])["chapter"] == "10"
        if name.startswith("Archive coverage"):
            (file,) = files
            assert file["extension"] == "cbr" and file["hasCover"]
            assert webp_dimensions(owner.request(f"{LIBRARY_ROOTS}/{root_id}/files/{file['id']}/cover", 200)) == (19, 33)
        if name == "Chapter order":
            (missing,) = [file for file in files if file["extension"] == "cbr"]
            assert not missing["hasCover"] and missing["seriesCoverKey"] == series["key"]
            (intake,) = owner.series(root_id, "?" + urlencode({"seriesKey": series["key"], "view": "all"}))["items"]
            cover_id = intake["localCoverCandidateId"]
            options = f"{LIBRARY_ROOTS}/{root_id}/series/{series['key']}/cover-options"
            assert json.loads(owner.request(options, 200))["guessedCover"]["id"] == cover_id
            assert owner.request(options + "/" + cover_id, 200) == owner.request(series_url + "?localOnly=true", 200)
        if name == "Reviewed cover opening":
            (volume,) = [file for file in files if file["relativePath"].endswith("/Vol.02.cbz")]
            owner.request(series_url.removesuffix("/cover") + "/coverage", 204, method="PUT", token=owner.csrf(),
                          body={"contentId": volume["contentId"], "volume": "2", "chapters": ["5-8"]})
            pending = json.loads(owner.request(series_url.removesuffix("/cover") + f"/coverage?contentId={volume['contentId']}", 200))
            assert [row["chapter"] for row in pending] == ["5", "6", "7", "8"]
    (large,) = owner.files(root_id, "?search=Large+page+fixture")["items"]
    url = f"/api/reader/{large['contentId']}"
    assert large["pageCount"] == json.loads(owner.request(url, 200))["pageCount"] == 4
    assert owner.request(url + "/pages/0", 200) == large_cover
    assert owner.request(url + "/pages/1", 200) == late
    assert owner.request(url + "/pages/2", 200) == large_page
    assert owner.request(url + "/pages/3", 200) == page
    assert webp_dimensions(owner.request(f"{LIBRARY_ROOTS}/{root_id}/files/{large['id']}/cover", 200)) == (19, 33)
    large_path.unlink()
    for name in opening_fixtures:
        rmtree(path / name)
    owner.scan(root_id)


def verify_cover_art(owner, root_id, path):
    first_page = synthetic_png(32, 160, 122, 12, 18)
    later_page = synthetic_png(221, 42, 70, 26, 39)
    detailed_cover = synthetic_png(42, 70, 225, 1600, 2400)
    # Independently encoded 21×33 JPEG and 19×30 WebP examples.
    jpeg = b64decode("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAUDBAQEAwUEBAQFBQUGBwwIBwcHBw8LCwkMEQ8SEhEPERETFhwXExQaFR"
                     "ERGCEYGh0dHx8fExciJCIeJBweHx7/2wBDAQUFBQcGBw4ICA4eFBEUHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4e"
                     "Hh4eHh4eHh4eHh4eHh4eHh4eHh4eHh7/wAARCAAhABUDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAf/xA"
                     "AUEAEAAAAAAAAAAAAAAAAAAAAA/8QAFgEBAQEAAAAAAAAAAAAAAAAAAAUI/8QAFBEBAAAAAAAAAAAAAAAAAAAAAP/a"
                     "AAwDAQACEQMRAD8Ai4DRq6AAAAAAAAAA/9k=")
    webp = b64decode("UklGRkgAAABXRUJQVlA4IDwAAABQAwCdASoTAB4APlEkj0WjoiEUBAA4BQSygDsAfgAAZN/sAAD9xx//"
                     "8guWF1yNf//ILlhdcUo2YiQAAAA=")
    src = path / "Éclipse"
    src.mkdir()
    first_archive = src / "Éclipse v01.cbz"
    with ZipFile(first_archive, "w", compression=ZIP_DEFLATED) as archive:
        archive.writestr("./unsafe.png", later_page)
        archive.writestr("pages/1.png", b"Corrupt first entry")
        archive.writestr("pages/10.png", later_page)
        archive.writestr("pages/2.png", first_page)
    with ZipFile(src / "Éclipse v02.cbz", "w", compression=ZIP_DEFLATED) as archive:
        archive.writestr("pages/1.png", first_page)
        archive.writestr("pages/2.png", detailed_cover)
        archive.writestr("pages/front-cover.png", later_page)
        archive.writestr("ComicInfo.xml", '<ComicInfo><Pages><Page Image="1" Type="FrontCover"/></Pages></ComicInfo>')
    with ZipFile(src / "Éclipse v03.zip", "w", compression=ZIP_DEFLATED) as archive:
        archive.writestr("pages/1.png", first_page)
        archive.writestr("pages/front-cover.png", later_page)
        archive.writestr("ComicInfo.xml", '<ComicInfo><Pages><Page Image="999" Type="FrontCover"/></Pages></ComicInfo>')
    (src / "Éclipse v04.cbz").write_bytes(first_archive.read_bytes())
    (src / "cover.jpg").write_bytes(jpeg)
    (src / "cover-1.webp").write_bytes(webp)
    (src / "cover-2.png").write_bytes(fixed_size_png(later_page, 256))
    owner.scan(root_id)
    assert any(root["id"] == root_id and root["hasCovers"] for root in owner.roots())
    (series,) = owner.series(root_id, "?search=eclipse&coverOnly=true")["items"]
    assert series["title"] == "Éclipse" and series["hasCover"]
    url = f"{LIBRARY_ROOTS}/{root_id}/series/{series['key']}/cover"
    sidecar = owner.request(url, 200)
    assert webp_dimensions(sidecar) == (21, 33)
    assert owner.headers.get_content_type() == "image/webp" and owner.headers["X-Content-Type-Options"] == "nosniff"
    Browser(owner.url).request(url, 401)

    files = owner.files(root_id, f"?seriesKey={series['key']}")["items"]
    assert len(files) == 4 and all(file["hasCover"] for file in files)
    archive_urls = [f"{LIBRARY_ROOTS}/{root_id}/files/{file['id']}/cover" for file in files]
    archive_covers = [owner.request(cover_url, 200) for cover_url in archive_urls]
    assert [webp_dimensions(cover) for cover in archive_covers] == [(12, 18), (1365, 2048), (26, 39), (12, 18)]
    assert archive_covers[0] == archive_covers[3]
    Browser(owner.url).request(archive_urls[0], 401)

    offline_archive = first_archive.with_suffix(".offline")
    first_archive.rename(offline_archive)
    try:
        assert owner.request(archive_urls[0], 200) == archive_covers[0]
        (src / "cover.jpg").write_bytes(b"Invalid cover")
        assert owner.request(url, 200) == sidecar
    finally:
        offline_archive.rename(first_archive)
    owner.scan(root_id)
    assert webp_dimensions(owner.request(url, 200)) == (19, 30)
    (src / "cover-1.webp").unlink()
    local_png = src / "cover-2.png"
    previous = local_png.stat()
    replacement = synthetic_png(45, 70, 130, 12, 18)
    local_png.write_bytes(fixed_size_png(replacement, previous.st_size))
    os.utime(local_png, ns=(previous.st_atime_ns, previous.st_mtime_ns))
    owner.scan(root_id)
    assert webp_dimensions(owner.request(url, 200)) == (12, 18)
    local_png.unlink()
    owner.scan(root_id)
    assert owner.request(url, 200) == archive_covers[0]
    all_series = owner.series(root_id, "?sort=files")["items"]
    assert all_series[0]["fileCount"] == 53 and any(not grouped["hasCover"] for grouped in all_series)
    owner.request(f"{LIBRARY_ROOTS}/{root_id}/series?sort=unknown", 400)


def verify_live_scan(owner, root_id, path):
    status_url = f"{LIBRARY_ROOTS}/scan-status"
    status_fields = ("id", "state", "lastScannedAt", "scanProgress")
    before = owner.roots()
    assert json.loads(owner.request(status_url, 200)) == [
        {field: root[field] for field in status_fields} for root in before
    ]
    probe = path / "Scan progress fixture.pdf"
    with probe.open("wb") as stream:
        stream.truncate(32 * 1024 * 1024)

    accepted = json.loads(owner.request(f"{LIBRARY_ROOTS}/{root_id}/scan", 202, method="POST", token=owner.csrf()))
    assert accepted["phase"] == "queued" and accepted["discoveredFiles"] == 0
    snapshots = [accepted]
    deadline = time.monotonic() + 15
    while time.monotonic() < deadline:
        statuses = json.loads(owner.request(status_url, 200))
        root = next(root for root in statuses if root["id"] == root_id)
        if root["state"] not in {"queued", "scanning"}:
            break
        if root["scanProgress"] is not None:
            snapshots.append(root["scanProgress"])
        time.sleep(0.01)
    assert root["state"] == "complete" and root["scanProgress"] is None
    published = next(folder for folder in owner.roots() if folder["id"] == root_id)
    assert root == {field: published[field] for field in status_fields}
    assert published["lastScannedAt"] != next(folder["lastScannedAt"] for folder in before if folder["id"] == root_id)
    assert published["fileCount"] == next(folder["fileCount"] for folder in before if folder["id"] == root_id) + 1
    for snapshot in snapshots:
        assert 0 <= snapshot["verifiedFiles"] <= snapshot["processedFiles"] <= snapshot["discoveredFiles"]
        assert snapshot["hashedFiles"] + snapshot["reusedFiles"] == snapshot["verifiedFiles"]
        assert 0 <= snapshot["bytesRead"] <= snapshot["totalBytes"]
        assert 0 <= snapshot["coversFound"] <= snapshot["seriesChecked"] <= snapshot["seriesTotal"]
    probe.unlink()
    owner.scan(root_id)


def verify_scan_checkpoints(executable, fixture, *, resume_executable=None):
    media, data = fixture / "checkpoint-media", fixture / "checkpoint-data"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    first = primary / "A Cabin Ch.1.pdf"
    first.write_bytes(b"original small digest")
    slow = primary / "Z Large fixture.pdf"
    password = uuid4().hex
    reuse = supports_quick_scan(primary)

    def state():
        return next(root for root in owner.roots() if root["id"] == root_id)

    def wait_for(predicate):
        deadline = time.monotonic() + 25
        while time.monotonic() < deadline:
            current = state()
            if predicate(current):
                return current
            time.sleep(0.01)
        raise AssertionError(current)

    def control(action, expected=202):
        owner.request(f"{route}/{action}", expected, method="POST", token=owner.csrf())

    def verify_in_progress(full=True):
        owner.request(route + ("?full=true" if full else ""), 202, method="POST", token=owner.csrf())
        wait_for(lambda root: (root["scanProgress"] or {}).get("currentPath") == slow.name
                 and root["scanProgress"]["phase"] == "hashing")

    with start_app(executable, data, media, password) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        root_id = owner.roots()[0]["id"]
        route = f"{LIBRARY_ROOTS}/{root_id}/scan"
        owner.scan(root_id)
        digest = owner.files(root_id)["items"][0]["sha256"]
        with slow.open("wb") as stream:
            stream.truncate(1024 ** 3)
        verify_in_progress()
        owner.request(route + "/pause", 400, method="POST")
        control("pause")
        paused = wait_for(lambda root: root["state"] == "paused")
        assert paused["fileCount"] == 1 and paused["scanProgress"]["processedFiles"] == 1, paused
        owner.request(route, 409, method="POST", token=owner.csrf())
        owner.request("/api/maintenance/artwork-cache/clear", 200, method="POST", token=owner.csrf())

    arrived = primary / "B New arrival Ch.1.pdf"
    arrived.write_bytes(b"new file after discovery")
    with start_app(resume_executable or executable, data, media, None) as address:
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        assert state()["scanProgress"] == paused["scanProgress"]
        control("resume")
        completed = wait_for(lambda root: root["state"] == "complete")
        assert completed["fileCount"] == 2 and completed["lastScan"]["full"], completed
        assert completed["lastScan"]["reusedFiles"] == int(reuse), completed
        assert owner.files(root_id)["items"][0]["sha256"] == digest

        verify_in_progress()
        control("stop")
        stopped = wait_for(lambda root: root["state"] == "stopped")
        assert stopped["fileCount"] == 2 and stopped["scanProgress"]["processedFiles"] == 2, stopped
        control("resume", 409)
        slow.unlink()
        older = first.stat()
        first.write_bytes(b"CHANGED small digest!")
        os.utime(first, ns=(older.st_atime_ns, older.st_mtime_ns))
        fresh = owner.scan(root_id)["lastScan"]
        assert fresh["reusedFiles"] == int(reuse) and fresh["discoveredFiles"] == 2, fresh
        files = owner.files(root_id)["items"]
        assert {file["relativePath"] for file in files} == {first.name, arrived.name}
        assert files[0]["sha256"] != digest

        root_url = f"{LIBRARY_ROOTS}/{root_id}"
        owner.request(root_url, 200, method="PUT", token=owner.csrf(), body={"path": str(primary), "kind": "both"})
        split_first = primary / "Split trial Ch.1.pdf"
        split_second = primary / "Split trial Ch.2.pdf"
        replaced = primary / "Replaced trial Ch.1.pdf"
        retained = primary / "Retained trial Ch.1.pdf"
        for file in (split_first, split_second, replaced, retained):
            file.write_bytes(file.name.encode())
        owner.scan(root_id)
        by_path = {item["relativePath"]: item for item in owner.files(root_id, "?view=all")["items"]}
        retained_group = by_path[retained.name]["seriesKey"]
        token = owner.csrf()

        def group(title, *paths):
            selection = [by_path[path.name] for path in paths]
            data = {"title": title, "seriesKeys": [item["seriesKey"] for item in selection],
                    "reviewFiles": [{"seriesKey": item["seriesKey"], "fileId": item["id"], "contentId": item["contentId"]}
                                    for item in selection]}
            return json.loads(owner.request(root_url + "/group-series", 202, method="POST", token=token, body=data))["id"]

        with slow.open("wb") as stream:
            stream.truncate(1024 ** 3)
        verify_in_progress(full=False)
        control("pause")
        wait_for(lambda root: root["state"] == "paused")
        queued_group = group("Reviewed group", first, arrived)
        assert group("Reviewed group", first, arrived) == queued_group
        split = by_path[split_first.name]
        queued_split = json.loads(owner.request(root_url + f"/series/{split['seriesKey']}/split-file",
            202, method="POST", token=token, body={"fileId": split["id"], "contentId": split["contentId"]}))["id"]
        conflicted = group("Changed selection", replaced, retained)
        cancelled = group("Cancelled selection", replaced, retained)
        changes = root_url + "/intake-changes"
        owner.request(changes + f"/{cancelled}?state=queued", 204, method="DELETE", token=token)
        assert {item["id"]: item["state"] for item in json.loads(owner.request(changes, 200))} == {
            queued_group: "queued", queued_split: "queued", conflicted: "queued"}
        control("stop")
        slow.unlink()
        renamed = arrived.with_name("Renamed discovery.pdf")
        arrived.rename(renamed)
        newcomer = primary / "A Cabin Ch.2.pdf"
        newcomer.write_bytes(b"new chapter in a selected source")
        replaced.write_bytes(b"replacement file")
        owner.scan(root_id, full=True)
        outcomes = {item["id"]: item for item in json.loads(owner.request(changes, 200))}
        assert set(outcomes) == {queued_group, queued_split, conflicted}, outcomes
        assert outcomes[queued_group]["state"] == outcomes[queued_split]["state"] == "complete", outcomes
        assert outcomes[conflicted]["state"] == "review" and replaced.name in outcomes[conflicted]["problem"], outcomes
        owner.request(changes + f"/{queued_group}?state=queued", 409, method="DELETE", token=token)
        by_path = {item["relativePath"]: item for item in owner.files(root_id, "?view=all")["items"]}
        assert by_path[first.name]["seriesKey"] == by_path[renamed.name]["seriesKey"] != by_path[newcomer.name]["seriesKey"]
        assert by_path[split_first.name]["seriesKey"] != by_path[split_second.name]["seriesKey"]
        assert by_path[retained.name]["seriesKey"] == retained_group
        assert by_path[replaced.name]["seriesKey"] != by_path[retained.name]["seriesKey"]


def verify_series_metadata(owner, root_id, path):
    (series,) = owner.series(root_id, "?search=A+Story+About+a+Knight")["items"]
    series_key = series["key"]
    url = f"{LIBRARY_ROOTS}/{root_id}/series/{series_key}"
    before = json.loads(owner.request(f"{url}/details", 200))
    assert before["availableChapters"] == 0 and before["volumes"][0] == "1"
    edit = {"title": "Knight Stories", "alternateTitle": "Chant des chevaliers", "kind": "doujin", "totalChapters": 10}
    owner.request(f"{url}/metadata", 400, method="PUT", body=edit)
    owner.request(f"{url}/metadata", 200, method="PUT", token=owner.csrf(), body=edit)
    assert owner.series(root_id, "?search=chant")["items"][0]["title"] == "Knight Stories"
    assert owner.files(root_id, "?search=chant")["total"] == 53
    assert owner.files(root_id, "?search=v01.cbz")["total"] >= 1

    files = owner.files(root_id, "?" + urlencode({"seriesKey": series_key, "limit": 100}))["items"]
    (volume,) = [file for file in files if file["volume"] == "1"]
    coverage = {"contentId": volume["contentId"], "volume": "01", "chapters": ["1", "1.50", "2", "2.0"]}
    owner.request(f"{url}/coverage", 204, method="PUT", token=owner.csrf(), body=coverage)
    details = json.loads(owner.request(f"{url}/details", 200))
    assert details["metadata"]["kind"] == "doujin" and details["metadata"]["totalChapters"] == 10
    fractional = details["chapters"][1]
    assert details["availableChapters"] == 3 and fractional == {
        "volume": "1", "chapter": "1.5", "contentId": volume["contentId"], "readableFiles": 1, "completed": False,
        "chapterId": fractional["chapterId"],
    } and re.fullmatch(r"[0-9a-f]{32}", fractional["chapterId"]), details
    assert details["reading"]["contentId"] == volume["contentId"] and details["reading"]["pageIndex"] is None

    original = path / volume["relativePath"]
    original.rename(path / "Same content without original title.cbz")
    owner.scan(root_id)
    after = json.loads(owner.request(f"{url}/details", 200))
    assert after["reading"]["relativePath"] != details["reading"]["relativePath"]
    assert dict(after, reading=details["reading"]) == details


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
        browser.request(refresh, 202, method="POST", token=token,
                        body={**preview_request, "mode": mode, "refreshProviders": refresh_providers})
        return wait_batch("ready")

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


def verify_yomi_reading(owner, root_id, path, data_directory=None):
    api = "/api/yomi/v1"
    reader_name = "Native Bridge"
    pages = (synthetic_png(90, 167, 200), synthetic_png(91, 168, 200))
    for index, label in enumerate(("Vol.01", "Ch.02", "Ch.10")):
        with ZipFile(path / f"{reader_name} {label}.cbz", "w") as archive:
            if index == 0:
                archive.writestr("01.png", pages[1])
                archive.writestr("20.png", pages[0])
                archive.writestr("ComicInfo.xml", '<ComicInfo><Pages><Page Image="1" Type="FrontCover"/></Pages></ComicInfo>')
            else:
                archive.writestr("01.png", synthetic_png(90 + index, 167, 200))
                archive.writestr("02.png", pages[1])
    owner.scan(root_id)
    query = "?" + urlencode({"search": reader_name, "limit": 1})
    (series,) = owner.series(root_id, query)["items"]
    archive = next(file for file in owner.files(root_id, f"?seriesKey={series['key']}")["items"] if "Vol.01" in file["relativePath"])
    chapter_url = f"{api}/chapters/{root_id}/{archive['contentId']}"
    series_url = f"{api}/series/{root_id}/{series['key']}"
    anonymous = Browser(owner.url)
    cover_url = series_url + "/cover"
    for url in (api, f"{api}/series", series_url, cover_url, chapter_url, f"{chapter_url}/pages/0"):
        anonymous.request(url, 401)
    assert json.loads(owner.request(api, 200)) == {"id": str(owner.server_id())}
    assert json.loads(owner.request(f"{api}/series{query}", 200)) == {"total": 0, "items": []}
    owner.request(cover_url, 404)
    owner.request(chapter_url, 422)
    owner.request(f"{chapter_url}/pages/0", 422)
    url = f"{LIBRARY_ROOTS}/{root_id}/series/{series['key']}"
    owner.request(f"{url}/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": reader_name, "kind": "manga", "author": "Fixture Writer", "artist": "Fixture Artist",
                        "summary": "Native reader metadata fixture.", "tags": [
                            {"name": "Adventure"}, {"name": "Parody: Fixture World"}, {"name": "Character: Test Pilot"},
                        ]})
    version = f"/api/versions/{root_id}/files/{archive['id']}"
    owner.request(version, 204, method="PUT", token=owner.csrf(),
                  body={"contentId": archive["contentId"], "revision": 0, "group": "Fixture Group"})
    endpoint = f"{api}/series/filter"
    def filtered(**filters):
        return json.loads(owner.request(endpoint + "?" + urlencode({"search": reader_name, **filters}), 200))["total"]
    assert filtered(tags="Adventure,-Horror", categories="Manga", groups="Fixture Group", artists="Fixture Artist",
                    parodies="Fixture World", characters="Test Pilot", added="<1d", pages=">5", sort="added") == 1
    for criteria in ({"tags": "-Adventure"}, {"categories": "-Manga"}, {"groups": "-Fixture Group"},
                  {"artists": "Missing"}, {"parodies": "-Fixture World"}, {"characters": "Missing"},
                  {"pages": ">6"}, {"added": ">1d"}, {"favorites": "true"}):
        assert filtered(**criteria) == 0, criteria
    for invalid_query in ("pages=ten", "added=1", "sort=popular", "favorites=maybe", "tags=Adventure,-Adventure"):
        owner.request(endpoint + "?" + invalid_query, 400)
    favorites = json.loads(owner.request("/api/library/collections", 200, method="POST", token=owner.csrf(), body={"name": "Favorites"}))
    owner.request(f"/api/library/collections/{favorites['id']}/membership", 204, method="PUT", token=owner.csrf(),
                  body={"rootId": root_id, "seriesKey": series["key"], "included": True})
    assert filtered(favorites="true") == 1
    owner.request(f"/api/library/collections/{favorites['id']}", 204, method="DELETE", token=owner.csrf())
    owner.request(f"{url}/coverage", 204, method="PUT", token=owner.csrf(),
                  body={"contentId": archive["contentId"], "volume": "1", "chapters": ["1", "2"]})
    listing = json.loads(owner.request(f"{api}/series{query}", 200))
    assert listing["total"] == 1 and listing["items"][0]["rootId"] == root_id
    assert json.loads(owner.request(f"{api}/series{query}&offset=1", 200)) == {"total": 1, "items": []}
    details = json.loads(owner.request(series_url, 200))
    assert (details["author"], details["artist"], details["description"]) == (
        "Fixture Writer", "Fixture Artist", "Native reader metadata fixture.")
    unchanged = {"title": reader_name, "kind": "manga", "summary": details["description"]}
    owner.request(f"{url}/metadata?published=true", 200, method="PUT", token=owner.csrf(), body=unchanged)
    assert json.loads(owner.request(series_url, 200))["author"] == "Fixture Writer"
    owner.request(f"{url}/metadata?published=true", 200, method="PUT", token=owner.csrf(), body={**unchanged, "author": ""})
    assert json.loads(owner.request(series_url, 200))["author"] is None
    owner.request(f"{url}/metadata?published=true", 200, method="PUT", token=owner.csrf(), body={**unchanged,
        "staff": [{"name": "New creator", "role": "Story & Art"}, {"name": "New editor", "role": "Editing"}]})
    revised = json.loads(owner.request(series_url, 200))
    assert revised["author"] == revised["artist"] == "New creator"
    assert [entry["chapter"] for entry in details["chapters"]] == ["10", "2", None]
    assert details["chapters"][-1]["title"].startswith("Volume 1")
    assert details["hasCover"]
    automatic = owner.request(cover_url, 200)
    automatic_etag = owner.headers["ETag"]
    assert automatic_etag == f'"{sha256(automatic).hexdigest()}"'
    assert owner.headers["Cache-Control"] == "private, no-cache"
    assert details["coverRevision"] == automatic_etag.strip('"')
    catalog = owner.series(root_id, "?view=library&search=Native+Bridge")
    assert catalog["items"][0]["coverRevision"] == details["coverRevision"]
    assert owner.series(root_id, "?view=library&search=Native+Bridge&offset=50") == {"total": 1, "items": []}
    owner.scan(root_id)
    assert owner.series(root_id, "?view=library&search=Native+Bridge")["items"][0]["coverRevision"] == details["coverRevision"]
    if data_directory is not None:
        with closing(sqlite3.connect(data_directory / "cover-cache.sqlite")) as artwork:
            assert artwork.execute("SELECT etag FROM image WHERE data = ? LIMIT 1", (automatic,)).fetchone() == (
                sha256(automatic).hexdigest(),)
    assert automatic == owner.request(url + "/cover", 200)
    assert owner.headers["ETag"] == automatic_etag
    cached_automatic = {"If-None-Match": automatic_etag}
    assert owner.request(url + "/cover", 304, headers=cached_automatic) == b""
    assert owner.headers["ETag"] == automatic_etag and owner.headers["Cache-Control"] == "private, no-cache"
    anonymous.request(url + "/cover", 401, headers=cached_automatic)
    assert owner.request(url + "/cover", 304, headers={"If-None-Match": "*"}) == b""
    assert owner.request(url + "/cover", 200, headers={"If-None-Match": '"*"'}) == automatic
    owner.request(url + "/cover", 412, headers={**cached_automatic, "If-Match": '"other-image"'})
    file_cover = f"{LIBRARY_ROOTS}/{root_id}/files/{archive['id']}/cover"
    image = owner.request(file_cover, 200)
    assert owner.headers["ETag"] == f'"{sha256(image).hexdigest()}"'
    assert owner.request(file_cover, 304, headers={"If-None-Match": owner.headers["ETag"]}) == b""
    options = json.loads(owner.request(url + "/cover-options?published=true", 200))
    selected = next(cover for cover in options["items"] if "Ch.10" in cover["label"])
    candidate = url + f"/cover-options/{selected['id']}?published=true"
    candidate_image = owner.request(candidate, 200)
    candidate_etag = owner.headers["ETag"]
    assert candidate_etag == f'"{sha256(candidate_image).hexdigest()}"'
    assert owner.request(candidate, 304, headers={"If-None-Match": candidate_etag}) == b""
    preference = url + "/cover-preference?published=true"
    owner.request(preference, 204, method="PUT", token=owner.csrf(), body={"candidateId": selected["id"]})
    chosen = owner.request(url + "/cover", 200, headers=cached_automatic)
    chosen_etag = owner.headers["ETag"]
    assert chosen_etag == candidate_etag and chosen_etag != automatic_etag
    assert owner.request(url + "/cover", 304, headers={"If-None-Match": "W/" + chosen_etag}) == b""
    assert owner.headers["ETag"] == chosen_etag
    assert chosen != automatic and owner.request(cover_url, 200) == chosen, "Android should receive the selected cover"
    chosen_details = json.loads(owner.request(series_url, 200))
    assert chosen_details["coverRevision"] == chosen_etag.strip('"')
    assert owner.series(root_id, "?view=library&search=Native+Bridge")["items"][0]["coverRevision"] == chosen_details["coverRevision"]
    assert json.loads(owner.request(f"{api}/series{query}", 200))["items"][0]["coverRevision"] == chosen_details["coverRevision"]
    owner.request(url + "/cover-upload?published=true", 204, method="PUT", token=owner.csrf(),
                  body=synthetic_png(48, 20, 190, 73, 101))
    uploaded = owner.request(url + "/cover", 200)
    assert owner.headers["ETag"] == f'"{sha256(uploaded).hexdigest()}"'
    if data_directory is not None:
        with closing(sqlite3.connect(data_directory / "organizer.sqlite")) as database:
            assert database.execute("SELECT etag FROM series_cover_preference WHERE data = ? LIMIT 1", (uploaded,)).fetchone() == (
                sha256(uploaded).hexdigest(),)
    assert uploaded != chosen and owner.request(cover_url, 200) == uploaded
    assert json.loads(owner.request(series_url, 200))["coverRevision"] != chosen_details["coverRevision"]
    owner.request(preference, 204, method="DELETE", token=owner.csrf())
    assert owner.request(cover_url, 200) == automatic
    assert json.loads(owner.request(series_url, 200))["coverRevision"] == details["coverRevision"]
    manifest = json.loads(owner.request(chapter_url, 200))
    assert manifest["pageCount"] == 2 and manifest["pageRevision"] > 0
    owner.request(f"{api}/chapters/{uuid4()}/{archive['contentId']}/pages/0", 422)
    for index, data in enumerate(pages):
        assert owner.request(f"{chapter_url}/pages/{index}", 200) == data
    owner.request(f"{chapter_url}/pages/2", 404)
    browser_book = json.loads(owner.request(f"/api/reader/{archive['contentId']}", 200))
    assert browser_book["progress"]["revision"] == 0
    assert browser_book["pageRevision"] == manifest["pageRevision"]
    token_url = "/api/yomi/reader-token"
    assert json.loads(owner.request(token_url, 200)) == {"configured": False}
    owner.request(token_url, 400, method="POST")
    anonymous.request(token_url, 401, method="POST")
    bearer = json.loads(owner.request(token_url, 200, method="POST", token=owner.csrf()))["token"]
    assert len(bearer) == 64
    assert json.loads(owner.request(token_url, 200)) == {"configured": True}
    owner.request(token_url, 409, method="POST", token=owner.csrf())
    anonymous.request(token_url, 401, bearer=bearer)
    anonymous.request("/api/server", 401, bearer=bearer)
    assert json.loads(anonymous.request(api, 200, bearer=bearer))["id"] == str(owner.server_id())
    anonymous.request(api + "?server=" + str(uuid4()), 409, bearer=bearer)
    assert json.loads(anonymous.request(f"{api}/series{query}", 200, bearer=bearer))["items"]
    assert json.loads(anonymous.request(f"{api}/series/latest", 200, bearer=bearer))["items"]
    assert anonymous.request(cover_url, 304, headers=cached_automatic, bearer=bearer) == b""
    assert json.loads(anonymous.request(chapter_url, 200, bearer=bearer))["pageCount"] == browser_book["pageCount"]
    for index, data in enumerate(pages):
        browser_page = f"/api/reader/{archive['contentId']}/pages/{index}"
        mobile_page = f"{chapter_url}/pages/{index}"
        version = f"?revision={manifest['pageRevision']}"
        assert owner.request(browser_page + version, 200) == data
        assert owner.headers["Cache-Control"] == "private, max-age=86400, immutable"
        tag = owner.headers["ETag"]
        assert tag
        conditional = {"If-None-Match": tag}
        assert owner.request(browser_page + version, 304, headers=conditional) == b""
        assert owner.headers["ETag"] == tag
        assert anonymous.request(mobile_page + version, 304, bearer=bearer, headers=conditional) == b""
        assert anonymous.headers["Cache-Control"] == "private, max-age=86400, immutable"
        anonymous.request(mobile_page + version, 401, headers=conditional)
        wrong_root = f"{api}/chapters/{uuid4()}/{archive['contentId']}/pages/{index}"
        anonymous.request(wrong_root + version, 422, bearer=bearer, headers=conditional)
        for legacy in ("", "?revision=0"):
            assert anonymous.request(mobile_page + legacy, 200, bearer=bearer) == data
            assert anonymous.headers["Cache-Control"] == "private, no-cache"
            assert anonymous.request(mobile_page + legacy, 304, bearer=bearer, headers=conditional) == b""
        other_tag = {"If-None-Match": '"different-page"'}
        assert owner.request(browser_page + version, 200, headers=other_tag) == data
    verify_reader_loads_pages_on_demand(owner, anonymous, root_id, path, bearer)
    owner.request(token_url, 204, method="DELETE", token=owner.csrf())
    anonymous.request(api, 401, bearer=bearer)


def verify_reader_loads_pages_on_demand(owner, reader, root_id, path, bearer):
    name = "Reader On Demand"
    release = path / (name + " Ch.01.cbz")
    first = synthetic_png(91, 42, 12, 40, 63)
    # This page has a readable PNG header and a damaged body. Opening the reader can reserve its space.
    damaged = synthetic_png(12, 42, 91, 42, 77)[:-12] + b"x" * 1024

    def write_archive(cover, comment=b"archived", second=damaged):
        with ZipFile(release, "w") as archive:
            archive.writestr("001.png", cover)
            archive.writestr("002.png", second)
            # Exercise full verification for a large archive whose image reads stay small.
            archive.writestr("archive-notes.dat", bytes(8 * 1024 * 1024))
            archive.comment = comment

    write_archive(first)
    try:
        owner.scan(root_id)
        query = "?" + urlencode({"search": name})
        (series,) = owner.series(root_id, query)["items"]
        owner.request(f"{LIBRARY_ROOTS}/{root_id}/series/{series['key']}/metadata",
                      200, method="PUT", token=owner.csrf(), body={"title": name, "kind": "manga"})
        (file,) = owner.files(root_id, query)["items"]
        book_url = f"/api/reader/{file['contentId']}"
        initial_url = book_url + "?includeInitialPage=true"
        yomi_url = f"/api/yomi/v1/chapters/{root_id}/{file['contentId']}"
        book = json.loads(owner.request(book_url, 200))
        assert book["pageSizes"] == [{"width": 40, "height": 63}, {"width": 42, "height": 77}]
        assert book.get("initialPage") is None
        reader.request(initial_url, 401)
        initial = json.loads(owner.request(initial_url, 200))["initialPage"]
        assert initial["index"] == 0 and initial["mediaType"] == "image/png" and b64decode(initial["bytes"]) == first
        assert owner.headers["Cache-Control"] == "no-store"
        assert json.loads(owner.request(initial_url + "&preview=true", 200)).get("initialPage") is None
        assert json.loads(reader.request(yomi_url, 200, bearer=bearer)) == {
            "pageCount": 2, "pageRevision": book["pageRevision"],
        }
        version = f"?revision={book['pageRevision']}"
        assert owner.request(book_url + "/pages/0" + version, 200) == first
        conditional = {"If-None-Match": owner.headers["ETag"]}
        assert owner.request(book_url + "/pages/0" + version, 304, headers=conditional) == b""
        assert reader.request(yomi_url + "/pages/0" + version, 304, bearer=bearer, headers=conditional) == b""
        owner.request(book_url + "/pages/1" + version, 422, headers={"If-None-Match": "*"})
        assert owner.headers["Cache-Control"] == "no-store"
        reader.request(yomi_url + "/pages/1" + version, 422, bearer=bearer, headers={"If-None-Match": "*"})
        owner.request(book_url + "/pages/2" + version, 404, headers={"If-None-Match": "*"})

        before = release.stat()
        # The requested image stays byte-for-byte identical during this change.
        write_archive(first, comment=b"modified")
        os.utime(release, ns=(before.st_atime_ns, before.st_mtime_ns))
        assert release.stat().st_size == before.st_size
        owner.request(book_url, 422)
        owner.request(initial_url, 422)
        reader.request(yomi_url, 422, bearer=bearer)
        owner.request(book_url + "/pages/0" + version, 422, headers=conditional)
        reader.request(yomi_url + "/pages/0" + version, 422, bearer=bearer, headers=conditional)

        write_archive(first, second=damaged[:-1] + b"y")
        os.utime(release, ns=(before.st_atime_ns, before.st_mtime_ns))
        assert release.stat().st_size == before.st_size
        owner.request(initial_url, 422)
        reader.request(yomi_url, 422, bearer=bearer)

        write_archive(first[:-1] + bytes([first[-1] ^ 1]))
        os.utime(release, ns=(before.st_atime_ns, before.st_mtime_ns))
        assert release.stat().st_size == before.st_size
        owner.request(initial_url, 422)
        owner.request(book_url + "/pages/0" + version, 422, headers=conditional)
        reader.request(yomi_url + "/pages/0" + version, 422, bearer=bearer, headers=conditional)
    finally:
        release.unlink()
        owner.scan(root_id)


def verify_reader_delivery_restart(executable, fixture):
    work = fixture / "reader-delivery"
    media = work / "media"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    data = work / "data"
    database_path = data / "organizer.sqlite"
    release = primary / "Delivery Restart Ch.01.cbz"
    password = uuid4().hex
    valid = (synthetic_png(91, 42, 12, 40, 63), synthetic_png(51, 74, 23, 43, 69))
    damaged = synthetic_png(12, 42, 91, 42, 77)[:-12] + b"x" * 1024

    def write_archive(path, comment):
        with ZipFile(path, "w") as archive:
            for index, image in enumerate((*valid, damaged)):
                archive.writestr(f"{index + 1:03}.png", image)
            archive.comment = comment

    def connect_owner(address):
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        return owner

    def delivered_pages(database):
        return database.execute("""
            SELECT page_index FROM reader_page_delivery
            WHERE content_id = ? AND revision = ? ORDER BY page_index
            """, (content_id, revision)).fetchall()

    def page(index):
        return f"/pages/{index}?revision={revision}"

    def assert_cached(owner, reader, index, etag, status):
        headers = {"If-None-Match": etag}
        web_body = owner.request(web + page(index), status, headers=headers)
        mobile_body = reader.request(mobile + page(index), status, bearer=bearer, headers=headers)
        if status == 304:
            assert web_body == mobile_body == b""

    write_archive(release, b"original")
    original_bytes = release.read_bytes()
    with ThreadPoolExecutor(max_workers=1) as calls, start_app(executable, data, media, password) as address:
        owner, reader = connect_owner(address), Browser(address)
        root = next(entry["id"] for entry in owner.roots() if Path(entry["path"]) == primary)
        owner.scan(root)
        (entry,) = owner.files(root, "?view=all")["items"]
        owner.request(f"{LIBRARY_ROOTS}/{root}/series/{entry['seriesKey']}/metadata", 200, method="PUT",
                      token=owner.csrf(), body={"title": "Delivery Restart", "kind": "manga"})
        content_id = entry["contentId"]
        web = f"/api/reader/{content_id}"
        mobile = f"/api/yomi/v1/chapters/{root}/{content_id}"
        bearer = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
        manifest = json.loads(owner.request(web, 200))
        assert manifest["pageCount"] == 3
        revision = manifest["pageRevision"]

        with closing(sqlite3.connect(database_path)) as blocker:
            assert blocker.execute("PRAGMA journal_mode").fetchone() == ("delete",)
            blocker.execute("BEGIN")
            assert delivered_pages(blocker) == []
            try:
                # A read snapshot prevents SQLite from committing the delivery until the barrier is released.
                response = calls.submit(owner.request, web + page(0), 200)
                assert response.result(timeout=5) == valid[0]
                saved_etag = owner.headers["ETag"]
                assert reader.request(mobile + page(0), 200, bearer=bearer) == valid[0]
                assert_cached(owner, reader, 0, saved_etag, 304)
                owner.request(web + page(2), 422, headers={"If-None-Match": "*"})
                owner.request(web + page(3), 404, headers={"If-None-Match": "*"})
                assert delivered_pages(blocker) == []
            finally:
                blocker.rollback()
            deadline = time.monotonic() + 8
            while delivered_pages(blocker) != [(0,)]:
                assert time.monotonic() < deadline, "Queued delivery was not saved when the snapshot ended"
                time.sleep(0.05)

    with closing(sqlite3.connect(database_path)) as blocker:
        with start_app(executable, data, media, None) as address:
            owner, reader = connect_owner(address), Browser(address)
            assert_cached(owner, reader, 0, saved_etag, 304)
            assert owner.request(web + page(0), 200) == valid[0]
            blocker.execute("BEGIN")
            assert delivered_pages(blocker) == [(0,)]
            assert reader.request(mobile + page(1), 200, bearer=bearer) == valid[1]
            pending_etag = reader.headers["ETag"]
            assert_cached(owner, reader, 1, pending_etag, 304)
        blocker.rollback()
        assert delivered_pages(blocker) == [(0,)], "A second delivery persisted despite the open read snapshot"

    # Replace just the archive comment, leaving both requested images, the file size, and its mtime intact.
    original = release.stat()
    replacement = primary / "replacement.tmp"
    write_archive(replacement, b"modified")
    os.utime(replacement, ns=(original.st_atime_ns, original.st_mtime_ns))
    assert replacement.stat().st_size == original.st_size
    os.replace(replacement, release)
    with start_app(executable, data, media, None) as address:
        owner, reader = connect_owner(address), Browser(address)
        assert_cached(owner, reader, 0, saved_etag, 422)
        assert_cached(owner, reader, 1, pending_etag, 422)

        # Restoring the indexed archive also verifies the successful fallback for the missing receipt.
        replacement.write_bytes(original_bytes)
        os.utime(replacement, ns=(original.st_atime_ns, original.st_mtime_ns))
        os.replace(replacement, release)
        assert_cached(owner, reader, 1, pending_etag, 304)
        assert owner.request(web + page(1), 200) == valid[1]
        assert reader.request(mobile + page(1), 200, bearer=bearer) == valid[1]
        owner.request(web + page(2), 422, headers={"If-None-Match": "*"})
        reader.request(mobile + page(2), 422, bearer=bearer, headers={"If-None-Match": "*"})


def solid_7z(entries):
    def number(value):
        for count in range(8):
            if value < (1 << (7 + 7 * count)):
                prefix = (255 << (8 - count)) & 255
                return bytes([prefix | (value >> (8 * count))]) + (value % (1 << (8 * count))).to_bytes(count, "little")
        return b"\xff" + value.to_bytes(8, "little")

    def compress(data):
        return lzma.compress(data, format=lzma.FORMAT_RAW, filters=[{"id": lzma.FILTER_LZMA2, "dict_size": 4096}])

    def streams(offset, compressed, sizes):
        result = b"\x06" + number(offset) + b"\x01\x09" + number(len(compressed)) + b"\x00"
        result += b"\x07\x0b\x01\x00\x01\x21\x21\x01\x00\x0c" + number(sum(sizes)) + b"\x00"
        if len(sizes) > 1:
            result += b"\x08\x0d" + number(len(sizes)) + b"\x09" + b"".join(map(number, sizes[:-1])) + b"\x00"
        return result + b"\x00"

    bodies = [body for _, body in entries]
    packed = compress(b"".join(bodies))
    names = b"\x00" + "".join(name + "\0" for name, _ in entries).encode("utf-16-le")
    header = b"\x01\x04" + streams(0, packed, list(map(len, bodies)))
    header += b"\x05" + number(len(entries)) + b"\x11" + number(len(names)) + names + b"\x00\x00"
    packed_header = compress(header)
    directory = b"\x17" + streams(len(packed), packed_header, [len(header)])
    span = struct.pack("<QQI", len(packed) + len(packed_header), len(directory), zlib.crc32(directory))
    return b"7z\xbc\xaf'\x1c\x00\x04" + struct.pack("<I", zlib.crc32(span)) + span + packed + packed_header + directory


def synthetic_pdf():
    objects = [
        b"<< /Type /Catalog /Pages 2 0 R >>",
        b"<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
        b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 20 33] /Contents 5 0 R >>",
        b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 30 45] /Contents 6 0 R >>",
    ]
    for drawing in (b"1 0 0 rg 0 0 20 33 re f", b"0 1 0 rg 0 0 30 45 re f"):
        objects.append(f"<< /Length {len(drawing)} >>\nstream\n".encode() + drawing + b"\nendstream")
    pdf = bytearray(b"%PDF-1.4\n")
    offsets = []
    for index, body in enumerate(objects, start=1):
        offsets.append(len(pdf))
        pdf.extend(f"{index} 0 obj\n".encode() + body + b"\nendobj\n")
    xref = len(pdf)
    pdf.extend(f"xref\n0 {len(objects) + 1}\n0000000000 65535 f \n".encode())
    for offset in offsets:
        pdf.extend(f"{offset:010d} 00000 n \n".encode())
    pdf.extend(f"trailer\n<< /Size {len(objects) + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n".encode())
    return pdf


def verify_reader_formats(owner, root, path):
    base = path / "Format fixtures"
    folder = base / "Loose" / "Chapter 2"
    folder.mkdir(parents=True)
    first = synthetic_png(63, 96, 17, 23, 34)
    second = synthetic_png(42, 83, 127, 31, 43)
    cover = synthetic_png(97, 71, 43, 20, 29)
    next_page = synthetic_png(70, 40, 90, 27, 36).ljust(512, b"\0")
    changed_page = synthetic_png(72, 42, 92, 27, 36).ljust(512, b"\0")
    intervening = [synthetic_png(30 + index, 90, 60, 22, 32) for index in range(11)]
    solid_pages = [cover, first, *intervening, next_page, second]
    (folder / "10.png").write_bytes(second)
    (folder / "2.png").write_bytes(first)
    solid_versions = {"Solid4.cbr": 4, "Solid5.cbr": 5}

    def solid_book(version, page):
        return stored_rar([("90.png", second), ("2.png", first), ("notes.txt", b"Solid archive notes"),
                           *((f"{i}.png", body) for i, body in enumerate(intervening, start=10)),
                           ("21.png", page), ("cover.png", cover)], rar5=version == 5, solid=True)

    for name, version in solid_versions.items():
        (base / name).write_bytes(solid_book(version, next_page))
    (base / "Archive.cb7").write_bytes(solid_7z([("10.png", second), ("2.png", first)]))
    (base / "Broken.7z").write_bytes(b"7z\xbc\xaf'\x1c\x00\x04")
    (base / "Document.pdf").write_bytes(synthetic_pdf())
    with ZipFile(base / "Book.epub", "w", ZIP_DEFLATED) as book:
        book.writestr("mimetype", "application/epub+zip")
        book.writestr("META-INF/container.xml", '<container><rootfiles><rootfile full-path="OPS/book.opf"/></rootfiles></container>')
        book.writestr("OPS/book.opf", """<package>
          <metadata><meta property="rendition:layout">pre-paginated</meta></metadata>
          <manifest><item id="first" href="pages/z.xhtml"/><item id="last" href="cover.png"/></manifest>
          <spine><itemref idref="first"/><itemref idref="last"/></spine>
        </package>""")
        book.writestr("OPS/pages/z.xhtml", '<html><body><img src="../z.png"/></body></html>')
        book.writestr("OPS/z.png", first)
        book.writestr("OPS/cover.png", second)

    owner.scan(root)
    query = "?" + urlencode({"search": "Format fixtures"})
    files = {item["relativePath"]: item for item in owner.files(root, query)["items"]}
    assert len(files) == 7, list(files)

    def reader(path):
        file = files[f"Format fixtures/{path}"]
        return file, f"/api/reader/{file['contentId']}"

    for release in ("Loose/Chapter 2", "Archive.cb7", "Book.epub", "Document.pdf", "Solid4.cbr", "Solid5.cbr"):
        file, url = reader(release)
        manifest = json.loads(owner.request(url, 200))
        solid = release in solid_versions
        assert manifest["pageCount"] == (len(solid_pages) if solid else 2), (release, manifest)
        if solid:
            assert manifest["pageSizes"][:2] == [{"width": 20, "height": 29}, {"width": 23, "height": 34}]
            assert manifest["pageSizes"][-2:] == [{"width": 27, "height": 36}, {"width": 31, "height": 43}]
            archive = base / release
            before = archive.stat()
            original = archive.read_bytes()
            changed = solid_book(solid_versions[release], changed_page)
            assert len(changed) == len(original) and changed != original
            # Request the preceding page first so that the next page can be in the read-ahead cache.
            changed_index = len(solid_pages) - 2
            changed_url = f"{url}/pages/{changed_index}"
            assert owner.request(f"{url}/pages/{changed_index - 1}", 200) == intervening[-1]
            replacement = archive.with_suffix(".tmp")
            replacement.write_bytes(changed)
            os.utime(replacement, ns=(before.st_atime_ns, before.st_mtime_ns))
            os.replace(replacement, archive)
            owner.request(changed_url, 422)
            owner.request(url, 422)
            archive.write_bytes(original)
            os.utime(archive, ns=(before.st_atime_ns, before.st_mtime_ns))
            assert owner.request(changed_url, 200) == next_page
            tag = owner.headers["ETag"]
            owner.request(changed_url, 304, headers={"If-None-Match": tag})
            archive.write_bytes(changed)
            os.utime(archive, ns=(before.st_atime_ns, before.st_mtime_ns))
            owner.request(changed_url, 422, headers={"If-None-Match": tag})
            archive.write_bytes(original)
            os.utime(archive, ns=(before.st_atime_ns, before.st_mtime_ns))
        if release == "Document.pdf":
            pdf = base / release
            before = pdf.stat()
            original = pdf.read_bytes()
            replacement = original.replace(b"0 1 0 rg", b"0 1 1 rg")
            assert replacement != original and len(replacement) == len(original)
            pdf.write_bytes(replacement)
            os.utime(pdf, ns=(before.st_atime_ns, before.st_mtime_ns))
            owner.request(f"{url}/pages/1", 422)
            pdf.write_bytes(original)
            os.utime(pdf, ns=(before.st_atime_ns, before.st_mtime_ns))
        pages = [owner.request(f"{url}/pages/{index}", 200) for index in range(manifest["pageCount"])]
        if release == "Document.pdf":
            assert all(page.startswith(b"\xff\xd8") for page in pages)
            assert manifest["pageSizes"] == [{"width": 40, "height": 66}, {"width": 60, "height": 90}]
            assert pages[0] != pages[1]
        elif solid:
            assert pages == solid_pages, release
        else:
            assert pages == [first, second], release
        assert owner.request(f"{LIBRARY_ROOTS}/{root}/files/{file['id']}/cover", 200)
    _, broken = reader("Broken.7z")
    owner.request(broken, 422)
    original, loose = reader("Loose/Chapter 2")
    assert original["extension"] == "images"
    (folder / "2.png").write_bytes(synthetic_png(11, 22, 33, 23, 34))
    owner.request(loose + "/pages/0", 422)
    owner.scan(root)
    changed = next(file for file in owner.files(root, query)["items"] if file["relativePath"] == original["relativePath"])
    assert changed["contentId"] != original["contentId"]
    rmtree(base)
    owner.scan(root)


def verify_reader(owner, peer, root_id, path):
    for edition in ("Four", "Five"):
        (rar,) = owner.files(root_id, "?" + urlencode({"search": "Archive coverage " + edition}))["items"]
        url = f"/api/reader/{rar['contentId']}"
        assert json.loads(owner.request(url, 200))["pageCount"] == 3
        assert owner.request(url + "/pages/0", 200) == synthetic_png(14, 90, 180, 19, 33)
        assert owner.request(url + "/pages/1", 200) == synthetic_png(10, 12, 65)
        assert owner.request(url + "/pages/2", 200) == synthetic_png(80, 120, 20, 23, 38)

    series = owner.series(root_id, "?search=eclipse")["items"][0]
    details = f"{LIBRARY_ROOTS}/{root_id}/series/{series['key']}"
    (archive,) = [file for file in owner.files(root_id, "?" + urlencode({"seriesKey": series["key"]}))["items"]
                  if file["relativePath"] == "Éclipse/Éclipse v01.cbz"]
    identity = archive["contentId"]
    book_url = f"/api/reader/{identity}"
    Browser(owner.url).request(book_url, 401)
    Browser(owner.url).request(f"{book_url}/pages/0", 401)
    book = json.loads(owner.request(book_url, 200))
    assert book["pageCount"] == 2 and book["progress"]["revision"] == 0
    assert len(book["pageSizes"]) == 2 and all(page["width"] > 0 and page["height"] > 0 for page in book["pageSizes"])
    assert book["preferences"] == {"defaults": None, "series": None}
    assert owner.request(f"{book_url}/pages/0", 200) == synthetic_png(32, 160, 122)
    assert owner.request(f"{book_url}/pages/1", 200) == synthetic_png(221, 42, 70, 26, 39)
    owner.request(f"{book_url}/pages/2", 404)
    owner.request("/api/reader/resume", 204)
    Browser(owner.url).request("/api/reader/recent", 401)
    assert json.loads(owner.request("/api/reader/recent", 200)) == []

    defaults_url = "/api/reader/preferences"
    legacy = {"direction": "ltr", "layout": "spread", "fit": "page", "zoom": 125, "zoneWidth": 15}
    defaults = {**legacy, "mode": "vertical", "readingWidth": 720, "readingWidthPercent": 60}
    override = {**defaults, "direction": "rtl", "fit": "width", "zoneWidth": 0, "mode": "horizontal"}
    Browser(owner.url).request(defaults_url, 401)
    owner.request(defaults_url, 400, method="PUT", body=defaults)
    owner.request(defaults_url, 400, method="PUT", token=owner.csrf(), body={**defaults, "zoom": 301})
    owner.request(defaults_url, 400, method="PUT", token=owner.csrf(), body={**defaults, "mode": "other"})
    owner.request(defaults_url, 400, method="PUT", token=owner.csrf(), body={**defaults, "readingWidth": 319})
    for width in (24, 101):
        owner.request(defaults_url, 400, method="PUT", token=owner.csrf(), body={**defaults, "readingWidthPercent": width})
    owner.request(defaults_url, 204, method="PUT", token=owner.csrf(), body={key: value for key, value in defaults.items() if key != "zoom"})
    assert json.loads(peer.request(defaults_url, 200))["defaults"] == {**defaults, "zoom": 100}
    owner.request(defaults_url, 204, method="PUT", token=owner.csrf(), body=legacy)
    assert json.loads(peer.request(defaults_url, 200))["defaults"] == {**legacy, "mode": "paged", "readingWidth": 800}
    owner.request(defaults_url, 204, method="PUT", token=owner.csrf(), body=defaults)
    assert json.loads(peer.request(defaults_url, 200))["defaults"] == defaults
    preferences_url = f"{book_url}/preferences?" + urlencode({"file": archive["id"]})
    owner.request(preferences_url, 400, method="PUT", body={"settings": override})
    owner.request(preferences_url, 400, method="PUT", token=owner.csrf(), body={})
    assert json.loads(owner.request(preferences_url, 200, method="PUT", token=owner.csrf(), body={"settings": override})) == {
        "defaults": defaults, "series": override,
    }
    assert json.loads(peer.request(url, 200))["preferences"] == {"defaults": defaults, "series": None}

    local = {"title": "Éclipse", "kind": "manga", "totalChapters": 4}
    owner.request(f"{details}/metadata", 200, method="PUT", body=local, token=owner.csrf())
    (sibling,) = owner.files(root_id, "?" + urlencode({"search": "Éclipse v02"}))["items"]
    sibling_url = f"/api/reader/{sibling['contentId']}"
    assert json.loads(peer.request(sibling_url, 200))["preferences"] == {"defaults": defaults, "series": override}
    changed_defaults = {**defaults, "layout": "single"}
    peer.request(defaults_url, 204, method="PUT", token=peer.csrf(), body=changed_defaults)
    assert json.loads(owner.request(book_url, 200))["preferences"] == {"defaults": changed_defaults, "series": override}
    assert json.loads(peer.request(preferences_url, 200, method="PUT", token=peer.csrf(), body={"settings": None})) == {
        "defaults": changed_defaults, "series": None,
    }
    assert json.loads(owner.request(sibling_url, 200))["preferences"] == {"defaults": changed_defaults, "series": None}
    verify_reader_profiles(owner, peer, changed_defaults, details, book_url, sibling_url, preferences_url, override)
    owner.request(f"{details}/coverage", 204, method="PUT", token=owner.csrf(),
                  body={"contentId": identity, "volume": "1", "chapters": ["1", "2"]})
    owner.request(f"{details}/release-metadata?volume=1", 204, method="PUT", token=owner.csrf(),
                  body={"title": "Opening volume"})
    source = "?" + urlencode({"file": archive["id"]})
    volume_book = json.loads(owner.request(book_url + source, 200))
    assert volume_book["title"] == "Éclipse v01.cbz" and volume_book["file"]["sha256"] == archive["sha256"]
    assert volume_book["series"]["releaseTitle"] == "Opening volume" and volume_book["series"]["chapters"] == ["1", "2"]
    owner.request(f"{details}/coverage", 204, method="PUT", token=owner.csrf(),
                  body={"contentId": identity, "volume": "1", "chapters": ["1"]})
    owner.request(f"{details}/release-metadata?volume=1&chapter=1", 204, method="PUT", token=owner.csrf(),
                  body={"title": "Opening chapter"})
    chapter_book = json.loads(owner.request(book_url + source, 200))
    assert chapter_book["series"]["releaseTitle"] == "Opening chapter" and chapter_book["series"]["metadata"]["title"] == "Éclipse"
    owner.request(f"{details}/coverage", 204, method="PUT", token=owner.csrf(),
                  body={"contentId": identity, "volume": "1", "chapters": ["1", "2"]})
    first_update = {"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1, "scrollOffset": 340}
    owner.request(f"{book_url}/progress", 400, method="PUT", body=first_update)
    owner.request(f"{book_url}/progress", 400, method="PUT", token=owner.csrf(), body={**first_update, "scrollOffset": 1001})
    result = json.loads(owner.request(f"{book_url}/progress", 200, method="PUT", token=owner.csrf(), body=first_update))
    assert result == {"pageIndex": 1, "revision": 1, "completed": False, "scrollOffset": 340}
    assert json.loads(peer.request(book_url, 200))["progress"] == result
    resumed = json.loads(peer.request(book_url + "?includeInitialPage=true", 200))
    assert resumed["progress"] == result and resumed["initialPage"]["index"] == 1
    assert b64decode(resumed["initialPage"]["bytes"]) == synthetic_png(221, 42, 70, 26, 39)
    series_reading = json.loads(peer.request(f"{details}/details", 200))["reading"]
    assert series_reading["contentId"] == identity and (series_reading["pageIndex"], series_reading["pageCount"]) == (1, 2)
    resume = json.loads(peer.request("/api/reader/resume", 200))
    assert resume["contentId"] == identity
    assert json.loads(peer.request("/api/reader/recent", 200)) == [resume]
    assert json.loads(owner.request(f"{book_url}/progress", 200, method="PUT", token=owner.csrf(), body=first_update)) == result
    conflict = dict(first_update, updateId=str(uuid4()), pageIndex=0)
    assert json.loads(peer.request(f"{book_url}/progress", 409, method="PUT", token=peer.csrf(), body=conflict)) == result
    back = {"updateId": str(uuid4()), "baseRevision": 1, "pageIndex": 0}
    assert json.loads(peer.request(f"{book_url}/progress", 200, method="PUT", token=peer.csrf(), body=back))["pageIndex"] == 0
    resumed_at_cover = json.loads(peer.request("/api/reader/resume", 200))
    assert resumed_at_cover["contentId"] == identity and resumed_at_cover["pageIndex"] == 0
    finish = {"updateId": str(uuid4()), "baseRevision": 2, "pageIndex": 1, "completed": True}
    result = json.loads(peer.request(f"{book_url}/progress", 200, method="PUT", token=peer.csrf(), body=finish))
    assert result["completed"] and result["revision"] == 3
    assert json.loads(owner.request(f"{details}/details", 200))["readChapters"] == 2
    owner.request("/api/reader/resume", 204)
    assert json.loads(owner.request("/api/reader/recent", 200)) == []

    source = path / archive["relativePath"]
    # The artwork test uses an exact copy. Leave one location for the replacement test.
    source.with_name("Éclipse v04.cbz").unlink()
    moved = source.with_name("Relocated volume.cbz")
    source.rename(moved)
    owner.scan(root_id)
    assert json.loads(owner.request(book_url, 200))["progress"] == result
    with ZipFile(moved, "w") as replacement:
        replacement.writestr("1.png", synthetic_png(1, 2, 3))
    owner.scan(root_id)
    owner.request(book_url, 422)
    (new_file,) = owner.files(root_id, "?search=Relocated+volume")["items"]
    new_book = json.loads(owner.request("/api/reader/" + new_file["contentId"], 200))
    assert new_book["progress"]["revision"] == 0 and new_file["contentId"] != identity


def verify_reader_profiles(owner, peer, defaults, details, book_url, sibling_url, preferences_url, override):
    profiles_url = "/api/reader/profiles"
    series_profile = details + "/reader-profile"
    Browser(owner.url).request(profiles_url, 401)
    config = json.loads(peer.request(profiles_url, 200))
    assert config["defaults"] == defaults
    assert config["profiles"]["manga"] == {"inherited": defaults, "custom": None}
    preset = {"direction": "rtl", "layout": "single", "fit": "page", "zoom": 100, "zoneWidth": 25,
              "mode": "vertical", "readingWidth": 800, "readingWidthPercent": 60}
    western = {**preset, "mode": "paged", "direction": "ltr"}
    assert config["profiles"]["webtoon"] == {"inherited": defaults, "custom": preset}
    assert config["profiles"]["western"] == {"inherited": defaults, "custom": western}
    assert json.loads(owner.request(series_profile, 200)) == {"profile": "automatic", "detectedProfile": None}
    owner.request(series_profile, 400, method="PUT", body={"profile": "webtoon"})
    owner.request(series_profile, 400, method="PUT", token=owner.csrf(), body={"profile": "unknown"})
    owner.request(profiles_url + "/default", 400, method="PUT", token=owner.csrf(), body={"settings": override})
    owner.request(series_profile, 200, method="PUT", token=owner.csrf(), body={"profile": "webtoon"})
    assert json.loads(peer.request(sibling_url, 200))["preferences"] == {
        "defaults": defaults, "series": None, "profile": "webtoon", "profileSettings": preset, "profileOrigin": "manual",
    }
    webtoon_url = profiles_url + "/webtoon"
    custom = {**defaults, "direction": "rtl", "mode": "vertical", "readingWidthPercent": 75}
    owner.request(webtoon_url, 400, method="PUT", token=owner.csrf(), body={})
    owner.request(webtoon_url, 204, method="PUT", token=owner.csrf(), body={"settings": custom})
    assert json.loads(peer.request(book_url, 200))["preferences"]["profileSettings"] == custom
    assert json.loads(peer.request(profiles_url, 200))["profiles"]["manga"] == config["profiles"]["manga"]
    saved = json.loads(owner.request(preferences_url, 200, method="PUT", token=owner.csrf(), body={"settings": override}))
    assert saved["series"] == override and saved["profileSettings"] == custom
    owner.request(webtoon_url, 204, method="PUT", token=owner.csrf(), body={"settings": None})
    saved = json.loads(peer.request(preferences_url, 200, method="PUT", token=peer.csrf(), body={"settings": None}))
    assert saved["series"] is None and saved["profileSettings"] == preset
    defaults_url = "/api/reader/preferences"
    owner.request(defaults_url, 400, method="PUT", token=owner.csrf(), body={
        **defaults, "mode": "paged", "continuousReleases": True,
    })
    new_defaults = {**defaults, "mode": "horizontal", "direction": "ltr", "continuousReleases": True}
    owner.request(defaults_url, 204, method="PUT", token=owner.csrf(), body=new_defaults)
    assert json.loads(peer.request(book_url, 200))["preferences"]["profileSettings"] == preset
    owner.request(series_profile, 200, method="PUT", token=owner.csrf(), body={"profile": "western"})
    assert json.loads(peer.request(book_url, 200))["preferences"]["profileSettings"] == western
    owner.request(series_profile, 200, method="PUT", token=owner.csrf(), body={"profile": "manga"})
    assert json.loads(peer.request(book_url, 200))["preferences"]["profileSettings"] == new_defaults
    manga_url = profiles_url + "/manga"
    owner.request(manga_url, 204, method="PUT", token=owner.csrf(), body={"settings": custom})
    assert json.loads(peer.request(book_url, 200))["preferences"]["profileSettings"] == custom
    owner.request(manga_url, 204, method="PUT", token=owner.csrf(), body={"settings": None})
    assert json.loads(peer.request(book_url, 200))["preferences"]["profileSettings"] == new_defaults
    owner.request(defaults_url, 204, method="PUT", token=owner.csrf(), body=defaults)
    owner.request(series_profile, 200, method="PUT", token=owner.csrf(), body={"profile": "webtoon"})
    saved = json.loads(owner.request(series_profile, 200, method="PUT", token=owner.csrf(), body={"profile": "custom", "settings": override}))
    assert saved["series"] == override and saved["profile"] == "webtoon"
    owner.request(series_profile, 200, method="PUT", token=owner.csrf(), body={"profile": "default"})
    assert json.loads(peer.request(book_url, 200))["preferences"] == {
        "defaults": defaults, "series": None, "profile": "default", "profileOrigin": "manual",
    }


def verify_reader_detection(owner, root, path):
    samples = {
        "Scroll Evidence": ([520, 520], None, "webtoon"),
        "Mixed Evidence": ([520, 180], None, None),
        "Manga Evidence": ([180], "<Manga>YesAndRightToLeft</Manga>", "manga"),
        "Western Evidence": ([180], "<Format>Western Comic</Format>", "western"),
    }
    for index, (title, (heights, comic_info, _)) in enumerate(samples.items()):
        for chapter, height in enumerate(heights, 1):
            with ZipFile(path / f"{title} Ch.{chapter:02}.cbz", "w") as archive:
                for page in range(8):
                    archive.writestr(f"{page:03}.png", synthetic_png(170 + index, 80 + chapter, 40 + page,
                                     width=160, height=150 if page in (0, 7) else height))
                if comic_info:
                    archive.writestr("ComicInfo.xml", f"<ComicInfo>{comic_info}</ComicInfo>")
    owner.scan(root)

    for title, (heights, _, expected) in samples.items():
        query = "?" + urlencode({"search": title})
        (series,) = owner.series(root, query)["items"]
        url = f"{LIBRARY_ROOTS}/{root}/series/{series['key']}"
        files = owner.files(root, query)["items"]
        (first,) = [item for item in files if item["relativePath"].endswith("Ch.01.cbz")]
        reader = f"/api/reader/{first['contentId']}"
        owner.request(url + "/reader-profile", 404)
        assert not json.loads(owner.request(reader + "?preview=true", 200))["canSaveProfile"]
        if title == "Scroll Evidence":
            owner.request(reader + "/progress", 200, method="PUT", token=owner.csrf(),
                          body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 2})
        owner.request(url + "/metadata", 200, method="PUT", token=owner.csrf(), body={"title": title, "kind": "manga"})
        if expected:
            # Verify admission alone queues detection. No file has been opened from Library yet.
            deadline = time.monotonic() + 20
            while time.monotonic() < deadline:
                choice = json.loads(owner.request(url + "/reader-profile", 200))
                if choice["detectedProfile"] == expected:
                    break
                time.sleep(0.15)
            else:
                raise AssertionError((title, choice))
        book = json.loads(owner.request(reader, 200))
        assert book["canSaveProfile"] and book["preferences"].get("profile") == expected
        assert book["preferences"].get("profileOrigin") == ("detected" if expected else None)
        if title == "Scroll Evidence":
            assert book["progress"]["pageIndex"] == 2
            owner.request(url + "/reader-profile", 200, method="PUT", token=owner.csrf(), body={"profile": "default"})
            for item in files:
                preferences = json.loads(owner.request(f"/api/reader/{item['contentId']}", 200))["preferences"]
                assert preferences["profile"] == "default" and preferences["profileOrigin"] == "manual"
            saved = json.loads(owner.request(url + "/reader-profile", 200, method="PUT", token=owner.csrf(), body={"profile": "automatic"}))
            assert saved["profile"] == "webtoon" and saved["profileOrigin"] == "detected"


def verify_reader_continuation(owner, root_id, path):
    samples = {
        "Reading Sequence": ["Ch.01", "Ch.02", "Ch.03", "Ch.04", "Vol.01 Ch.1-3", "Vol.02 Ch.4-6"],
        "Reading Switch": ["Vol.01 Ch.1-3", "Ch.04", "Vol.02 Ch.5-7", "Ch.08"],
        "Reading Overlap": ["Ch.02", "Vol.01 Ch.2-4", "Ch.05"],
        "Reading Volumes": ["Vol.01", "Vol.02", "Vol.04"],
        "Reading Gap": ["Ch.01", "Ch.03"],
        "Reading Decimal Gap": ["Ch.06", "Ch.07"],
        "Reading Decimal Tail": ["Ch.06", "Ch.06.5", "Ch.07"],
        "Reading Marks": [f"Ch.{number:02}" for number in range(1, 8)],
    }
    for index, (title, entries) in enumerate(samples.items()):
        for number, entry in enumerate(entries):
            with ZipFile(path / f"{title} {entry}.cbz", "w") as archive:
                archive.writestr("01.png", synthetic_png(214, 70 + index, 100 + number))
                archive.writestr("02.png", synthetic_png(215, 70 + index, 100 + number))
    owner.scan(root_id)

    def next_release(title, source, target=None, *, preview=False, volume=None, chapter=None):
        current = files[title][source]
        url = f"/api/reader/{current['contentId']}/next?" + urlencode({"file": current["id"], "preview": str(preview).lower()})
        if target is None:
            owner.request(url, 204)
            return
        result = json.loads(owner.request(url, 200))
        entry = files[title][target]
        assert result == {"contentId": entry["contentId"], "fileId": entry["id"], "seriesKey": entry["seriesKey"],
                          "rootId": root_id, "volume": volume, "chapter": chapter, "volumeArchive": chapter is None}

    files, endpoints = {}, {}
    for title in samples:
        query = "?" + urlencode({"search": title})
        matches = owner.files(root_id, query)["items"]
        files[title] = {file["relativePath"][len(title) + 1 : -4]: file for file in matches}
        (series,) = owner.series(root_id, query)["items"]
        endpoints[title] = f"{LIBRARY_ROOTS}/{root_id}/series/{series['key']}"

    unconfirmed = files["Reading Sequence"]["Ch.03"]
    Browser(owner.url).request(f"/api/reader/{unconfirmed['contentId']}/next", 401)
    next_release("Reading Sequence", "Ch.03")
    next_release("Reading Sequence", "Ch.03", "Ch.04", preview=True, chapter="4")
    # Old clients could save progress before a file was admitted to the Library.
    owner.request(f"/api/reader/{unconfirmed['contentId']}/progress", 200, method="PUT", token=owner.csrf(),
                  body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1})
    assert unconfirmed["contentId"] not in {item["contentId"] for item in json.loads(owner.request("/api/reader/recent", 200))}
    for title, endpoint in endpoints.items():
        owner.request(endpoint + "/metadata", 200, method="PUT", token=owner.csrf(), body={"title": title, "kind": "manga"})
    assert unconfirmed["contentId"] in {item["contentId"] for item in json.loads(owner.request("/api/reader/recent", 200))}

    next_release("Reading Sequence", "Ch.03", "Ch.04", chapter="4")
    next_release("Reading Sequence", "Vol.01 Ch.1-3", "Vol.02 Ch.4-6", volume="2")
    next_release("Reading Switch", "Vol.01 Ch.1-3", "Ch.04", chapter="4")
    next_release("Reading Switch", "Ch.04", "Vol.02 Ch.5-7", volume="2")
    next_release("Reading Switch", "Vol.02 Ch.5-7", "Ch.08", chapter="8")
    next_release("Reading Overlap", "Ch.02")
    next_release("Reading Volumes", "Vol.01", "Vol.02", volume="2")
    next_release("Reading Volumes", "Vol.02")

    details = endpoints["Reading Marks"] + "/details?published=true"
    chapter_one = files["Reading Marks"]["Ch.01"]["contentId"]
    assert json.loads(owner.request(details, 200))["reading"]["contentId"] == chapter_one
    owner.request(f"/api/reader/{chapter_one}/progress", 200, method="PUT", token=owner.csrf(),
                  body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1})
    assert json.loads(owner.request(details, 200))["reading"]["pageIndex"] == 1
    for number in range(1, 7):
        owner.request(endpoints["Reading Marks"] + "/chapter-progress?published=true", 204, method="PUT", token=owner.csrf(),
                      body={"chapter": str(number), "completed": True})
    reading = json.loads(owner.request(details, 200))["reading"]
    assert reading["hasFinishedFile"] and reading["pageIndex"] is None
    assert reading["contentId"] == files["Reading Marks"]["Ch.07"]["contentId"]

    owner.request(endpoints["Reading Volumes"] + "/volume-progress?published=true", 204, method="PUT", token=owner.csrf(),
                  body={"volume": "1", "completed": True})
    reading = json.loads(owner.request(endpoints["Reading Volumes"] + "/details?published=true", 200))["reading"]
    assert reading["hasFinishedFile"] and reading["contentId"] == files["Reading Volumes"]["Vol.02"]["contentId"]

    owner.request(endpoints["Reading Switch"] + "/volume-progress?published=true", 204, method="PUT", token=owner.csrf(),
                  body={"volume": "1", "completed": True})
    reading = json.loads(owner.request(endpoints["Reading Switch"] + "/details?published=true", 200))["reading"]
    assert reading["hasFinishedFile"] and reading["contentId"] == files["Reading Switch"]["Ch.04"]["contentId"]

    def ending(title, label):
        file = files[title][label]
        return json.loads(owner.request(f"/api/reader/{file['contentId']}/ending?file={file['id']}", 200))

    def finish(title, label, *, expected_revision=0):
        file = files[title][label]
        url = f"/api/reader/{file['contentId']}/progress"
        return json.loads(owner.request(url, 200, method="PUT", token=owner.csrf(), body={
            "updateId": str(uuid4()), "baseRevision": expected_revision, "pageIndex": 1, "completed": True, "finishBoundary": True,
        }))

    owner.request(endpoints["Reading Gap"] + "/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": "Reading Gap", "kind": "manga", "totalChapters": 5})
    owner.request(endpoints["Reading Volumes"] + "/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": "Reading Volumes", "kind": "manga", "totalVolumes": 6})
    contiguous = ending("Reading Sequence", "Ch.01")
    assert not contiguous["gap"] and contiguous["next"]["chapter"] == "2"
    gap = ending("Reading Gap", "Ch.01")
    assert gap["gap"] and gap["next"]["chapter"] == "3" and gap["missingChapters"] == []
    assert gap["possibleChapterGaps"] == [{"first": 2, "last": 2}] and gap["missingChapterLabels"] == []
    volume_gap = ending("Reading Volumes", "Vol.02")
    assert volume_gap["gap"] and volume_gap["next"]["volume"] == "4" and volume_gap["missingVolumes"] == [{"first": 3, "last": 3}]
    terminal = ending("Reading Gap", "Ch.03")
    assert terminal["next"] is None and not terminal["gap"] and terminal["missingChapters"] == []
    assert terminal["coverageUnknown"] and terminal["possibleChapterGaps"] == []
    # The old count-only fixture is now explicitly qualified using a reviewed manifest.
    owner.request(endpoints["Reading Gap"] + "/edition-volumes?published=true", 204, method="PUT", token=owner.csrf(),
                  body={"edition": "Reviewed sequence", "volume": "1", "chapters": ["1-5"],
                        "contentIds": [], "absoluteNumbering": True})
    gap = ending("Reading Gap", "Ch.01")
    assert gap["gap"] and gap["next"]["chapter"] == "3"
    assert gap["missingChapters"] == [{"first": 2, "last": 2}] and gap["possibleChapterGaps"] == []
    assert [item["chapter"] for item in gap["missingChapterLabels"]] == ["2"]
    terminal = ending("Reading Gap", "Ch.03")
    assert terminal["missingChapters"] == [{"first": 4, "last": 5}]
    assert [item["chapter"] for item in terminal["missingChapterLabels"]] == ["4", "5"]

    # E03/E11: a known fractional label between consecutive integer releases
    # is not an integer range. Named labels without an established position stay unplaced.
    owner.request(endpoints["Reading Decimal Gap"] + "/edition-volumes?published=true", 204, method="PUT", token=owner.csrf(),
                  body={"edition": "Reviewed sequence", "volume": "1", "chapters": ["6", "6.5", "7", "Extra: Afterword"],
                        "contentIds": [], "absoluteNumbering": True})
    fractional_gap = ending("Reading Decimal Gap", "Ch.06")
    assert fractional_gap["gap"] and fractional_gap["next"]["chapter"] == "7"
    assert fractional_gap["missingChapters"] == [] and fractional_gap["possibleChapterGaps"] == []
    assert [item["chapter"] for item in fractional_gap["missingChapterLabels"]] == ["6.5"]
    next_release("Reading Decimal Gap", "Ch.06")
    named_tail = ending("Reading Decimal Gap", "Ch.07")
    assert [item["chapter"] for item in named_tail["missingChapterLabels"]] == ["Extra: Afterword"], named_tail
    assert named_tail["missingChapters"] == []
    assert named_tail["unplacedMissingChapterLabels"] == []
    # E10: highest known label 7, reported count 8. No fabricated terminal chapter.
    owner.request(endpoints["Reading Decimal Tail"] + "/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": "Reading Decimal Tail", "kind": "manga", "totalChapters": 8})
    decimal_url = endpoints["Reading Decimal Tail"]
    fractional_content = files["Reading Decimal Tail"]["Ch.06.5"]["contentId"]
    owner.request(f"/api/reader/{fractional_content}/progress", 200, method="PUT", token=owner.csrf(),
                  body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1, "completed": True})
    (fractional,) = json.loads(owner.request(decimal_url + "/chapters?published=true&search=6.5", 200))["items"]
    assert fractional["chapter"] == "6.5" and fractional["completed"]
    assert json.loads(owner.request(decimal_url + "/details?published=true", 200))["chapterSummary"]["readChapterCount"] == 1
    next_release("Reading Decimal Tail", "Ch.06.5", "Ch.07", chapter="7")
    tail = ending("Reading Decimal Tail", "Ch.07")
    assert tail["next"] is None and tail["coverageUnknown"] and tail["missingChapters"] == []
    assert tail["missingChapterLabels"] == [] and tail["possibleChapterGaps"] == []
    next_release("Reading Decimal Tail", "Ch.07")
    print("E10: previously read decimal chapter, next-file and unknown terminal assertions passed", flush=True)
    terminal_volume = ending("Reading Volumes", "Vol.04")
    assert terminal_volume["next"] is None and terminal_volume["missingVolumes"] == [{"first": 5, "last": 6}]
    assert ending("Reading Switch", "Ch.08")["coverageUnknown"]

    assert finish("Reading Sequence", "Ch.01")["completed"]
    resume = json.loads(owner.request("/api/reader/resume", 200))
    second = files["Reading Sequence"]["Ch.02"]["contentId"]
    assert resume["contentId"] == second and resume["pageIndex"] == 0
    assert json.loads(owner.request(f"/api/reader/{second}", 200))["progress"]["revision"] == 0
    sequence_reading = json.loads(owner.request(endpoints["Reading Sequence"] + "/details?published=true", 200))["reading"]
    assert sequence_reading["contentId"] == second and sequence_reading["pageIndex"] == 0
    owner.request(endpoints["Reading Sequence"] + "/chapter-progress?published=true", 204, method="PUT", token=owner.csrf(),
                  body={"chapter": "2", "completed": True})
    resume = json.loads(owner.request("/api/reader/resume", 200))
    assert resume["contentId"] == unconfirmed["contentId"] and resume["pageIndex"] == 1
    assert finish("Reading Gap", "Ch.01")["completed"]
    resume = json.loads(owner.request("/api/reader/resume", 200))
    assert resume["contentId"] == files["Reading Gap"]["Ch.01"]["contentId"] and resume["atEnding"]
    gap_reading = json.loads(owner.request(endpoints["Reading Gap"] + "/details?published=true", 200))["reading"]
    assert gap_reading["contentId"] == resume["contentId"] and gap_reading["atEnding"]

def supports_quick_scan(path):
    if os.name == "nt":
        import ctypes

        kernel = ctypes.windll.kernel32
        volume = ctypes.create_unicode_buffer(512)
        filesystem = ctypes.create_unicode_buffer(16)
        return bool(kernel.GetVolumePathNameW(str(path), volume, len(volume))
                    and kernel.GetDriveTypeW(volume) == 3
                    and kernel.GetVolumeInformationW(volume, None, 0, None, None, None, filesystem, len(filesystem))
                    and filesystem.value == "NTFS")

    types = {"ef53", "58465342", "9123683e", "1021994"}
    result = subprocess.run(["stat", "-f", "-c", "%t", path], check=True, text=True, capture_output=True)
    return Path("/proc/sys/kernel/random/boot_id").is_file() and result.stdout.strip() in types


def scan_library(owner, media):
    primary, archive = owner.roots()
    assert primary["state"] == archive["state"] == "idle"
    root_id, archive_id = primary["id"], archive["id"]
    assert owner.files(root_id) == {"total": 0, "items": []}
    owner.request(f"{LIBRARY_ROOTS}/{root_id}/scan", 400, method="POST")
    owner.request(f"{LIBRARY_ROOTS}/{uuid4()}/scan", 404, method="POST", token=owner.csrf())
    owner.request(f"{LIBRARY_ROOTS}/{root_id}/files?limit=501", 400)
    assert owner.files(root_id, "?limit=500") == {"total": 0, "items": []}

    preferences = "/api/library/preferences"
    assert json.loads(owner.request(preferences, 200)) == {"coverColumns": 10, "pageSize": 50}
    owner.request(preferences, 400, method="PUT", body={"pageSize": 500})
    owner.request(preferences, 400, method="PUT", token=owner.csrf(), body={"pageSize": 150})
    for page_size in (100, 200, 500, 50):
        owner.request(preferences, 204, method="PUT", token=owner.csrf(), body={"pageSize": page_size})
        assert json.loads(owner.request(preferences, 200)) == {"coverColumns": 10, "pageSize": page_size}
    owner.request(preferences, 204, method="PUT", token=owner.csrf(), body={"pageSize": 200})
    owner.request(preferences, 204, method="PUT", token=owner.csrf(), body={"coverColumns": 8})
    assert json.loads(owner.request(preferences, 200)) == {"coverColumns": 8, "pageSize": 200}
    owner.request(preferences, 204, method="PUT", token=owner.csrf(), body={"pageSize": 50, "coverColumns": 10})

    primary_path = media / "primary"
    chapter = primary_path / "nested" / "Chapter 12.5.CBZ"
    before = (chapter.read_bytes(), chapter.stat().st_mtime_ns)
    first_scan = owner.scan(root_id)
    assert first_scan["fileCount"] == 53 and first_scan["lastScannedAt"]
    assert first_scan["skippedLinks"] == (1 if os.name == "nt" else 2)
    cold = first_scan["lastScan"]
    assert not cold["full"] and cold["hashedFiles"] == 53 and cold["reusedFiles"] == 0 and cold["bytesRead"] > 0
    warm = owner.scan(root_id)["lastScan"]
    reuse = supports_quick_scan(primary_path)
    assert not warm["full"] and warm["reusedFiles"] == (53 if reuse else 0), warm
    assert warm["hashedFiles"] == (0 if reuse else 53), warm
    assert warm["bytesRead"] == (0 if reuse else cold["bytesRead"]), warm
    first_scan = owner.scan(root_id, full=True)
    full = first_scan["lastScan"]
    assert full["full"] and full["hashedFiles"] == 53 and full["reusedFiles"] == 0
    assert full["bytesRead"] == cold["bytesRead"] and full["elapsedMilliseconds"] >= 0
    first_page = owner.files(root_id)
    final_page = owner.files(root_id, "?offset=50")
    assert first_page["total"] == final_page["total"] == 53
    assert len(first_page["items"]) == 50 and len(final_page["items"]) == 3
    (chapter_row,) = (row for row in final_page["items"] if row["relativePath"] == "nested/Chapter 12.5.CBZ")
    assert chapter_row["extension"] == "cbz" and chapter_row["size"] == len(before[0]) and chapter_row["modifiedAt"]

    assert owner.scan(archive_id)["fileCount"] == 1
    assert owner.files(archive_id)["items"][0]["relativePath"] == "Volume.epub"
    assert (chapter.read_bytes(), chapter.stat().st_mtime_ns) == before

    offline_path = media / "offline"
    primary_path.rename(offline_path)
    assert owner.scan(root_id, "unavailable")["lastScannedAt"] == first_scan["lastScannedAt"]
    assert owner.files(root_id) == first_page
    primary_path.mkdir()
    assert owner.scan(root_id, "emptyReview")["fileCount"] == 53
    assert owner.files(root_id) == first_page
    primary_path.rmdir()
    offline_path.rename(primary_path)

    (primary_path / "Issue 00.pdf").unlink()
    assert owner.scan(root_id)["fileCount"] == 52
    assert owner.files(root_id, "?offset=50")["items"][-1]["id"] == chapter_row["id"]
    assert (chapter.read_bytes(), chapter.stat().st_mtime_ns) == before


def verify_file_identity(owner, media):
    primary, archive = owner.roots()
    source = media / "primary" / "nested" / "Chapter 12.5.CBZ"
    source_bytes = source.read_bytes()

    def entries(root):
        return {row["relativePath"]: row for row in owner.files(root["id"], "?limit=100")["items"]}

    chapter_path = "nested/Chapter 12.5.CBZ"
    original = entries(primary)[chapter_path]
    identity = original["contentId"]
    assert identity and original["sha256"] == sha256(source_bytes).hexdigest() and original["indexedLocations"] == 1

    copy = media / "archive" / "Copy.cbz"
    alias = media / "archive" / "Alias.cbz"
    copy.write_bytes(source_bytes)
    os.link(source, alias)
    owner.scan(archive["id"])
    locations = [entries(primary)[chapter_path], entries(archive)[copy.name], entries(archive)[alias.name]]
    assert len({row["id"] for row in locations}) == 3
    assert all(row["contentId"] == identity and row["indexedLocations"] == 3 for row in locations)
    copy.unlink()
    alias.unlink()
    owner.scan(archive["id"])

    renamed = source.with_name("Renamed.cbz")
    source.rename(renamed)
    owner.scan(primary["id"])
    after_rename = entries(primary)
    assert chapter_path not in after_rename
    assert after_rename["nested/Renamed.cbz"]["contentId"] == identity

    moved = media / "archive" / renamed.name
    renamed.rename(moved)
    owner.scan(primary["id"])
    assert "nested/Renamed.cbz" not in entries(primary)
    owner.scan(archive["id"])
    after_move = entries(archive)[moved.name]
    assert after_move["contentId"] == identity and after_move["indexedLocations"] == 1

    previous = moved.stat()
    replacement = b"!" + source_bytes[1:]
    moved.write_bytes(replacement)
    os.utime(moved, ns=(previous.st_atime_ns, previous.st_mtime_ns))
    changed_scan = owner.scan(archive["id"])["lastScan"]
    assert changed_scan["hashedFiles"] >= 1
    if supports_quick_scan(moved.parent):
        assert changed_scan["hashedFiles"] == 1 and changed_scan["reusedFiles"] == 1
        assert changed_scan["bytesRead"] == len(replacement)
    replaced = entries(archive)[moved.name]
    assert replaced["id"] == after_move["id"] and replaced["contentId"] != identity
    assert replaced["sha256"] == sha256(replacement).hexdigest()

    source.write_bytes(source_bytes)
    moved.unlink()
    owner.scan(archive["id"])
    if hasattr(os, "mkfifo"):
        special = source.with_name("Pipe.cbz")
        os.mkfifo(special)
        owner.scan(primary["id"])
        unreadable = entries(primary)["nested/Pipe.cbz"]
        assert unreadable["contentId"] is None and unreadable["sha256"] is None and unreadable["indexedLocations"] is None
        special.unlink()

    owner.scan(primary["id"])
    assert entries(primary)[chapter_path]["contentId"] == identity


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


def verify_volume_chapters(owner, root_id, path):
    editions = path / "Collected editions"
    editions.mkdir()
    range_file = editions / "Collected editions Vol.02 Ch.3–5.cbz"
    archive_file = editions / "Collected editions Vol.03.cbz"
    ambiguous_file = editions / "Collected editions Vol.04 Ch.13-17.cbz"
    unnamed_file = editions / "Collected editions Vol.05.cbz"
    standalone = editions / "Collected editions Vol.02 Ch.3.cbz"
    examples = [(range_file, ["1.png", "2.png"]),
                (archive_file, ["cover.png", "Chapter 6 - Beginnings/1.png", "Chapter 7.5/1.png"]),
                (ambiguous_file, ["Chapter 13/1.png", "Chapter 17/1.png"]),
                (unnamed_file, ["001.png", "002.png"]), (standalone, ["1.png"])]
    for index, (archive_file_path, pages) in enumerate(examples):
        with ZipFile(archive_file_path, "w") as archive:
            for page in pages:
                archive.writestr(page, synthetic_png(1, 2, index + 3))
    owner.scan(root_id)
    (group,) = owner.series(root_id, "?search=Collected+editions")["items"]
    group_url = f"{LIBRARY_ROOTS}/{root_id}/series/{group['key']}"
    files = {Path(item["relativePath"]).name: item for item in owner.files(root_id, "?seriesKey=" + group["key"])["items"]}

    def coverage(file, url=group_url):
        content_id = files[file.name]["contentId"]
        return json.loads(owner.request(f"{url}/coverage?contentId={content_id}", 200))

    assert [(item["volume"], item["chapter"], item["source"]) for item in coverage(range_file)] == [
        ("2", "3", "filename"), ("2", "4", "filename"), ("2", "5", "filename"),
    ]
    assert [(item["chapter"], item["source"]) for item in coverage(archive_file)] == [("6", "archive"), ("7.5", "archive")]
    assert coverage(ambiguous_file) == coverage(unnamed_file) == []
    details = json.loads(owner.request(f"{group_url}/details", 200))
    assert details["availableChapters"] == 5
    assert details["indexedVolumes"] == len(details["volumes"])
    assert "2" in details["readableVolumes"] and "5" in details["readableVolumes"]
    volume_progress = next(item for item in details["volumeReading"] if item["volume"] == "5")
    assert (volume_progress["pagesRead"], volume_progress["pageCount"]) == (0, 2)
    volume_query = "?seriesKey=" + group["key"] + "&volume=02&limit=1"
    first_volume_page = owner.files(root_id, volume_query)
    second_volume_page = owner.files(root_id, volume_query + "&offset=1")
    assert first_volume_page["total"] == second_volume_page["total"] == 2
    assert {Path(page["items"][0]["relativePath"]).name for page in (first_volume_page, second_volume_page)} == {range_file.name, standalone.name}
    assert owner.files(root_id, "?seriesKey=" + group["key"] + "&volume=9") == {"total": 0, "items": []}
    owner.request(f"{LIBRARY_ROOTS}/{root_id}/files?volume=2", 400)
    owner.request(f"{LIBRARY_ROOTS}/{root_id}/files?seriesKey={group['key']}&volume=unknown", 400)
    volume_two = json.loads(owner.request(f"{group_url}/volume-releases?volume=02", 200))
    assert {Path(file["relativePath"]).name for file in volume_two} == {range_file.name}
    assert json.loads(owner.request(f"{group_url}/volume-releases?volume=9", 200)) == []
    releases = json.loads(owner.request(f"{group_url}/chapter-releases?volume=2&chapter=3", 200))
    assert {item["contentId"] for item in releases} == {files[range_file.name]["contentId"], files[standalone.name]["contentId"]}
    preferred_id = files[standalone.name]["contentId"]
    preference = {"volume": "02", "chapter": "03", "contentId": preferred_id}
    owner.request(f"{group_url}/chapter-preference", 404, method="PUT", token=owner.csrf(), body=dict(preference, chapter="4"))
    owner.request(f"{group_url}/chapter-preference", 204, method="PUT", token=owner.csrf(), body=preference)
    preferred = json.loads(owner.request(f"{group_url}/chapter-releases?volume=2&chapter=3", 200))
    assert preferred[0]["contentId"] == preferred_id and preferred[0]["preferred"] and not preferred[1]["preferred"]
    assert json.loads(owner.request(f"{group_url}/details", 200))["chapters"][0]["preferredContentId"] == preferred_id
    owner.request(f"{group_url}/chapter-preference", 204, method="PUT", token=owner.csrf(), body=dict(preference, contentId=None))
    mark = {"volume": "02", "chapter": "03", "completed": True}
    owner.request(f"{group_url}/chapter-progress", 400, method="PUT", body=mark)
    owner.request(f"{group_url}/chapter-progress", 204, method="PUT", token=owner.csrf(), body=mark)
    marked = json.loads(owner.request(f"{group_url}/details", 200))
    assert marked["readChapters"] == 1 and marked["chapters"][0]["completed"]
    assert all(item["pageIndex"] is None for item in json.loads(owner.request(f"{group_url}/chapter-releases?volume=2&chapter=3", 200)))
    owner.request(f"{group_url}/chapter-progress", 204, method="PUT", token=owner.csrf(), body=dict(mark, completed=False))
    assert json.loads(owner.request(f"{group_url}/details", 200))["readChapters"] == 0

    candidates = json.loads(owner.request(f"{group_url}/volume-releases?volume=5", 200))
    assert len(candidates) == 1 and candidates[0]["unresolvedVolume"]
    volume_five = owner.files(root_id, "?seriesKey=" + group["key"] + "&volume=5")
    assert volume_five["total"] == 1 and volume_five["items"][0]["contentId"] == candidates[0]["contentId"]
    reader_url = f"/api/reader/{candidates[0]['contentId']}"
    assert json.loads(owner.request(reader_url, 200))["pageCount"] == 2
    owner.request(reader_url + "/progress", 200, method="PUT", token=owner.csrf(),
                  body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 0})
    volume_progress = next(item for item in json.loads(owner.request(f"{group_url}/details", 200))["volumeReading"] if item["volume"] == "5")
    assert (volume_progress["pagesRead"], volume_progress["pageCount"]) == (0, 2)
    owner.request(reader_url + "/progress", 200, method="PUT", token=owner.csrf(),
                  body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1})
    volume_progress = next(item for item in json.loads(owner.request(f"{group_url}/details", 200))["volumeReading"] if item["volume"] == "5")
    assert (volume_progress["pagesRead"], volume_progress["pageCount"]) == (2, 2)
    manifest = {"edition": "Fixture digital edition", "volume": "5", "chapters": ["21-22"],
                "contentIds": [files[unnamed_file.name]["contentId"]]}
    for invalid in (["21.5-22"], ["22-21"], ["1-501"]):
        owner.request(f"{group_url}/edition-volumes", 400, method="PUT", token=owner.csrf(), body={**manifest, "chapters": invalid})
    owner.request(f"{group_url}/edition-volumes", 204, method="PUT", token=owner.csrf(), body=manifest)
    (unknown,) = json.loads(owner.request(f"{group_url}/edition-volumes", 200))
    assert unknown["state"] == "unknown" and unknown["chapters"] == ["21", "22"]
    verified = dict(manifest, fullVolumeContentId=files[unnamed_file.name]["contentId"])
    owner.request(f"{group_url}/edition-volumes", 204, method="PUT", token=owner.csrf(), body=verified)
    (complete,) = json.loads(owner.request(f"{group_url}/edition-volumes", 200))
    assert complete["id"] == unknown["id"] and complete["state"] == "complete" and complete["available"] == ["21", "22"]
    owner.request(f"{group_url}/edition-volumes", 409, method="PUT", token=owner.csrf(), body=verified)
    editions_url = f"{group_url}/edition-volumes"
    owner.request(editions_url, 204, method="PUT", token=owner.csrf(),
                  body={**manifest, "edition": "Second fixture edition"})
    owner.request(editions_url, 204, method="PUT", token=owner.csrf(), body={**manifest, "chapters": ["21-23"]})
    updated = next(item for item in json.loads(owner.request(editions_url, 200)) if item["id"] == complete["id"])
    assert updated["revision"] != complete["revision"]
    remove_url = f"{editions_url}/{updated['id']}?revision="
    owner.request(remove_url + complete["revision"], 409, method="DELETE", token=owner.csrf())
    owner.request(remove_url + updated["revision"], 400, method="DELETE")
    outside_series = f"{LIBRARY_ROOTS}/{root_id}/series/{'0' * 64}/edition-volumes/{updated['id']}?revision="
    owner.request(outside_series + updated["revision"], 409, method="DELETE", token=owner.csrf())
    before_removal = coverage(unnamed_file)
    reading_before_removal = json.loads(owner.request(f"{group_url}/details", 200))["volumeReading"]
    owner.request(remove_url + updated["revision"], 204, method="DELETE", token=owner.csrf())
    (remaining,) = json.loads(owner.request(editions_url, 200))
    assert remaining["edition"] == "Second fixture edition"
    assert coverage(unnamed_file) == before_removal and unnamed_file.is_file()
    assert json.loads(owner.request(f"{group_url}/details", 200))["volumeReading"] == reading_before_removal
    manual = {"contentId": files[range_file.name]["contentId"], "volume": "2", "chapters": ["9"]}
    owner.request(f"{group_url}/coverage", 204, method="PUT", token=owner.csrf(), body=manual)
    assert coverage(range_file) == [{"volume": "2", "chapter": "9"}]
    owner.request(f"{group_url}/coverage", 204, method="PUT", token=owner.csrf(), body=dict(manual, chapters=["1-12"]))
    assert coverage(range_file) == [{"volume": "2", "chapter": str(chapter)} for chapter in range(1, 13)]
    owner.request(f"{group_url}/coverage", 204, method="PUT", token=owner.csrf(), body=dict(manual, chapters=[]))
    assert len(coverage(range_file)) == 3

    moved = editions / "Collection renamed without chapter labels.cbz"
    range_file.rename(moved)
    owner.scan(root_id)
    (renamed,) = owner.series(root_id, "?search=Collection+renamed")["items"]
    files[moved.name] = files[range_file.name]
    new_url = f"{LIBRARY_ROOTS}/{root_id}/series/{renamed['key']}"
    assert len(coverage(moved, new_url)) == 3


def verify_numeric_chapter_subtitles(owner, root_id, path):
    # E19–E23: synthetic images only; preserve the original filename rather than
    # introducing a persisted chapter-title field or rewriting a reviewed claim.
    samples = {
        "OshiNoKo": [
            ("Volume 16/Chapter 154 - 15-Year Lie.cbz", "16", "154", ["154"]),
            ("Volume 16/Chapter 155.cbz", "16", "155", ["155"]),
        ],
        "T02A Numeric titles": [
            ("Volume 2/Ch.5 - 10 Years Later.cbz", "2", "5", ["5"]),
            ("Volume 2/Ch.6.5 - 2 Years Later.cbz", "2", "6.5", ["6.5"]),
            ("Volume 2/Ch.12 - 2020 Vision.cbz", "2", "12", ["12"]),
            ("Volume 2/Ch.7 — 3 Étoiles.cbz", "2", "7", ["7"]),
        ],
        "T02A Compact range": [("Volume 2/Ch.5-10.cbz", "2", None, list(map(str, range(5, 11))))],
        "T02A Spaced range": [("Volume 2/Ch.5 - 10.cbz", "2", None, list(map(str, range(5, 11))))],
        "T02A En dash range": [("Volume 2/Ch.5–10.cbz", "2", None, list(map(str, range(5, 11))))],
        "T02A Em dash range": [("Volume 2/Ch.5—10.cbz", "2", None, list(map(str, range(5, 11))))],
        "T02A Explicit volume range": [("Vol.2 Ch.5-10.cbz", "2", None, list(map(str, range(5, 11))))],
        "T02A Bundle title": [("Volume 2/Ch.5-10 - Reunion.cbz", "2", None, list(map(str, range(5, 11))))],
        # Unscoped bundle evidence is not published as volume coverage yet.
        # Its valid range start must nevertheless beat a later chapter for cover.
        "T02A Unscoped range cover": [
            ("Ch.5-10.cbz", None, None, []),
            ("Ch.11.cbz", None, "11", ["11"]),
        ],
        "T02A Series 2": [
            ("T02A Series 2 Ch.006.50 (2021) [group].cbz", None, "6.5", ["6.5"]),
            ("T02A Series 2 Ch.7 (v2).cbz", None, "7", ["7"]),
        ],
        "T02A Bare suffix": [
            ("T02A Bare suffix.cbz", None, None, []),
            ("T02A Bare suffix 3.cbz", None, "3", ["3"]),
        ],
        # T02 first typed-parser slice: verify the actual scan/coverage/catalog
        # projections as well as the pure parser's richer in-memory result.
        "T02B Exact labels": [
            ("Ch.6.05.cbz", None, "6.05", ["6.05"]),
            ("Ch.6.1.cbz", None, "6.1", ["6.1"]),
            ("Ch.006.50.cbz", None, "6.5", ["6.5"]),
            ("Ch.7.cbz", None, "7", ["7"]),
        ],
        "T02B Fractional interval": [
            ("Volume 2/Ch.5.5-10.cbz", "2", None, []),
        ],
        "T02B Collection context": [
            ("Vol.1-3/Ch.4.cbz", None, "4", ["4"]),
        ],
        "T02B Aggregate volume": [
            ("Vol.1-3 Ch.1-30.cbz", None, None, []),
        ],
        "T02C Parenthetical scope": [
            ("c001-003 (v01).cbz", "1", None, ["1", "2", "3"]),
            ("c007 (v02).cbz", "2", "7", ["7"]),
        ],
        "T02C Compound list": [
            ("Ch.1-3, 5.cbz", None, None, []),
        ],
        "T02C Qualified scopes": [
            ("Vol.1 Ch.1-3 + Vol.2 Ch.4-6.cbz", None, None, []),
        ],
        "T02C Localized collection": [
            ("T01 à T03/Ch.5.cbz", None, "5", ["5"]),
        ],
        "T02D Chapter parts": [
            ("Ch.7a.cbz", None, "7a", ["7a"]),
            ("Ch.7b.cbz", None, "7b", ["7b"]),
            ("Ch.7 Part 2.cbz", None, "7 Part 2", ["7 Part 2"]),
            ("Ch.7 Part 10.cbz", None, "7 Part 10", ["7 Part 10"]),
            ("Ch.7.1 Part 2.cbz", None, "7.1 Part 2", ["7.1 Part 2"]),
        ],
        "T02D Named extras": [
            ("Extra - Afterword.cbz", None, "Extra: Afterword", ["Extra: Afterword"]),
            ("Prologue.cbz", None, "Prologue", ["Prologue"]),
        ],
        "T02D Range with named extra": [
            ("v01 c01-08 + Special.cbz", "1", None, list(map(str, range(1, 9)))),
        ],
        "T02D Part cover order": [
            ("Ch.7 Part 10.cbz", None, "7 Part 10", ["7 Part 10"]),
            ("Ch.7b.cbz", None, "7b", ["7b"]),
            ("Ch.7 Part 2.cbz", None, "7 Part 2", ["7 Part 2"]),
            ("Ch.7a.cbz", None, "7a", ["7a"]),
        ],
        "T02E Season aliases": [
            ("Ch. 001 - [Season 1] Ep. 0.cbz", None, "1", ["1"]),
            ("Ch. 002 - [Season 1] Ep. 1 - 1F.Headon's Floor.cbz", None, "2", ["2"]),
            ("[Season 2] Ep.0.cbz", None, None, []),
        ],
        "T02E Edition units": [
            ("v01 (2019) (Omnibus Edition) (Digital).cbz", None, None, []),
            ("Omnibus 02.cbz", None, None, []),
            ("Vol.9/Omnibus 03/Ch.3.cbz", None, "3", ["3"]),
        ],
        "T02E Edition cover order": [
            ("v02 (Omnibus Edition).cbz", None, None, []),
            ("v01 (Omnibus Edition).cbz", None, None, []),
        ],
        "T02E Revision and titles": [
            ("C37v2.cbz", None, "37", ["37"]),
            ("Ch.6.5 - After the Battle [Fixed] (2024) [Group].cbz", None, "6.5", ["6.5"]),
            ("Vol.2 - The Dragon King's Daughter (Digital).cbz", "2", None, []),
        ],
        # P14-P16 / EA01/EA05/EA08/EA09: sanitized audit-shaped names,
        # real generated pages, independently corroborated series context.
        "T02F Bare zero": [
            ("T02F Bare zero - 000 - Prologue (Digital) (Fixture).cbz", None, "0", ["0"]),
            ("T02F Bare zero 001 (Digital).cbz", None, "1", ["1"]),
        ],
        "T02F Bare decimal and range": [
            ("T02F Bare decimal and range 01-04 [Fixture].cbz", None, None, []),
            ("T02F Bare decimal and range 5.5 [Fixture].cbz", None, "5.5", ["5.5"]),
        ],
        "T02F Scoped bare range": [
            ("Volume 2/T02F Scoped bare range 01-04.cbz", "2", None, ["1", "2", "3", "4"]),
            ("Volume 2/T02F Scoped bare range 5.5.cbz", "2", "5.5", ["5.5"]),
        ],
        "T02F Bare part": [
            ("T02F Bare part 020#1 (2021) (Digital) (Fixture).cbz", None, "20#1", ["20#1"]),
            ("T02F Bare part 021 (2021) (Digital) (Fixture).cbz", None, "21", ["21"]),
        ],
        "T02F Lexical title": [
            ("Chapter 001 Step 1 Komura-San.cbz", None, "1", ["1"]),
            ("C07.5a Shopping Special.cbz", None, "7.5a", ["7.5a"]),
            ("Volume 2/11 - Vol. 2 Ch. 10 - Title.cbz", "2", "10", ["10"]),
        ],
        "T02F Title 8": [
            ("T02F Title 8 (2024) (Digital).cbz", None, None, []),
            ("T02F Title 8 001 (2024) (Digital).cbz", None, "1", ["1"]),
        ],
        "T02F Collection context": [
            ("Vol.01-18/Ch.0.cbz", None, "0", ["0"]),
            ("Vol.01-18/Ch.2.cbz", None, "2", ["2"]),
        ],
        "T02F Unnumbered collection": [
            ("T02F Unnumbered collection.cbz", None, None, []),
            ("Ch.2.cbz", None, "2", ["2"]),
        ],
    }
    ordinal = 0
    first_cover_dimensions = {}
    for title, files in samples.items():
        first_cover_dimensions[title] = (19 + ordinal, 33 + ordinal)
        first_ordinal = ordinal
        for relative, _, _, _ in files:
            target = path / title / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            with ZipFile(target, "w") as archive:
                # Different dimensions let us identify the automatic cover, and
                # different image bytes prevent accidental deduplication.
                archive.writestr("01.png", synthetic_png(31, 70, ordinal + 30, width=19 + ordinal, height=33 + ordinal))
            ordinal += 1
        if title == "T02D Part cover order":
            # The first filename is deliberately not the expected first cover.
            first_cover_dimensions[title] = (22 + first_ordinal, 36 + first_ordinal)
        if title == "T02E Edition cover order":
            first_cover_dimensions[title] = (20 + first_ordinal, 34 + first_ordinal)

    # Do not require the old grouping heuristic to merge malformed releases.
    # They must stay visible at their original paths with no invented chapter.
    malformed = path / "T02A Invalid ranges" / "Volume 3"
    malformed.mkdir(parents=True)
    invalid_names = ("Ch.10-5.cbz", "Ch.5-10-12.cbz", "Ch.5 - 10-12.cbz", "Ch.5-10 Years Later.cbz")
    for index, name in enumerate(invalid_names):
        with ZipFile(malformed / name, "w") as archive:
            archive.writestr("01.png", synthetic_png(31, 71, 80 + index))

    # Resolution tokens are not volume or chapter numbers.
    resolution = path / "T02A Resolution" / "T1.1920px.cbz"
    resolution.parent.mkdir()
    with ZipFile(resolution, "w") as archive:
        archive.writestr("01.png", synthetic_png(31, 70, 100))

    def check():
        identities = {}
        for title, expected in samples.items():
            query = "?" + urlencode({"search": title})
            (group,) = owner.series(root_id, query)["items"]
            assert group["title"] == title, group
            group_url = f"{LIBRARY_ROOTS}/{root_id}/series/{group['key']}"
            rows = owner.files(root_id, "?" + urlencode({"seriesKey": group["key"], "includeCoverage": "true"}))["items"]
            actual = {item["relativePath"]: item for item in rows}
            assert set(actual) == {title + "/" + relative for relative, *_ in expected}, actual
            for relative, volume, chapter, labels in expected:
                item = actual[title + "/" + relative]
                assert item["volume"] == volume and item["chapter"] == chapter, item
                assert item["coverage"]["volume"] == volume and item["coverage"]["chapters"] == labels, item
                if len(labels) > 1:
                    coverage = json.loads(owner.request(group_url + "/coverage?contentId=" + item["contentId"], 200))
                    assert [(row["volume"], row["chapter"], row["source"]) for row in coverage] == [
                        (volume, label, "filename") for label in labels
                    ], coverage
                identities[item["relativePath"]] = (item["id"], item["contentId"], item["seriesKey"])
            details = json.loads(owner.request(group_url + "/details", 200))
            assert details["availableChapters"] == len({(volume, label) for _, volume, _, labels in expected for label in labels}), details
            if title in ("OshiNoKo", "T02A Unscoped range cover", "T02D Part cover order", "T02E Edition cover order",
                          "T02F Bare zero", "T02F Bare decimal and range", "T02F Bare part"):
                assert webp_dimensions(owner.request(group_url + "/cover?localOnly=true", 200)) == first_cover_dimensions[title]
        invalid_rows = owner.files(root_id, "?search=T02A+Invalid+ranges&includeCoverage=true")["items"]
        assert {item["relativePath"] for item in invalid_rows} == {
            "T02A Invalid ranges/Volume 3/" + name for name in invalid_names
        }, invalid_rows
        for item in invalid_rows:
            assert item["volume"] == "3" and item["chapter"] is None and item["coverage"]["chapters"] == [], item
            identities[item["relativePath"]] = (item["id"], item["contentId"], item["seriesKey"])
        (file,) = owner.files(root_id, "?search=T1.1920px")["items"]
        assert file["volume"] is None and file["chapter"] is None, file
        return identities

    owner.scan(root_id)
    initial = check()
    owner.scan(root_id)
    assert check() == initial
    owner.scan(root_id, full=True)
    assert check() == initial

    # E23: exercise the real intake naming API, then scan a distinct synthetic
    # release at its generated destination name without moving original bytes.
    title = "T02A Numeric titles"
    original_path = title + "/Volume 2/Ch.6.5 - 2 Years Later.cbz"
    file_id, content_id, series_key = initial[original_path]
    group_url = f"{LIBRARY_ROOTS}/{root_id}/series/{series_key}"
    owner.request(group_url + "/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": title, "kind": "manga"})
    rows = owner.files(root_id, "?" + urlencode({"seriesKey": series_key, "view": "all"}))["items"]
    original = next(row for row in rows if row["id"] == file_id)
    generated = original["intakePath"]
    assert generated == title + "/" + title + " - Vol.2 Ch.6.5.cbz", original
    with ZipFile(path / generated, "w") as archive:
        archive.writestr("01.png", synthetic_png(31, 72, 100))
    owner.scan(root_id)
    rows = owner.files(root_id, "?" + urlencode({"seriesKey": series_key, "view": "all", "includeCoverage": "true"}))["items"]
    original = next(row for row in rows if row["relativePath"] == original_path)
    roundtrip = next(row for row in rows if row["relativePath"] == generated)
    assert original["id"] == file_id and original["contentId"] == content_id
    assert roundtrip["contentId"] != content_id and roundtrip["seriesKey"] == series_key
    assert roundtrip["volume"] == "2" and roundtrip["chapter"] == "6.5", roundtrip
    assert roundtrip["coverage"]["chapters"] == ["6.5"], roundtrip

    for title in (*samples, "T02A Invalid ranges", "T02A Resolution"):
        rmtree(path / title)
    owner.scan(root_id)



def verify_intake_coverage_roundtrip(owner, root, path):
    # P11/P26/P27: exercise the real edit, naming, association and scan APIs
    # using generated files only. No private archive or media bytes.
    cases = [
        ("T02G Same volume", "Vol.02", "2",
         ["1-3+5.5, 007 Part 2, Extra: Afterword"],
         "Vol.2 Ch.1-3+Ch.5.5+Ch.7 Part 2+Extra - Afterword",
         {("2", label) for label in ("1", "2", "3", "5.5", "7 Part 2", "Extra: Afterword")}),
        ("T02G Multiple scopes", "Vol.01", "",
         ["Vol.1 Ch.1-3 + Vol.2 Ch.4, 6.05 + Extra - Afterword"],
         "Vol.1 Ch.1-3 + Vol.2 Ch.4+Ch.6.05+Extra - Afterword",
         {("1", label) for label in ("1", "2", "3")} | {("2", label) for label in ("4", "6.05", "Extra: Afterword")}),
        ("T02G Named extra", "Ch.9", "", ["Extra: Afterword"],
         "Extra - Afterword", {("", "Extra: Afterword")}),
        ("T02G Part identity", "Ch.9", "", ["007.10 Part 10"],
         "Ch.7.1 Part 10", {("", "7.1 Part 10")}),
        ("T02G Legacy scopes", "Vol.01", "", ["2:7, 3:8, 3:Extra: Afterword"],
         "Vol.2 Ch.7 + Vol.3 Ch.8+Extra - Afterword", {("2", "7"), ("3", "8"), ("3", "Extra: Afterword")}),
    ]
    inferred_title = "T02G Inferred range"
    inferred_name = inferred_title + "/Vol.02 Ch.1-4.cbz"
    sources = {}
    for index, (title, stem, *_rest) in enumerate(cases):
        directory = path / title
        directory.mkdir()
        relative = title + "/" + stem + ".cbz"
        with ZipFile(path / relative, "w") as archive:
            for page in range(2):
                archive.writestr(f"{page:03}.png", synthetic_png(125 + index, 40 + page, 62))
        sources[title] = relative
    (path / inferred_title).mkdir()
    with ZipFile(path / inferred_name, "w") as archive:
        archive.writestr("01.png", synthetic_png(135, 41, 62))
    owner.scan(root)

    def file_for(title, *, coverage=True, suggest=False):
        query = urlencode({"search": title, "view": "all", "includeCoverage": str(coverage).lower(),
                           "suggestCoverage": str(suggest).lower()})
        (file,) = owner.files(root, "?" + query)["items"]
        return file

    def review_title(title):
        file = file_for(title)
        url = f"{LIBRARY_ROOTS}/{root}/series/{file['seriesKey']}"
        owner.request(url + "/metadata", 200, method="PUT", token=owner.csrf(),
                      body={"title": title, "kind": "manga"})
        return url

    def member_pairs(file):
        coverage = file["coverage"]
        result = set()
        for label in coverage["chapters"]:
            prefix, colon, rest = label.partition(":")
            if coverage["multipleVolumes"] and colon and prefix.replace(".", "", 1).isdigit():
                result.add((prefix, rest))
            else:
                result.add((coverage["volume"] or "", label))
        return result

    def edit(file, volume, chapters):
        return {"fileId": file["id"], "contentId": file["contentId"], "seriesKey": file["seriesKey"],
                "revision": file["coverage"]["revision"], "volume": volume, "chapters": chapters}

    endpoint = f"{LIBRARY_ROOTS}/{root}/file-coverage?published=true"
    naming = f"{LIBRARY_ROOTS}/{root}/intake-naming"
    settings = json.loads(owner.request(naming, 200))
    urls = {title: review_title(title) for title, *_rest in cases}
    review_title(inferred_title)
    inferred = file_for(inferred_title)
    assert inferred["coverage"]["chapters"] == ["1", "2", "3", "4"], inferred
    assert inferred["intakePath"] == inferred_title + "/" + inferred_title + " - Vol.2 Ch.1-4.cbz", inferred
    assert file_for(inferred_title, coverage=False)["intakePath"] == inferred["intakePath"]

    originals = {title: file_for(title) for title, *_rest in cases}
    changes = [edit(originals[title], volume, labels) for title, _, volume, labels, _, _ in cases]
    for bad in ("Vol.1-3 Ch.1-30", "1-3-5", "2.5-5", "Ch.7v2", "Ch.1+Vol.2",
                "Ch.1+Vol.2 Ch.3", "Vol.1 Ch.1-3, unknown, 6.5"):
        owner.request(endpoint, 400, method="PUT", token=owner.csrf(),
                      body={"changes": [changes[0], {**changes[1], "chapters": [bad]}]})
    owner.request(endpoint, 409, method="PUT", token=owner.csrf(),
                  body={"changes": [changes[0], {**changes[1], "revision": "0" * 64}]})
    assert {title: file_for(title)["coverage"] for title in originals} == {
        title: file["coverage"] for title, file in originals.items()}
    owner.request(endpoint, 204, method="PUT", token=owner.csrf(), body={"changes": changes})

    # A named extra with a real saved group/language exercises the default
    # filename prefix/suffix and Windows-safe extra spelling.
    extra_title = cases[2][0]
    extra_file = file_for(extra_title)
    owner.request(f"/api/versions/{root}/files/{extra_file['id']}", 204, method="PUT", token=owner.csrf(),
                  body={"contentId": extra_file["contentId"], "revision": 0, "language": "en", "group": "Fixture Group"})

    expected_paths = {}
    before = {}
    for title, _, _, _, stem, members in cases:
        file = file_for(title, suggest=True)
        prefix = "[Fixture Group] " if title == extra_title else ""
        suffix = " (English)" if title == extra_title else ""
        target = f"{title}/{prefix}{title} - {stem}{suffix}.cbz"
        assert member_pairs(file) == members and file["coverage"]["reviewed"], file
        assert file["intakePath"] == target, file
        assert file_for(title, coverage=False)["intakePath"] == target
        assert file["contentId"] == originals[title]["contentId"]
        expected_paths[title] = target
        before[title] = file

    # A template lacking a numbering field must not emit an apparently
    # valid but lossy destination for a compound assignment.
    owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"pattern": "{title}"})
    assert file_for(cases[0][0])["intakePath"] == sources[cases[0][0]]
    assert file_for(cases[1][0])["intakePath"] == sources[cases[1][0]]
    owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"pattern": "{title}{volume}{chapter}"})
    split_target = file_for(cases[1][0])["intakePath"]
    assert split_target == cases[1][0] + "/" + cases[1][0] + " " + cases[1][4] + ".cbz", split_target
    owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"blocks": settings["defaultBlocks"]})

    # Reviewed chapter identity and reading state must survive the filename
    # change. Capture canonical IDs and actual reading progress before rename.
    def references(title):
        rows = json.loads(owner.request(urls[title] + "/chapter-model?published=true", 200))["items"]
        return {row["id"]: row["canonicalId"] for row in rows}
    ids_before = {title: references(title) for title in before}
    assert all(ids_before.values()), ids_before
    first_title = cases[0][0]
    book_url = "/api/reader/" + before[first_title]["contentId"]
    owner.request(book_url + "/progress", 200, method="PUT", token=owner.csrf(),
                  body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1, "completed": False})
    reading_before = json.loads(owner.request(urls[first_title] + "/details?published=true", 200))["reading"]
    tag_before = json.loads(owner.request(f"/api/versions/{root}/files/{before[extra_title]['id']}", 200))["tags"]
    for title, target in expected_paths.items():
        (path / sources[title]).rename(path / target)
    (path / inferred_name).rename(path / inferred["intakePath"])
    owner.scan(root)
    owner.scan(root, full=True)
    for title, _, _, _, _, members in cases:
        renamed = file_for(title, suggest=True)
        assert renamed["relativePath"] == expected_paths[title] and renamed["contentId"] == before[title]["contentId"], renamed
        assert renamed["seriesKey"] == before[title]["seriesKey"] and member_pairs(renamed) == members, renamed
        assert renamed["coverage"]["reviewed"] and renamed["intakePath"] == expected_paths[title], renamed
        assert all(references(title).get(reference) == canonical for reference, canonical in ids_before[title].items()), title
    inferred_after = file_for(inferred_title, suggest=True)
    assert inferred_after["contentId"] == inferred["contentId"] and inferred_after["relativePath"] == inferred["intakePath"]
    assert inferred_after["coverage"]["chapters"] == ["1", "2", "3", "4"] and not inferred_after["coverage"].get("reviewed"), inferred_after
    reading_after = json.loads(owner.request(urls[first_title] + "/details?published=true", 200))["reading"]
    assert reading_before["contentId"] == reading_after["contentId"] and reading_before["pageIndex"] == reading_after["pageIndex"] == 1
    renamed_extra = file_for(extra_title)
    assert json.loads(owner.request(f"/api/versions/{root}/files/{renamed_extra['id']}", 200))["tags"] == tag_before

    # A different content at a generated qualified name remains a declaration
    # for review: do not promote it to confirmed manual membership.
    copy_title = "T02G Declaration review"
    copy_dir = path / copy_title
    copy_dir.mkdir()
    with ZipFile(copy_dir / (copy_title + " - " + cases[1][4] + ".cbz"), "w") as archive:
        archive.writestr("01.png", synthetic_png(145, 41, 62))
    owner.scan(root)
    proposed = file_for(copy_title, suggest=True)
    assert proposed["coverage"]["chapters"] == [] and not proposed["coverage"].get("reviewed"), proposed
    assert set(proposed["coverage"]["suggestion"]["chapters"]) == {"1:1", "1:2", "1:3", "2:4", "2:6.05", "2:Extra: Afterword"}, proposed
    alias_name = "T02G Harbor Serial 01-04.cbz"
    with ZipFile(path / alias_name, "w") as archive:
        archive.writestr("01.png", synthetic_png(146, 41, 62))
    owner.scan(root)
    alias_file = file_for("T02G Harbor Serial")
    assert alias_file["coverage"]["chapters"] == [], alias_file
    owner.request(f"{LIBRARY_ROOTS}/{root}/series/{alias_file['seriesKey']}/metadata", 200,
                  method="PUT", token=owner.csrf(), body={"title": "T02G Verified Harbor",
                      "alternateTitles": ["T02G Harbor Serial"], "kind": "manga"})
    alias_review = file_for("T02G Verified Harbor", suggest=True)
    assert alias_review["coverage"]["chapters"] == [] and alias_review["coverage"]["suggestion"]["chapters"] == ["1", "2", "3", "4"], alias_review
    (path / alias_name).unlink()
    for title in (*sources, inferred_title, copy_title):
        rmtree(path / title)
    owner.scan(root)


def verify_bulk_file_coverage(owner, root, series_key, first, later):
    endpoint = f"{LIBRARY_ROOTS}/{root}/file-coverage?published=true"

    def rows():
        items = owner.files(root, f"?seriesKey={series_key}&view=library&includeCoverage=true")["items"]
        return {item["relativePath"]: item for item in items}

    def edit(file, volume, chapters):
        return {"fileId": file["id"], "contentId": file["contentId"], "seriesKey": file["seriesKey"],
                "revision": file["coverage"]["revision"], "volume": volume, "chapters": chapters}

    original = rows()
    edits = [edit(original[first], "08", ["1–12", "005.50", "8"]), edit(original[later], "9", [])]
    owner.request(endpoint, 400, method="PUT", body={"changes": edits})
    for invalid_chapters in (["5-2"], ["2.5-5"], ["1-501"], ["1-500", "5.5"],
                             ["1000000a"], ["7.1234567a"], ["7#12345"], ["7 Part 12345"]):
        owner.request(endpoint, 400, method="PUT", token=owner.csrf(),
                      body={"changes": [edits[0], {**edits[1], "chapters": invalid_chapters}]})
    owner.request(endpoint, 409, method="PUT", token=owner.csrf(),
                  body={"changes": [edits[0], {**edits[1], "revision": "0" * 64}]})
    assert rows() == original
    owner.request(endpoint, 204, method="PUT", token=owner.csrf(), body={"changes": edits})
    applied = rows()
    assert applied[first]["coverage"]["volume"] == "8"
    assert applied[first]["coverage"]["chapters"] == ["1", "2", "3", "4", "5", "5.5", "6", "7", "8", "9", "10", "11", "12"]
    assert applied[later]["coverage"]["volume"] == "9" and applied[later]["coverage"]["chapters"] == []
    owner.request(endpoint, 409, method="PUT", token=owner.csrf(), body={"changes": edits})
    part_labels = ["Extra: Afterword", "7 Part 10", "7b", "7.025", "7 Part 2", "6.5", "6.05", "6.1", "7a", "7"]
    ordered = ["6.05", "6.1", "6.5", "7", "7a", "7b", "7 Part 2", "7 Part 10", "7.025", "Extra: Afterword"]
    owner.request(endpoint, 204, method="PUT", token=owner.csrf(),
                  body={"changes": [edit(applied[first], "8", part_labels)]})
    applied = rows()
    assert applied[first]["coverage"]["chapters"] == ordered, applied[first]
    owner.request(endpoint, 204, method="PUT", token=owner.csrf(),
                  body={"changes": [edit(applied[first], "", []), edit(applied[later], "", [])]})
    assert rows() == original


def declare_chapter(owner, url, chapter, volume=None, active=True):
    target = {"chapter": chapter, "volume": volume, "active": active}
    preview = json.loads(owner.request(url + "/chapter-declaration/preview", 200, method="POST",
                                       token=owner.csrf(), body=target))
    owner.request(url + "/chapter-declaration", 204, method="PUT", token=owner.csrf(),
                  body={**target, "revision": preview["revision"]})
    return preview


def verify_series_inventory_defaults(owner, root, path):
    folder = path / "Default tab fixtures"
    folder.mkdir()
    samples = {
        "Birch Shelf": ("Vol.01 Ch.1-3", "Vol.02"),
        "Cedar Shelf": ("Vol.01 Ch.01", "Vol.01 Ch.02"),
        "Elm Shelf": ("Ch.01", "Vol.02 Ch.2-5"),
        "Fir Shelf": ("Vol.01", "Ch.01", "Ch.02"),
        "Maple Shelf": ("",),
        "Oak Shelf": ("Vol.01 Ch.01", "Vol.02 Ch.01"),
        "Poplar Shelf": ("Vol.01",),
        "Willow Shelf": ("Vol.01", "Vol.02", "Vol.03", "Ch.07", "Ch.07 (Digital)"),
        "Count Evidence Fraction": tuple(f"Ch.{number:02}" for number in range(1, 8)) + ("Ch.6.5",),
        "Count Evidence Shortfall": tuple(f"Ch.{number:02}" for number in range(1, 8)),
        "Count Evidence Zero": tuple(f"Ch.{number:02}" for number in range(11)),
        "Count Evidence Extras": tuple(f"Ch.{number:02}" for number in range(1, 11)) + ("Ch.5.5", "Ch.8.5"),
        "Count Evidence Alias": ("Ch.6.05", "Ch.6.1", "Ch.6.5", "Ch.006.50", "Ch.6.10"),
    }
    for index, (title, entries) in enumerate(samples.items()):
        for number, entry in enumerate(entries):
            with ZipFile(folder / (f"{title} {entry}".strip() + ".cbz"), "w") as archive:
                archive.writestr("01.png", synthetic_png(80 + index, 90 + number, 100))
                if title == "Maple Shelf":
                    archive.writestr("02.png", synthetic_png(80 + index, 90 + number, 101))
    owner.scan(root)

    series_keys = {}

    def details(title, chapters=None, volumes=None, status=None):
        (series,) = owner.series(root, "?search=" + title.replace(" ", "+"))["items"]
        series_keys[title] = series["key"]
        endpoint = f"{LIBRARY_ROOTS}/{root}/series/{series['key']}"
        owner.request(endpoint + "/metadata", 200, method="PUT", token=owner.csrf(),
                      body={"kind": "manga", "title": title, "totalChapters": chapters, "totalVolumes": volumes, "status": status})
        return json.loads(owner.request(endpoint + "/details?published=true", 200))

    birch = details("Birch Shelf", 6, 2)
    assert birch["availableChapters"] == 3 and birch["defaultInventoryView"] == "volumes"
    assert birch["volumeCoverage"]["1"] == {"chapterCount": 3, "owned": True, "completed": False}
    cedar = details("Cedar Shelf", 2, 1)
    assert cedar["defaultInventoryView"] == "chapters"
    assert cedar["volumeCoverage"]["1"] == {"chapterCount": 2, "pageCount": 2, "owned": True, "completed": False}
    assert details("Elm Shelf", 5, 2)["defaultInventoryView"] == "volumes"
    assert details("Elm Shelf", 5, 12)["defaultInventoryView"] == "chapters"
    assert details("Elm Shelf", 5, 5)["defaultInventoryView"] == "chapters"
    assert details("Fir Shelf", 10)["defaultInventoryView"] == "chapters"
    maple = details("Maple Shelf", 10, 2)
    assert maple["defaultInventoryView"] == "files" and "initialFiles" not in maple

    def initial_files(title, expected_details, *, open_files=False):
        key = series_keys[title]
        endpoint = f"{LIBRARY_ROOTS}/{root}/series/{key}"
        requested = endpoint + "/details?published=true&filesPageSize=1"
        payload = json.loads(owner.request(requested + ("&openFiles=true" if open_files else ""), 200))
        snapshot = payload.pop("initialFiles")
        assert payload == expected_details
        assert snapshot == {
            "page": owner.files(root, "?" + urlencode({"seriesKey": key, "view": "library", "includeCoverage": "true", "limit": 1})),
            "folders": json.loads(owner.request(endpoint + "/release-folders?view=library", 200)),
            "releaseLayouts": json.loads(owner.request(endpoint + "/release-layouts", 200)),
        }

    initial_files("Maple Shelf", maple)
    for title, expected in (("Birch Shelf", birch), ("Cedar Shelf", cedar)):
        endpoint = f"{LIBRARY_ROOTS}/{root}/series/{series_keys[title]}/details?published=true"
        assert json.loads(owner.request(endpoint + "&filesPageSize=1", 200)) == expected
        owner.request(endpoint + "&filesPageSize=501", 400)
    initial_files("Cedar Shelf", cedar, open_files=True)
    reading = owner.series(root, "?view=library&includeReading=true&search=Birch+Shelf")["items"][0]["readingProgress"]
    assert reading == {"status": "unstarted", "unit": "volumes", "read": 0, "total": 2, "scope": "volume-progress"}
    reading = owner.series(root, "?view=library&includeReading=true&search=Cedar+Shelf")["items"][0]["readingProgress"]
    assert reading == {"status": "unstarted", "unit": "chapters", "read": 0, "total": 2, "scope": "identified-chapters"}
    reading = owner.series(root, "?view=library&includeReading=true&search=Maple+Shelf")["items"][0]["readingProgress"]
    assert reading == {"status": "unstarted", "unit": None, "read": 0, "total": 0, "scope": "local-files"}

    poplar = details("Poplar Shelf", 3, 1, "FINISHED")
    assert poplar["availableChapters"] == 0 and poplar["defaultInventoryView"] == "volumes"
    (series,) = owner.series(root, "?view=library&search=Poplar+Shelf")["items"]
    endpoint = f"{LIBRARY_ROOTS}/{root}/series/{series['key']}/chapter-progress?published=true"

    def check_progress(status, count, total, unit="chapters", title="Poplar Shelf", files_count=1):
        query = "?" + urlencode({"view": "library", "search": title, "includeReading": "true", "limit": 1})
        page = owner.series(root, query + "&reading=" + status)
        assert page["total"] == 1
        assert page["items"][0]["readingProgress"] == {"status": status, "unit": unit, "read": count, "total": total,
            "scope": {"chapters": "identified-chapters", "volumes": "volume-progress", None: "local-files"}[unit]}
        for other in {"reading", "waiting", "completed"} - {status}:
            assert owner.series(root, query + "&reading=" + other)["total"] == 0
        files = owner.files(root, "?" + urlencode({"view": "library", "search": title, "reading": status}))
        assert files["total"] == files_count
        assert all(title in file["relativePath"] for file in files["items"])

    def update_reading(file, completed=True, revision=0, page=0):
        owner.request(f"/api/reader/{file['contentId']}/progress", 200, method="PUT", token=owner.csrf(),
                      body={"updateId": str(uuid4()), "baseRevision": revision, "pageIndex": page, "completed": completed})

    poplar_url = endpoint.split("/chapter-progress")[0]
    assert json.loads(owner.request(poplar_url + "/chapters?published=true", 200))["total"] == 0
    owner.request(endpoint, 404, method="PUT", token=owner.csrf(), body={"chapter": "1", "completed": True})
    for chapter in range(1, 4):
        declare_chapter(owner, poplar_url, str(chapter))
    for chapter in range(1, 4):
        owner.request(endpoint, 204, method="PUT", token=owner.csrf(), body={"chapter": str(chapter), "completed": True})
        if chapter == 1:
            check_progress("reading", 1, 3)
    check_progress("completed", 3, 3)
    assert details("Poplar Shelf", 3, 1, "RELEASING")["readCatalogChapters"] == 3
    check_progress("waiting", 3, 3)
    (volume,) = owner.files(root, "?view=library&search=Poplar+Shelf")["items"]
    update_reading(volume)
    details("Poplar Shelf", 4, 1, "RELEASING")
    check_progress("reading", 1, 1, unit="volumes")
    assert json.loads(owner.request(poplar_url + "/chapters?published=true&search=4", 200))["total"] == 0
    owner.request(endpoint, 404, method="PUT", token=owner.csrf(), body={"chapter": "4", "completed": True})
    declare_chapter(owner, poplar_url, "4")
    owner.request(endpoint, 204, method="PUT", token=owner.csrf(), body={"chapter": "4", "completed": True})
    check_progress("waiting", 4, 4)

    details("Cedar Shelf", 3, 1, "HIATUS")
    for file in owner.files(root, "?view=library&search=Cedar+Shelf")["items"]:
        update_reading(file)
    check_progress("reading", 2, 2, title="Cedar Shelf", files_count=2)
    details("Cedar Shelf", 1, 1, "HIATUS")
    (cedar_series,) = owner.series(root, "?view=library&search=Cedar+Shelf")["items"]
    cedar_marks = f"{LIBRARY_ROOTS}/{root}/series/{cedar_series['key']}/chapter-progress?published=true"
    owner.request(cedar_marks, 204, method="PUT", token=owner.csrf(), body={"volume": "1", "chapter": "2", "completed": False})
    check_progress("reading", 1, 2, title="Cedar Shelf", files_count=2)
    owner.request(cedar_marks, 204, method="PUT", token=owner.csrf(), body={"volume": "1", "chapter": "2", "completed": True})
    check_progress("waiting", 2, 2, title="Cedar Shelf", files_count=2)

    details("Oak Shelf", 2, 2, "RELEASING")
    for file in owner.files(root, "?view=library&search=Oak+Shelf")["items"]:
        update_reading(file)
    check_progress("waiting", 2, 2, title="Oak Shelf", files_count=2)

    details("Maple Shelf", status="RELEASING")
    (unnumbered,) = owner.files(root, "?view=library&search=Maple+Shelf")["items"]
    update_reading(unnumbered, completed=False, page=1)
    check_progress("reading", 0, 1, unit=None, title="Maple Shelf")
    update_reading(unnumbered, revision=1, page=1)
    check_progress("waiting", 1, 1, unit=None, title="Maple Shelf")
    details("Maple Shelf", 8, status="RELEASING")
    check_progress("waiting", 1, 1, unit=None, title="Maple Shelf")

    assert details("Willow Shelf", status="RELEASING")["defaultInventoryView"] == "volumes"
    willow_files = owner.files(root, "?view=library&search=Willow+Shelf")["items"]
    assert len(willow_files) == 5
    for file in willow_files:
        if not file["relativePath"].endswith("(Digital).cbz"):
            update_reading(file)
    check_progress("reading", 3, 3, unit="volumes", title="Willow Shelf", files_count=5)
    (willow,) = owner.series(root, "?view=library&search=Willow+Shelf")["items"]
    marks = f"{LIBRARY_ROOTS}/{root}/series/{willow['key']}/chapter-progress?published=true"
    owner.request(marks, 204, method="PUT", token=owner.csrf(), body={"chapter": "7", "completed": True})
    check_progress("waiting", 3, 3, unit="volumes", title="Willow Shelf", files_count=5)
    owner.request(marks, 204, method="PUT", token=owner.csrf(), body={"chapter": "7", "completed": False})
    check_progress("reading", 3, 3, unit="volumes", title="Willow Shelf", files_count=5)

    # The cached card must pick up newly published coverage and a missing file after a scan.
    new_chapter = folder / "Maple Shelf Ch.01.cbz"
    with ZipFile(new_chapter, "w") as archive:
        archive.writestr("01.png", synthetic_png(50, 60, 70))
    owner.scan(root)
    details("Maple Shelf", 8, status="RELEASING")
    check_progress("reading", 0, 1, title="Maple Shelf", files_count=2)
    new_chapter.unlink()
    owner.scan(root)
    check_progress("waiting", 1, 1, unit=None, title="Maple Shelf")

    # E01/E02/E04/E05: actual catalog counts and ordering, independent of a reported total.
    for title, reported, expected, highest in (
        ("Count Evidence Fraction", 8, ["1", "2", "3", "4", "5", "6", "6.5", "7"], "7"),
        ("Count Evidence Shortfall", 8, [str(number) for number in range(1, 8)], "7"),
        ("Count Evidence Zero", 11, [str(number) for number in range(11)], "10"),
        ("Count Evidence Extras", 12, ["1", "2", "3", "4", "5", "5.5", "6", "7", "8", "8.5", "9", "10"], "10"),
        ("Count Evidence Alias", 5, ["6.05", "6.1", "6.5"], "6.5"),
    ):
        data = details(title, reported, status="FINISHED")
        summary = data["chapterSummary"]
        assert summary["identifiedChapterCount"] == summary["ownedChapterCount"] == summary["readableChapterCount"] == len(expected), (title, summary)
        assert summary["reportedChapterCount"] == reported and summary["reportedCountScope"] == "unknown"
        assert summary["highestObservedChapterLabel"] == highest and summary["verifiedFinalChapterLabel"] is None
        assert summary["knownMissingChapterCount"] == 0
        (entry,) = owner.series(root, "?" + urlencode({"view": "library", "search": title}))["items"]
        address = f"{LIBRARY_ROOTS}/{root}/series/{entry['key']}"
        catalog_url = address + "/chapters?published=true"
        catalog = json.loads(owner.request(catalog_url, 200))
        assert catalog["total"] == len(expected) and [row["chapter"] for row in catalog["items"]] == expected, (title, catalog)
        assert json.loads(owner.request(catalog_url + "&availability=missing", 200))["total"] == 0
        if title == "Count Evidence Alias":
            assert owner.files(root, "?" + urlencode({"view": "library", "search": title}))["total"] == 5
            assert json.loads(owner.request(catalog_url + "&availability=multiple", 200))["total"] == 2
        owner.request(address + "/chapter-progress/batch", 204, method="PUT", token=owner.csrf(),
                      body={"chapters": [{"chapter": label} for label in expected], "completed": True})
        after = json.loads(owner.request(address + "/details?published=true", 200))["chapterSummary"]
        assert after["readChapterCount"] == len(expected), (title, after)

    # E08/E12/E13/E18: explicit remote labels, stale confirmation, withdrawal
    # without losing owner state or identity, and metadata refresh independently.
    target = {"chapter": "125.8", "volume": None, "active": True}
    Browser(owner.url).request(poplar_url + "/chapter-declaration/preview", 401, method="POST", body=target)
    owner.request(poplar_url + "/chapter-declaration/preview", 400, method="POST", body=target)
    owner.request(endpoint, 404, method="PUT", token=owner.csrf(), body={"chapter": "125.8", "completed": True})
    stale = json.loads(owner.request(poplar_url + "/chapter-declaration/preview", 200, method="POST",
                                     token=owner.csrf(), body=target))
    declare_chapter(owner, poplar_url, "125.8")
    owner.request(poplar_url + "/chapter-declaration", 409, method="PUT", token=owner.csrf(),
                  body={**target, "revision": stale["revision"]})
    for label in ("0", "6.5", "Extra: Afterword"):
        declare_chapter(owner, poplar_url, label)
    labels = ["0", "6.5", "125.8", "Extra: Afterword"]
    owner.request(poplar_url + "/chapter-progress/batch", 204, method="PUT", token=owner.csrf(),
                  body={"chapters": [{"chapter": label} for label in labels], "completed": True})
    before = json.loads(owner.request(poplar_url + "/chapters?published=true", 200))
    ids = {row["chapter"]: row["chapterId"] for row in before["items"]}
    assert all(label in ids for label in labels)
    for reported in (3, 2, None):
        summary = details("Poplar Shelf", reported, 1, "RELEASING")["chapterSummary"]
        assert summary["identifiedChapterCount"] == summary["readChapterCount"] == 8
        assert summary["reportedChapterCount"] == reported
    declare_chapter(owner, poplar_url, "125.8", active=False)
    withdrawn = json.loads(owner.request(poplar_url + "/details?published=true", 200))["chapterSummary"]
    assert withdrawn["identifiedChapterCount"] == 7 and withdrawn["readChapterCount"] == 7 and withdrawn["historicalReadCount"] >= 1
    history = json.loads(owner.request(poplar_url + "/chapter-model?published=true&search=125.8", 200))["items"]
    historical = next(row for row in history if row["id"] == ids["125.8"])
    assert historical["completed"] and historical["publicationEvidence"] == "history-only", historical
    declare_chapter(owner, poplar_url, "125.8")
    active = json.loads(owner.request(poplar_url + "/chapters?published=true&search=125.8", 200))["items"]
    assert len(active) == 1 and active[0]["chapterId"] == ids["125.8"] and active[0]["completed"]

    for file in folder.iterdir():
        file.unlink()
    folder.rmdir()
    owner.scan(root)


def verify_chapter_crosswalk(owner, peer, root, path):
    title = "Canonical Crosswalk Fixture"
    directory = path / title
    directory.mkdir()
    names = ["Ch.07", "Ch.08", "Vol.02", "Vol.03", "Vol.04", "Vol.05"]
    for index, name in enumerate(names):
        with ZipFile(directory / f"{title} {name}.cbz", "w") as archive:
            for page in range(3):
                archive.writestr(f"{page:03}.png", synthetic_png(15 + index, 45 + page, 79))
    owner.scan(root)
    query = "?" + urlencode({"search": title})
    (series,) = owner.series(root, query)["items"]
    base = f"{LIBRARY_ROOTS}/{root}/series/{series['key']}"
    model = base + "/chapter-model"
    published = "?published=true"
    token = owner.csrf()

    def labels():
        return json.loads(owner.request(model + published, 200))["items"]

    unlinked = json.loads(owner.request(model, 200))["items"]
    before = next(row for row in unlinked if row["label"] == "7")
    owner.request(base + "/metadata", 200, method="PUT", token=token, body={"title": title, "kind": "manga"})
    assert next(row for row in labels() if row["label"] == "7")["workId"] == before["workId"]
    files = {Path(file["relativePath"]).stem.removeprefix(title + " "): file for file in owner.files(root, query)["items"]}

    def manifest(edition, volume, chapters, name, absolute=False):
        content = files[name]["contentId"]
        owner.request(base + "/edition-volumes" + published, 204, method="PUT", token=token, body={
            "edition": edition, "volume": volume, "chapters": chapters, "contentIds": [content],
            "fullVolumeContentId": content, "absoluteNumbering": absolute,
        })

    manifest("Absolute print", "2", ["7", "7.025", "7.1", "7.1 Part 2", "7.1 Part 10", "12", "Extra: Afterword"], "Vol.02", True)
    manifest("Original numbering", "3", ["1"], "Vol.03")
    manifest("Reset numbering", "4", ["1"], "Vol.04")
    manifest("Other edition", "5", ["9"], "Vol.05", True)
    refs = labels()
    standalone = next(row for row in refs if row["id"] == before["id"])
    in_volume = next(row for row in refs if row["label"] == "7" and row["edition"] == "Absolute print")
    assert standalone["id"] == in_volume["canonicalId"], (standalone, in_volume)
    members = [row["label"] for row in refs if row["edition"] == "Absolute print"]
    assert members == ["7", "7.025", "7.1", "7.1 Part 2", "7.1 Part 10", "12", "Extra: Afterword"], members
    assert "8" not in members and "9" not in members

    def release_ids(chapter_id, browser=owner):
        rows = json.loads(browser.request(model + f"/{chapter_id}/releases" + published, 200))
        return {row["contentId"] for row in rows}

    seven_releases = {files[name]["contentId"] for name in ("Ch.07", "Vol.02")}
    assert release_ids(in_volume["id"]) == seven_releases
    for volume in ("", "2"):
        legacy = base + "/chapter-releases?" + urlencode({"published": "true", "chapter": "7", "volume": volume})
        assert {row["contentId"] for row in json.loads(owner.request(legacy, 200))} == seven_releases

    owner.request(base + "/chapter-progress" + published, 204, method="PUT", token=token,
                  body={"chapter": "7", "completed": True})
    chapter = next(row for row in json.loads(peer.request(base + "/chapters?published=true&volume=2", 200))["items"]
                   if row["chapter"] == "7")
    assert chapter["completed"] and chapter["chapterId"] == standalone["id"]
    book = f"/api/reader/{files['Ch.07']['contentId']}"
    before_resume = json.loads(owner.request(book + "/progress", 200, method="PUT", token=token,
                                           body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1}))
    assert before_resume["revision"] == 1
    assert json.loads(peer.request(book, 200))["progress"]["pageIndex"] == 1

    first = next(row for row in refs if row["edition"] == "Original numbering")
    second = next(row for row in refs if row["edition"] == "Reset numbering")
    assert first["canonicalId"] != second["canonicalId"]
    assert release_ids(first["id"]) == {files["Vol.03"]["contentId"]}
    assert release_ids(second["id"]) == {files["Vol.04"]["contentId"]}
    owner.request(model + f"/{first['id']}/preference" + published, 204, method="PUT", token=token,
                  body={"contentId": files["Vol.03"]["contentId"]})
    owner.request(model + f"/{first['id']}/progress" + published, 204, method="PUT", token=token, body={"completed": True})

    change = {"referenceId": first["id"], "expectedId": first["canonicalId"], "canonicalId": standalone["id"]}
    owner.request(model + published, 409, method="PUT", token=token, body=change)

    def preview(body):
        return json.loads(owner.request(model + "/preview" + published, 200, method="POST", token=token, body=body))

    initial = preview(change)
    assert initial["releases"] == 3 and initial["completionRecords"] == 2 and initial["preferenceRecords"] == 1, initial
    owner.request(model + f"/{first['id']}/progress" + published, 204, method="PUT", token=token, body={"completed": False})
    owner.request(model + published, 409, method="PUT", token=token, body={**change, "revision": initial["revision"]})
    owner.request(model + published, 204, method="PUT", token=token, body={**change, "revision": preview(change)["revision"]})
    assert release_ids(first["id"], peer) == seven_releases | {files["Vol.03"]["contentId"]}
    assert next(row for row in labels() if row["id"] == standalone["id"])["completionConflict"]
    assert release_ids(second["id"]) == {files["Vol.04"]["contentId"]}

    unlink = {"referenceId": first["id"], "expectedId": standalone["id"], "canonicalId": None}
    owner.request(model + published, 204, method="PUT", token=token, body={**unlink, "revision": preview(unlink)["revision"]})
    first_after = next(row for row in labels() if row["id"] == first["id"])
    assert first_after["completed"] is False and first_after["preferredContentId"] == files["Vol.03"]["contentId"]
    owner.scan(root)
    assert next(row for row in labels() if row["id"] == standalone["id"])["workId"] == before["workId"]
    assert json.loads(peer.request(book, 200))["progress"]["revision"] == 1


def verify_chapter_work_rename(owner, root, path):
    directory = path / "Crosswalk folder original"
    directory.mkdir()
    for chapter in (1, 2):
        with ZipFile(directory / f"{chapter:03}.cbz", "w") as archive:
            archive.writestr("01.png", synthetic_png(44 + chapter, 80, 90))

    def model(search):
        owner.scan(root)
        (group,) = owner.series(root, "?" + urlencode({"search": search}))["items"]
        url = f"{LIBRARY_ROOTS}/{root}/series/{group['key']}"
        return url, json.loads(owner.request(url + "/chapter-model", 200))["items"]

    previous_url, items = model(directory.name)
    before = next(row for row in items if row["label"] == "1")
    owner.request(previous_url + "/chapter-progress", 204, method="PUT", token=owner.csrf(),
                  body={"chapter": "1", "completed": True})
    renamed = directory.with_name("Crosswalk folder renamed")
    directory.rename(renamed)
    current_url, items = model(renamed.name)
    assert previous_url != current_url
    after = next(row for row in items if row["id"] == before["id"])
    assert after["workId"] == before["workId"] and after["completed"]


def verify_library_releases(owner, root, path, *, filesystem_mutations=True):
    directory = path / "Reader Release Fixture"
    directory.mkdir()
    names = ["Reader Release Fixture Ch.01 [English].cbz", "Reader Release Fixture Ch.01 [Other].cbz",
             "Reader Release Fixture Vol.01 [English].cbz", "Reader Release Fixture Vol.01 [Other].cbz",
             "Reader Release Fixture Ch.02.cbz"]
    for index, filename in enumerate(names):
        with ZipFile(directory / filename, "w") as archive:
            for page in range(3):
                archive.writestr(f"{page:03}.png", synthetic_png(12 + index, 45 + page, 82))
    (directory / (names[1] + ".cbz")).write_bytes((directory / names[1]).read_bytes())
    owner.scan(root)
    (series,) = owner.series(root, "?search=Reader+Release+Fixture")["items"]
    url = f"{LIBRARY_ROOTS}/{root}/series/{series['key']}"
    token = owner.csrf()
    owner.request(url + "/metadata", 200, method="PUT", token=token,
                  body={"title": "Reader Release Fixture", "kind": "manga", "totalChapters": 3, "totalVolumes": 3})
    rows = owner.files(root, "?view=library&search=Reader+Release+Fixture")["items"]
    locations = {Path(file["relativePath"]).name: file for file in rows}
    owner.request(url + "/chapters?published=true&availability=unknown", 400)

    def chapters(query=""):
        return json.loads(owner.request(url + "/chapters?published=true" + query, 200))

    multiple = chapters("&availability=multiple&limit=1")
    assert multiple["total"] == 1 and multiple["items"][0]["chapter"] == "1"
    assert multiple["items"][0]["readableFiles"] == 2
    assert chapters("&availability=owned&limit=1")["total"] == 2
    assert chapters("&availability=missing")["total"] == 0
    declare_chapter(owner, url, "3")
    assert [item["chapter"] for item in chapters("&availability=missing&reading=unread")["items"]] == ["3"]
    owner.request(url + "/chapter-progress?published=true", 204, method="PUT", token=token,
                  body={"volume": None, "chapter": "1", "completed": True})
    assert chapters("&availability=multiple&reading=read")["total"] == 1
    assert chapters("&availability=multiple&reading=unread")["total"] == 0

    first = locations[names[0]]
    other = locations[names[1]]
    release_url = f"/api/versions/{root}/files/{other['id']}"
    owner.request(release_url, 204, method="PUT", token=token,
                  body={"contentId": other["contentId"], "revision": 0, "language": "fr", "edition": "Fixture edition"})
    reader = f"/api/reader/{first['contentId']}"
    assert json.loads(owner.request(reader, 200))["file"]["id"] == first["id"]
    Browser(owner.url).request(reader + "/releases", 401)
    matches = json.loads(owner.request(reader + "/releases?chapter=1", 200))["items"]
    assert len(matches) == 2 and matches[0]["fileId"] == first["id"]
    assert matches[1]["tags"]["language"] == "fr" and matches[1]["tags"]["edition"] == "Fixture edition"
    assert all(item["hasCover"] and item["pageCount"] == 3 for item in matches)
    assert json.loads(owner.request(reader + "/releases?chapter=2", 200))["items"] == []
    assert json.loads(owner.request(reader + "/releases?volume=1", 200))["items"] == []
    volume = locations[names[2]]
    volume_reader = f"/api/reader/{volume['contentId']}"
    matches = json.loads(owner.request(volume_reader + "/releases", 200))["items"]
    assert len(matches) == 2 and matches[0]["fileId"] == volume["id"]

    change = {"chapter": "1", "volume": "02"}
    owner.request(url + "/chapter-volume", 400, method="PUT", body=change)
    owner.request(url + "/chapter-volume", 204, method="PUT", token=token, body=change)
    owner.request(url + "/chapter-volume", 204, method="PUT", token=token, body=change)
    owner.request(url + "/chapter-volume", 409, method="PUT", token=token, body={"chapter": "50", "volume": "2"})
    owner.request(url + "/chapter-volume", 409, method="PUT", token=token, body={"chapter": "1", "volume": "3"})
    owner.request(url + "/chapter-volume", 204, method="PUT", token=token, body={"chapter": "3", "volume": "3"})
    assert chapters()["total"] == 3
    (linked,) = chapters("&volume=2&availability=multiple&reading=read")["items"]
    assert linked["chapter"] == "1" and linked["volume"] == "2"
    (missing,) = chapters("&volume=3&availability=missing&reading=unread")["items"]
    assert missing["chapter"] == "3" and missing["missing"]
    matches = json.loads(owner.request(reader + "/releases", 200))
    assert matches["volume"] == "2" and matches["chapter"] == "1" and len(matches["items"]) == 2
    details = json.loads(owner.request(url + "/details?published=true", 200))
    assert details["volumeCoverage"]["2"]["owned"] and details["volumeCoverage"]["2"]["completed"]
    assert not details["volumeCoverage"]["3"]["owned"] and not details["volumeCoverage"]["3"]["completed"]
    assert next(item for item in details["volumeReading"] if item["volume"] == "1")["releaseCount"] == 2

    owner.request(url + "/chapter-volume", 409, method="PUT", token=token,
                  body={"chapter": "1", "volume": "3", "expectedVolume": "1"})
    owner.request(url + "/chapter-volume", 204, method="PUT", token=token,
                  body={"chapter": "1", "volume": "3", "expectedVolume": "2"})
    (moved,) = chapters("&volume=3&availability=multiple&reading=read")["items"]
    assert moved["chapter"] == "1" and moved["volumeLinked"]
    assert chapters("&volume=2")["total"] == 0

    def mark_volume(number, completed, status=204, authenticated=True):
        owner.request(url + "/volume-progress", status, method="PUT", token=token if authenticated else None,
                      body={"volume": number, "completed": completed})

    def volume_done(number):
        return json.loads(owner.request(url + "/details?published=true", 200))["volumeStatus"].get(number, False)

    mark_volume("3", True, status=400, authenticated=False)
    mark_volume("10", True, status=404)
    mark_volume("03", True)
    marked = chapters("&volume=3&reading=read")["items"]
    assert {item["chapter"] for item in marked} == {"1", "3"} and volume_done("3")
    assert next(item for item in marked if item["chapter"] == "3")["missing"]
    owner.request(url + "/chapter-progress?published=true", 204, method="PUT", token=token,
                  body={"volume": "3", "chapter": "1", "completed": False})
    assert not volume_done("3") and chapters("&volume=3&reading=unread")["total"] == 1
    owner.request(url + "/chapter-progress?published=true", 204, method="PUT", token=token,
                  body={"volume": "3", "chapter": "1", "completed": True})
    assert volume_done("3")
    mark_volume("3", False)
    assert not volume_done("3") and chapters("&volume=3&reading=unread")["total"] == 2

    owner.request(url + "/chapter-progress?published=true", 204, method="PUT", token=token,
                  body={"volume": "3", "chapter": "1", "completed": True})
    assert not volume_done("3"), "One read chapter cannot complete the volume"

    mark_volume("2", True)
    assert volume_done("2") and chapters("&volume=2")["total"] == 0
    mark_volume("2", False)
    assert not volume_done("2")
    owner.request(volume_reader + "/progress", 200, method="PUT", token=token,
                  body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1})
    saved_position = json.loads(owner.request(volume_reader, 200))["progress"]
    mark_volume("1", True)
    assert volume_done("1") and json.loads(owner.request(volume_reader, 200))["progress"] == saved_position
    owner.request(url + "/metadata?published=true", 200, method="PUT", token=token,
                  body={"title": "Reader Release Fixture", "kind": "manga", "totalChapters": 3, "totalVolumes": 1})
    (cover,) = owner.series(root, "?view=library&includeReading=true&search=Reader+Release+Fixture")["items"]
    # The volume-1 mark is still complete, but the separately identified
    # chapter 3 is explicitly unread. A reported volume total of 1 cannot
    # erase that known unread chapter or make the entire work complete.
    assert volume_done("1")
    assert chapters("&volume=3&reading=unread")["total"] == 1
    assert cover["readingProgress"] == {"status": "reading", "unit": "volumes", "read": 1, "total": 1, "scope": "volume-progress"}, cover
    mark_volume("1", False)
    assert not volume_done("1") and json.loads(owner.request(volume_reader, 200))["progress"] == saved_position

    def batch(unit, targets, completed, status=204):
        owner.request(url + f"/{unit}-progress/batch", status, method="PUT", token=token,
                      body={unit + "s": targets, "completed": completed})

    batch("volume", ["1", "3"], True)
    assert volume_done("1") and volume_done("3")
    batch("volume", ["1", "50"], False, status=409)
    assert volume_done("1"), "An invalid batch must leave every volume unchanged"
    targets = [{"volume": "3", "chapter": "1"}, {"volume": "3", "chapter": "3"}]
    batch("chapter", targets, False)
    assert not volume_done("3") and chapters("&volume=3&reading=unread")["total"] == 2
    batch("chapter", [targets[0], {"volume": "3", "chapter": "50"}], True, status=409)
    assert chapters("&volume=3&reading=read")["total"] == 0
    batch("chapter", targets, True)
    assert volume_done("3")

    volume_path = directory / names[2]
    unresolved_volume = directory / names[3]
    direct = directory / names[4]
    bundle = directory / "Reader Release Fixture Vol.09 [Collected Archive].cbz"
    cover = directory / "cover.png"
    with ZipFile(bundle, "w") as archive:
        archive.writestr("000.png", synthetic_png(48, 84, 104))
    cover.write_bytes(synthetic_png(8, 90, 26))
    owner.scan(root)
    (collection,) = owner.files(root, "?search=Collected+Archive")["items"]
    owner.request(url + "/association", 204, method="POST", token=token,
                  body={"fileId": collection["id"], "contentId": collection["contentId"]})
    owner.request(url + "/chapter-volume", 204, method="PUT", token=token, body={"chapter": "2", "volume": "1"})
    owner.request(url + "/coverage?published=true", 204, method="PUT", token=token,
                  body={"contentId": volume["contentId"], "volume": "1", "chapters": ["2", "4"]})
    owner.request(url + "/coverage?published=true", 204, method="PUT", token=token,
                  body={"contentId": collection["contentId"], "chapters": ["1:4", "2:5"]})

    folder = next(item for item in owner.roots() if item["id"] == root)
    deletion = f"/api/file-operations/deletion/{root}"

    def permission(allow):
        owner.request(f"{LIBRARY_ROOTS}/{root}", 200, method="PUT", token=token,
                      body={"path": folder["path"], "kind": folder["kind"], "name": folder["name"],
                            "managed": folder["managed"], "allowDeletion": allow})

    def review(scope, ids, status=200):
        selection = {"scope": scope, "seriesKey": series["key"], "ids": ids}
        plan = json.loads(owner.request(deletion + "/preview", status, method="POST", token=token, body=selection))
        return selection, plan

    def paths(plan):
        return {Path(item["path"]).name for item in plan["items"]}

    def excluded(plan):
        return {Path(item["path"]).name: item["reason"] for item in plan.get("exclusions", [])}

    def apply(selection, plan, status=200):
        return json.loads(owner.request(deletion + "/apply", status, method="POST", token=token,
                                        body={**selection, "revision": plan["revision"]}))

    def restore(expected):
        trash = "/api/file-operations/trash"
        entries = json.loads(owner.request(trash, 200))["items"]
        media_dir = Path(folder["path"]) / directory.name
        fixture = [entry for entry in entries if Path(entry["originalPath"]).parent == media_dir]
        assert {Path(entry["originalPath"]).name for entry in fixture} == {file.name for file in expected}
        restored = json.loads(owner.request(trash + "/restore", 200, method="POST", token=token,
                                          body={"ids": [entry["id"] for entry in fixture]}))
        assert all(item["result"]["state"] == "restored" for item in restored)
        assert all(file.is_file() for file in expected)

    permission(False)
    review("library-chapters", ["1:2"], status=409)
    permission(True)
    selection, plan = review("library-chapters", ["1:2"])
    assert paths(plan) == {direct.name}
    assert excluded(plan)[volume_path.name] == "The file also covers unselected chapters."
    assert "unverified" in excluded(plan)[unresolved_volume.name]
    assert all(file.is_file() for file in (direct, volume_path, bundle, cover)), "Preview leaves files in place"
    _, complete = review("library-chapters", ["1:2", "1:4"])
    assert paths(complete) == {direct.name} and "share an archive" in excluded(complete)[volume_path.name]
    _, collection_plan = review("library-chapters", ["1:2", "1:4", "2:5"])
    assert bundle.name in excluded(collection_plan) and "share an archive" in excluded(collection_plan)[bundle.name]
    protected_selection, only_protected = review("library-chapters", ["1:4", "3:3"])
    assert not only_protected["items"] and volume_path.name in excluded(only_protected)
    assert excluded(only_protected)["Chapter 3 (volume 3)"] == "No indexed file covers this entry."
    apply(protected_selection, only_protected, status=409)

    owner.request(url + "/chapter-volume", 409, method="PUT", token=token,
                  body={"chapter": "2", "volume": "2", "expectedVolume": "1"})
    owner.request(url + "/coverage?published=true", 204, method="PUT", token=token,
                  body={"contentId": locations[names[4]]["contentId"], "volume": "2", "chapters": ["2"]})
    apply(selection, plan, status=409)
    assert direct.exists()
    owner.request(url + "/coverage?published=true", 204, method="PUT", token=token,
                  body={"contentId": locations[names[4]]["contentId"], "volume": "1", "chapters": ["2"]})
    if filesystem_mutations:
        assert all(item["removed"] for item in apply(*review("library-chapters", ["1:2"])))
        assert not direct.exists() and all(file.exists() for file in (volume_path, unresolved_volume, bundle, cover))
        restore([direct])

    owner.request(url + "/edition-volumes?published=true", 204, method="PUT", token=token,
                  body={"edition": "Reviewed fixture", "volume": "1", "chapters": ["2", "4"],
                        "contentIds": [locations[names[3]]["contentId"]]})
    _, verified_archive = review("library-chapters", ["1:2", "1:4"])
    assert "share an archive" in excluded(verified_archive)[unresolved_volume.name]

    selection, plan = review("library-volumes", ["1"])
    assert paths(plan) == {direct.name, volume_path.name, unresolved_volume.name}
    assert "unselected" in excluded(plan)[bundle.name]
    _, all_volumes = review("library-volumes", ["1", "2"])
    assert bundle.name in paths(all_volumes)
    if filesystem_mutations:
        assert all(item["removed"] for item in apply(selection, plan))
        assert bundle.exists() and cover.exists()
        restore([direct, volume_path, unresolved_volume])
    permission(folder["allowDeletion"])

    volume_batch = url + "/chapter-volume/batch"
    assignments = {"volume": "08", "chapters": [{"chapter": "1", "expectedVolume": "3"},
                                               {"chapter": "3", "expectedVolume": "3"}]}
    owner.request(volume_batch, 400, method="PUT", body=assignments)

    collision = directory / "Reader Release Fixture Vol.08 Ch.03 [Occupied].cbz"
    with ZipFile(collision, "w") as archive:
        archive.writestr("000.png", synthetic_png(41, 92, 220))
    owner.scan(root)
    (occupied,) = owner.files(root, "?search=Occupied")["items"]
    owner.request(url + "/association", 204, method="POST", token=token,
                  body={"fileId": occupied["id"], "contentId": occupied["contentId"]})
    refused = owner.request(volume_batch, 409, method="PUT", token=token, body=assignments)
    assert "Volume 8 already has chapter 3" in json.loads(refused)["message"]
    assert {row["chapter"] for row in chapters("&volume=3")["items"]} == {"1", "3"}
    assert [row["chapter"] for row in chapters("&volume=8")["items"]] == ["3"]
    collision.unlink()
    owner.scan(root)

    for invalid in ({"chapter": "3", "expectedVolume": "2"}, {"chapter": "4", "expectedVolume": "1"}):
        owner.request(volume_batch, 409, method="PUT", token=token, body={
            **assignments, "chapters": [assignments["chapters"][0], invalid],
        })
        assert {row["chapter"] for row in chapters("&volume=3")["items"]} == {"1", "3"}
        assert chapters("&volume=8")["total"] == 0
    old_details = url + "/release-metadata?volume=3&chapter=1"
    owner.request(old_details, 204, method="PUT", token=token, body={"title": "Old title"})
    owner.request(volume_batch, 204, method="PUT", token=token, body=assignments)
    owner.request(volume_batch, 204, method="PUT", token=token, body=assignments)
    linked = chapters("&volume=8&reading=read")["items"]
    assert {row["chapter"] for row in linked if row["volumeLinked"]} == {"1", "3"}

    # Simulate a title left behind by the older copy-on-assignment logic.
    owner.request(old_details, 204, method="PUT", token=token, body={"title": "Stale title"})
    owner.request(url + "/release-metadata?volume=8&chapter=1", 204, method="PUT", token=token,
                  body={"title": "Corrected title"})
    batch("chapter", [{"volume": "8", "chapter": "1"}], False)
    owner.request(volume_batch, 204, method="PUT", token=token, body={
        "volume": "3", "chapters": [{"chapter": "1", "expectedVolume": "8"}, {"chapter": "3", "expectedVolume": "8"}],
    })
    (returned,) = chapters("&volume=3&reading=unread")["items"]
    assert returned["chapter"] == "1" and returned["title"] == "Corrected title"

    for file in directory.iterdir():
        file.unlink()
    directory.rmdir()
    owner.scan(root)


def verify_provisional_chapter_mapping(owner, root, path):
    title = "Provisional Numbering Fixture"
    directory = path / title
    directory.mkdir()
    paths = []
    for volume in range(1, 14):
        file = directory / f"{title} Vol.{volume:02}.cbz"
        paths.append(file)
        with ZipFile(file, "w") as archive:
            archive.writestr("01.png", synthetic_png(134, 55, volume))
    owner.scan(root)
    files = owner.files(root, "?" + urlencode({"view": "all", "search": title}))["items"]
    keys = {file["seriesKey"] for file in files}
    assert len(files) == 13 and len(keys) == 1, files
    url = f"{LIBRARY_ROOTS}/{root}/series/{keys.pop()}"
    chapters = url + "/chapters?published=true"
    batch = url + "/chapter-volume/batch"

    def get(address):
        return json.loads(owner.request(address, 200))

    def save(endpoint, status, body):
        return owner.request(endpoint, status, method="PUT", token=owner.csrf(), body=body)

    def report(total):
        save(url + "/metadata", 200, {"title": title, "kind": "manga", "totalChapters": total, "totalVolumes": 13})

    def assign(labels, volume, status, provisional=True):
        save(batch, status, {"volume": volume, "includeProvisional": provisional,
                             "chapters": [{"chapter": str(label), "expectedVolume": None} for label in labels]})

    report(125)
    listing = chapters + "&includeProvisional=true"
    details = get(url + "/details?published=true")
    summary = details["chapterSummary"]
    assert details["defaultInventoryView"] == "volumes"
    assert details["indexedVolumes"] == 13 and summary["identifiedChapterCount"] == summary["knownMissingChapterCount"] == 0
    assert get(chapters)["total"] == 0
    for offset, first, last in [(0, 1, 48), (48, 49, 96), (96, 97, 125)]:
        page = get(listing + f"&offset={offset}&limit=48")
        assert page["total"] == 125 and [row["chapter"] for row in page["items"]] == [str(i) for i in range(first, last + 1)]
        assert all(row.get("provisional") and not row.get("missing") and not row.get("chapterId") and
                   not row["readableFiles"] and not row["completed"] for row in page["items"])
    assert get(listing + "&search=125")["items"][0]["chapter"] == "125"
    assert get(listing + "&volume=1")["total"] == get(listing + "&availability=missing")["total"] == 0
    assert get(listing + "&reading=unread")["total"] == 125
    assert get(url + "/details?published=true")["chapterSummary"] == summary
    save(url + "/chapter-progress?published=true", 404, {"chapter": "12", "completed": True})

    def rename(slot, chapter, label, shift, status=204):
        save(url + "/provisional-chapters/number", status, {
            "target": {"slot": slot, "chapter": chapter}, "label": label, "shiftFollowing": shift,
        })

    def mark(entries, completed, status=204):
        save(url + "/provisional-chapters/progress", status, {
            "chapters": [{"slot": slot, "chapter": chapter} for slot, chapter in entries], "completed": completed,
        })

    marked = [(slot, str(slot)) for slot in [1, 2, 3, 4, 7]]
    mark(marked, True)
    state = get(url + "/details?published=true")
    assert state["readCatalogChapters"] == state["chapterSummary"]["approximateReadChapterCount"] == 5
    assert state["availableChapters"] == state["chapterSummary"]["identifiedChapterCount"] == 0
    assert state["reading"]["hasFinishedFile"] is False
    assert get(listing + "&reading=read")["total"] == 5
    assert get(listing + "&reading=unread")["total"] == 120
    assert get(listing + "&reading=read&offset=5&limit=1") == {"total": 5, "items": []}
    assert get(listing + "&reading=unread&offset=120&limit=1") == {"total": 120, "items": []}

    def numbers(query):
        return [(row["chapter"], row.get("provisionalSlot"), row["completed"]) for row in get(listing + query)["items"]]

    rename(6, "6", "5.5", False)
    assert numbers("&offset=5&limit=3") == [("5.5", 6, False), ("7", 7, True), ("8", 8, False)]
    assert numbers("&search=5.5") == [("5.5", 6, False)]
    assert not numbers("&search=6")
    rename(6, "5.5", "6", False)
    rename(6, "6", "5.5", True)
    assert numbers("&offset=5&limit=4") == [("5.5", 6, False), ("6", 7, True), ("7", 8, False), ("8", 9, False)]
    assert numbers("&offset=124&limit=1") == [("124", 125, False)]
    report(100_000)
    assert numbers("&offset=99998&limit=5") == [("99998", 99999, False), ("99999", 100000, False)]
    report(125)
    assert numbers("&reading=read")[-1] == ("6", 7, True)
    mark([(7, "7"), (1, "1")], False, status=409)
    assert get(listing + "&reading=read")["total"] == 5
    mark([(7, "6")], False)
    assert get(url + "/details?published=true")["readCatalogChapters"] == 4
    rename(6, "5.5", "6", True)
    mark(marked, False)
    assert get(url + "/details?published=true")["readCatalogChapters"] == 0

    assign(range(1, 7), "1", 409, provisional=False)
    assign([1, 126], "1", 409)
    assert get(chapters)["total"] == 0
    assign(range(1, 7), "1", 204)
    assign([6, 7], "2", 409)
    assert get(chapters + "&volume=2")["total"] == 0
    declare_chapter(owner, url, "0")
    declare_chapter(owner, url, "6.5")
    declare_chapter(owner, url, "Extra: Afterword")
    declare_chapter(owner, url, "9", volume="3")
    rename(8, "8", "7.5", True, status=409)
    rename(9, "9", "8.5", False, status=409)
    assign([8, 9], "2", 409)
    assert get(chapters + "&volume=2")["total"] == 0
    all_expected = ["0", *(str(i) for i in range(1, 7)), "6.5", *(str(i) for i in range(7, 126)), "Extra: Afterword"]
    for offset in (0, 6, 7, 47, 99, 126, 128):
        page = get(listing + f"&offset={offset}&limit=3")
        assert page["total"] == 128 and [row["chapter"] for row in page["items"]] == all_expected[offset:offset + 3], page
    assert all(row["volumeLinked"] and not row.get("provisional") for row in get(chapters + "&volume=1")["items"])
    report(100_000)
    assert [row["chapter"] for row in get(listing + "&offset=99998&limit=5")["items"]] == [
        "99997", "99998", "99999", "100000", "Extra: Afterword"]
    report(None)
    assert get(listing)["total"] == 10
    assert get(listing + "&offset=10&limit=1") == {"total": 10, "items": []}

    report(125)
    rename(10, "10", "9.5", True)
    save(batch, 409, {"volume": "4", "positions": {"first": 124, "last": 126}})
    assert get(chapters + "&volume=4")["total"] == 0
    save(batch, 204, {"volume": "4", "positions": {"first": 10, "last": 11}})
    assert [row["chapter"] for row in get(chapters + "&volume=4")["items"]] == ["9.5", "10"]

    for file in paths:
        file.unlink()
    directory.rmdir()
    if any(path.iterdir()):
        owner.scan(root)


def verify_catalog_visibility(owner, root, path, data_directory=None):
    def comic(name, color):
        with ZipFile(path / name, "w") as archive:
            archive.writestr("01.png", synthetic_png(*color))

    def files(view, *params):
        response = owner.files(root, "?view=" + view + "".join("&" + param for param in params))
        return response["total"], {item["relativePath"]: item for item in response["items"]}

    def group(search):
        return owner.series(root, "?search=" + search)["items"][0]["key"]

    first = "Published Parchment Vol.01 Ch.01.cbz"
    later = "Published Parchment Vol.02 Ch.02.cbz"
    no_cover = "Unillustrated Periodical Vol.01.pdf"
    pending = "Pending Signal Ch.01.cbz"
    comic(first, (90, 120, 150))
    comic(pending, (90, 121, 150))
    duplicate = "Pending Signal Ch.01 [Exact Copy].cbz"
    (path / duplicate).write_bytes((path / pending).read_bytes())
    for name in (pending, duplicate):
        os.utime(path / name, (1_650_000_000, 1_650_000_000))
    comic("03.cbz", (90, 122, 150))
    (path / no_cover).write_bytes(b"Unillustrated periodical fixture")
    owner.scan(root)
    parchment = group("Published+Parchment")
    url = f"{LIBRARY_ROOTS}/{root}/series/{parchment}"
    assert files("library", f"seriesKey={parchment}")[0] == 0
    assert first in files("attention", "search=Published+Parchment")[1]
    assert pending in files("association", "search=Pending+Signal")[1]
    ordinary = files("association", "search=Pending+Signal")[1][pending]
    version = f"/api/versions/{root}/files/{ordinary['id']}"
    change = {"contentId": ordinary["contentId"], "revision": 0, "language": "ja",
              "color": "black-and-white", "censorship": "uncensored"}
    owner.request(version, 400, method="PUT", body=change)
    owner.request(version, 204, method="PUT", token=owner.csrf(), body=change)
    pending_files = files("all", "search=Pending+Signal")[1]
    ungrouped = files("all", "search=03.cbz")[1]["03.cbz"]
    verify_bulk_release_tags(owner, root, [pending_files[pending], pending_files[duplicate], ungrouped])
    assert "03.cbz" in files("series", "search=03.cbz")[1]
    assert pending in files("metadata", "search=Pending+Signal")[1]
    owner.request(url + "/details?published=true", 404)

    metadata = {"title": "Published Parchment", "alternateTitle": "Opposite Title", "kind": "manga", "totalChapters": 9}
    owner.request(url + "/metadata", 200, method="PUT", token=owner.csrf(), body=metadata)
    time.sleep(0.02)
    no_cover_url = f"{LIBRARY_ROOTS}/{root}/series/{group('Unillustrated+Periodical')}"
    owner.request(no_cover_url + "/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": "Unillustrated Periodical", "kind": "manga", "status": "HIATUS"})
    recent_url = "/api/library/recently-added"
    Browser(owner.url).request(recent_url, 401)
    recent = json.loads(owner.request(recent_url, 200))
    assert [item["title"] for item in recent[:2]] == ["Unillustrated Periodical", "Published Parchment"]
    assert all(item["title"] != "Pending Signal" for item in recent)
    yomi_series = "/api/yomi/v1/series"
    yomi_latest = yomi_series + "/latest"
    Browser(owner.url).request(yomi_latest, 401)
    owner.request(yomi_latest + "?offset=-1", 400)
    first_latest = json.loads(owner.request(yomi_latest + "?limit=1", 200))
    second_latest = json.loads(owner.request(yomi_latest + "?offset=1&limit=1", 200))
    assert first_latest["total"] == second_latest["total"] >= 2
    assert [item["title"] for item in first_latest["items"] + second_latest["items"]] == [
        "Unillustrated Periodical", "Published Parchment",
    ]
    alias_search = json.loads(owner.request(yomi_series + "?search=opposite+title", 200))
    assert alias_search == second_latest | {"total": 1}
    assert json.loads(owner.request(yomi_series + "?search=Pending+Signal", 200)) == {"total": 0, "items": []}
    original_dates = {item["seriesKey"]: item["addedAt"] for item in recent[:2]}
    added = "?view=library&sort=added"
    owner.request(f"{LIBRARY_ROOTS}/{root}/files?view=all&sort=added", 400)
    owner.request(f"{LIBRARY_ROOTS}/{root}/series?view=all&sort=added", 400)
    assert owner.series(root, added + "&limit=1")["items"][0]["title"] == "Unillustrated Periodical"
    assert owner.files(root, added + "&limit=1")["items"][0]["relativePath"] == no_cover
    for sort, expected in (("added", False), ("oldest-added", True), ("title", True), ("title-desc", False)):
        titles = [item["title"] for item in owner.series(root, f"?view=library&sort={sort}")["items"]]
        # Alphabetical ordering places Published before Unillustrated, as does oldest admission.
        assert (titles.index("Published Parchment") < titles.index("Unillustrated Periodical")) == expected
    for sort, expected in (("added", False), ("oldest-added", True), ("path", True), ("path-desc", False)):
        paths = []
        for offset in range(0, owner.files(root, "?view=library")["total"], 100):
            paths.extend(item["relativePath"] for item in owner.files(root, f"?view=library&sort={sort}&limit=100&offset={offset}")["items"])
        assert (paths.index(first) < paths.index(no_cover)) == expected

    filtered = f"?view=library&seriesKey={parchment}&minTotalChapters=9&maxAvailableChapters=1&availability=missing"
    assert owner.series(root, filtered)["total"] == 0
    declare_chapter(owner, url, "4")
    broad = "?view=library&limit=500&availability=missing"
    no_cover_key = no_cover_url.rsplit("/", 1)[-1]
    cold = owner.series(root, broad)
    assert parchment in {entry["key"] for entry in cold["items"]}
    assert no_cover_key not in {entry["key"] for entry in cold["items"]}
    assert owner.series(root, broad) == cold
    available_paths = {entry["relativePath"] for entry in owner.files(root, broad)["items"]}
    assert first in available_paths and no_cover not in available_paths

    def coverage_rows():
        with closing(sqlite3.connect(data_directory / "organizer.sqlite", timeout=10)) as database:
            return dict(database.execute("""
                SELECT series_key, refreshed_at FROM chapter_availability_summary
                WHERE root_id = UPPER(?) AND series_key IN (?, ?)
                """, (root, parchment, no_cover_key)))

    if data_directory is not None:
        before = coverage_rows()
        assert set(before) == {parchment, no_cover_key}
    assert owner.series(root, filtered)["total"] == 1
    assert owner.series(root, filtered + "&minPagesPerChapter=0.11&maxPagesPerChapter=0.12")["total"] == 1
    assert owner.series(root, filtered + "&minPagesPerChapter=0.12")["total"] == 0
    assert owner.series(root, f"?view=library&seriesKey={parchment}&availability=complete")["total"] == 0
    assert owner.series(root, "?view=library&search=Unillustrated+Periodical&availability=unknown")["total"] == 1
    assert owner.series(root, "?view=library&search=Unillustrated+Periodical&maxPagesPerChapter=500")["total"] == 0
    assert owner.series(root, "?view=library&publicationStatus=hiatus")["items"][0]["title"] == "Unillustrated Periodical"
    assert owner.files(root, "?view=library&publicationStatus=HIATUS")["items"][0]["relativePath"] == no_cover
    assert [item["relativePath"] for item in owner.files(root, filtered + "&minPagesPerChapter=0.11")["items"]] == [first]
    declare_chapter(owner, url, "4", active=False)
    if data_directory is not None:
        assert coverage_rows() == {no_cover_key: before[no_cover_key]}
    assert owner.series(root, filtered)["total"] == 0
    owner.request(f"{LIBRARY_ROOTS}/{root}/series?view=library&minTotalChapters=12&maxTotalChapters=2", 400)
    owner.request(f"{LIBRARY_ROOTS}/{root}/files?view=all&availability=complete", 400)
    owner.request(f"{LIBRARY_ROOTS}/{root}/series?view=library&publicationStatus=invalid", 400)
    owner.request(f"{LIBRARY_ROOTS}/{root}/files?view=all&reading=started", 400)
    published_series = f"?view=library&seriesKey={parchment}"
    assert owner.series(root, published_series + "&reading=not-started")["total"] == 1
    assert owner.series(root, published_series + "&reading=started")["total"] == 0
    assert owner.files(root, f"?view=library&seriesKey={parchment}")["items"][0]["pageCount"] == 1
    chapter_list = json.loads(owner.request(url + "/chapters?published=true", 200))["items"]
    chapter = chapter_list[0]
    assert (chapter["pagesRead"], chapter["pageCount"]) == (0, 1) and not chapter.get("fromVolumeArchive", False)
    progress = {"volume": chapter.get("volume"), "chapter": chapter["chapter"], "completed": True}
    owner.request(url + "/chapter-progress?published=true", 204, method="PUT", token=owner.csrf(), body=progress)
    completed = json.loads(owner.request(url + "/chapters?published=true", 200))["items"][0]
    assert (completed["pagesRead"], completed["pageCount"]) == (1, 1)
    assert owner.series(root, published_series + "&reading=started")["total"] == 1
    assert owner.files(root, published_series + "&reading=started")["items"][0]["relativePath"] == first
    owner.request(url + "/chapter-progress?published=true", 204, method="PUT", token=owner.csrf(),
                  body={**progress, "completed": False})
    assert owner.series(root, published_series + "&reading=not-started")["total"] == 1
    progress_url = f"/api/reader/{chapter['contentId']}/progress"
    cover_open = {"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 0}
    assert json.loads(owner.request(progress_url, 200, method="PUT", token=owner.csrf(), body=cover_open))["revision"] == 0
    assert owner.series(root, published_series + "&reading=not-started")["total"] == 1
    owner.request(progress_url, 200, method="PUT", token=owner.csrf(),
                  body={**cover_open, "updateId": str(uuid4()), "completed": True})
    assert owner.series(root, published_series + "&reading=started")["total"] == 1
    assert owner.series(root, published_series + "&reading=not-started")["total"] == 0
    assert first not in files("attention", "search=Published+Parchment")[1]
    assert first not in files("pending", "search=Published+Parchment")[1]
    assert pending in files("pending", "search=Pending+Signal")[1]
    assert no_cover in files("library", "search=Unillustrated+Periodical")[1]
    assert no_cover in files("cover", "search=Unillustrated+Periodical")[1]
    assert no_cover in files("attention", "search=Unillustrated+Periodical")[1]
    assert files("library", "search=Unillustrated+Periodical")[1][no_cover]["id"] == files("all", "search=Unillustrated+Periodical")[1][no_cover]["id"]

    comic(later, (91, 120, 150))
    os.utime(path / later, (1_600_000_000, 1_600_000_000))
    owner.scan(root)
    pending_by_date = "?view=pending&sort=indexed&limit=1"
    assert owner.files(root, pending_by_date)["items"][0]["relativePath"] == later
    assert owner.series(root, pending_by_date)["items"][0]["key"] == parchment
    pending_key = group("Pending+Signal")
    for sort, parchment_first in (("indexed", True), ("oldest-indexed", False), ("title", False), ("title-desc", True),
                                   ("recent", False), ("oldest-modified", True), ("files", False), ("fewest", True)):
        keys = [item["key"] for item in owner.series(root, f"?view=pending&sort={sort}&limit=100")["items"]]
        assert (keys.index(parchment) < keys.index(pending_key)) == parchment_first, sort
    for sort, parchment_first in (("indexed", True), ("oldest-indexed", False), ("path", False), ("path-desc", True),
                                   ("recent", False), ("oldest-modified", True)):
        paths = list(files("pending", f"sort={sort}", "limit=100")[1])
        assert (paths.index(later) < paths.index(pending)) == parchment_first, sort
    owner.scan(root)
    assert owner.files(root, pending_by_date)["items"][0]["relativePath"] == later
    owner.request(url + "/metadata?published=true", 200, method="PUT", token=owner.csrf(), body={**metadata, "totalChapters": 10})
    assert owner.series(root, added + "&limit=1")["items"][0]["title"] == "Unillustrated Periodical"
    assert json.loads(owner.request(yomi_latest + "?limit=1", 200)) == first_latest
    assert files("library", f"seriesKey={parchment}", "limit=1")[0] == 1
    assert owner.series(root, f"?seriesKey={parchment}&view=library")["items"][0]["fileCount"] == 1
    assert owner.series(root, f"?seriesKey={parchment}&view=attention")["items"][0]["fileCount"] == 1
    total, attention = files("attention", f"seriesKey={parchment}")
    assert total == 1 and set(attention) == {later}
    assert files("metadata", f"seriesKey={parchment}")[0] == 0
    details = json.loads(owner.request(url + "/details?published=true", 200))
    assert details["availableChapters"] == 1 and details["volumes"] == ["1"] and details["metadata"]["totalChapters"] == 10
    chapter = json.loads(owner.request(url + "/chapter-releases?published=true&volume=2&chapter=2", 200))
    assert chapter == []
    assert json.loads(owner.request(url + "/volume-releases?published=true&volume=2", 200)) == []

    release = attention[later]
    confirmation = {"fileId": release["id"], "contentId": release["contentId"]}
    owner.request(url + "/association", 400, method="POST", body=confirmation)
    owner.request(url + "/association", 409, method="POST", token=owner.csrf(), body={**confirmation, "contentId": uuid4().hex})
    owner.request(url + "/association", 204, method="POST", token=owner.csrf(), body=confirmation)
    owner.request(url + "/association", 204, method="POST", token=owner.csrf(), body=confirmation)
    assert owner.files(root, added + "&limit=1")["items"][0]["relativePath"] == later
    assert owner.series(root, added + "&limit=1")["items"][0]["title"] == "Published Parchment"
    assert json.loads(owner.request(yomi_latest + "?limit=1", 200)) == second_latest
    renamed = "Published Parchment Vol.01 Ch.01 [Renamed].cbz"
    (path / first).rename(path / renamed)
    owner.scan(root)
    assert owner.files(root, added + "&limit=1")["items"][0]["relativePath"] == later
    (path / renamed).rename(path / first)
    owner.scan(root)
    recent = json.loads(owner.request(recent_url, 200))
    assert [item["title"] for item in recent[:2]] == ["Unillustrated Periodical", "Published Parchment"]
    assert {item["seriesKey"]: item["addedAt"] for item in recent[:2]} == original_dates
    total, page = files("library", f"seriesKey={parchment}", "limit=1", "offset=1")
    assert total == 2 and page[later]["id"] == release["id"]
    assert page[later]["associationConfirmed"]
    assert files("attention", f"seriesKey={parchment}")[0] == 0
    catalog_url = url + "/chapters?published=true"
    assert json.loads(owner.request(catalog_url + "&search=10", 200))["total"] == 0
    for number in range(3, 11):
        declare_chapter(owner, url, str(number))
    verify_bulk_file_coverage(owner, root, parchment, first, later)
    assert json.loads(owner.request(version, 200))["tags"] == {
        "language": "ja", "color": "black-and-white", "censorship": "uncensored",
        "edition": None, "group": "Batch Fixture", "revision": 2, "sourceType": "unknown",
    }
    chapter_page = json.loads(owner.request(catalog_url + "&offset=2&limit=2", 200))
    assert chapter_page["total"] == 10 and [item["chapter"] for item in chapter_page["items"]] == ["3", "4"]
    assert all(item["missing"] and item["readableFiles"] == 0 and item["contentId"] is None for item in chapter_page["items"])
    owner.request(url + "/chapter-progress", 204, method="PUT", token=owner.csrf(),
                  body={"volume": None, "chapter": "4", "completed": True})
    (chapter_four,) = json.loads(owner.request(catalog_url + "&search=4", 200))["items"]
    assert chapter_four["completed"] and chapter_four["missing"]
    owner.request(url + "/chapter-progress", 404, method="PUT", token=owner.csrf(),
                  body={"volume": None, "chapter": "11", "completed": True})
    owner.request(url + "/edition-volumes", 204, method="PUT", token=owner.csrf(),
                  body={"edition": "Default", "volume": "4", "chapters": ["4", "5"], "contentIds": []})
    volume_chapters = json.loads(owner.request(catalog_url + "&volume=4", 200))["items"]
    assert [item["chapter"] for item in volume_chapters] == ["4", "5"]
    assert volume_chapters[0]["completed"] and all(item["missing"] for item in volume_chapters)
    details = json.loads(owner.request(url + "/details?published=true", 200))
    assert details["readCatalogChapters"] == 1 and "4" in details["volumes"] and "4" not in details["readableVolumes"]
    owner.request(url + "/coverage", 204, method="PUT", token=owner.csrf(), body={
        "contentId": release["contentId"], "chapters": ["2:2", "3:7-8", "3:8a", "3:Extra: Afterword"],
    })
    resolved = json.loads(owner.request(url + f"/coverage?contentId={release['contentId']}", 200))
    assert {(row["volume"], row["chapter"]) for row in resolved} == {
        ("2", "2"), ("3", "7"), ("3", "8"), ("3", "8a"), ("3", "Extra: Afterword"),
    }
    for edition in ("First edition", "Second edition"):
        owner.request(url + "/edition-volumes", 204, method="PUT", token=owner.csrf(),
                      body={"edition": edition, "volume": "3", "chapters": ["7"], "contentIds": []})
    model = url + "/chapter-model"
    labels = json.loads(owner.request(model, 200))["items"]
    first_edition = next(row for row in labels if row["edition"] == "First edition")
    second_edition = next(row for row in labels if row["edition"] == "Second edition")
    extra = next(row for row in labels if row["label"] == "Extra: Afterword")
    assert extra["kind"] == "extra" and extra["releases"] == 1
    assert first_edition["canonicalId"] != second_edition["canonicalId"]
    mapping = {"referenceId": first_edition["id"], "expectedId": first_edition["id"], "canonicalId": extra["id"]}
    owner.request(model, 204, method="PUT", token=owner.csrf(), body=mapping)
    owner.request(model, 409, method="PUT", token=owner.csrf(), body=mapping)
    owner.scan(root)
    after = {row["id"]: row for row in json.loads(owner.request(model, 200))["items"]}
    assert after[first_edition["id"]]["canonicalId"] == extra["id"]
    assert after[second_edition["id"]]["canonicalId"] == second_edition["id"]
    (matched_release,) = json.loads(owner.request(model + f"/{first_edition['id']}/releases?published=true", 200))
    assert matched_release["contentId"] == release["contentId"]
    earlier = next(row for row in labels if row["volume"] == "1" and row["label"] == "1" and row["id"] == row["canonicalId"])
    correction = {"referenceId": earlier["id"], "expectedId": earlier["canonicalId"], "canonicalId": extra["id"]}
    owner.request(model, 409, method="PUT", token=owner.csrf(), body=correction)
    impact = json.loads(owner.request(model + "/preview", 200, method="POST", token=owner.csrf(), body=correction))
    owner.request(model, 204, method="PUT", token=owner.csrf(), body={**correction, "revision": impact["revision"]})
    mapped_releases = json.loads(owner.request(url + "/chapter-releases?published=true&volume=1&chapter=1", 200))
    assert {row["relativePath"] for row in mapped_releases} == {first, later}
    mapped_chapters = json.loads(owner.request(catalog_url + "&availability=multiple", 200))["items"]
    canonical = [chapter for chapter in mapped_chapters if chapter.get("chapterId") == extra["id"]]
    assert len(canonical) == 1 and canonical[0]["chapter"] == "Extra: Afterword" and canonical[0]["readableFiles"] == 2, mapped_chapters
    aliases = json.loads(owner.request(catalog_url + "&volume=1&search=1&availability=multiple", 200))["items"]
    assert any(chapter["chapter"] == "1" and chapter["chapterId"] == extra["id"] and chapter["readableFiles"] == 2 for chapter in aliases), aliases
    owner.request(url + "/chapter-progress?published=true", 204, method="PUT", token=owner.csrf(),
                  body={"volume": "1", "chapter": "1", "completed": True})
    assert next(row for row in json.loads(owner.request(model, 200))["items"] if row["id"] == extra["id"])["completed"]
    verify_file_association(owner, root, path, pending, ordinary, parchment, version)


def verify_intake_file_split(owner, root, path):
    kept = path / "Split Fixture Vol.01.pdf"
    outlier = path / "Split Fixture Vol.02.pdf"
    alias = path / "Different Proposed Group Vol.01.pdf"
    kept.write_bytes(b"Split fixture keep")
    outlier.write_bytes(b"Split fixture outlier")
    alias.write_bytes(kept.read_bytes())
    owner.scan(root)
    (group,) = owner.series(root, "?search=Split+Fixture")["items"]
    group_url = f"{LIBRARY_ROOTS}/{root}/series/{group['key']}"
    before = {file["relativePath"]: file for file in owner.files(root, f"?seriesKey={group['key']}")["items"]}
    assert len(before) == 2
    owner.request(group_url + "/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": "Assigned Split Fixture", "kind": "manga"})
    (proposed,) = owner.series(root, "?search=Different+Proposed+Group")["items"]
    proposed_url = f"{LIBRARY_ROOTS}/{root}/series/{proposed['key']}"
    assert json.loads(owner.request(proposed_url + "/details", 200))["metadata"] is None
    owner.request(proposed_url + "/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": "Reviewed Different Group", "kind": "manga"})
    assert json.loads(owner.request(group_url + "/details", 200))["metadata"]["title"] == "Assigned Split Fixture"
    assert owner.files(root, f"?seriesKey={proposed['key']}&view=library")["total"] == 0

    split_url = group_url + "/split-file"
    file = before[outlier.name]
    change = {"fileId": file["id"], "contentId": file["contentId"]}
    owner.request(split_url, 400, method="POST", body=change)
    owner.request(split_url, 409, method="POST", token=owner.csrf(), body={**change, "contentId": uuid4().hex})
    keeper = before[kept.name]
    owner.request(split_url, 409, method="POST", token=owner.csrf(),
                  body={"fileId": keeper["id"], "contentId": keeper["contentId"]})
    owner.request(split_url, 204, method="POST", token=owner.csrf(), body=change)
    owner.request(split_url, 409, method="POST", token=owner.csrf(), body=change)

    def assert_split():
        (split,) = owner.files(root, "?search=Split+Fixture+Vol.02.pdf")["items"]
        assert split["seriesKey"] != group["key"] and split["id"] == file["id"]
        assert split["contentId"] == file["contentId"] and not split["associationConfirmed"]
        assert owner.files(root, f"?seriesKey={group['key']}&view=library")["total"] >= 1
        assert owner.files(root, f"?seriesKey={split['seriesKey']}&view=library")["total"] == 0
        assert outlier.read_bytes() == b"Split fixture outlier"
        return split["seriesKey"]

    key = assert_split()
    owner.scan(root)
    assert assert_split() == key
    outlier.write_bytes(b"New archive at previously split path")
    owner.scan(root)
    (replacement,) = owner.files(root, "?search=Split+Fixture+Vol.02.pdf")["items"]
    assert replacement["seriesKey"] == group["key"] and replacement["contentId"] != file["contentId"]
    assert not replacement["associationConfirmed"]
    for entry in (kept, outlier, alias):
        entry.unlink()
    owner.scan(root)


def verify_numbered_and_manual_intake_groups(owner, root, path):
    releases = [
        "[Grove (North Smith)] Paper Lantern 1 (x3200) [Owl Press].pdf",
        "[Grove (North Smith)] Paper Lantern 2 (x3200) [Alternate Press].pdf",
        "[North Smith] Paper Lantern 8.pdf",
        "[South Smith] Paper Lantern 3.pdf",
        "Frost Path 1.pdf",
        "Frost Path 2.pdf",
    ]
    for index, name in enumerate(releases):
        (path / name).write_text(f"Disposable release {index}")
    owner.scan(root)
    inferred = {file["relativePath"]: file for file in owner.files(root, "?search=Paper+Lantern")["items"]}
    selected = [inferred[name] for name in releases[:3]]
    key = selected[0]["seriesKey"]
    assert {file["seriesKey"] for file in selected} == {key}
    assert [file["chapter"] for file in selected] == ["1", "2", "8"]
    assert all(file["seriesTitle"] == "Paper Lantern" and not file["associationConfirmed"] for file in selected)
    assert inferred[releases[3]]["seriesKey"] == key and inferred[releases[3]]["chapter"] is None
    assert owner.files(root, "?view=library&search=Paper+Lantern")["total"] == 0

    manual = owner.files(root, "?search=Frost+Path")["items"]
    keys = [file["seriesKey"] for file in manual]
    assert len(set(keys)) == 2
    change = {"seriesKeys": keys, "title": "Frost Path"}
    route = f"{LIBRARY_ROOTS}/{root}/group-series"
    owner.request(route, 400, method="POST", body=change)
    owner.request(route, 409, method="POST", token=owner.csrf(), body={**change, "seriesKeys": [keys[0], sha256(b"stale").hexdigest()]})
    owner.request(route, 204, method="POST", token=owner.csrf(), body=change)
    (group,) = owner.series(root, "?search=Frost+Path")["items"]
    assert group["fileCount"] == 2 and not group["hasMetadata"]
    owner.scan(root)
    files = owner.files(root, "?seriesKey=" + group["key"])["items"]
    assert [file["chapter"] for file in files] == ["1", "2"] and all(not file["associationConfirmed"] for file in files)
    metadata = f"{LIBRARY_ROOTS}/{root}/series/{group['key']}/metadata"
    local_tags = [{"name": "Winter", "spoiler": False}, {"name": "Frozen clue", "spoiler": True}]
    owner.request(metadata, 200, method="PUT", token=owner.csrf(),
                  body={"title": "Frost Path", "kind": "doujin", "tags": local_tags})
    (published,) = owner.series(root, "?view=library&search=Frost+Path")["items"]
    assert published["fileCount"] == 2 and "aniList" not in published

    late = "Frost Path 3.pdf"
    (path / late).write_text("Late unlinked chapter")
    releases.append(late)
    owner.scan(root)
    (late_file,) = owner.files(root, "?search=Frost+Path+3")["items"]
    owner.request(route, 204, method="POST", token=owner.csrf(), body={
        "seriesKeys": [group["key"], late_file["seriesKey"]], "targetSeriesKey": group["key"], "confirm": True,
    })
    appended = owner.files(root, "?view=library&seriesKey=" + group["key"])["items"]
    assert [file["chapter"] for file in appended] == ["1", "2", "3"]
    details = json.loads(owner.request(metadata.rsplit("/", 1)[0] + "/details?published=true", 200))["metadata"]
    assert details["kind"] == "doujin" and details["tags"] == local_tags
    tags = json.loads(owner.request(f"{LIBRARY_ROOTS}/{root}/tags", 200))
    assert "Winter" in tags and "Frozen clue" not in tags
    assert owner.series(root, "?view=library&search=Frost+Path&includeTag=winter")["total"] == 1
    owner.request(route, 409, method="POST", token=owner.csrf(),
                  body={"seriesKeys": [group["key"], key], "title": "New title"})
    for name in releases:
        (path / name).unlink()
    owner.scan(root)


def verify_group_numbering_review(owner, root, path):
    cases = [
        ("Eastern Lights City Lanterns",
         ["[Circle] Eastern Lights City Lanterns [English].pdf", "[Circle] Eastern Lights 2 City Lanterns 2 [English].pdf"],
         {"[Circle] Eastern Lights City Lanterns [English].pdf": "1", "[Circle] Eastern Lights 2 City Lanterns 2 [English].pdf": "2"}),
        ("Journal of the Bay",
         [f"[Circle] Journal of the Bay {number} (x3200).pdf" for number in range(1, 7)]
         + ["[Circle] Journal of the Bay 7 At the Harbor - Part One (x3200).pdf",
            "[Circle] Journal of the Bay 8 At the Harbor - Part Two (x3200).pdf"],
         {"[Circle] Journal of the Bay 7 At the Harbor - Part One (x3200).pdf": "7",
          "[Circle] Journal of the Bay 8 At the Harbor - Part Two (x3200).pdf": "8"}),
    ]
    route = f"{LIBRARY_ROOTS}/{root}/group-series"
    range_file, bundle_file, volume_file, blank_file = (
        f"Grouping Coverage Fixture {suffix}.pdf" for suffix in ("Range", "Bundle", "Complete", "Unassigned"))
    coverage_files = [range_file, bundle_file, volume_file, blank_file]
    files = [name for _, names, _ in cases for name in names] + coverage_files
    for name in files:
        (path / name).write_bytes(name.encode())
    owner.scan(root)

    def inventory(title):
        query = urlencode({"search": title.split()[0], "includeCoverage": "true", "view": "all"})
        return {row["relativePath"]: row for row in owner.files(root, "?" + query)["items"]}

    for title, names, expected in cases:
        indexed = inventory(title)
        snapshots = [indexed[name] for name in names]
        reviewed = [{"fileId": row["id"], "contentId": row["contentId"], "seriesKey": row["seriesKey"]} for row in snapshots]
        group = {"seriesKeys": list(dict.fromkeys(row["seriesKey"] for row in reviewed)), "reviewFiles": reviewed, "title": title}
        before = {name: indexed[name]["chapter"] for name in names}
        preview = json.loads(owner.request(route, 200, method="POST", token=owner.csrf(), body={**group, "previewNumbering": True}))
        assert {row["path"]: row["chapter"] for row in preview} == expected, preview
        assert all(row["volume"] is None and row["inferred"] == (row["chapter"] == "1") for row in preview)
        after_preview = inventory(title)
        assert {name: after_preview[name]["chapter"] for name in names} == before
        edits = [{key: row[key] for key in ("fileId", "revision", "volume", "chapter")} for row in preview]
        stale = [{**edits[0], "revision": "0" * 64}, *edits[1:]]
        owner.request(route, 409, method="POST", token=owner.csrf(), body={**group, "numbering": stale})
        if title == "Eastern Lights City Lanterns":
            # Grouping without applying proposed numbering must never turn
            # the guessed first release into local evidence.
            owner.request(route, 204, method="POST", token=owner.csrf(), body={**group, "numbering": []})
            key = inventory(title)[names[0]]["seriesKey"]
            query = urlencode({"seriesKey": key, "view": "all", "includeCoverage": "true", "suggestCoverage": "true"})
            grouped = {row["relativePath"]: row for row in owner.files(root, "?" + query)["items"]}
            first = grouped[names[0]]["coverage"]
            assert first["chapters"] == [] and first["evidence"]["chapters"] == [], first
            assert first["suggestion"]["chapters"] == ["1"], first
            # Apply explicitly reviewed proposals through the coverage API,
            # using current revisions after the group change.
            edits = [{"fileId": row["id"], "contentId": row["contentId"], "seriesKey": key,
                      "revision": row["coverage"]["revision"], "chapters": row["coverage"]["suggestion"]["chapters"],
                      "volume": None} for row in grouped.values() if row["coverage"].get("suggestion")]
            owner.request(f"{LIBRARY_ROOTS}/{root}/file-coverage", 204, method="PUT", token=owner.csrf(), body={"changes": edits})
        elif title == "Journal of the Bay":
            owner.request(route, 204, method="POST", token=owner.csrf(), body={**group, "numbering": []})
            key = inventory(title)[names[0]]["seriesKey"]
            suggestion_query = urlencode({"seriesKey": key, "view": "all", "includeCoverage": "true", "suggestCoverage": "true"})
            suggested = [row for row in owner.files(root, "?" + suggestion_query)["items"] if row["coverage"].get("suggestion")]
            assert {row["relativePath"]: row["coverage"]["suggestion"]["chapters"][0] for row in suggested} == expected
            edits = [{"fileId": row["id"], "contentId": row["contentId"], "seriesKey": key,
                      "revision": row["coverage"]["revision"], "chapters": row["coverage"]["suggestion"]["chapters"],
                      "volume": "02" if row["coverage"]["suggestion"]["chapters"] == ["8"] else None} for row in suggested]
            owner.request(f"{LIBRARY_ROOTS}/{root}/file-coverage", 204, method="PUT", token=owner.csrf(), body={"changes": edits})
        else:
            owner.request(route, 204, method="POST", token=owner.csrf(), body={**group, "numbering": edits})

    indexed = inventory("Grouping")
    reviewed = [{"fileId": indexed[name]["id"], "contentId": indexed[name]["contentId"], "seriesKey": indexed[name]["seriesKey"]}
                for name in coverage_files]
    group = {"seriesKeys": [row["seriesKey"] for row in reviewed], "reviewFiles": reviewed, "title": "Grouping Coverage Fixture"}
    preview = json.loads(owner.request(route, 200, method="POST", token=owner.csrf(), body={**group, "previewNumbering": True}))
    proposed = {row["path"]: {"fileId": row["fileId"], "revision": row["revision"]} for row in preview}
    numbering = [
        {**proposed[range_file], "volume": "02", "chapters": ["4-6, 5.5"]},
        {**proposed[bundle_file], "chapters": ["Vol.1 Ch.1-2 + Vol.2 Ch.3-4", "2:Extra: Afterword"]},
        {**proposed[volume_file], "volume": "03", "chapters": []},
        {**proposed[blank_file], "volume": "", "chapters": []},
    ]
    bad = [*numbering[:-1], {**numbering[-1], "chapters": ["bad range !!!"]}]
    owner.request(route, 400, method="POST", token=owner.csrf(), body={**group, "numbering": bad})
    assert {row["seriesKey"] for row in inventory("Grouping").values()} == set(group["seriesKeys"])
    owner.request(route, 204, method="POST", token=owner.csrf(), body={**group, "numbering": numbering})

    owner.scan(root)
    grouped = inventory("Grouping")
    assert len({grouped[name]["seriesKey"] for name in coverage_files}) == 1
    assert grouped[range_file]["coverage"]["volume"] == "2"
    assert set(grouped[range_file]["coverage"]["chapters"]) == {"4", "5", "5.5", "6"}
    bundle = grouped[bundle_file]["coverage"]
    assert bundle["multipleVolumes"] and set(bundle["chapters"]) == {"1:1", "1:2", "2:3", "2:4", "2:Extra: Afterword"}, bundle
    assert grouped[volume_file]["coverage"]["volume"] == "3" and grouped[volume_file]["coverage"]["chapters"] == []
    assert grouped[blank_file]["coverage"]["volume"] is None and grouped[blank_file]["coverage"]["chapters"] == []
    for title, names, expected in cases:
        indexed = inventory(title)
        assert len({indexed[name]["seriesKey"] for name in names}) == 1
        for i, name in enumerate(names):
            coverage = indexed[name]["coverage"]
            assert coverage["chapters"] == [expected[name] if name in expected else str(i + 1)], indexed[name]
            if title == "Journal of the Bay" and expected.get(name) == "8":
                assert coverage["volume"] == "2"
    for name in files:
        (path / name).unlink()
    owner.scan(root)


def verify_intake_folder_bulk_tags(owner, root, path):
    counts = {"Parent A": 52, "Parent B": 2}
    name = "Folder Tags Fixture"
    for directory, count in counts.items():
        (path / directory).mkdir()
        for number in range(count):
            archive = path / directory / f"{name} Ch.{number + 1:03}.pdf"
            archive.write_bytes(f"{directory} fixture {number}".encode())

    owner.scan(root)
    (series,) = owner.series(root, "?view=all&search=Folder+Tags+Fixture")["items"]
    folders_url = f"{LIBRARY_ROOTS}/{root}/series/{series['key']}/release-folders"
    Browser(owner.url).request(folders_url, 401)
    assert json.loads(owner.request(folders_url + "?view=library", 200)) == []
    folders = json.loads(owner.request(folders_url + "?view=all", 200))
    assert {folder["directory"]: len(folder["fileIds"]) for folder in folders} == counts
    all_ids = set(id for folder in folders for id in folder["fileIds"])
    assert len(all_ids) == 54
    page_url = "?view=all&seriesKey=" + series["key"]
    first = owner.files(root, page_url)
    last = owner.files(root, page_url + "&offset=50")
    assert len(first["items"]) == 50 and len(last["items"]) == 4
    assert {file["id"] for file in first["items"] + last["items"]} == all_ids

    ids = folders[0]["fileIds"]
    versions = f"/api/versions/{root}"
    selection = {"fileIds": ids}
    preview = json.loads(owner.request(versions + "/batch-preview", 200, method="POST", token=owner.csrf(), body=selection))
    assert len(preview) == 52 and all(row["relativePath"].startswith("Parent A/") for row in preview)
    targets = [{"fileId": row["fileId"], "contentId": row["contentId"], "relativePath": row["relativePath"],
                "revision": row["tags"]["revision"]} for row in preview]
    owner.request(versions + "/batch", 204, method="PUT", token=owner.csrf(),
                  body={"targets": targets, "field": "language", "value": "en"})
    after = json.loads(owner.request(versions + "/batch-preview", 200, method="POST", token=owner.csrf(),
                                     body={"fileIds": ids + folders[1]["fileIds"]}))
    assert all(row["tags"]["language"] == ("en" if row["fileId"] in ids else None) for row in after)
    owner.request(f"{LIBRARY_ROOTS}/{root}/series/{series['key']}/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": name, "kind": "manga"})
    published_folders = json.loads(owner.request(folders_url + "?view=library", 200))
    assert published_folders == folders
    assert json.loads(owner.request(folders_url + "?view=library&volume=10", 200)) == []
    for directory in counts:
        folder = path / directory
        for file in folder.iterdir():
            file.unlink()
        folder.rmdir()
    owner.scan(root)


def verify_bulk_release_tags(owner, root, files):
    url = f"/api/versions/{root}"
    selection = {"fileIds": [item["id"] for item in files]}
    owner.request(url + "/batch-preview", 400, method="POST", body=selection)
    owner.request(url + "/batch-preview", 400, method="POST", token=owner.csrf(),
                  body={"fileIds": [files[0]["id"], files[0]["id"].upper()]})
    owner.request(url + "/batch-preview", 409, method="POST", token=owner.csrf(),
                  body={"fileIds": [files[0]["id"], uuid4().hex]})

    def preview():
        return json.loads(owner.request(url + "/batch-preview", 200, method="POST", token=owner.csrf(), body=selection))

    def targets(rows):
        return [{"fileId": row["fileId"], "contentId": row["contentId"], "relativePath": row["relativePath"],
                 "revision": row["tags"]["revision"]} for row in rows]

    original = preview()
    assert [row["fileId"] for row in original] == selection["fileIds"]
    assert original[0]["tags"] == original[1]["tags"] and original[2]["tags"]["revision"] == 0
    batch = {"field": "group", "value": "Batch Fixture", "targets": targets(original)}
    owner.request(url + "/batch", 400, method="PUT", body=batch)
    owner.request(url + "/batch", 400, method="PUT", token=owner.csrf(), body={**batch, "field": "unsupported"})
    moved = [*batch["targets"][:-1], {**batch["targets"][-1], "relativePath": "different.cbz"}]
    owner.request(url + "/batch", 409, method="PUT", token=owner.csrf(), body={**batch, "targets": moved})
    assert preview() == original

    last = original[-1]
    owner.request(url + "/files/" + last["fileId"], 204, method="PUT", token=owner.csrf(),
                  body={**last["tags"], "contentId": last["contentId"], "edition": "Concurrent edition"})
    owner.request(url + "/batch", 409, method="PUT", token=owner.csrf(), body=batch)
    current = preview()
    assert current[:2] == original[:2] and current[-1]["tags"]["edition"] == "Concurrent edition"
    owner.request(url + "/batch", 204, method="PUT", token=owner.csrf(), body={**batch, "targets": targets(current)})
    corrected = preview()
    for before, after in zip(current, corrected):
        assert after["tags"] == {**before["tags"], "group": "Batch Fixture", "revision": before["tags"]["revision"] + 1}
    owner.request(url + "/batch", 204, method="PUT", token=owner.csrf(),
                  body={"field": "edition", "value": None, "targets": targets(corrected[2:])})
    assert preview()[-1]["tags"]["edition"] is None


def verify_file_association(owner, root, path, pending, ordinary, target_key, version):
    endpoint = "/api/file-associations"
    Browser(owner.url).request(endpoint + "/series", 401)
    target_list = json.loads(owner.request(endpoint + "/series?search=opposite&limit=1", 200))
    assert target_list["total"] == 1
    (target,) = target_list["items"]
    assert target["title"] == "Published Parchment" and target["alternateTitle"] == "Opposite Title"
    assert owner.files(root, "?view=unassociated&search=Pending+Signal")["total"] == 2
    published = f"?view=library&seriesKey={target_key}"
    expected = {"contentId": ordinary["contentId"], "seriesKey": ordinary["seriesKey"], "metadataId": target["id"]}
    url = f"{endpoint}/{root}/files/{ordinary['id']}"
    owner.request(url + "/preview", 400, method="POST", body=expected)
    owner.request(url + "/preview", 409, method="POST", token=owner.csrf(), body={**expected, "contentId": uuid4().hex})
    preview = json.loads(owner.request(url + "/preview", 200, method="POST", token=owner.csrf(), body=expected))
    assert preview["count"] == 2 and preview["locations"][0]["relativePath"] == pending and preview["currentTitle"] is None
    assert preview["seriesKey"] == target_key and preview["seriesKey"] != ordinary["seriesKey"]
    owner.request(url, 400, method="PUT", body={**expected, "revision": preview["revision"]})

    data = (path / pending).read_bytes()
    late = path / "Unrelated late alias.cbz"
    late.write_bytes(data)
    owner.scan(root)
    owner.request(url, 409, method="PUT", token=owner.csrf(), body={**expected, "revision": preview["revision"]})
    assert owner.files(root, published)["total"] == 2
    current = json.loads(owner.request(url + "/preview", 200, method="POST", token=owner.csrf(), body=expected))
    assert current["count"] == 3 and current["target"]["id"] == target["id"]

    book = f"/api/reader/{ordinary['contentId']}"
    progress = json.loads(owner.request(book + "/progress", 200, method="PUT", token=owner.csrf(),
                                       body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 0, "completed": True}))
    owner.request(url, 204, method="PUT", token=owner.csrf(), body={**expected, "revision": current["revision"]})
    assert owner.files(root, published)["total"] == 5
    assert owner.files(root, "?view=unassociated&search=Pending+Signal")["total"] == 0
    tags = json.loads(owner.request(version, 200))["tags"]
    assert tags["group"] == "Batch Fixture"
    assert json.loads(owner.request(book, 200))["progress"] == progress
    assert late.read_bytes() == data and (path / pending).read_bytes() == data

    renamed = late.with_name("Relocated archive without its series name.cbz")
    late.rename(renamed)
    owner.scan(root)
    (restored,) = owner.files(root, published + "&search=Relocated+archive")["items"]
    assert restored["contentId"] == ordinary["contentId"] and restored["associationConfirmed"]
    assert json.loads(owner.request(book, 200))["progress"] == progress


def verify_maintenance(owner):
    url = "/api/maintenance"
    roots = owner.roots()
    root, file = next((item, file) for item in roots if item["kind"] in {"library", "both"}
                      for file in owner.files(item["id"], "?limit=100")["items"] if file["hasCover"])
    cover = f"{LIBRARY_ROOTS}/{root['id']}/files/{file['id']}/cover"
    original_cover = owner.request(cover, 200)
    inventory = owner.files(root["id"], "?limit=100")
    owner.request(url + "/artwork-cache/clear", 400, method="POST")
    cleared = json.loads(owner.request(url + "/artwork-cache/clear", 200, method="POST", token=owner.csrf()))
    assert cleared["images"] > 0 and cleared["imageBytes"] > 0
    owner.request(cover, 404)
    after = owner.files(root["id"], "?limit=100")
    assert [(item["id"], item["sha256"]) for item in inventory["items"]] == [(item["id"], item["sha256"]) for item in after["items"]]

    def wait(ids):
        for _ in range(100):
            current = {item["id"]: item["state"] for item in owner.roots() if item["id"] in ids}
            if len(current) == len(ids) and not any(state in {"queued", "scanning"} for state in current.values()):
                return
            time.sleep(0.1)
        raise AssertionError("Maintenance scans did not finish")

    missing = str(uuid4())
    selection = {"rootIds": [root["id"], root["id"], missing]}
    owner.request(url + "/scans", 400, method="POST", body=selection)
    body = owner.request(url + "/scans", 202, method="POST", token=owner.csrf(), body=selection)
    assert json.loads(body) == [{"rootId": root["id"], "state": "queued"}, {"rootId": missing, "state": "missing"}]
    wait({root["id"]})
    assert owner.request(cover, 200) == original_cover
    all_scans = json.loads(owner.request(url + "/scans", 202, method="POST", token=owner.csrf(), body={"allLibraries": True}))
    library_ids = {item["id"] for item in roots if item["kind"] in {"library", "both"}}
    assert {result["rootId"] for result in all_scans} == library_ids
    wait(library_ids)
    reset_preview = json.loads(owner.request(url + "/resets/preview", 200, method="POST", token=owner.csrf(),
                                             body={"level": "progress"}))
    assert any(item["count"] for item in reset_preview["affected"])
    reset = json.loads(owner.request(url + "/resets/apply", 200, method="POST", token=owner.csrf(), body={
        "token": reset_preview["token"], "confirmation": reset_preview["confirmation"],
    }))
    assert reset["level"] == "progress" and reset["backupDirectory"]


def verify_web_paths(browser, html):
    root, series, content = str(uuid4()), uuid4().hex + uuid4().hex, uuid4().hex
    series_key = f"{root}/{series}"
    file_path = f"/read/{content}"
    duplicate_path = f"/tools/duplicates/{series_key}"
    for path in (
        "/settings", "/settings/", "/library", "/intake", "/collections",
        f"/series/{series_key}", f"/series/{series_key}/linked", f"/intake/{series_key}",
        file_path, f"{file_path}/intake?file={uuid4().hex}",
        f"{file_path}/series/{series_key}?chapter=2&atEnding=true",
        f"{file_path}/intake/{series_key}?volume=1&doNotTrack=true",
        "/tools", "/tools/maintenance", "/tools/metadata", "/tools/organize",
        f"/tools/organize/{root}", f"/tools/organize/{series_key}", "/tools/versions",
        f"/tools/versions/{series_key}", "/tools/releases", f"/tools/releases/{series_key}", "/tools/duplicates", duplicate_path,
        f"{duplicate_path}/{uuid4().hex}", f"{duplicate_path}/folders", f"{duplicate_path}/overlaps",
    ):
        assert browser.request(path, 200).decode() == html, path
        assert browser.headers.get_content_type() == "text/html", path
    browser.request("/settings", 200, method="HEAD")
    for path in (
        "/api/unknown", "/assets/missing.js", "/assets/missing", "/unrecognized",
        f"/read/{'x' * 32}", f"/intake/{series_key}/linked", f"{duplicate_path}/missing",
    ):
        browser.request(path, 404)


def assert_root_snapshot_preserved(before, after):
    # Root configuration, scan state, revisions, inventory and ordering must
    # survive unchanged. Metadata lookup progress is a live worker projection,
    # not a frozen root setting; it can advance between clients or on restart.
    assert len(after) == len(before), (before, after)
    for previous, current in zip(before, after):
        previous_settings = {k: v for k, v in previous.items() if k != "metadataProgress"}
        current_settings = {k: v for k, v in current.items() if k != "metadataProgress"}
        assert current_settings == previous_settings, (
            "root persisted fields changed",
            {k: (previous_settings.get(k), current_settings.get(k))
             for k in previous_settings.keys() | current_settings.keys()
             if k not in previous_settings or k not in current_settings
             or previous_settings[k] != current_settings[k]})
        old, new = previous.get("metadataProgress"), current.get("metadataProgress")
        if old is None or new is None:
            assert old == new, ("metadata lookup cohort changed", old, new)
            continue
        assert old["total"] == new["total"], ("metadata lookup cohort changed", old, new)
        assert 0 <= old["completed"] <= new["completed"] <= new["total"], (
            "metadata lookup progress regressed", old, new)
        assert 0 <= old.get("failed", 0) <= old["completed"], old
        assert 0 <= new.get("failed", 0) <= new["completed"], new
        if old != new:
            print(f"Root {current['id']} metadata lookup progress advanced: {old} -> {new}", flush=True)


def verify_appearance_contention(first, second, data_directory):
    """Disjoint appearance updates must commit, even under short read contention."""
    endpoint = "/api/appearance"
    before = json.loads(first.request(endpoint, 200))
    tokens = first.csrf(), second.csrf()
    gate = threading.Barrier(3)

    def update(browser, token, change):
        gate.wait(timeout=5)
        return json.loads(browser.request(endpoint, 200, method="PUT", token=token, body=change))

    def submit(executor):
        theme = executor.submit(update, first, tokens[0], {"theme": "ink"})
        accent = executor.submit(update, second, tokens[1], {"accent": "coral"})
        gate.wait(timeout=5)
        return theme, accent

    with ThreadPoolExecutor(max_workers=2) as executor:
        if data_directory is not None:
            # Native runs can hold an actual read transaction on the same
            # database. In rollback-journal mode this prevents a writer
            # from committing until the reader is released. WAL also
            # exercises independent concurrent readers/writers safely.
            with closing(sqlite3.connect(data_directory / "organizer.sqlite")) as reader:
                reader.execute("BEGIN")
                assert reader.execute("SELECT theme, accent FROM library_settings WHERE singleton = 1").fetchone() == (
                    before["theme"], before["accent"])
                try:
                    theme, accent = submit(executor)
                    # Give both authenticated requests a contention window;
                    # no timing-dependent pass criterion or client retry.
                    time.sleep(0.25)
                finally:
                    reader.rollback()
        else:
            # Non-root Docker does not expose its private data directory.
            theme, accent = submit(executor)
        assert theme.result()["theme"] == "ink"
        assert accent.result()["accent"] == "coral"

    assert json.loads(first.request(endpoint, 200)) == {"theme": "ink", "accent": "coral"}
    assert json.loads(first.request(endpoint, 200, method="PUT", token=first.csrf(), body=before)) == before
    assert json.loads(second.request(endpoint, 200)) == before


def smoke(start, media, *, readonly=False, data_directory=None):
    password = uuid4().hex
    with start(password) as url:
        wait_for_server(url)
        first, second = Browser(url), Browser(url)
        html = first.request("/", 200).decode()
        assert "<title>Yomifold Server</title>" in html
        assert '<link rel="icon" type="image/svg+xml" href="/yomifold.svg"' in html
        assert b"<title>Yomifold</title>" in first.request("/yomifold.svg", 200)
        verify_web_paths(first, html)
        (script,) = re.findall(r'<script[^>]+src="([^"]+)"', html)
        assert first.request(script, 200)
        (stylesheet,) = re.findall(r'<link[^>]+rel="stylesheet"[^>]+href="([^"]+)"', html)
        assert first.request(stylesheet, 200)
        assert first.headers.get_content_type() == "text/css"
        first.request("/api/server", 401)
        appearance_url = "/api/appearance"
        default_appearance = {"theme": "yomi", "accent": "default"}
        assert json.loads(first.request("/healthz", 200)) == {"status": "ok"}
        assert first.headers["Cache-Control"] == "no-store"
        appearance_revision = first.headers["X-Yomifold-Appearance-Revision"]
        assert appearance_revision
        assert json.loads(first.request(appearance_url, 200)) == default_appearance
        first.request(appearance_url, 401, method="PUT", body={"theme": "ink"})
        first.request("/api/updates", 401)
        first.request(LIBRARY_ROOTS, 401)
        first.request(f"{LIBRARY_ROOTS}/scan-status", 401)
        first.request(f"{LIBRARY_ROOTS}/{uuid4()}/series", 401)
        first.request("/api/library/folders", 401)
        first.request("/api/maintenance/artwork-cache/clear", 401, method="POST")
        first.request("/api/session", 400, method="POST", body={"password": password})
        first.sign_in(uuid4().hex, 401)
        first.sign_in(password)
        (session,) = first.headers.get_all("Set-Cookie")
        assert session.startswith("MangaOrganizer.Session.") and "; httponly" in session.lower()
        server_id = first.server_id()
        updates = json.loads(first.request("/api/updates", 200))
        assert updates["channel"] == "stable" and updates["method"] in {"portable", "installer", "container"}
        if readonly:
            assert updates["method"] == "container" and not updates["canInstall"]
        first.request("/api/updates/channel", 400, method="PUT", body={"channel": "prerelease"})
        first.request("/api/updates/channel", 400, method="PUT", token=first.csrf(), body={"channel": "unknown"})
        first.request("/api/updates/channel", 204, method="PUT", token=first.csrf(), body={"channel": "prerelease"})
        assert json.loads(first.request("/api/updates", 200))["channel"] == "prerelease"
        first.request("/api/updates/channel", 204, method="PUT", token=first.csrf(), body={"channel": "stable"})
        first.request("/api/updates/install", 400, method="POST", token=first.csrf(), body={"tag": "../invalid"})
        if readonly:
            first.request("/api/updates/install", 409, method="POST", token=first.csrf(), body={"tag": "v10.0.0"})
        second.request("/api/server", 401)
        second.sign_in(password)
        assert second.server_id() == server_id
        first.request(appearance_url, 400, method="PUT", body={"theme": "ink"})
        for invalid in ({}, {"theme": "unknown"}, {"theme": "paper", "accent": "unknown"}):
            first.request(appearance_url, 400, method="PUT", token=first.csrf(), body=invalid)
        first.request("/healthz", 200)
        assert first.headers["X-Yomifold-Appearance-Revision"] == appearance_revision
        assert json.loads(second.request(appearance_url, 200)) == default_appearance
        got = first.request(appearance_url, 200, method="PUT", token=first.csrf(), body={"theme": "paper"})
        assert json.loads(got) == {"theme": "paper", "accent": "default"}
        second.request("/healthz", 200)
        theme_revision = second.headers["X-Yomifold-Appearance-Revision"]
        assert theme_revision and theme_revision != appearance_revision
        got = second.request(appearance_url, 200, method="PUT", token=second.csrf(), body={"accent": "mint"})
        saved_appearance = {"theme": "paper", "accent": "mint"}
        assert json.loads(got) == saved_appearance
        assert json.loads(first.request(appearance_url, 200)) == saved_appearance
        first.request("/healthz", 200)
        accent_revision = first.headers["X-Yomifold-Appearance-Revision"]
        assert accent_revision and accent_revision != theme_revision
        second.request("/healthz", 200)
        assert second.headers["X-Yomifold-Appearance-Revision"] == accent_revision
        verify_appearance_contention(first, second, data_directory)
        scan_library(first, media)
        verify_file_identity(first, media)
        roots = verify_folder_settings(first, media, data_directory)
        verify_reader(first, second, roots[-1]["id"], media / "intake")
        verify_reader_formats(first, roots[-1]["id"], media / "intake")
        verify_volume_chapters(first, roots[-1]["id"], media / "intake")
        verify_numeric_chapter_subtitles(first, roots[-1]["id"], media / "intake")
        verify_intake_coverage_roundtrip(first, roots[-1]["id"], media / "intake")
        from t02_audit_fixtures import verify_audit_fixtures
        timed_check("verify_audit_fixtures", verify_audit_fixtures, first, roots[-1]["id"], media / "intake",
                    synthetic_png, LIBRARY_ROOTS)
        verify_catalog_visibility(first, roots[-1]["id"], media / "intake", data_directory)
        verify_yomi_reading(first, roots[-1]["id"], media / "intake", data_directory)
        verify_chapter_crosswalk(first, second, roots[-1]["id"], media / "intake")
        verify_chapter_work_rename(first, roots[-1]["id"], media / "intake")
        verify_library_releases(first, roots[-1]["id"], media / "intake", filesystem_mutations=not readonly)
        verify_series_inventory_defaults(first, roots[-1]["id"], media / "intake")
        verify_provisional_chapter_mapping(first, roots[-1]["id"], media / "intake")
        verify_intake_file_split(first, roots[-1]["id"], media / "intake")
        verify_numbered_and_manual_intake_groups(first, roots[-1]["id"], media / "intake")
        verify_group_numbering_review(first, roots[-1]["id"], media / "intake")
        verify_intake_folder_bulk_tags(first, roots[-1]["id"], media / "intake")
        verify_reader_continuation(first, roots[-1]["id"], media / "intake")
        verify_reader_detection(first, roots[-1]["id"], media / "intake")
        verify_maintenance(first)
        roots = first.roots()
        inventory = first.files(roots[0]["id"], "?limit=100")
        series = first.series(roots[-1]["id"])
        assert_root_snapshot_preserved(roots, second.roots())
        first.request("/api/session", 400, method="DELETE")
        first.request("/api/session", 204, method="DELETE", token=first.csrf())
        first.request("/api/server", 401)
        assert json.loads(first.request(appearance_url, 200)) == saved_appearance
        assert second.server_id() == server_id

    with start(None) as url:
        wait_for_server(url)
        browser = Browser(url, second.cookies)
        assert json.loads(browser.request(appearance_url, 200)) == saved_appearance
        assert browser.server_id() == server_id
        browser.sign_in(password)
        assert browser.server_id() == server_id
        assert_root_snapshot_preserved(roots, browser.roots())
        assert browser.files(roots[0]["id"], "?limit=100") == inventory
        assert browser.series(roots[-1]["id"]) == series


def create_media_fixture(media):
    primary, archive = media / "primary", media / "archive"
    (primary / "nested").mkdir(parents=True)
    archive.mkdir()
    media.chmod(0o755)
    (primary / "nested" / "Chapter 12.5.CBZ").write_bytes(b"Synthetic chapter inventory fixture" * 5000)
    for index in range(52):
        (primary / f"Issue {index:02}.pdf").write_bytes(b"Synthetic inventory fixture")
    (primary / "notes.txt").write_text("Ignored by the inventory.")
    (archive / "Volume.epub").write_bytes(b"Synthetic volume inventory fixture")
    for folder in ("extra", "spare", "intake"):
        (media / folder).mkdir()
    (media / "extra" / "Keep.cbz").write_bytes(b"Synthetic file outside the catalog after a settings update")
    (media / "intake" / "Unmatched.cbz").write_bytes(b"Synthetic unmatched intake file")
    if os.name == "nt":
        subprocess.run(["cmd", "/c", "mklink", "/J", str(primary / "linked-folder"), str(archive)],
                       check=True, stdout=subprocess.DEVNULL)
    else:
        (primary / "linked-folder").symlink_to("../archive", target_is_directory=True)
        (primary / "linked-file.epub").symlink_to("../archive/Volume.epub")


def create_managed_fixture(media):
    for path in (media, media / "primary", media / "archive"):
        path.mkdir()
        path.chmod(0o777)
    with ZipFile(media / "primary" / "Chapter 1.cbz", "w", compression=ZIP_DEFLATED) as archive:
        archive.writestr("pages/1.png", synthetic_png(32, 160, 122))


def verify_routed_intake(owner, media, source, target):
    source_id, target_id = source["id"], target["id"]
    route = f"{LIBRARY_ROOTS}/{source_id}/intake-target"
    operations = "/api/file-operations"
    ready = media / "primary" / "Routed Release Vol.01.pdf"
    pending = media / "primary" / "Waiting Release Vol.01.pdf"
    destination = media / "archive" / ready.name
    unnumbered = media / "primary" / "Unnumbered Fixture.cbz"
    with ZipFile(unnumbered, "w") as archive:
        archive.writestr("01.png", synthetic_png(90, 110, 140))
    ready.write_bytes(b"Confirmed routed fixture")
    pending.write_bytes(b"Unconfirmed routed fixture")
    indexed_copy = media / "archive" / "Routed identical copy.pdf"
    indexed_copy.write_bytes(ready.read_bytes())
    owner.scan(source_id)
    owner.scan(target_id)
    indexed = {file["relativePath"]: file for file in owner.files(source_id)["items"]}
    ready_plan = {
        "sourceRoot": source_id, "targetRoot": target_id, "intakeTransfer": True,
        "fileId": indexed[ready.name]["id"], "targetPath": ready.name,
    }
    pending_plan = {**ready_plan, "fileId": indexed[pending.name]["id"], "targetPath": pending.name}
    owner.request(route, 400, method="PUT", body={"targetRoot": target_id})
    owner.request(route, 400, method="PUT", token=owner.csrf(), body={"targetRoot": str(uuid4())})

    def set_target(target_root):
        owner.request(route, 204, method="PUT", token=owner.csrf(), body={"targetRoot": target_root})

    def preview(body, expected=200):
        return json.loads(owner.request(f"{operations}/preview", expected, method="POST", token=owner.csrf(), body=body))

    key = indexed[ready.name]["seriesKey"]
    owner.request(f"{LIBRARY_ROOTS}/{source_id}/series/{key}/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": "Routed Release", "kind": "manga"})
    published_url = f"{LIBRARY_ROOTS}/{source_id}/series/{key}/published-location"
    assert json.loads(owner.request(published_url, 200)) == {"rootId": source_id, "seriesKey": key}
    assert owner.files(source_id, "?view=transfer-blocked&search=Routed+Release")["total"] == 1
    preview(ready_plan, 409)
    set_target(target_id)
    assert owner.files(source_id, "?view=pending&sort=indexed&search=Routed+Release")["total"] == 1
    selected = owner.files(source_id, f"?view=ready&fileIds={ready_plan['fileId']}&fileIds={pending_plan['fileId']}")
    assert [item["id"] for item in selected["items"]] == [ready_plan["fileId"]]
    assert owner.files(source_id, "?view=transfer-blocked&search=Waiting+Release")["total"] == 1
    preview(pending_plan, 409)
    ready_item = owner.files(source_id, "?search=Routed+Release")["items"][0]
    assert ready_item["intakePath"] == "Routed Release/Routed Release - Vol.1.pdf"
    naming = f"{LIBRARY_ROOTS}/{source_id}/intake-naming"
    routing = f"{LIBRARY_ROOTS}/{source_id}/intake-rules"
    naming_settings = json.loads(owner.request(naming, 200))
    default_pattern = naming_settings["pattern"]
    assert default_pattern == "{group}{title}{numbering}{language}"
    assert naming_settings["example"] == "Northbound (2024)/[Blue Harbor] Northbound - Vol.3 Ch.24 (English).cbz"
    assert naming_settings["exampleWithoutOptionalFields"] == "Northbound/Northbound.cbz"
    assert naming_settings["blocks"] == naming_settings["defaultBlocks"]
    owner.request(naming, 400, method="PUT", token=owner.csrf(), body={"pattern": "../{title}"})
    pattern = "{group}{title}{numbering}{edition}{language}"
    sample = json.loads(owner.request(f"{naming}/preview?" + urlencode({"pattern": pattern}), 200))
    assert sample["example"] == "Northbound (2024)/[Blue Harbor] Northbound - Vol.3 Ch.24 (Digital) (English).cbz"
    owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"pattern": pattern})
    tags = f"/api/versions/{source_id}/files/{ready_item['id']}"
    owner.request(tags, 204, method="PUT", token=owner.csrf(), body={
        "contentId": ready_item["contentId"], "revision": 0, "language": "fr", "group": "Blue Harbor", "edition": "Digital",
    })
    ready_item = owner.files(source_id, "?search=Routed+Release")["items"][0]
    assert ready_item["intakePath"] == "Routed Release/[Blue Harbor] Routed Release - Vol.1 (Digital) (French).pdf"
    legacy_settings = json.loads(owner.request(naming, 200))
    assert [block["field"] for block in legacy_settings["blocks"]] == ["group", "title", "numbering", "edition", "language"]
    visual_blocks = [
        {"field": "group", "prefix": "{", "suffix": "} "},
        {"field": "title"},
        {"field": "numbering", "prefix": " - ", "volumeLabel": "v", "volumePadding": 2,
         "chapterLabel": "c", "chapterPadding": 3},
        {"field": "language", "prefix": " [", "suffix": "]"},
        {"text": " {reviewed}"},
    ]
    custom_sample = json.loads(owner.request(f"{naming}/preview", 200, method="POST", body={"blocks": visual_blocks}))
    assert custom_sample["example"] == "Northbound (2024)/{Blue Harbor} Northbound - v03 c024 [English] {reviewed}.cbz"
    assert custom_sample["exampleWithoutOptionalFields"] == "Northbound/Northbound {reviewed}.cbz"
    owner.request(f"{naming}/preview", 400, method="POST", body={"blocks": [{"field": "language"}]})
    owner.request(naming, 400, method="PUT", token=owner.csrf(), body={"blocks": [{"field": "title", "prefix": "../"}]})
    owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"blocks": visual_blocks})
    visual_settings = json.loads(owner.request(naming, 200))
    assert visual_settings["example"] == custom_sample["example"]
    assert visual_settings["blocks"][0]["prefix"] == "{"
    ready_item = owner.files(source_id, "?search=Routed+Release")["items"][0]
    assert ready_item["intakePath"] == "Routed Release/{Blue Harbor} Routed Release - v01 [French] {reviewed}.pdf"
    saved_routes = [{"field": "language", "value": "fr", "destination": source_id},
                    {"field": "series", "value": "Routed Release", "destination": target_id}]
    owner.request(routing, 204, method="PUT", token=owner.csrf(), body={"rules": saved_routes})
    assert json.loads(owner.request(routing, 200)) == saved_routes
    assert owner.files(source_id, "?search=Routed+Release")["items"][0]["intakeDestinationId"] == source_id
    preview(ready_plan, 409)
    owner.request(routing, 204, method="PUT", token=owner.csrf(), body={"rules": list(reversed(saved_routes))})
    assert owner.files(source_id, "?view=ready&search=Routed+Release")["items"][0]["intakeDestinationId"] == target_id
    routed_plan = preview(ready_plan)
    owner.request(routing, 204, method="PUT", token=owner.csrf(), body={"rules": saved_routes})
    owner.request(f"{operations}/{routed_plan['id']}/apply", 409, method="POST", token=owner.csrf())
    owner.request(routing, 204, method="PUT", token=owner.csrf(), body={"rules": []})
    owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"blocks": naming_settings["defaultBlocks"]})
    no_number = indexed[unnumbered.name]
    volume_url = f"{LIBRARY_ROOTS}/{source_id}/series/{no_number['seriesKey']}"
    owner.request(volume_url + "/metadata", 200, method="PUT", token=owner.csrf(),
                  body={"title": "Unnumbered Fixture", "kind": "manga"})
    draft = {**ready_plan, "fileId": no_number["id"], "targetPath": unnumbered.name}
    assert preview(draft)["target"].endswith(unnumbered.name)
    whole_volume = {"contentId": no_number["contentId"], "volume": "07", "chapters": [], "wholeVolume": True}
    owner.request(volume_url + "/coverage", 204, method="PUT", token=owner.csrf(), body=whole_volume)
    owner.scan(source_id)
    (volume_item,) = owner.files(source_id, f"?seriesKey={no_number['seriesKey']}&volume=7")["items"]
    assert volume_item["volume"] == "7" and volume_item["chapter"] is None
    assert volume_item["intakePath"] == "Unnumbered Fixture/Unnumbered Fixture - Vol.7.cbz"
    details = json.loads(owner.request(volume_url + "/details?published=true", 200))
    assert details["volumes"] == details["readableVolumes"] == ["7"] and details["availableChapters"] == 0
    (release,) = json.loads(owner.request(volume_url + "/volume-releases?volume=7&published=true", 200))
    assert release["contentId"] == no_number["contentId"] and release["unresolvedVolume"]
    owner.request(volume_url + "/coverage", 204, method="PUT", token=owner.csrf(), body={**whole_volume, "volume": "", "wholeVolume": False})
    assert preview(draft)["target"].endswith(unnumbered.name)
    owner.request(volume_url + "/coverage", 204, method="PUT", token=owner.csrf(), body=whole_volume)
    volume_target = media / "archive" / volume_item["intakePath"]
    # Match the other managed fixture folders shared by the host and the non-root Docker user.
    volume_target.parent.mkdir()
    volume_target.parent.chmod(0o777)
    volume_plan = preview({**draft, "targetPath": volume_item["intakePath"]})
    owner.request(f"{operations}/{volume_plan['id']}/apply", 200, method="POST", token=owner.csrf())
    assert not unnumbered.exists() and volume_target.is_file()
    (transferred,) = owner.files(target_id, f"?seriesKey={no_number['seriesKey']}&volume=7&view=library")["items"]
    assert transferred["contentId"] == volume_item["contentId"]
    assert json.loads(owner.request(volume_url + "/published-location", 200)) == {
        "rootId": target_id, "seriesKey": no_number["seriesKey"],
    }
    owner.request(f"{operations}/{volume_plan['id']}/restore", 200, method="POST", token=owner.csrf())
    assert unnumbered.is_file() and not volume_target.exists()
    unnumbered.unlink()
    mixed = json.loads(owner.request(f"{operations}/batch-preview", 200, method="POST", token=owner.csrf(),
                                     body={"items": [ready_plan, pending_plan]}))
    assert mixed[0]["plan"]["target"].endswith(ready.name) and mixed[1]["plan"] is None
    assert mixed[0]["indexedCopies"] == [indexed_copy.name]
    assert ready.exists() and pending.exists() and not destination.exists()
    stale_id = mixed[0]["plan"]["id"]

    set_target(source_id)
    preview({**ready_plan, "targetRoot": source_id, "targetPath": "No transfer.pdf"}, 409)
    owner.request(f"{operations}/{stale_id}/apply", 409, method="POST", token=owner.csrf())
    assert ready.exists() and not destination.exists()
    assert owner.files(source_id, "?view=library&search=Routed+Release")["total"] == 1
    set_target(target_id)

    offline = media / "temporarily-offline"
    destination.parent.rename(offline)
    try:
        owner.scan(target_id, "unavailable")
        preview(ready_plan, 409)
    finally:
        offline.rename(destination.parent)
    owner.scan(target_id)
    preview(ready_plan, 409)
    indexed_copy.write_bytes(b"Different bytes at the previous duplicate path")
    owner.scan(target_id)

    destination.write_bytes(b"Pre-existing protected destination")
    preview(ready_plan, 409)
    destination.unlink()
    accepted = preview(ready_plan)
    operation = f"{operations}/{accepted['id']}"
    applied = json.loads(owner.request(f"{operation}/apply", 200, method="POST", token=owner.csrf()))
    assert applied["state"] == "completed" and applied["recovery"]
    assert applied["seriesKey"] == key
    assert not ready.exists() and destination.read_bytes() == b"Confirmed routed fixture" and pending.exists()
    published = owner.files(target_id, f"?view=library&fileIds={ready_plan['fileId']}")["items"]
    assert [item["relativePath"] for item in published] == [ready.name]
    indexed_copy.unlink()
    owner.scan(target_id)
    set_target(source_id)
    owner.request(f"{operation}/restore", 200, method="POST", token=owner.csrf())
    assert ready.read_bytes() == b"Confirmed routed fixture" and not destination.exists()

    set_target(target_id)
    owner.request(f"{LIBRARY_ROOTS}/{target_id}", 204, method="DELETE", token=owner.csrf())
    assert next(folder for folder in owner.roots() if folder["id"] == source_id)["intakeTargetId"] is None
    preview(ready_plan, 409)
    target_settings = {"path": target["path"], "name": target["name"], "kind": "both", "managed": True}
    readded = json.loads(owner.request(LIBRARY_ROOTS, 200, method="POST", token=owner.csrf(), body=target_settings))
    assert readded["id"] == target_id
    set_target(target_id)
    ready.unlink()
    pending.unlink()
    owner.scan(source_id)

    # Confirming files in an Import-only folder leaves them undated until Library admission.
    source_settings = {"path": source["path"], "name": source["name"], "kind": "import", "managed": True}
    owner.request(f"{LIBRARY_ROOTS}/{source_id}", 200, method="PUT", token=owner.csrf(), body=source_settings)
    first_import = media / "primary" / "Older queue acceptance Vol.01.pdf"
    final_import = media / "primary" / "Newest library admission Vol.01.pdf"
    first_import.write_bytes(b"First in queue, transferred second")
    final_import.write_bytes(b"Second in queue, transferred first")
    owner.scan(source_id)
    staged = {item["relativePath"]: item for item in owner.files(source_id)["items"]}
    for path in (first_import, final_import):
        item = staged[path.name]
        owner.request(f"{LIBRARY_ROOTS}/{source_id}/series/{item['seriesKey']}/metadata", 200,
                      method="PUT", token=owner.csrf(), body={"title": item["seriesTitle"], "kind": "manga"})
    assert owner.files(source_id, "?view=library&sort=added")["total"] == 0
    imported_operations = []
    for path in (final_import, first_import):
        planned = preview({**ready_plan, "fileId": staged[path.name]["id"], "targetPath": path.name})
        imported_operations.append(f"{operations}/{planned['id']}")
        owner.request(imported_operations[-1] + "/apply", 200, method="POST", token=owner.csrf())
        time.sleep(0.02)
    assert [item["relativePath"] for item in owner.files(target_id, "?view=library&sort=added&limit=2")["items"]] == [
        first_import.name, final_import.name,
    ]
    for operation in imported_operations:
        owner.request(operation + "/restore", 200, method="POST", token=owner.csrf())
    for path in (first_import, final_import):
        path.unlink()
    owner.scan(source_id)
    owner.request(f"{LIBRARY_ROOTS}/{source_id}", 200, method="PUT", token=owner.csrf(),
                  body={**source_settings, "kind": "both"})


def verify_managed_files(start, media, *, shared_permissions=False, data_directory=None):
    password = uuid4().hex
    original = media / "primary" / "Chapter 1.cbz"
    original_bytes = original.read_bytes()
    target = media / "archive" / "Sorted" / "Moved.cbz"
    if shared_permissions:
        target.parent.mkdir()
        target.parent.chmod(0o777)
    operations = "/api/file-operations"
    with start(password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.request(operations, 401)
        owner.sign_in(password)
        primary, archive = owner.roots()
        owner.scan(primary["id"])
        (item,) = owner.files(primary["id"])["items"]
        (series,) = owner.series(primary["id"])["items"]
        original_cover = f"{LIBRARY_ROOTS}/{primary['id']}/series/{series['key']}/cover"
        moved_cover = f"{LIBRARY_ROOTS}/{archive['id']}/series/{series['key']}/cover"
        cover_bytes = owner.request(original_cover, 200)
        plan = {"sourceRoot": primary["id"], "fileId": item["id"], "targetRoot": archive["id"], "targetPath": "Sorted/Moved.cbz"}
        owner.request(f"{operations}/preview", 409, method="POST", token=owner.csrf(), body=plan)
        for root in (primary, archive):
            options = {"path": root["path"], "kind": "both", "name": root["name"], "managed": True}
            saved = json.loads(owner.request(f"{LIBRARY_ROOTS}/{root['id']}", 200, method="PUT", token=owner.csrf(), body=options))
            assert saved["managed"] and saved["id"] == root["id"]

        verify_routed_intake(owner, media, primary, archive)

        def preview(path, destination=archive["id"], expected=200, **options):
            return json.loads(owner.request(f"{operations}/preview", expected, method="POST", token=owner.csrf(),
                                            body=dict(plan, targetPath=path, targetRoot=destination, **options)))

        preview("../Escaped.cbz", expected=409)
        collision = preview("Occupied.cbz")
        occupied = media / "archive" / "Occupied.cbz"
        occupied.write_bytes(b"Existing copy protected")
        owner.request(f"{operations}/{collision['id']}/apply", 409, method="POST", token=owner.csrf())
        assert occupied.read_bytes() == b"Existing copy protected" and original.read_bytes() == original_bytes

        move = preview("Sorted/Moved.cbz")
        assert move["state"] == "planned" and not target.exists() and target.parent.exists() == shared_permissions
        operation = f"{operations}/{move['id']}"
        owner.request(f"{operation}/apply", 400, method="POST")
        completed = json.loads(owner.request(f"{operation}/apply", 200, method="POST", token=owner.csrf()))
        assert completed["state"] == "completed" and completed["recovery"]
        assert not original.exists() and target.read_bytes() == original_bytes
        assert owner.files(primary["id"])["total"] == 0
        (moved,) = owner.files(archive["id"])["items"]
        assert moved["id"] == item["id"] and moved["contentId"] == item["contentId"]
        assert owner.request(moved_cover, 200) == cover_bytes
        assert json.loads(owner.request(f"{operation}/apply", 200, method="POST", token=owner.csrf())) == completed

    with start(None) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        assert next(root for root in owner.roots() if root["id"] == primary["id"])["intakeTargetId"] == archive["id"]
        history = json.loads(owner.request(operations, 200))
        assert any(entry["id"] == move["id"] and entry["state"] == "completed" for entry in history)
        restored = json.loads(owner.request(f"{operation}/restore", 200, method="POST", token=owner.csrf()))
        assert restored["state"] == "restored" and not target.exists() and original.read_bytes() == original_bytes
        (restored_file,) = owner.files(primary["id"])["items"]
        assert restored_file["id"] == item["id"] and restored_file["contentId"] == item["contentId"]
        assert owner.request(original_cover, 200) == cover_bytes

        case_change = preview("chapter 1.cbz", destination=primary["id"])
        case_url = f"{operations}/{case_change['id']}"
        owner.request(f"{case_url}/apply", 200, method="POST", token=owner.csrf())
        assert "chapter 1.cbz" in {file.name for file in original.parent.iterdir()}
        owner.request(f"{case_url}/restore", 200, method="POST", token=owner.csrf())
        assert original.name in {file.name for file in original.parent.iterdir()}

        variants = media / "archive" / "primary"
        variants.mkdir()
        variants.chmod(0o777)
        later_chapter = variants / "Chapter 10.cbz"
        with ZipFile(later_chapter, "w", compression=ZIP_DEFLATED) as later:
            later.writestr("pages/1.png", synthetic_png(212, 123, 197, 15, 26))
        owner.scan(archive["id"])
        assert webp_dimensions(owner.request(moved_cover, 200)) == (15, 26)
        earliest = preview("primary/Chapter 1.cbz")
        earliest_operation = f"{operations}/{earliest['id']}"
        owner.request(f"{earliest_operation}/apply", 200, method="POST", token=owner.csrf())
        assert owner.request(moved_cover, 200) == cover_bytes
        owner.request(f"{earliest_operation}/restore", 200, method="POST", token=owner.csrf())
        assert webp_dimensions(owner.request(moved_cover, 200)) == (15, 26)
        later_chapter.unlink()
        owner.scan(archive["id"])

        # Distinct same-chapter editions and their folder images can share a final directory.
        existing_release = variants / "Chapter 1.cbz"
        with ZipFile(existing_release, "w", compression=ZIP_DEFLATED) as translated:
            translated.writestr("pages/1.png", synthetic_png(218, 102, 65))
        existing_bytes = existing_release.read_bytes()
        existing_cover = synthetic_png(61, 110, 184, 15, 21)
        (variants / "cover.png").write_bytes(existing_cover)
        source_covers = [synthetic_png(140, 91, 72, 18, 23), synthetic_png(85, 190, 126, 23, 34)]
        for name, cover in zip(("cover.png", "cover-1.png"), source_covers):
            (original.parent / name).write_bytes(cover)

        variant_path = "primary/Chapter 1.cbz"
        preview(variant_path, expected=409)
        plan_with_covers = preview(variant_path, keepBoth=True, copyFolderCovers=True)
        assert Path(plan_with_covers["target"]).name == "Chapter 1 [Variant 1].cbz"
        assert [Path(cover["target"]).name for cover in plan_with_covers["covers"]] == ["cover-1.png", "cover-2.png"]
        assert not any(cover["published"] for cover in plan_with_covers["covers"])
        blocked_cover = variants / "cover-1.png"
        blocked_cover.write_bytes(b"An independent file created after preview")
        owner.request(f"{operations}/{plan_with_covers['id']}/apply", 409, method="POST", token=owner.csrf())
        assert original.read_bytes() == original_bytes and blocked_cover.read_bytes() == b"An independent file created after preview"
        blocked_cover.unlink()

        plan_with_covers = preview(variant_path, keepBoth=True, copyFolderCovers=True)
        variant_operation = f"{operations}/{plan_with_covers['id']}"
        result = json.loads(owner.request(f"{variant_operation}/apply", 200, method="POST", token=owner.csrf()))
        assert result["state"] == "completed" and all(cover["published"] for cover in result["covers"])
        assert existing_release.read_bytes() == existing_bytes
        assert (variants / "Chapter 1 [Variant 1].cbz").read_bytes() == original_bytes
        assert (variants / "cover.png").read_bytes() == existing_cover
        assert [(variants / f"cover-{index}.png").read_bytes() for index in (1, 2)] == source_covers
        assert [(original.parent / name).read_bytes() for name in ("cover.png", "cover-1.png")] == source_covers
        owner.scan(archive["id"])
        (variant_group,) = [group for group in owner.series(archive["id"])["items"] if group["key"] == series["key"]]
        assert variant_group["fileCount"] == 2
        assert webp_dimensions(owner.request(moved_cover, 200)) == (15, 21)
        restored_variant = json.loads(owner.request(f"{variant_operation}/restore", 200, method="POST", token=owner.csrf()))
        assert restored_variant["state"] == "restored" and original.read_bytes() == original_bytes
        assert [(variants / f"cover-{index}.png").read_bytes() for index in (1, 2)] == source_covers

        second_source = original.parent / "Batch Chapter 2.cbz"
        second_source.write_bytes(b"Another indexed archive fixture")
        owner.scan(primary["id"])
        (second_file,) = [file for file in owner.files(primary["id"])["items"] if file["relativePath"] == second_source.name]
        second_plan = dict(plan, fileId=second_file["id"])
        collision_plans = {"items": [dict(plan, targetPath="Batch.cbz"), dict(second_plan, targetPath="Batch.cbz")]}
        owner.request(operations + "/batch-preview", 400, method="POST", body=collision_plans)
        collisions = json.loads(owner.request(operations + "/batch-preview", 200, method="POST", token=owner.csrf(), body=collision_plans))
        assert all(item["plan"] is None and "conflicts" in item["error"] for item in collisions)
        planned = json.loads(owner.request(operations + "/batch-preview", 200, method="POST", token=owner.csrf(), body={"items": [
            dict(plan, targetPath="Batch-one.cbz"), dict(second_plan, targetPath="Batch-two.cbz")]}))
        assert all(item["plan"] and not item["error"] for item in planned)
        applied = json.loads(owner.request(operations + "/batch-apply", 200, method="POST", token=owner.csrf(), body={"ids": [planned[0]["plan"]["id"]]}))
        assert len(applied) == 1 and applied[0]["result"]["state"] == "completed"
        assert second_source.exists() and not original.exists()
        owner.request(f"{operations}/{planned[0]['plan']['id']}/restore", 200, method="POST", token=owner.csrf())
        assert original.read_bytes() == original_bytes
        second_source.unlink()
        owner.scan(primary["id"])

        review_duplicates(owner, primary["id"], original.parent, shared_permissions=shared_permissions)
        verify_folder_duplicate_removal(owner, media, primary["id"], archive["id"])
        verify_reviewed_deletion(owner, primary["id"], original.parent, shared_permissions=shared_permissions)

        changed = preview("Changed.cbz")
        old = original.stat()
        modified = b"!" + original_bytes[1:]
        replacement = original.with_suffix(".replacement")
        replacement.write_bytes(modified)
        os.utime(replacement, ns=(old.st_atime_ns, old.st_mtime_ns))
        replacement.replace(original)
        owner.request(f"{operations}/{changed['id']}/apply", 409, method="POST", token=owner.csrf())
        assert original.read_bytes() == modified and not (media / "archive" / "Changed.cbz").exists()
        review = next(operation for operation in json.loads(owner.request(operations, 200)) if operation["id"] == changed["id"])
        assert review["state"] == "review" and review["recovery"] is None

        if data_directory is None:
            return

        original.write_bytes(original_bytes)
        interrupted = preview("Interrupted.cbz")

    # Mimic an interruption after verification and parking, before the catalog commit.
    interrupted_id = UUID(interrupted["id"]).hex
    backup = data_directory / "file-recovery" / f"{interrupted_id}.backup"
    backup.write_bytes(original_bytes)
    original.rename(original.with_name(f".manga-organizer-{interrupted_id}-original.recovery"))
    blocked_target = media / "archive" / "Interrupted.cbz"
    blocked_target.write_bytes(b"A file created independently before recovery")
    with closing(sqlite3.connect(data_directory / "organizer.sqlite")) as database, database:
        changed_rows = database.execute("UPDATE file_operation SET state = 'applying' WHERE lower(id) = ?", (interrupted["id"],))
        assert changed_rows.rowcount == 1

    with start(None) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        history = json.loads(owner.request(operations, 200))
        assert any(entry["id"] == interrupted["id"] and entry["state"] == "review" for entry in history)
        result = json.loads(owner.request(f"{operations}/{interrupted['id']}/restore", 200, method="POST", token=owner.csrf()))
        assert result["state"] == "restored" and original.read_bytes() == original_bytes
        assert blocked_target.read_bytes() == b"A file created independently before recovery"


def review_duplicates(owner, root, directory, *, shared_permissions=False):
    if shared_permissions:
        quarantine_directory = directory / ".manga-organizer-quarantine"
        quarantine_directory.mkdir()
        quarantine_directory.chmod(0o777)
    volume = directory / "Safety Fixture Vol.01 Ch.1-3.cbz"
    chapter = directory / "Safety Fixture Vol.01 Ch.1.cbz"
    unrelated_chapter = directory / "Safety Fixture Vol.01 Ch.9.cbz"
    copy = directory / "Safety Fixture Vol.01 Ch.1-3 [Variant 1].zip"
    alias = directory / "Safety Fixture Vol.01 Ch.1 [Variant 1].cbz"
    for index, path in enumerate((volume, chapter, unrelated_chapter)):
        with ZipFile(path, "w", compression=ZIP_DEFLATED) as archive:
            archive.writestr("1.png", synthetic_png(125, index + 5, 35))
    copy.write_bytes(volume.read_bytes())
    os.link(chapter, alias)
    owner.scan(root)
    files = {item["relativePath"]: item for item in owner.files(root)["items"]}
    operations = "/api/file-operations"

    def compare(path):
        return json.loads(owner.request(f"{operations}/duplicates/{root}/{files[path.name]['id']}", 200))

    def quarantine(source, retain, status):
        return json.loads(owner.request(operations + "/quarantine-preview", status, method="POST", token=owner.csrf(), body={
            "rootId": root, "sourceFile": files[source.name]["id"], "keepFile": files[retain.name]["id"],
        }))

    review = compare(volume)
    assert review["source"]["volumeArchive"]
    comparisons = {item["candidate"]["relativePath"]: item for item in review["comparisons"]}
    (series,) = owner.series(root, "?search=Safety+Fixture")["items"]
    versions = "/api/versions"
    assert json.loads(owner.request(versions + "/series?search=Safety+Fixture", 200))["total"] == 0
    index = f"{operations}/duplicates/series"
    listed = json.loads(owner.request(f"{index}?search=Safety+Fixture&kind=bytes&limit=1", 200))
    assert listed == {"total": 1, "items": [{
        "rootId": root, "seriesKey": series["key"], "title": "Safety Fixture", "candidateFiles": 4,
    }]}
    assert json.loads(owner.request(f"{index}?search=Safety+Fixture&kind=bytes&limit=1&offset=1", 200)) == {
        "total": 1, "items": [],
    }
    assert json.loads(owner.request(f"{index}?search=Safety+Fixture&kind=volume", 200)) == {"total": 0, "items": []}
    owner.request(f"{index}?kind=unknown", 400)
    queue = f"{operations}/duplicates/{root}/series/{series['key']}/queue"
    first = json.loads(owner.request(f"{queue}?limit=2", 200))
    second = json.loads(owner.request(f"{queue}?limit=2&offset=2", 200))
    assert first["total"] == second["total"] == 4
    assert [item["relativePath"] for item in first["items"] + second["items"]] == sorted(
        (volume.name, chapter.name, copy.name, alias.name))
    assert all(item["reasons"] == ["bytes", "chapter"] for item in first["items"] + second["items"])
    assert json.loads(owner.request(f"{queue}?limit=2&offset=4", 200)) == {"total": 4, "items": []}
    assert json.loads(owner.request(f"{queue}?kind=volume", 200)) == {"total": 0, "items": []}
    group_url = queue.removesuffix("/queue") + "/group"
    comparison_group = json.loads(owner.request(group_url, 200))
    assert {item["relativePath"] for item in comparison_group} == {volume.name, chapter.name, copy.name, alias.name}
    assert {item["relativePath"] for item in json.loads(owner.request(group_url + "?kind=bytes", 200))} == {chapter.name, copy.name, alias.name, volume.name}
    owner.request(group_url + "?kind=unknown", 400)
    verify_duplicate_decisions(owner, root, series["key"], files[chapter.name])
    owner.request(f"{LIBRARY_ROOTS}/{root}/series/{series['key']}/edition-volumes", 204, method="PUT", token=owner.csrf(),
                  body={"edition": "Safety fixture", "volume": "1", "chapters": ["1", "24"], "contentIds": []})
    series_review = json.loads(owner.request(f"{operations}/duplicates/{root}/series/{series['key']}", 200))
    assert series_review["canReviewQuarantine"]
    assert {item["relativePath"] for item in series_review["files"]} == {volume.name, chapter.name, copy.name, alias.name, unrelated_chapter.name}
    assert {item["chapter"] for item in series_review["expected"]} == {"1", "24"}
    assert unrelated_chapter.name not in comparisons
    overlap = comparisons[chapter.name]
    assert overlap["kind"] == "overlap" and not overlap["canQuarantine"] and not overlap["canQuarantineCandidate"]
    assert not overlap["candidate"]["volumeArchive"]
    assert [item["chapter"] for item in overlap["shared"]] == ["1"]
    assert [item["chapter"] for item in overlap["sourceOnly"]] == ["2", "3"]
    assert comparisons[copy.name]["canQuarantine"] and comparisons[copy.name]["canQuarantineCandidate"]
    (alias_comparison,) = [item for item in compare(chapter)["comparisons"] if item["kind"] == "hardlink"]
    assert not alias_comparison["canQuarantine"] and not alias_comparison["canQuarantineCandidate"]
    quarantine(volume, chapter, 409)
    quarantine(chapter, volume, 409)
    quarantine(chapter, alias, 409)
    preview = quarantine(copy, volume, 200)
    backup_source = volume.read_bytes()
    before = volume.stat()
    volume.write_bytes(b"!" + backup_source[1:])
    os.utime(volume, ns=(before.st_atime_ns, before.st_mtime_ns))
    owner.request(f"{operations}/{preview['id']}/apply", 409, method="POST", token=owner.csrf())
    assert copy.read_bytes() == backup_source
    volume.write_bytes(backup_source)
    owner.scan(root)
    reverse = quarantine(volume, copy, 200)
    forward = quarantine(copy, volume, 200)
    conflicts = json.loads(owner.request(operations + "/batch-apply", 200, method="POST", token=owner.csrf(),
                                        body={"ids": [reverse["id"], forward["id"]]}))
    assert all(item["result"] is None and "retained copy" in item["error"] for item in conflicts)
    assert copy.is_file() and volume.is_file()
    trash_url = operations + "/trash"
    (confirmed,) = json.loads(owner.request(operations + "/quarantine-batch-preview", 200, method="POST", token=owner.csrf(),
                                           body={"items": [{"rootId": root, "sourceFile": files[copy.name]["id"],
                                                           "keepFile": files[volume.name]["id"], "trashRetentionDays": 30}]}))
    assert confirmed["plan"] and confirmed["impact"]
    assert json.loads(owner.request(trash_url, 200))["total"] == 0
    confirmed = confirmed["plan"]
    (batch_item,) = json.loads(owner.request(operations + "/batch-apply", 200, method="POST", token=owner.csrf(), body={"ids": [confirmed["id"]]}))
    result = batch_item["result"]
    assert result["kind"] == "quarantine" and result["state"] == "completed"
    assert not copy.exists() and volume.read_bytes() == backup_source
    assert Path(result["target"]).name.endswith(".recovery")
    assert copy.name not in {item["relativePath"] for item in owner.files(root)["items"]}
    owner.scan(root)
    assert owner.files(root, "?search=recovery")["total"] == 0
    (entry,) = json.loads(owner.request(trash_url, 200))["items"]
    assert entry["id"] == confirmed["id"] and entry["state"] == "completed" and entry["expiresAt"]
    assert Path(entry["originalPath"]).name == copy.name and Path(entry["trashPath"]).name.endswith(".recovery")
    settings = {"revision": entry["revision"], "protected": True, "retentionDays": 0}
    owner.request(f"{trash_url}/{entry['id']}", 204, method="PUT", token=owner.csrf(), body=settings)
    owner.request(f"{trash_url}/{entry['id']}", 409, method="PUT", token=owner.csrf(), body=settings)
    (updated,) = json.loads(owner.request(trash_url, 200))["items"]
    assert updated["protected"] and updated["expiresAt"] is None
    (restored,) = json.loads(owner.request(trash_url + "/restore", 200, method="POST", token=owner.csrf(),
                                          body={"ids": [entry["id"]]}))
    assert restored["result"]["state"] == "restored"
    assert copy.read_bytes() == volume.read_bytes() == backup_source

    unassigned = directory / "Safety Fixture Vol.02.cbz"
    alternate = directory / "Safety Fixture Vol.02 [Alternate] [French].zip"
    translated = directory / "Safety Fixture Vol.01 Ch.1 [Translated].cbz"
    for path, count in ((unassigned, 2), (alternate, 3)):
        with ZipFile(path, "w", compression=ZIP_DEFLATED) as archive:
            for page in range(count):
                archive.writestr(f"{page + 1}.png", synthetic_png(125, 25, page + 5))
            language_and_group = "<LanguageISO>en</LanguageISO><ScanlationGroup>Fixture Press</ScanlationGroup>" if path == alternate else ""
            archive.writestr("ComicInfo.xml", "<ComicInfo><Series>Safety Fixture</Series><Volume>2</Volume>"
                             f"<Publisher>Fixture press</Publisher><PageCount>50</PageCount>{language_and_group}</ComicInfo>")
    with ZipFile(translated, "w") as archive:
        archive.writestr("01.png", synthetic_png(192, 140, 122))
    owner.scan(root)
    files = {item["relativePath"]: item for item in owner.files(root)["items"]}
    unresolved = compare(unassigned)
    assert unresolved["source"]["chapters"] == []
    (candidate,) = unresolved["comparisons"]
    assert candidate["kind"] == "same-volume" and not candidate["canQuarantine"]
    assert candidate["candidate"]["relativePath"] == alternate.name and candidate["candidate"]["format"] == "zip"
    narrowed = json.loads(owner.request(f"{queue}?kind=volume", 200))
    assert narrowed["total"] == 2
    assert {item["relativePath"] for item in narrowed["items"]} == {unassigned.name, alternate.name}
    alternative_url = f"{operations}/duplicates/{root}/{files[alternate.name]['id']}/alternative"
    decision = json.loads(owner.request(alternative_url, 200))
    assert decision["decision"] is None
    change = {"revision": decision["revision"], "reason": "edition", "note": "Keep the alternate release."}
    owner.request(alternative_url, 204, method="PUT", token=owner.csrf(), body=change)
    owner.request(alternative_url, 409, method="PUT", token=owner.csrf(), body=change)
    assert json.loads(owner.request(alternative_url, 200))["decision"]["current"]
    pending = json.loads(owner.request(f"{queue}?kind=volume&status=pending", 200))
    assert [item["relativePath"] for item in pending["items"]] == [unassigned.name]
    evidence = json.loads(owner.request(f"{operations}/duplicates/{root}/{files[unassigned.name]['id']}/archive", 200))
    assert evidence["imagePages"] == 2
    assert {field["label"]: field["value"] for field in evidence["comicInfo"]} == {
        "Series": "Safety Fixture", "Volume": "2", "Publisher": "Fixture press", "Declared page count": "50",
    }
    quarantine(unassigned, alternate, 409)

    page = json.loads(owner.request(versions + "/series?search=Safety+Fixture&limit=1", 200))
    assert page["total"] == 1 and page["items"][0]["releaseCount"] == 4
    version_series = f"{versions}/{root}/series/{series['key']}"
    rows = json.loads(owner.request(version_series, 200))["items"]
    assert {file["reason"] for file in rows} == {"span", "volume"}
    assert len({file["contentId"] for file in rows}) == 4
    release = next(file for file in rows if file["relativePath"] == alternate.name)
    release_url = f"{versions}/{root}/files/{release['fileId']}"
    observations = json.loads(owner.request(release_url + "/evidence", 200))
    assert {(item["field"], item["value"], item["source"]) for item in observations if not item.get("requiresReview")} == {
        ("language", "fr", "Filename"), ("language", "en", "ComicInfo"), ("group", "Fixture Press", "ComicInfo"),
    }
    assert {(item["field"], item["value"], item["source"]) for item in observations if item.get("requiresReview")} == {
        ("edition", "Alternate", "Filename"), ("group", "Alternate", "Filename"),
    }
    tags = {"contentId": release["contentId"], "revision": 0, "language": "en-US", "color": "full-color",
            "censorship": "mixed", "edition": "Digital edition", "group": "Fixture group"}
    owner.request(release_url, 400, method="PUT", token=owner.csrf(), body={**tags, "language": "en @invalid"})
    owner.request(release_url, 409, method="PUT", token=owner.csrf(), body={**tags, "contentId": uuid4().hex})
    owner.request(release_url, 204, method="PUT", token=owner.csrf(), body={**tags, "recordEvidence": True})
    assert json.loads(owner.request(release_url, 200))["sourceEvidence"] == observations
    assert not json.loads(owner.request(alternative_url, 200))["decision"]["current"]
    pending = json.loads(owner.request(f"{queue}?kind=volume&status=pending", 200))
    assert {item["relativePath"] for item in pending["items"]} == {unassigned.name, alternate.name}
    owner.request(release_url, 409, method="PUT", token=owner.csrf(), body=tags)
    owner.scan(root)
    filtered = json.loads(owner.request(version_series + "?language=en-US&color=full-color&censorship=mixed&edition=digital"
                                       "&group=fixture&reviewed=true&limit=1", 200))
    assert filtered["total"] == 1 and filtered["items"][0]["tags"] == {
        "language": "en-us", "color": "full-color", "censorship": "mixed", "edition": "Digital edition",
        "group": "Fixture group", "revision": 1, "sourceType": "unknown",
    }
    original = next(file for file in rows if file["fileId"] != release["fileId"])
    owner.request(f"{versions}/{root}/files/{original['fileId']}", 204, method="PUT", token=owner.csrf(),
                  body={"contentId": original["contentId"], "revision": 0, "censorship": "uncensored"})
    owner.request(release_url, 204, method="PUT", token=owner.csrf(),
                  body={**tags, "revision": 1, "censorship": "decensored"})
    assert json.loads(owner.request(release_url, 200))["tags"]["censorship"] == "decensored"
    uncensored = json.loads(owner.request(version_series + "?censorship=uncensored", 200))["items"]
    assert {item["fileId"] for item in uncensored} == {release["fileId"], original["fileId"]}
    decensored = json.loads(owner.request(version_series + "?censorship=decensored", 200))["items"]
    assert [item["fileId"] for item in decensored] == [release["fileId"]]
    assert json.loads(owner.request(f"{operations}/duplicates/series?search=Safety+Fixture&kind=bytes", 200))["total"] == 1

    for path in (volume, chapter, copy, alias, unrelated_chapter, unassigned, alternate, translated):
        path.unlink()
    owner.scan(root)


def verify_folder_duplicate_removal(owner, media, source_root, retained_root):
    source = media / "primary" / "Folder Fixture"
    retained = media / "archive" / "Folder Fixture"
    source.mkdir()
    retained.mkdir()
    source.chmod(0o777)
    retained.chmod(0o777)
    filename = "Folder Fixture Ch.01.cbz"
    another = source / "Folder Fixture Ch.02.cbz"
    for index, path in enumerate((source / filename, another)):
        with ZipFile(path, "w") as archive:
            archive.writestr("01.png", synthetic_png(120, 31 + index, 80))
    contents = (source / filename).read_bytes()
    (retained / filename).write_bytes(contents)
    owner.scan(source_root)
    owner.scan(retained_root)
    (series,) = owner.series(source_root, "?search=Folder+Fixture")["items"]
    operations = "/api/file-operations"
    url = f"{operations}/duplicates/{source_root}/series/{series['key']}"
    local = json.loads(owner.request(url, 200))["files"]
    assert {file["rootId"] for file in local} == {source_root}
    files = json.loads(owner.request(url + "/folder-files", 200))
    assert len(files) == 3 and {file["rootId"] for file in files} == {source_root, retained_root}
    left = next(file for file in files if file["rootId"] == source_root and file["relativePath"].endswith(filename))
    right = next(file for file in files if file["rootId"] == retained_root)
    distinct = next(file for file in local if file["fileId"] != left["fileId"])
    grouped = json.loads(owner.request(url + "/group?kind=bytes", 200))
    assert {file["fileId"] for file in grouped} == {left["fileId"], right["fileId"]}
    body = {"rootId": source_root, "sourceFile": left["fileId"], "keepRootId": retained_root, "keepFile": right["fileId"]}
    endpoint = operations + "/quarantine-preview"
    folder_url = f"{LIBRARY_ROOTS}/{retained_root}"
    folder = next(item for item in owner.roots() if item["id"] == retained_root)
    settings = {key: folder[key] for key in ("path", "name", "kind", "managed")}
    owner.request(folder_url, 200, method="PUT", token=owner.csrf(), body={**settings, "managed": False})
    (direction,) = json.loads(owner.request(f"{operations}/duplicates/{retained_root}/{right['fileId']}", 200))["comparisons"]
    assert not direction["canQuarantine"] and direction["canQuarantineCandidate"]
    assert "Enable managed file operations" in direction["reason"]
    grouped = json.loads(owner.request(url + "/group?kind=bytes", 200))
    assert "Enable managed file operations" in next(file for file in grouped if file["fileId"] == right["fileId"])["quarantineBlock"]
    owner.request(endpoint, 409, method="POST", token=owner.csrf(), body={
        "rootId": retained_root, "sourceFile": right["fileId"], "keepRootId": source_root, "keepFile": left["fileId"],
    })
    owner.request(folder_url, 200, method="PUT", token=owner.csrf(), body=settings)
    owner.request(endpoint, 409, method="POST", token=owner.csrf(), body={**body, "sourceFile": distinct["fileId"]})
    first = json.loads(owner.request(endpoint, 200, method="POST", token=owner.csrf(), body=body))
    moved = retained / "Missing.cbz"
    (retained / filename).rename(moved)
    owner.request(f"{operations}/{first['id']}/apply", 409, method="POST", token=owner.csrf())
    assert (source / filename).read_bytes() == contents
    moved.rename(retained / filename)
    second = json.loads(owner.request(endpoint, 200, method="POST", token=owner.csrf(), body=body))
    operation = f"{operations}/{second['id']}"
    result = json.loads(owner.request(operation + "/apply", 200, method="POST", token=owner.csrf()))
    assert result["state"] == "completed" and not (source / filename).exists() and another.exists()
    assert (retained / filename).read_bytes() == contents
    (retained / filename).unlink()
    result = json.loads(owner.request(operation + "/restore", 200, method="POST", token=owner.csrf()))
    assert result["state"] == "restored" and (source / filename).read_bytes() == contents
    (source / filename).unlink()
    another.unlink()
    retained.rmdir()
    owner.scan(source_root)


def verify_duplicate_decisions(owner, root, series, chapter):
    api = f"/api/file-operations/duplicates/{root}/series/{series}"
    url = api + "/decisions"
    index = "/api/file-operations/duplicates/series?search=Safety+Fixture"
    Browser(owner.url).request(url, 401)

    def summary():
        return json.loads(owner.request(url, 200))

    def save(kind, finding, decision, status=204, note=None):
        owner.request(f"{url}/{kind}", status, method="PUT", token=owner.csrf(), body={
            "fingerprint": finding["fingerprint"], "latest": finding["latest"], "decision": decision, "note": note,
        })

    original = {item["kind"]: item for item in summary()["groups"]}
    assert set(original) == {"bytes", "chapter"} and all(item["status"] == "pending" for item in original.values())
    body = {"fingerprint": original["bytes"]["fingerprint"], "latest": 0, "decision": "defer"}
    owner.request(url + "/bytes", 400, method="PUT", body=body)
    save("chapter", original["chapter"], "keep", note="Keep the standalone and volume.")
    save("chapter", original["chapter"], "keep", status=409)
    save("bytes", original["bytes"], "defer")
    assert json.loads(owner.request(index + "&status=pending", 200))["total"] == 0
    assert json.loads(owner.request(index + "&status=kept&kind=chapter", 200))["total"] == 1
    assert json.loads(owner.request(index + "&status=deferred&kind=bytes", 200))["total"] == 1
    page = json.loads(owner.request(api + "/queue?status=kept&limit=1", 200))
    assert page["total"] == 4 and page["items"][0]["reasons"] == ["chapter"]
    assert json.loads(owner.request(api + "/queue?status=kept&limit=1&offset=4", 200)) == {"total": 4, "items": []}
    owner.request(index + "&status=other", 400)

    before = summary()
    owner.scan(root)
    assert summary() == before
    version = f"/api/versions/{root}/files/{chapter['id']}"
    owner.request(version, 204, method="PUT", token=owner.csrf(),
                  body={"contentId": chapter["contentId"], "revision": 0, "language": "en"})
    changed = summary()
    by_kind = {item["kind"]: item for item in changed["groups"]}
    assert by_kind["chapter"]["status"] == "pending" and by_kind["chapter"]["evidenceChanged"]
    assert by_kind["bytes"]["status"] == "deferred" and not by_kind["bytes"]["evidenceChanged"]
    assert changed["recent"] == before["recent"]
    assert changed["recent"][1]["note"] == "Keep the standalone and volume."
    save("bytes", by_kind["bytes"], "reopen")
    assert summary()["recent"][0]["decision"] == "reopen"
    assert json.loads(owner.request(index + "&status=pending&kind=bytes", 200))["total"] == 1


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
                running = calls[-1][0]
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
                release_page.set()
                settled(browser, 8)
                assert [name for name, _ in calls][7:] == [running, wanted, *(priority_titles - {running, wanted})]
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


def verify_import_evidence_reset(executable, fixture):
    media, data = fixture / "import-evidence-media", fixture / "import-evidence-data"
    source = media / "primary"
    same_folder = source / "Creator aliases"
    same_folder.mkdir(parents=True)
    (media / "archive").mkdir()
    page = synthetic_png(35, 96, 170)
    files = [
        (same_folder / "[Oouso] Dirty Deeds on the Way to Work (x3200) [FAKKU].cbz", "01.png"),
        *[(same_folder / f"[Usotsukiya (Oouso)] Dirty Deeds on the Way to Work {number} (x3200) [FAKKU & Irodori Comics].cbz",
           "01.png") for number in range(2, 6)],
        (source / "Blue Fixture v01.cbz", "01.png"),
        (source / "Blue Fixture v02.cbz", "Chapter 1/01.png"),
        (source / "Blue Fixture v03.cbz", "Ch.01/01.png"),
        (source / "Blue Fixture Ch.26.cbz", "01.png"),
    ]
    for index, (path, entry) in enumerate(files):
        with ZipFile(path, "w") as archive:
            archive.writestr(entry, page)
            archive.comment = str(index).encode()
    password = uuid4().hex
    reset = "/api/maintenance/import-evidence/reset"
    class NoMatches(BaseHTTPRequestHandler):
        def log_message(self, *_args):
            pass

        def do_POST(self):
            self.rfile.read(int(self.headers["Content-Length"]))
            payload = b'{"data":{"Page":{"media":[]}}}'
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

    @contextmanager
    def empty_metadata_service():
        with ThreadingHTTPServer(("127.0.0.1", 0), NoMatches) as provider:
            thread = threading.Thread(target=provider.serve_forever, daemon=True)
            thread.start()
            try:
                yield f"http://127.0.0.1:{provider.server_port}/graphql"
            finally:
                provider.shutdown()
                thread.join()

    with (empty_metadata_service() as service,
          start_app(executable, data, media, password, metadata_service=service) as address):
        wait_for_server(address)
        owner = Browser(address)
        owner.sign_in(password)
        folder, other = owner.roots()
        root = folder["id"]
        owner.request(f"{LIBRARY_ROOTS}/{root}", 200, method="PUT", token=owner.csrf(),
                      body={"path": folder["path"], "kind": "both"})
        owner.scan(root)
        (group,) = owner.series(root, "?view=all&search=Dirty+Deeds")["items"]
        assert group["fileCount"] == 5
        group_files = owner.files(root, f"?view=all&seriesKey={group['key']}")["items"]
        assert next(file for file in group_files if "[Oouso]" in file["relativePath"])["chapter"] is None
        (blue,) = owner.series(root, "?view=all&search=Blue+Fixture")["items"]
        base = f"{LIBRARY_ROOTS}/{root}/series/"
        owner.request(base + blue["key"] + "/metadata", 200, method="PUT", token=owner.csrf(),
                      body={"title": "Blue Fixture", "kind": "manga", "importRevision": folder["importRevision"],
                            "reviewFiles": blue["reviewFiles"]})
        reader = f"/api/yomi/v1/series/{root}/{blue['key']}"
        chapters = json.loads(owner.request(reader, 200))["chapters"]
        assert [entry["chapter"] for entry in chapters] == ["26", None, None, None], chapters
        assert [entry["title"] for entry in chapters] == [
            "Chapter 26", "Volume 3 · Chapter 1", "Volume 2 · Chapter 1", "Volume 1"], chapters

        # The reset clears even a settled proposal.
        def legacy_proposal():
            with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
                proposal = [{"RankedMatch": {"Provider": "anilist", "Id": "91", "Metadata": {
                    "Title": "Old suggestion", "Kind": "manga", "ProviderId": 91}, "Origin": {"Source": "anilist"}}}]
                db.execute("UPDATE metadata_suggestion SET queued=0, candidates=?, retry_at=NULL, revision=? WHERE series_key=?",
                           (json.dumps(proposal), "f" * 32, group["key"]))
                db.commit()

        legacy_proposal()

        outlier = next(file for file in group_files if "[Oouso]" in file["relativePath"])
        base_group = base + group["key"]
        owner.request(base_group + "/split-file", 204, method="POST", token=owner.csrf(),
                      body={"fileId": outlier["id"], "contentId": outlier["contentId"]})
        assert owner.files(root, f"?view=all&seriesKey={group['key']}")["total"] == 4
        draft_url = f"{LIBRARY_ROOTS}/{root}/import-drafts"
        draft = {"selected": "local", "drafts": {"local": {"values": {"title": "Draft only"}}},
                 "cover": {"kind": "automatic"}}
        draft_change = {"importRevision": folder["importRevision"], "draft": draft}
        draft_reply = json.loads(owner.request(draft_url + "/" + group["key"], 200, method="PUT",
                                              token=owner.csrf(), body=draft_change))
        second = Browser(address)
        second.sign_in(password)
        assert json.loads(second.request(draft_url, 200))[group["key"]] == draft_reply
        owner.request(draft_url + "/" + group["key"], 409, method="PUT", token=owner.csrf(), body=draft_change)
        pending_file = next(file for file in group_files if file["id"] != outlier["id"])
        coverage = base_group + "/coverage"
        version = f"/api/versions/{root}/files/{pending_file['id']}"
        owner.request(coverage, 204, method="PUT", token=owner.csrf(),
                      body={"contentId": pending_file["contentId"], "volume": "4", "chapters": ["61"]})
        owner.request(version, 204, method="PUT", token=owner.csrf(),
                      body={"contentId": pending_file["contentId"], "language": "fr", "revision": 0})
        assert json.loads(second.request(version, 200))["tags"]["language"] == "fr"
        assert json.loads(second.request(coverage + f"?contentId={pending_file['contentId']}", 200))[0]["chapter"] == "61"
        before_hashes = {file["relativePath"]: file["sha256"] for file in owner.files(root)["items"]}
        payload = {"rootIds": [root]}
        Browser(address).request(reset, 401, method="POST", body=payload)
        owner.request(reset, 400, method="POST", body=payload)
        owner.request(reset, 409, method="POST", token=owner.csrf(), body={"rootIds": [other["id"]]})
        result = json.loads(owner.request(reset, 202, method="POST", token=owner.csrf(), body=payload))
        assert result == [{"rootId": root, "state": "queued"}], result
        until = time.monotonic() + 20
        while time.monotonic() < until:
            status = next(folder for folder in owner.roots() if folder["id"] == root)
            if status["state"] == "complete":
                break
            time.sleep(0.1)
        assert status["state"] == "complete" and status["importRevision"] == folder["importRevision"] + 1
        if supports_quick_scan(source):
            assert status["lastScan"]["reusedFiles"] == len(files), status["lastScan"]
        (proposed,) = json.loads(owner.request("/api/metadata-suggestions?search=Dirty+Deeds", 200))["items"]
        assert proposed["revision"] != "f" * 32 and not proposed.get("metadataSuggestions")
        assert json.loads(owner.request(reader, 200))["chapters"] == chapters
        assert owner.files(root, f"?view=all&seriesKey={group['key']}")["total"] == 5
        assert {file["relativePath"]: file["sha256"] for file in owner.files(root)["items"]} == before_hashes
        assert json.loads(second.request(draft_url, 200)) == {}
        assert json.loads(second.request(version, 200))["tags"]["language"] is None
        assert not any(row["chapter"] == "61" for row in json.loads(second.request(
            coverage + f"?contentId={pending_file['contentId']}", 200)))
        owner.request(draft_url + "/" + group["key"], 409, method="PUT", token=owner.csrf(),
                      body={**draft_change, "revision": draft_reply["revision"]})
        owner.request(coverage, 204, method="PUT", token=owner.csrf(),
                      body={"contentId": pending_file["contentId"], "volume": "3", "chapters": ["42"]})
        metadata = base + group["key"] + "/metadata"
        edit = {"title": group["title"], "kind": "manga", "summary": "Reviewed locally", "reviewFiles": group["reviewFiles"]}
        owner.request(metadata, 409, method="PUT", token=owner.csrf(), body={**edit, "importRevision": folder["importRevision"]})
        saved = json.loads(owner.request(metadata, 200, method="PUT", token=owner.csrf(),
                                         body={**edit, "importRevision": status["importRevision"]}))
        assert "providerId" not in saved and saved["summary"] == edit["summary"]
        assert owner.series(root, "?view=library&search=Dirty+Deeds")["total"] == 1

        published = json.loads(owner.request(coverage + f"?contentId={pending_file['contentId']}&published=true", 200))
        assert published == [{"volume": "3", "chapter": "42"}]

        copy = media / "archive" / "Identical copy.cbz"
        copy.write_bytes((source / "Blue Fixture v02.cbz").read_bytes())
        owner.request(f"{LIBRARY_ROOTS}/{other['id']}", 200, method="PUT", token=owner.csrf(),
                      body={"path": other["path"], "kind": "import"})
        owner.scan(other["id"])
        (duplicate,) = owner.files(other["id"], "?view=all")["items"]
        assert duplicate["associationConfirmed"] and duplicate["seriesKey"] == blue["key"], duplicate
        assert duplicate["indexedLocations"] == 2
        matches = json.loads(owner.request(f"/api/file-operations/duplicates/{other['id']}/series/{blue['key']}/group?kind=bytes", 200))
        assert copy.name in {match["relativePath"] for match in matches}, matches
        assert owner.files(other["id"], "?view=pending")["total"] == 0
        assert owner.files(other["id"], "?view=ready")["total"] == 0
        assert json.loads(owner.request(reader, 200))["chapters"] == chapters


def verify_maintenance_resets(executable, fixture):
    media, data = fixture / "reset-media", fixture / "reset-data"
    create_managed_fixture(media)
    source_file = media / "primary" / "Chapter 1.cbz"
    target_file = media / "archive" / "Chapter 1.cbz"
    contents = source_file.read_bytes()
    password = uuid4().hex
    endpoint = "/api/maintenance/resets"
    operations = "/api/file-operations"

    def preview(owner, level, roots=(), expected=200):
        return json.loads(owner.request(endpoint + "/preview", expected, method="POST", token=owner.csrf(),
                                        body={"level": level, "rootIds": list(roots)}))

    def apply(owner, plan, expected=200, text=None):
        return json.loads(owner.request(endpoint + "/apply", expected, method="POST", token=owner.csrf(),
                                        body={"token": plan["token"], "confirmation": text if text is not None else plan["confirmation"]}))

    with start_app(executable, data, media, password) as url:
        wait_for_server(url)
        Browser(url).request(endpoint, 401)
        owner = Browser(url)
        owner.sign_in(password)
        source, target = owner.roots()
        source_id, target_id = source["id"], target["id"]
        for folder, kind, name in [(source, "both", "Reset source"), (target, "library", "Retained target")]:
            owner.request(f"{LIBRARY_ROOTS}/{folder['id']}", 200, method="PUT", token=owner.csrf(),
                          body={"path": folder["path"], "kind": kind, "name": name, "managed": True, "allowDeletion": True})
        owner.request(f"{LIBRARY_ROOTS}/{source_id}/intake-target", 204, method="PUT", token=owner.csrf(),
                      body={"targetRoot": target_id})
        owner.scan(source_id)
        (file,) = owner.files(source_id)["items"]
        series = f"{LIBRARY_ROOTS}/{source_id}/series/{file['seriesKey']}"
        owner.request(series + "/metadata", 200, method="PUT", token=owner.csrf(), body={"title": "Reset Fixture", "kind": "manga"})
        transfer = json.loads(owner.request(operations + "/preview", 200, method="POST", token=owner.csrf(), body={
            "sourceRoot": source_id, "targetRoot": target_id, "fileId": file["id"],
            "targetPath": target_file.name, "intakeTransfer": True,
        }))
        operation = f"{operations}/{transfer['id']}"
        token = owner.csrf()
        if os.name == "nt":
            # Standard Windows file reads allow another reader but block renaming the open file.
            staging = target_file.with_name(f".manga-organizer-{UUID(transfer['id']).hex}-apply.part")
            with source_file.open("rb") as sample, ThreadPoolExecutor(max_workers=1) as executor:
                move = executor.submit(owner.request, operation + "/apply", 200, method="POST", token=token)
                try:
                    deadline = time.monotonic() + 5
                    while not staging.exists() and not move.done() and time.monotonic() < deadline:
                        time.sleep(0.01)
                    if move.done():
                        move.result()
                        raise AssertionError("The source was moved while a reader held it open")
                    assert staging.exists(), "The transfer did not stage the destination"
                    time.sleep(0.1)
                finally:
                    sample.close()
                move.result()
        else:
            owner.request(operation + "/apply", 200, method="POST", token=token)
        recovery = data / "file-recovery" / f"{UUID(transfer['id']).hex}.backup"
        assert recovery.read_bytes() == contents
        source_file.write_bytes(contents)
        owner.scan(source_id)

        book = "/api/reader/" + file["contentId"]
        owner.request(book + "/progress", 200, method="PUT", token=owner.csrf(),
                      body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 0, "completed": True})
        cancelled = preview(owner, "progress")
        assert any(change["count"] for change in cancelled["affected"])
        assert json.loads(owner.request(endpoint, 200)) == []
        apply(owner, cancelled, 400, "WRONG")
        owner.request(book + "/progress", 200, method="PUT", token=owner.csrf(),
                      body={"updateId": str(uuid4()), "baseRevision": 1, "pageIndex": 0, "completed": False})
        apply(owner, cancelled, 409)
        assert json.loads(owner.request(book, 200))["progress"]["revision"] == 2

        plan = preview(owner, "progress")
        backup_root = data / "maintenance-backups"
        backup_root.write_text("Fixture destination creation failure")
        try:
            apply(owner, plan, 503)
            assert json.loads(owner.request(book, 200))["progress"]["revision"] == 2
        finally:
            backup_root.unlink()
        progress = apply(owner, preview(owner, "progress"))
        backup_path = backup_root / progress["backupDirectory"]
        assert (backup_path / "manifest.json").is_file()
        assert json.loads(owner.request(book, 200))["progress"]["revision"] == 0
        with closing(sqlite3.connect(backup_path / "organizer.sqlite")) as backup:
            assert backup.execute("PRAGMA integrity_check").fetchone() == ("ok",)
            assert backup.execute("SELECT revision FROM reading_progress").fetchone() == (2,)

        with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
            db.execute("UPDATE library_root SET state = 'queued' WHERE lower(id) = ?", (source_id,))
        preview(owner, "catalog", [source_id], 409)
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
            db.execute("UPDATE library_root SET state = 'complete' WHERE lower(id) = ?", (source_id,))

        catalog = apply(owner, preview(owner, "catalog", [source_id]))
        assert owner.files(source_id)["total"] == 0
        assert owner.files(target_id, "?view=library")["total"] == 1
        assert source_file.read_bytes() == target_file.read_bytes() == contents
        assert recovery.read_bytes() == contents

        configuration = apply(owner, preview(owner, "configuration", [source_id]))
        saved = next(folder for folder in owner.roots() if folder["id"] == source_id)
        assert saved["kind"] == "library" and not saved["managed"] and not saved["allowDeletion"] and saved["intakeTargetId"] is None
        assert saved["name"] is None and Path(saved["path"]).samefile(source_file.parent)
        assert recovery.read_bytes() == contents
        assert [record["id"] for record in json.loads(owner.request(endpoint, 200))] == [configuration["id"], catalog["id"], progress["id"]]

    with start_app(executable, data, media, None) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        assert len(json.loads(owner.request(endpoint, 200))) == 3
        assert json.loads(owner.request(book, 200))["progress"]["revision"] == 0

        current_source = next(folder for folder in owner.roots() if folder["id"] == source_id)
        owner.request(f"{LIBRARY_ROOTS}/{source_id}", 200, method="PUT", token=owner.csrf(),
                      body={"path": current_source["path"], "kind": "both", "name": "Keep this configuration", "managed": True})
        owner.request(f"{LIBRARY_ROOTS}/{source_id}/intake-target", 204, method="PUT", token=owner.csrf(),
                      body={"targetRoot": target_id})
        owner.request(book + "/progress", 200, method="PUT", token=owner.csrf(),
                      body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 0, "completed": True})
        reader_token = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
            db.execute("""
                INSERT INTO reader_preference(owner_id, work_key, direction, layout, fit, zoom, zone_width)
                SELECT owner_id, ?, 'rtl', 'single', 'page', 100, 15 FROM reading_progress
                """, ("",))
            db.execute("""
                INSERT INTO reader_preference(owner_id, work_key, direction, layout, fit, zoom, zone_width)
                SELECT owner_id, 'reader-profile/manga', 'rtl', 'single', 'page', 100, 15 FROM reading_progress
                UNION ALL SELECT owner_id, 'fixture-work', 'rtl', 'single', 'page', 100, 15 FROM reading_progress
                """)
            db.execute("INSERT INTO series_collection VALUES (?, 'Reset collection', NULL)", (uuid4().hex,))
            db.execute("INSERT INTO provisional_chapter_number VALUES ('fixture-work', 4, 0, '3.5')")
            db.execute("""
                INSERT INTO provisional_chapter_read(owner_id, work_key, slot)
                SELECT owner_id, 'fixture-work', 4 FROM reading_progress
                """)
            db.execute("""
                INSERT INTO series_metadata_provider (series_id, provider, external_id)
                SELECT id, 'anilist', '934' FROM series_metadata WHERE title = 'Reset Fixture'
                """)

        owner.request(endpoint + "/preview", 400, method="POST", token=owner.csrf(),
                      body={"level": "library", "rootIds": [source_id]})
        full_plan = preview(owner, "library")
        assert full_plan["confirmation"] == "RESET LIBRARY AND IMPORT"
        apply(owner, full_plan, 400, "RESET LIBRARY")
        complete = apply(owner, preview(owner, "library"))
        assert complete["level"] == "library"
        assert json.loads(owner.request(endpoint, 200))[0]["id"] == complete["id"]
        owner.request("/api/yomi/v1", 200, bearer=reader_token)
        saved_folders = {folder["id"]: folder for folder in owner.roots()}
        assert all(saved_folders[root]["state"] == "idle" for root in (source_id, target_id))
        saved_source = saved_folders[source_id]
        assert saved_source["kind"] == "both" and saved_source["managed"] and saved_source["intakeTargetId"] == target_id
        assert saved_source["name"] == "Keep this configuration"
        for root in (source_id, target_id):
            assert owner.files(root)["total"] == owner.series(root, "?view=library")["total"] == 0
        assert source_file.read_bytes() == target_file.read_bytes() == recovery.read_bytes() == contents
        assert any(item["id"] == transfer["id"] for item in json.loads(owner.request(operations, 200)))
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
            assert db.execute("PRAGMA foreign_key_check").fetchall() == []
            assert db.execute("SELECT work_key FROM reader_preference ORDER BY work_key").fetchall() == [("",), ("reader-profile/manga",)]
            for table in ("content_metadata", "series_metadata", "series_metadata_provider", "series_collection",
                          "reading_progress", "canonical_chapter_state", "library_addition", "metadata_suggestion",
                          "provisional_chapter_number", "provisional_chapter_read", "yomi_virtual_chapter", "yomi_catalog_projection"):
                assert db.execute(f"SELECT COUNT(*) FROM {table}").fetchone()[0] == 0, table
        with closing(sqlite3.connect(backup_root / complete["backupDirectory"] / "organizer.sqlite")) as backup:
            assert backup.execute("SELECT completed FROM reading_progress").fetchone() == (1,)
            assert backup.execute("SELECT COUNT(*) FROM series_metadata_provider").fetchone() == (1,)
            assert backup.execute("SELECT label FROM provisional_chapter_number").fetchone() == ("3.5",)
            assert backup.execute("SELECT slot FROM provisional_chapter_read").fetchone() == (4,)

        for root in (target_id, source_id):
            owner.scan(root, full=True)
            assert owner.files(root)["total"] == 1
            assert owner.series(root, "?view=library")["total"] == 0
        assert owner.files(source_id, "?view=pending")["total"] == 1
        assert json.loads(owner.request(book, 200))["progress"]["revision"] == 0

    restored_data = fixture / "reset-restore"
    copytree(backup_path, restored_data)
    with start_app(executable, restored_data, media, None) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        assert json.loads(owner.request(book, 200))["progress"]["revision"] == 2
        assert any(item["id"] == transfer["id"] for item in json.loads(owner.request(operations, 200)))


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


def verify_reviewed_series_structure(executable, fixture):
    primary = fixture / "series-structure-media" / "primary"
    primary.mkdir(parents=True)
    (primary.parent / "archive").mkdir()
    data = fixture / "series-structure-data"
    for label, color in (("1", 90), ("1.5", 95), ("3", 100)):
        with ZipFile(primary / f"Series Structure Ch.{label}.cbz", "w") as archive:
            archive.writestr("01.png", synthetic_png(color, 20, 30))

    password = uuid4().hex
    with start_app(executable, data, primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        (series,) = owner.series(root, "?search=Series+Structure")["items"]
        key = series["key"]
        base = f"{LIBRARY_ROOTS}/{root}/series/{key}"
        owner.request(base + "/metadata", 200, method="PUT", token=owner.csrf(),
                      body={"title": "Series Structure", "kind": "manga"})
        provider_id = str(uuid4())
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db, db:
            db.execute("""
                INSERT INTO series_metadata_provider(series_id, provider, external_id)
                SELECT metadata_id, 'mangadex', ? FROM series_metadata_binding WHERE series_key = ?
                """, (provider_id, key))
        owner.request(f"/api/providers/metadata/mangadex/{provider_id}/chapters", 404)
        owner.request(base + "/chapter-volume-map?published=true", 404)
        reviewed = base + "/reviewed-chapter-volumes?published=true"
        assert json.loads(owner.request(reviewed, 200)) == []
        owner.request(base + "/chapter-volume", 204, method="PUT", token=owner.csrf(),
                      body={"chapter": "1.5", "volume": "2"})
        assert json.loads(owner.request(reviewed, 200)) == [{"chapter": "1.5", "volume": "2"}]
        items = json.loads(owner.request(base + "/chapters?published=true", 200))["items"]
        assert {item["chapter"] for item in items} == {"1", "1.5", "3"}, items
        assert any(item["chapter"] == "1.5" and item["volume"] == "2" for item in items)
        assert json.loads(owner.request(base + "/provider-links?published=true", 200)) == [
            {"provider": "mangadex", "id": provider_id}]
        with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
            assert not db.execute("SELECT 1 FROM sqlite_schema WHERE name = 'series_provider_chapter_volume'").fetchone()


def verify_exact_reader_alignment(executable, fixture, verify_web=None):
    primary = fixture / "alignment-media" / "primary"
    primary.mkdir(parents=True)
    (primary.parent / "archive").mkdir()
    data = fixture / "alignment-data"

    def book(label, colors):
        with ZipFile(primary / f"Aligned Story {label}.cbz", "w") as archive:
            for number, color in enumerate(colors, start=1):
                archive.writestr("cover.png" if label == "Volume 2" and number == 1 else f"{number:02}.png", synthetic_png(color, 30, 40))

    book("Chapter 1 [English]", [45, 46])
    book("Chapter 1 [French]", [45, 46])
    book("Chapter 1 [Different layout]", [54, 55])
    book("Chapter 2", [47, 48])
    book("Volume 2", [44, 45, 46, 47, 48])

    # Identical decoded pages should remain separate release files for this test.
    with ZipFile(primary / "Aligned Story Chapter 1 [French].cbz", "a") as archive:
        archive.comment = b"French archive packaging"
    password = uuid4().hex
    with start_app(executable, data, primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root)
        (series,) = owner.series(root, "?search=Aligned+Story")["items"]
        key = series["key"]
        base = f"{LIBRARY_ROOTS}/{root}/series/{key}"
        owner.request(base + "/metadata", 200, method="PUT", token=owner.csrf(),
                      body={"title": "Aligned Story", "kind": "manga"})
        files = {item["relativePath"].removeprefix("Aligned Story ").removesuffix(".cbz"): item
                 for item in owner.files(root, f"?seriesKey={key}&view=library&includeCoverage=true")["items"]}
        assert len(files) == 5, files
        english, french, other, second, volume = (files[name] for name in (
            "Chapter 1 [English]", "Chapter 1 [French]", "Chapter 1 [Different layout]", "Chapter 2", "Volume 2"))
        changes = [{
            "fileId": file["id"], "contentId": file["contentId"], "seriesKey": file["seriesKey"],
            "revision": file["coverage"]["revision"], "volume": "2", "chapters": chapter_labels,
        } for file, chapter_labels in ((english, ["1"]), (french, ["1"]), (other, ["1"]), (second, ["2"]), (volume, ["1-2"]))]
        owner.request(f"{LIBRARY_ROOTS}/{root}/file-coverage?published=true", 204, method="PUT",
                      token=owner.csrf(), body={"changes": changes})

        def read(file, **extra):
            query = urlencode({"continuity": "true", "root": root, "series": key, "file": file["id"], **extra})
            return json.loads(owner.request(f"/api/reader/{file['contentId']}?{query}", 200))

        def progress(file, page, revision, **flags):
            query = urlencode({"file": file["id"], "root": root, "series": key})
            return json.loads(owner.request(f"/api/reader/{file['contentId']}/progress?{query}", 200, method="PUT",
                  token=owner.csrf(), body={"pageIndex": page, "baseRevision": revision, "updateId": str(uuid4()), **flags}))

        yomi_series = f"/api/yomi/v1/series/{root}/{key}"
        before = json.loads(owner.request(yomi_series, 200))["chapters"]
        assert volume["contentId"] in {entry["contentId"] for entry in before}

        whole = read(volume)
        assert [(span["chapter"], span["firstPage"], span["lastPage"]) for span in whole["continuity"]["chapters"]] == [
            ("1", 1, 2), ("2", 3, 4)], whole["continuity"]
        assert read(other, chapter="1", volume="2", fromContent=english["contentId"], fromPage=1)["continuity"]["resume"] is None
        assert read(french, chapter="1", volume="2", fromContent=english["contentId"], fromPage=1)["continuity"]["resume"]["pageIndex"] == 1
        assert read(volume, chapter="1", volume="2", fromContent=english["contentId"], fromPage=1)["continuity"]["resume"]["pageIndex"] == 2

        progress(english, 1, 0)
        projected = read(volume, chapter="1", volume="2")
        assert projected["continuity"]["resume"]["pageIndex"] == 2 and projected["progress"]["revision"] == 0
        if verify_web:
            verify_web(url, root, key, password, english, volume)

        skipped = progress(volume, 3, 0)
        reached_end = progress(volume, 4, skipped["revision"], completed=True, finishBoundary=True)
        assert reached_end["completed"] is False
        status = json.loads(owner.request(base + "/details?published=true", 200))["volumeStatus"]
        assert status["2"] is False
        owner.request(base + "/chapter-progress?published=true", 204, method="PUT", token=owner.csrf(),
                      body={"volume": "2", "chapter": "2", "completed": False})
        reset = progress(volume, 0, reached_end["revision"], completed=False)
        current = progress(volume, 1, reset["revision"])
        current = progress(volume, 2, current["revision"])
        current = progress(volume, 3, current["revision"])
        chapters = json.loads(owner.request(base + "/chapters?published=true&volume=2", 200))["items"]
        assert {chapter["chapter"]: chapter["completed"] for chapter in chapters} == {"1": True, "2": False}
        assert read(second, chapter="2", volume="2", fromContent=volume["contentId"], fromPage=4)["continuity"]["resume"]["pageIndex"] == 1
        status = json.loads(owner.request(base + "/details?published=true", 200))["volumeStatus"]
        assert status["2"] is False
        progress(second, 1, 0, completed=True, finishBoundary=True)
        status = json.loads(owner.request(base + "/details?published=true", 200))["volumeStatus"]
        assert status["2"] is True

        existing = json.loads(owner.request(yomi_series, 200))["chapters"]
        assert volume["contentId"] not in {entry["contentId"] for entry in existing}, existing
        assert english["contentId"] in {entry["contentId"] for entry in existing}
        for label in ("Chapter 1 [English]", "Chapter 1 [French]", "Chapter 1 [Different layout]", "Chapter 2"):
            (primary / f"Aligned Story {label}.cbz").unlink()
        owner.scan(root)
        slices = json.loads(owner.request(yomi_series, 200))["chapters"]
        assert [entry["chapter"] for entry in slices] == ["2", "1"], slices
        assert volume["contentId"] not in {entry["contentId"] for entry in slices}
        token = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
        mihon = Browser(url)
        first = "/api/yomi/v1/chapters/" + root + "/" + slices[1]["contentId"]
        manifest = json.loads(mihon.request(first, 200, bearer=token))
        assert manifest["pageCount"] == 2
        revision = "?revision=" + str(manifest["pageRevision"])
        assert mihon.request(first + "/pages/0" + revision, 200, bearer=token) == synthetic_png(45, 30, 40)
        assert mihon.request(first + "/pages/1" + revision, 200, bearer=token) == synthetic_png(46, 30, 40)
        mihon.request(first + "/pages/2" + revision, 404, bearer=token)
        old_url = f"/api/yomi/v1/chapters/{root}/{volume['contentId']}"
        assert json.loads(mihon.request(old_url, 200, bearer=token))["pageCount"] == 5


def verify_archive_chapter_folders(executable, fixture):
    primary = fixture / "folder-chapters-media" / "primary"
    series_folder = primary / "Folder Chapters"
    covers = series_folder / "CoVeRs"
    loose = primary / "Loose Pages" / "Chapter 1"
    for folder in (covers, loose):
        folder.mkdir(parents=True)
        for page in range(1, 3):
            (folder / f"{page:03}.png").write_bytes(synthetic_png(page, 30, 40))
    (series_folder / "cover.png").write_bytes(synthetic_png(10, 30, 40))
    volume_name = "Folder Chapters - Volume_01.cbz"
    with ZipFile(series_folder / volume_name, "w") as archive:
        for chapter in reversed(range(1, 10)):
            for page in reversed(range(2)):
                archive.writestr(f"Vol.1 Ch.{chapter} - Chapter Title/{page:03}.png", synthetic_png(chapter * 2 + page, 30, 40))
    incomplete_name = "Incomplete Layout - Volume 2 Ch.1-2.cbz"
    with ZipFile(primary / incomplete_name, "w") as archive:
        for folder in ("Vol.2 Ch.1 - Start", "Vol.3 Ch.2 - Wrong Volume"):
            archive.writestr(f"{folder}/001.png", synthetic_png(38, 30, 40))
    # EA11: flat declared 1–11 with 239 generated pages; a declaration
    # alone must not yield virtual per-chapter page boundaries.
    flat_name = "Flat Declaration c001-011 (v01).cbz"
    with ZipFile(primary / flat_name, "w") as archive:
        for page in range(239):
            archive.writestr(f"{page:03}.png", synthetic_png(41, 30, page, width=3, height=4))
    # EA01/EA04/EA07: rich folder claims are understood by the typed
    # parser, but new physical layouts are not enabled in T02.
    rich_name = "Rich Folder Evidence Vol.02.cbz"
    with ZipFile(primary / rich_name, "w") as archive:
        for number, folder in enumerate(("C07.5a Shopping Special [Fixture]", "C07.5b Omake [Fixture]",
                                         "15", "Vol.02 Ch.0008.5 - Arrival (Part 2) (en) [Fixture]")):
            archive.writestr(f"{folder}/001.png", synthetic_png(43, 30, number))
    # P23/EA10/EA11: title-only archive with real child-folder evidence,
    # next to an explicitly numbered release. No fabricated chapter 1.
    collection = primary / "Unnumbered Collection"
    collection.mkdir()
    collection_name = "Unnumbered Collection/Unnumbered Collection.cbz"
    sibling_name = "Unnumbered Collection/Unnumbered Collection Ch.2.cbz"
    with ZipFile(primary / collection_name, "w") as archive:
        for number, folder in enumerate(("Ch. 1", "Ch. 2", "Ch. Extra/Ch. 1.5", "Ch. Extra/Ch. 3.5", "#")):
            archive.writestr(f"{folder}/001.png", synthetic_png(44, 30, number))
    with ZipFile(primary / sibling_name, "w") as archive:
        archive.writestr("001.png", synthetic_png(45, 30, 1))
    password = uuid4().hex
    with start_app(executable, fixture / "folder-chapters-data", primary.parent, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root, full=True)
        inventory = owner.files(root, "?view=all&includeCoverage=true")["items"]
        by_path = {entry["relativePath"]: entry for entry in inventory}
        assert set(by_path) == {f"Folder Chapters/{volume_name}", incomplete_name, "Loose Pages/Chapter 1",
                                flat_name, rich_name, collection_name, sibling_name}, by_path
        flat = by_path[flat_name]
        assert flat["volume"] == "1" and flat["chapter"] is None
        assert flat["coverage"]["chapters"] == list(map(str, range(1, 12))), flat
        rich = by_path[rich_name]
        assert rich["volume"] == "2" and rich["chapter"] is None and rich["coverage"]["chapters"] == [], rich
        unnumbered = by_path[collection_name]
        sibling = by_path[sibling_name]
        assert unnumbered["chapter"] is None and unnumbered["coverage"]["chapters"] == [], unnumbered
        assert sibling["chapter"] == "2" and sibling["coverage"]["chapters"] == ["2"], sibling
        for release, title, pages in ((flat, "Flat Declaration", 239), (rich, "Rich Folder Evidence", 4)):
            group_key = release["seriesKey"]
            owner.request(f"{LIBRARY_ROOTS}/{root}/series/{group_key}/metadata", 200, method="PUT",
                          token=owner.csrf(), body={"title": title, "kind": "manga"})
            yomi_fallback = json.loads(owner.request(f"/api/yomi/v1/series/{root}/{group_key}", 200))["chapters"]
            assert yomi_fallback == [{"contentId": release["contentId"], "title": f"Volume {release['volume']}",
                                      "chapter": None}], yomi_fallback
            assert json.loads(owner.request(f"/api/reader/{release['contentId']}", 200))["pageCount"] == pages
        file = by_path[f"Folder Chapters/{volume_name}"]
        assert file["coverage"]["chapters"] == [str(number) for number in range(1, 10)], file
        key = file["seriesKey"]
        base = f"{LIBRARY_ROOTS}/{root}/series/{key}"
        owner.request(base + "/metadata", 200, method="PUT", token=owner.csrf(),
                      body={"title": "Folder Chapters", "kind": "manga"})
        release_context = urlencode({"root": root, "series": key, "file": file["id"]})
        reader = f"/api/reader/{file['contentId']}"
        def manifest():
            return json.loads(owner.request(f"{reader}?{release_context}&continuity=true&volume=1&chapter=3", 200))
        state = manifest()
        assert state["continuity"]["resume"]["pageIndex"] == 4, state
        assert [(span["chapter"], span["firstPage"], span["lastPage"]) for span in state["continuity"]["chapters"]] == [
            (str(chapter), (chapter - 1) * 2, chapter * 2 - 1) for chapter in range(1, 10)]
        revision = state["progress"]["revision"]
        for index in (4, 5, 6):
            progress = json.loads(owner.request(f"{reader}/progress?{release_context}", 200, method="PUT",
                token=owner.csrf(), body={"pageIndex": index, "baseRevision": revision, "updateId": str(uuid4())}))
            revision = progress["revision"]
        chapters = json.loads(owner.request(base + "/chapters?published=true&volume=1", 200))["items"]
        assert [chapter["chapter"] for chapter in chapters if chapter["completed"]] == ["3"], chapters
        yomi = json.loads(owner.request(f"/api/yomi/v1/series/{root}/{key}", 200))["chapters"]
        assert [chapter["chapter"] for chapter in yomi] == [str(number) for number in range(9, 0, -1)], yomi
        assert file["contentId"] not in {chapter["contentId"] for chapter in yomi}
        for chapter, entry in zip(range(9, 0, -1), yomi):
            endpoint = f"/api/yomi/v1/chapters/{root}/{entry['contentId']}"
            manifest = json.loads(owner.request(endpoint, 200))
            assert manifest["pageCount"] == 2
            revision = "?revision=" + str(manifest["pageRevision"])
            assert owner.request(endpoint + "/pages/0" + revision, 200) == synthetic_png(chapter * 2, 30, 40)
            assert owner.request(endpoint + "/pages/1" + revision, 200) == synthetic_png(chapter * 2 + 1, 30, 40)
        invalid = by_path[incomplete_name]
        owner.request(f"{LIBRARY_ROOTS}/{root}/series/{invalid['seriesKey']}/metadata", 200, method="PUT",
                      token=owner.csrf(), body={"title": "Incomplete Layout", "kind": "manga"})
        fallback = json.loads(owner.request(f"/api/yomi/v1/series/{root}/{invalid['seriesKey']}", 200))["chapters"]
        assert fallback == [{"contentId": invalid["contentId"], "title": "Volume 2 · Chapter 1", "chapter": None}], fallback
        full = f"/api/yomi/v1/chapters/{root}/{invalid['contentId']}"
        assert json.loads(owner.request(full, 200))["pageCount"] > 1

        inferred_peer = "Folder Chapters - Volume_01 [Alternate].cbz"
        with ZipFile(series_folder / inferred_peer, "w") as archive:
            for chapter in (2, 3):
                archive.writestr(f"Vol.1 Ch.{chapter} - Alternate/001.png", synthetic_png(55, chapter, 40))
        owner.scan(root)
        queue = f"/api/file-operations/duplicates/{root}/series/{key}/queue"
        inferred_paths = {f"Folder Chapters/{name}" for name in (volume_name, inferred_peer)}
        series_files = owner.files(root, f"?seriesKey={key}&includeCoverage=true")["items"]
        assert next(entry for entry in series_files if entry["relativePath"].endswith(inferred_peer))["coverage"]["chapters"] == ["2", "3"]
        overlaps = json.loads(owner.request(f"{queue}?status=pending&kind=chapter", 200))
        assert overlaps["total"] == 2
        assert {item["relativePath"]: item["reasons"] for item in overlaps["items"]} == {
            path: ["chapter"] for path in inferred_paths
        }
        assert json.loads(owner.request(f"{queue}?status=pending&kind=volume", 200)) == {"total": 0, "items": []}

        unknown = "Folder Chapters - Volume_01 [Unassigned].cbz"
        with ZipFile(series_folder / unknown, "w") as archive:
            archive.writestr("001.png", synthetic_png(56, 30, 40))
        owner.scan(root)
        volumes = json.loads(owner.request(f"{queue}?status=pending&kind=volume", 200))
        assert volumes["total"] == 3
        assert {item["relativePath"] for item in volumes["items"]} == inferred_paths | {f"Folder Chapters/{unknown}"}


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


def verify_package_webui(browser):
    html = browser.request("/", 200).decode()
    assert "<title>Yomifold Server</title>" in html
    (script,) = re.findall(r'<script[^>]+src="([^"]+)"', html)
    assert browser.request(script, 200)
    (stylesheet,) = re.findall(r'<link[^>]+rel="stylesheet"[^>]+href="([^"]+)"', html)
    assert browser.request(stylesheet, 200)
    assert browser.headers.get_content_type() == "text/css"


def verify_installed_app(executable, fixture):
    """Check the packaged payload and database startup."""
    media = fixture / "installed-media"
    create_media_fixture(media)
    password = uuid4().hex
    data = fixture / "installed-data"
    with start_app(executable, data, media, password) as url:
        wait_for_server(url)
        browser = Browser(url)
        verify_package_webui(browser)
        browser.request("/api/server", 401)
        browser.sign_in(password)
        identity = browser.server_id()
        roots = browser.roots()
        root = next(root for root in roots if Path(root["path"]).samefile(media / "primary"))
        browser.scan(root["id"])
        assert browser.files(root["id"], "?limit=100")
        assert (data / "organizer.sqlite").is_file()
    with start_app(executable, data, media, password) as url:
        wait_for_server(url)
        browser = Browser(url)
        browser.sign_in(password)
        assert browser.server_id() == identity
    print("Passed installed WebUI, authentication, library scan, database and restart")


def timed_check(name, check, *args, **kwargs):
    started = time.monotonic()
    print(f"Starting {name}", flush=True)
    try:
        return check(*args, **kwargs)
    finally:
        print(f"{name}: {time.monotonic() - started:.1f}s", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--app", type=Path, help="published executable")
    mode.add_argument("--image", help="built Docker image")
    mode.add_argument("--installed-app", type=Path, help="packaged executable (targeted package smoke)")
    target = parser.parse_args()
    with tempfile.TemporaryDirectory() as fixture:
        if target.installed_app:
            timed_check("installed application", verify_installed_app, str(target.installed_app.resolve()), Path(fixture))
            return
        media = Path(fixture) / "media"
        create_media_fixture(media)
        managed_media = Path(fixture) / "managed-media"
        create_managed_fixture(managed_media)
        if target.app:
            executable = str(target.app.resolve())
            timed_check("verify_web_setup", verify_web_setup, executable, Path(fixture), media)
            timed_check("verify_external_metadata", verify_external_metadata, executable, Path(fixture))
            timed_check("verify_metadata_providers", verify_metadata_providers, executable, Path(fixture))
            timed_check("verify_reviewed_series_structure", verify_reviewed_series_structure, executable, Path(fixture))
            timed_check("verify_exact_reader_alignment", verify_exact_reader_alignment, executable, Path(fixture))
            timed_check("verify_reader_delivery_restart", verify_reader_delivery_restart, executable, Path(fixture))
            timed_check("verify_archive_chapter_folders", verify_archive_chapter_folders, executable, Path(fixture))
            timed_check("verify_existing_intake_match", verify_existing_intake_match, executable, Path(fixture))
            timed_check("verify_metadata_queue", verify_metadata_queue, executable, Path(fixture))
            timed_check("verify_metadata_queue_wake", verify_metadata_queue_wake, executable, Path(fixture))
            timed_check("verify_scan_checkpoints", verify_scan_checkpoints, executable, Path(fixture))
            timed_check("verify_import_evidence_reset", verify_import_evidence_reset, executable, Path(fixture))
            timed_check("verify_maintenance_resets", verify_maintenance_resets, executable, Path(fixture))
            data_dir = Path(fixture) / "data"
            smoke(lambda password: start_app(executable, data_dir, media, password), media, data_directory=data_dir)
            managed_data = Path(fixture) / "managed-data"
            verify_managed_files(lambda password: start_app(executable, managed_data, managed_media, password), managed_media,
                                 data_directory=managed_data)
        else:
            volume = f"manga-smoke-{uuid4().hex}"
            subprocess.run(["docker", "volume", "create", volume], check=True, stdout=subprocess.DEVNULL)
            try:
                smoke(lambda password: start_container(target.image, volume, media, password), media, readonly=True)
            finally:
                subprocess.run(["docker", "volume", "rm", volume], check=True, stdout=subprocess.DEVNULL)
            managed_volume = f"manga-managed-{uuid4().hex}"
            subprocess.run(["docker", "volume", "create", managed_volume], check=True, stdout=subprocess.DEVNULL)
            try:
                verify_managed_files(lambda password: start_container(target.image, managed_volume, managed_media, password, readonly=False),
                                     managed_media, shared_permissions=True)
            finally:
                subprocess.run(["docker", "volume", "rm", managed_volume], check=True, stdout=subprocess.DEVNULL)
    print("Passed WebUI assets, authentication, CSRF, scans, covers, metadata, reader handoff, and reviewed file operations")


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        if os.environ.get("GITHUB_ACTIONS") == "true":
            frames = traceback.extract_tb(error.__traceback__)
            location = frames[-2] if len(frames) > 1 and frames[-1].name == "request" else frames[-1]
            message = f"{location.name}: {type(error).__name__} {error}"
            message = message.replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
            print(f"::error file=tests/foundation_smoke.py,line={location.lineno}::{message}")
        raise
