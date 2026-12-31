"""Verify the packaged offline migration command against fresh and legacy SQLite files."""

import argparse
from contextlib import closing
from hashlib import sha256
import json
import os
from pathlib import Path
from shutil import copyfile
import sqlite3
import subprocess
from tempfile import TemporaryDirectory
from uuid import uuid4

from foundation_smoke import Browser, LIBRARY_ROOTS, drop_chapter_availability_schema, drop_metadata_polling_schema, drop_native_extension_repository_schema, drop_published_cover_schema, drop_reading_summary_schema, drop_structure_source_schema, start_app, wait_for_server


MIGRATIONS = Path(__file__).resolve().parents[1] / "src" / "MangaOrganizer.Server" / "Migrations"


def run_migrations(app, data, expected=0):
    env = dict(os.environ, MANGA_ORGANIZER_DATA_DIR=str(data), ASPNETCORE_URLS="http://0.0.0.0:0")
    env.pop("MANGA_ORGANIZER_BOOTSTRAP_PASSWORD", None)
    result = subprocess.run([app, "--migrate"], env=env, text=True, capture_output=True, timeout=30)
    assert result.returncode == expected, (result.returncode, result.stdout, result.stderr)
    return result


def entries(data):
    with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
        return database.execute("SELECT version, name, applied_at FROM schema_migration ORDER BY version").fetchall()

def verified_snapshot(data, source_schema, target_schema):
    (backup,) = (data / "upgrade-backups").iterdir()
    manifest = json.loads((backup / "manifest.json").read_text(encoding="utf-8"))
    assert manifest["SourceSchema"] == source_schema and manifest["TargetSchema"] == target_schema
    for item in manifest["Files"]:
        content = (backup / item["Path"]).read_bytes()
        assert len(content) == item["Bytes"] and sha256(content).hexdigest() == item["Sha256"]
    with closing(sqlite3.connect(backup / "organizer.sqlite")) as database:
        assert database.execute("PRAGMA integrity_check").fetchone() == ("ok",)
    return backup


def restore_tuple_reading_schema(database):
    # Remove newer dependent views before dropping their source columns.
    drop_structure_source_schema(database)
    database.execute("ALTER TABLE series_metadata DROP COLUMN title_variants")
    for name in ("0012-chapter-editions.sql", "0014-preferred-chapter-release.sql"):
        script = (MIGRATIONS / name).read_text(encoding="utf-8")
        database.execute(script.split(";", 1)[0])
    labels = (MIGRATIONS / "0036-canonical-chapters.sql").read_text(encoding="utf-8")
    database.executescript("DROP VIEW existing_chapter_labels; CREATE VIEW existing_chapter_labels AS" +
                           labels.split("CREATE VIEW existing_chapter_labels AS", 1)[1])
    database.execute("DROP TRIGGER cover_reading_canonical_chapter_state_update")
    database.execute("DROP TABLE yomi_chapter_slice")
    database.execute("DROP TABLE reader_chapter_alignment")
    for column in ("imported_completed", "imported_preferred_content_id"):
        database.execute(f"ALTER TABLE canonical_chapter_state DROP COLUMN {column}")
    database.executescript("""
        CREATE TRIGGER cover_reading_canonical_chapter_state_update
        AFTER UPDATE OF chapter_id, owner_id, completed, completion_members ON canonical_chapter_state
        BEGIN
            INSERT INTO cover_reading_invalidate
                SELECT work_key, OLD.owner_id FROM canonical_chapter WHERE id = OLD.chapter_id
                UNION SELECT work_key, NEW.owner_id FROM canonical_chapter WHERE id = NEW.chapter_id;
        END;
        """)


def drop_work_crosswalk_schema(database):
    drop_metadata_polling_schema(database)
    restore_tuple_reading_schema(database)
    database.execute("DROP TABLE import_release_draft")
    database.execute("DROP TABLE import_file_coverage")
    database.execute("DROP TABLE import_series_draft")
    database.execute("ALTER TABLE library_folder DROP COLUMN import_revision")
    database.execute("ALTER TABLE library_file DROP COLUMN refresh_import_evidence")
    drop_reading_summary_schema(database)
    database.execute("ALTER TABLE series_cover_preference DROP COLUMN source_sha256")
    database.execute("DROP TABLE provider_metadata_cache")
    database.execute("DROP TABLE provider_listing_cache")
    legacy_chapters = (MIGRATIONS / "0036-canonical-chapters.sql").read_text(encoding="utf-8")
    legacy_coverage = legacy_chapters.split("CREATE VIEW canonical_legacy_coverage AS", 1)[1].split("CREATE VIEW existing_chapter_labels", 1)[0]
    database.executescript("""
        ALTER TABLE series_metadata ADD COLUMN provider_id INTEGER CHECK (provider_id > 0);
        UPDATE series_metadata SET provider_id = (SELECT CAST(external_id AS INTEGER) FROM series_metadata_provider
            WHERE series_id = series_metadata.id AND provider = 'anilist');
        CREATE UNIQUE INDEX series_metadata_anilist_id ON series_metadata(provider_id) WHERE provider_id IS NOT NULL;
        DROP VIEW canonical_legacy_coverage;
        CREATE VIEW canonical_legacy_coverage AS
        """ + legacy_coverage + """
        DROP TABLE series_metadata_provider;
        ALTER TABLE series_metadata DROP COLUMN field_origins;
        """)
    database.executescript("""
        DROP TABLE reader_page_delivery;
        ALTER TABLE reader_preference DROP COLUMN continuous_releases;
        ALTER TABLE series_metadata DROP COLUMN staff_credits;
        ALTER TABLE series_metadata DROP COLUMN manual_author;
        ALTER TABLE series_metadata DROP COLUMN manual_artist;
        DROP VIEW chapter_edition_member;
        DROP VIEW chapter_reference;
        DROP TABLE canonical_chapter_state;
        DROP TABLE chapter_mapping_history;
        DROP TABLE chapter_mapping_exclusion;
        DROP TABLE chapter_automatic_mapping;
        DROP INDEX canonical_chapter_mapping_target;
        DROP TABLE catalog_work_redirect;
        DROP TABLE catalog_work_alias;
        DROP TABLE catalog_work;
        ALTER TABLE edition_volume_manifest DROP COLUMN absolute_numbering;
        """)


def drop_server_appearance_schema(database):
    database.execute("ALTER TABLE library_settings DROP COLUMN theme")
    database.execute("ALTER TABLE library_settings DROP COLUMN accent")


def drop_admission_and_chapter_schema(database):
    drop_work_crosswalk_schema(database)
    drop_server_appearance_schema(database)
    database.execute("DROP TABLE yomi_reader_token")
    database.executescript("""
        DROP TABLE intake_review_queue;
        ALTER TABLE library_folder DROP COLUMN allow_deletion;
        ALTER TABLE file_operation DROP COLUMN deletion_kind;
        ALTER TABLE library_settings DROP COLUMN cover_columns;
        ALTER TABLE library_settings DROP COLUMN page_size;
        ALTER TABLE library_file DROP COLUMN indexed_at;
        ALTER TABLE library_content DROP COLUMN archive_page_count;
        DROP TABLE volume_completion;
        DROP TABLE reader_preference;
        DROP TABLE reader_series_profile;
        DROP TABLE reader_profile_detection;
        ALTER TABLE reading_progress DROP COLUMN scroll_offset;
        DROP TABLE chapter_volume_link;
        ALTER TABLE library_settings DROP COLUMN update_channel;
        DROP VIEW existing_chapter_labels;
        DROP VIEW canonical_legacy_coverage;
        DROP VIEW chapter_location_work;
        DROP TABLE canonical_chapter_mapping;
        DROP TABLE canonical_chapter;
        DROP TABLE library_intake_rule;
        DROP TABLE library_intake_naming;
        ALTER TABLE release_tag DROP COLUMN source_evidence;
        ALTER TABLE release_tag DROP COLUMN source_type;
        DROP TABLE library_addition;
        """)


def verify_canonical_upgrade(app, fresh, data, target_version):
    data.mkdir()
    root = str(uuid4())
    with (closing(sqlite3.connect(fresh / "organizer.sqlite")) as source,
          closing(sqlite3.connect(data / "organizer.sqlite")) as database):
        source.backup(database)
        drop_admission_and_chapter_schema(database)
        database.executescript("""
            DROP TABLE release_alternative;
            DROP TABLE managed_trash_entry;
            ALTER TABLE file_operation DROP COLUMN trash_retention_days;
            ALTER TABLE series_metadata DROP COLUMN summary_markup;
            ALTER TABLE series_metadata DROP COLUMN alternate_titles;
            DROP TABLE file_association_review;
            ALTER TABLE content_metadata DROP COLUMN reviewed_locations_only;
            DROP TABLE library_scan_metadata;
            DROP TABLE library_scan_checkpoint;
            DROP TABLE library_sidecar_stamp;
            ALTER TABLE library_file DROP COLUMN scan_stamp;
            ALTER TABLE library_file DROP COLUMN scan_chapters;
            ALTER TABLE library_file DROP COLUMN scan_chapter_source;
            ALTER TABLE library_root DROP COLUMN last_scan;
            DROP TABLE series_release_metadata;
            DROP TABLE series_identity_alias;
            DROP TABLE series_cover_preference;
            DROP INDEX series_metadata_anilist_id;
            DROP INDEX content_metadata_series;
            ALTER TABLE series_metadata DROP COLUMN manual_tags;
            ALTER TABLE library_settings DROP COLUMN metadata_providers;
            ALTER TABLE metadata_suggestion DROP COLUMN lookup_state;
            ALTER TABLE metadata_suggestion DROP COLUMN lookup_failed;
            DROP TABLE IF EXISTS chapter_publication_declaration;
            DELETE FROM schema_migration WHERE version > 23;
            INSERT INTO library_settings(singleton) VALUES (1);
            INSERT INTO series_metadata(id, series_key, title, kind, provider_id, updated_at)
              VALUES ('first', 'alpha', 'Saved custom title', 'manga', 321, '2026-01-01'),
                     ('second', 'beta', 'Older duplicate title', 'manga', 321, '2026-01-01'),
                     ('local', 'gamma', 'Independent manual work', 'manga', NULL, '2026-01-01');
            INSERT INTO library_content(id, sha256) VALUES ('release', zeroblob(32)), ('bound', randomblob(32));
            INSERT INTO release_tag(content_id, language, color, censorship, edition_name, group_name, revision, updated_at)
              VALUES ('release', 'fr', 'unknown', 'uncensored', 'Digital edition', 'Confirmed group', 1, '2026-01-01');
            INSERT INTO content_metadata VALUES ('release', 'second'), ('bound', 'second');
            INSERT INTO chapter_completion VALUES ('owner', 'second', '2', '8', 1);
            INSERT INTO edition_volume_manifest VALUES ('edition', 'second', 'Verified edition', '2', '["8"]');
            """)
        database.execute("INSERT INTO library_root (id, path_key) VALUES (?, ?)", (root, str(data)))
        database.execute("INSERT INTO library_folder (root_id, path, kind) VALUES (?, ?, 'both')", (root, str(data)))
        database.execute("INSERT INTO series_metadata_binding VALUES (?, 'other-bound-key', 'second')", (root,))
        database.execute("""
            INSERT INTO library_file (root_id, relative_path, extension, size, modified_at, series_key, content_id)
            VALUES (?, 'Unbound release.cbz', 'cbz', 1, '2026-01-01', 'beta', 'release')
            """, (root,))
        database.commit()

    run_migrations(app, data)
    snapshot = verified_snapshot(data, 23, target_version)
    with closing(sqlite3.connect(snapshot / "organizer.sqlite")) as backup:
        assert backup.execute("SELECT COUNT(*) FROM series_metadata WHERE provider_id = 321").fetchone() == (2,)
    with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
        assert database.execute("PRAGMA foreign_key_check").fetchall() == []
        assert database.execute("SELECT allow_deletion FROM library_folder").fetchall() == [(0,)]
        assert database.execute("SELECT page_size FROM library_settings").fetchone() == (50,)
        assert database.execute("SELECT theme, accent FROM library_settings").fetchone() == ("yomi", "default")
        assert database.execute("SELECT edition_name, group_name, source_type FROM release_tag").fetchall() == [
            ("Digital edition", "Confirmed group", "unknown")
        ]
        assert database.execute("SELECT id, title FROM series_metadata ORDER BY id").fetchall() == [
            ("first", "Saved custom title"), ("local", "Independent manual work")
        ]
        assert database.execute("SELECT series_id, provider, external_id FROM series_metadata_provider").fetchall() == [("first", "anilist", "321")]
        assert "provider_id" not in [row[1] for row in database.execute("PRAGMA table_info(series_metadata)")]
        assert database.execute("SELECT * FROM series_identity_alias").fetchall() == [("second", "first")]
        assert database.execute("SELECT series_key, metadata_id FROM series_metadata_binding ORDER BY series_key").fetchall() == [
            ("beta", "first"), ("other-bound-key", "first")
        ]
        assert database.execute("SELECT DISTINCT metadata_id FROM content_metadata").fetchall() == [("first",)]
        assert database.execute("SELECT content_id, added_at FROM library_addition").fetchall() == [("release", None)]
        references = database.execute("SELECT id, work_key, source, volume, label FROM canonical_chapter").fetchall()
        assert len({row[0] for row in references}) == len(references)
        assert {(row[1], row[2], row[3], row[4]) for row in references} >= {
            ("second", "", "2", "8"), ("second", "Verified edition", "2", "8"),
        }
        history = database.execute("""
            SELECT alias.series_id, status.imported_completed, edition.chapters
            FROM series_identity_alias alias JOIN canonical_chapter chapter ON chapter.work_key = alias.previous_id
            JOIN canonical_chapter_state status ON status.chapter_id = chapter.id
            JOIN edition_volume_manifest edition ON edition.work_key = alias.previous_id
            """).fetchone()
        assert history == ("first", 1, '["8"]')
        try:
            database.execute("INSERT INTO series_metadata_provider VALUES ('local', 'anilist', '321', NULL)")
        except sqlite3.IntegrityError:
            pass
        else:
            raise AssertionError("AniList ID uniqueness was not enforced")


def verify_work_crosswalk_upgrade(app, fresh, data, target_version, previous_app):
    data.mkdir()
    if previous_app:
        run_migrations(previous_app, data)
    with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
        if previous_app is None:
            with closing(sqlite3.connect(fresh / "organizer.sqlite")) as source:
                source.backup(database)
            drop_work_crosswalk_schema(database)
            drop_server_appearance_schema(database)
            database.execute("ALTER TABLE series_cover_preference DROP COLUMN revision")
            database.execute("DROP TABLE yomi_reader_token")
            database.execute("ALTER TABLE library_settings DROP COLUMN metadata_providers")
            database.execute("ALTER TABLE metadata_suggestion DROP COLUMN lookup_state")
            database.execute("ALTER TABLE metadata_suggestion DROP COLUMN lookup_failed")
            drop_chapter_availability_schema(database)
            database.execute("DROP TABLE IF EXISTS chapter_publication_declaration")
            database.execute("DELETE FROM schema_migration WHERE version >= 55")
        assert database.execute("SELECT MAX(version) FROM schema_migration").fetchone() == (54,)
        database.executescript("""
            INSERT INTO series_metadata(id, series_key, title, kind, updated_at)
                VALUES ('work', 'group', 'Migration fixture', 'manga', '2026-01-01');
            INSERT INTO series_identity_alias VALUES ('previous-work', 'work');
            INSERT INTO library_content (id, sha256) VALUES ('release', zeroblob(32));
            INSERT INTO canonical_chapter(id, work_key, source, volume, label, kind) VALUES
                ('reference-a', 'previous-work', '', '', '7', 'chapter'),
                ('reference-b', 'work', '', '', '7', 'chapter'),
                ('reference-c', 'work', 'Volume-reset edition', '1', '7', 'chapter'),
                ('reference-d', 'work', 'Other edition', '2', '7', 'chapter');
            INSERT INTO canonical_chapter_mapping VALUES ('reference-c', 'reference-b', '2026-01-01');
            INSERT INTO chapter_completion VALUES ('owner', 'previous-work', '', '7', 1), ('owner', 'work', '', '7', 0);
            INSERT INTO preferred_chapter_release VALUES ('owner', 'previous-work', '', '7', 'release');
            INSERT INTO edition_volume_manifest VALUES
                ('volume-1', 'work', 'Volume-reset edition', '1', '["7", "Extra: Afterword"]'),
                ('volume-2', 'work', 'Other edition', '2', '["7", "7.05", "7.1 Part 2", "12"]');
            INSERT INTO edition_volume_release VALUES ('volume-2', 'release');
            INSERT INTO reading_progress(owner_id, content_id, page_index, page_count, revision, updated_at, scroll_offset)
                VALUES ('owner', 'release', 6, 21, 14, '2026-01-01', 0.4);
            """)

    run_migrations(app, data)
    backup = verified_snapshot(data, 54, target_version)
    with closing(sqlite3.connect(backup / "organizer.sqlite")) as snapshot:
        assert snapshot.execute("SELECT COUNT(*) FROM canonical_chapter").fetchone() == (4,)
        assert snapshot.execute("SELECT MAX(version) FROM schema_migration").fetchone() == (54,)
    if previous_app:
        restored = data.parent / "work-crosswalk-restored"
        restored.mkdir()
        copyfile(backup / "organizer.sqlite", restored / "organizer.sqlite")
        run_migrations(previous_app, restored)
    with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
        assert database.execute("PRAGMA foreign_key_check").fetchall() == []
        work_ids = database.execute("SELECT DISTINCT work_id FROM catalog_work_alias WHERE work_key IN ('previous-work', 'work')").fetchall()
        assert len(work_ids) == 1
        mapped = database.execute("SELECT id, canonical_id FROM chapter_reference WHERE id LIKE 'reference-%' ORDER BY id").fetchall()
        assert mapped == [('reference-a', 'reference-b'), ('reference-b', 'reference-b'),
                          ('reference-c', 'reference-b'), ('reference-d', 'reference-d')], mapped
        assert database.execute("SELECT label, ordinal FROM chapter_edition_member WHERE manifest_id = 'volume-2' ORDER BY ordinal").fetchall() == [
            ('7', 0), ('7.05', 1), ('7.1 Part 2', 2), ('12', 3)
        ]
        assert database.execute("SELECT work_key, imported_completed FROM canonical_chapter_state JOIN canonical_chapter ON id = chapter_id WHERE imported_completed IS NOT NULL ORDER BY work_key").fetchall() == [('previous-work', 1), ('work', 0)]
        assert database.execute("SELECT imported_preferred_content_id FROM canonical_chapter_state WHERE imported_preferred_content_id IS NOT NULL").fetchall() == [('release',)]
        assert database.execute("SELECT content_id, page_index, page_count, revision, scroll_offset FROM reading_progress").fetchall() == [('release', 6, 21, 14, 0.4)]
    run_migrations(app, data)
    with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
        assert database.execute("SELECT id, canonical_id FROM chapter_reference WHERE id LIKE 'reference-%' ORDER BY id").fetchall() == mapped


def verify_provider_coverage_upgrade(app, fresh, data, target_version):
    data.mkdir()
    root = str(uuid4())
    previous_view = (MIGRATIONS / "0064-metadata-field-origins.sql").read_text(encoding="utf-8")
    previous_view = previous_view.split("DROP VIEW canonical_legacy_coverage;", 1)[1].split("DROP INDEX", 1)[0]
    with (closing(sqlite3.connect(fresh / "organizer.sqlite")) as source,
          closing(sqlite3.connect(data / "organizer.sqlite")) as database):
        source.backup(database)
        database.executescript("DROP VIEW canonical_legacy_coverage;" + previous_view)
        restore_tuple_reading_schema(database)
        drop_chapter_availability_schema(database)
        database.execute("DROP TABLE IF EXISTS chapter_publication_declaration")
        database.execute("DELETE FROM schema_migration WHERE version >= 72")
        database.execute("ALTER TABLE import_series_draft ADD COLUMN provider_snapshots TEXT NOT NULL DEFAULT '{}'")
        database.execute("INSERT INTO library_root (id, path_key) VALUES (?, ?)", (root, str(data)))
        database.execute("INSERT INTO library_folder (root_id, path, kind) VALUES (?, ?, 'both')", (root, str(data)))
        for work, provider in (("legacy", "anilist"), ("saved", "mangabaka"), ("manual", None)):
            database.execute("""
                INSERT INTO series_metadata(id, series_key, title, kind, status, total_chapters, updated_at)
                VALUES (?, ?, ?, 'manga', 'FINISHED', 1, '2026-01-01')
                """, (work, work, work))
            if provider:
                database.execute("INSERT INTO series_metadata_provider VALUES (?, ?, '321', NULL)", (work, provider))
            database.execute("INSERT INTO library_content(id, sha256) VALUES (?, randomblob(32))", (work,))
            database.execute("INSERT INTO content_metadata(content_id, metadata_id) VALUES (?, ?)", (work, work))
            database.execute("INSERT INTO series_metadata_binding VALUES (?, ?, ?)", (root, work, work))
            database.execute("""
                INSERT INTO library_file(root_id, relative_path, extension, size, modified_at, series_key, content_id)
                VALUES (?, ?, 'cbz', 1, '2026-01-01', ?, ?)
                """, (root, work + ".cbz", work, work))
        database.execute("INSERT INTO chapter_completion VALUES ('owner', 'legacy', '', '1', 1)")
        database.commit()
        assert database.execute("SELECT work_key, chapter FROM canonical_legacy_coverage").fetchall() == [("legacy", "1")]

    run_migrations(app, data)
    verified_snapshot(data, 71, target_version)
    with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
        assert database.execute("SELECT work_key, chapter FROM canonical_legacy_coverage ORDER BY work_key").fetchall() == [
            ("legacy", "1"), ("saved", "1")]
        assert database.execute("SELECT work_key, label FROM canonical_chapter WHERE label = '1' ORDER BY work_key").fetchall() == [
            ("legacy", "1"), ("saved", "1")]
        assert database.execute("SELECT work_key, imported_completed FROM canonical_chapter_state JOIN canonical_chapter ON id = chapter_id WHERE imported_completed IS NOT NULL").fetchall() == [("legacy", 1)]
        assert database.execute("SELECT series_id, provider, external_id FROM series_metadata_provider ORDER BY series_id").fetchall() == [
            ("legacy", "anilist", "321"), ("saved", "mangabaka", "321")]


def verify_import_provider_draft_upgrade(app, data, target_version):
    media = data.parent / "draft-media"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    titles = ["Trusted Copy", "Pending Copy", "Conflicting Copy", "Existing Library Work"]
    for title in titles:
        (primary / f"{title} Ch.01.pdf").write_bytes(title.encode())
    password = uuid4().hex
    with start_app(app, data, media, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = next(folder for folder in owner.roots() if Path(folder["path"]).name == "primary")
        base = f"{LIBRARY_ROOTS}/{root['id']}"
        owner.request(base, 200, method="PUT", token=owner.csrf(), body={"path": root["path"], "kind": "both"})
        settings = json.loads(owner.request("/api/providers/metadata/settings", 200))
        owner.request("/api/providers/metadata/settings", 200, method="PUT", token=owner.csrf(), body={
            "providers": [{"id": item["id"], "usage": "manual" if item["id"] == "anilist" else "disabled"}
                          for item in settings["providers"]]})
        owner.scan(root["id"])
        works = {item["title"]: item for item in owner.series(root["id"], "?view=all")["items"]}
        saved = works["Existing Library Work"]
        owner.request(f"{base}/series/{saved['key']}/metadata", 200, method="PUT", token=owner.csrf(),
                      body={"title": saved["title"], "summary": "Keep Library metadata"})

    def old_choice(identifier, title, cover):
        return {"candidate": {"providerId": identifier, "title": title},
                "values": {"providerId": identifier, "title": title, "kind": "manga", "summary": "Keep my edits",
                           "useEditedFields": True}, "cover": cover}

    artwork = "https://s4.anilist.co/file/anilistcdn/media/manga/cover/large/fixture.jpg"
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
        restore_tuple_reading_schema(db)
        drop_chapter_availability_schema(db)
        db.execute("DROP TABLE IF EXISTS chapter_publication_declaration")
        db.execute("DELETE FROM schema_migration WHERE version >= 73")
        db.execute("ALTER TABLE import_series_draft ADD COLUMN provider_snapshots TEXT NOT NULL DEFAULT '{}'")
        db.execute("""
            INSERT INTO series_metadata_provider(series_id, provider, external_id)
            SELECT id, 'anilist', '43' FROM series_metadata WHERE title = 'Existing Library Work'
            """)
        stored_root, = db.execute("SELECT root_id FROM library_folder WHERE kind = 'both'").fetchone()
        for title, identifier, trusted in zip(titles, (42, 44, 43), (True, False, True)):
            cover = {"kind": "anilist", "providerId": identifier} if trusted else {"kind": "automatic"}
            choice = old_choice(identifier, "Owner's pending title" if identifier == 44 else title, cover)
            snapshot = {str(identifier): {"Match": {"ProviderId": identifier, "Title": "Provider title", "Kind": "manga",
                        "ProviderDetails": {"CoverUrl": artwork, "Genres": [], "Tags": [], "Credits": []}},
                        "ObservedAt": "2026-01-01T00:00:00+00:00"}} if trusted else {}
            draft = {"selected": str(identifier), "cover": cover, "drafts": {str(identifier): choice}}
            if identifier == 42:
                draft["drafts"]["local"] = {"values": {"title": "An unrelated local draft"}}
                draft["drafts"]["44"] = old_choice(44, "Inactive choice", {"kind": "automatic"})
            db.execute("INSERT INTO import_series_draft VALUES (?, ?, 'legacy', ?, ?)",
                       (stored_root, works[title]["key"], json.dumps(draft), json.dumps(snapshot)))
        for key, details in (
            ("usable-cache", {"CoverUrl": artwork, "CoverIntermediateUrl": artwork}),
            ("stale-thumbnail", {"CoverUrl": artwork}),
        ):
            old_proposals = [{"Match": {"ProviderId": 47, "Title": "Cached candidate", "Kind": "manga",
                "ProviderDetails": {**details, "Genres": [], "Tags": [], "Credits": []}},
                "FetchedAt": "2026-01-01T00:00:00+00:00"}]
            db.execute("""
                INSERT INTO metadata_suggestion(series_key, title, revision, queued, requested_at, candidates, lookup_state)
                VALUES (?, 'Cached candidate', 'legacy', 0, 1, ?, 'legacy')
                """, (key, json.dumps(old_proposals)))
        db.commit()

    run_migrations(app, data)
    backup = verified_snapshot(data, 72, target_version)
    with closing(sqlite3.connect(backup / "organizer.sqlite")) as old:
        assert old.execute("SELECT COUNT(*) FROM import_series_draft WHERE revision = 'legacy'").fetchone() == (3,)
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
        assert "provider_snapshots" not in {row[1] for row in db.execute("PRAGMA table_info(import_series_draft)")}
        rows = {key: (queued, json.loads(candidates), state) for key, queued, candidates, state in db.execute("""
            SELECT series_key, queued, candidates, lookup_state FROM metadata_suggestion
            WHERE series_key IN ('usable-cache', 'stale-thumbnail')
            """)}
        assert rows["stale-thumbnail"] == (1, [], None), rows
        queued, candidates, _ = rows["usable-cache"]
        assert queued == 0 and len(candidates) == 1 and "Match" not in candidates[0], rows
        assert candidates[0]["RankedMatch"]["Provider"] == "anilist", rows
        persisted = db.execute("SELECT series_key, revision, draft FROM import_series_draft ORDER BY series_key").fetchall()
    run_migrations(app, data)
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
        assert db.execute("SELECT series_key, revision, draft FROM import_series_draft ORDER BY series_key").fetchall() == persisted

    with start_app(app, data, media, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        existing_url = f"{base}/series/{saved['key']}/details?published=true"
        assert json.loads(owner.request(existing_url, 200))["metadata"]["summary"] == "Keep Library metadata"
        drafts = json.loads(owner.request(base + "/import-drafts", 200))
        for title, identifier in zip(titles, (42, 44, 43)):
            series = works[title]
            entry = drafts[series["key"]]
            assert entry["revision"] != "legacy"
            draft = entry["draft"]
            choice = draft["drafts"][draft["selected"]]
            assert choice["values"]["title"] == ("Owner's pending title" if identifier == 44 else title)
            assert choice["values"]["summary"] == "Keep my edits"
            assert "providerId" not in choice["values"]
            if identifier == 42:
                assert draft["selected"] == "anilist/42/single/false"
                assert draft["cover"]["source"] == "anilist" and draft["cover"]["id"] == "42"
                assert draft["drafts"]["local"]["values"]["title"] == "An unrelated local draft"
                assert draft["drafts"]["pending/anilist/44"]["values"]["title"] == "Inactive choice"
                assert choice["values"]["providerReview"] == choice["providerReview"]
                # Prove that the running app can open the token issued by the offline migrator.
                result = json.loads(owner.request(f"{base}/series/{series['key']}/metadata", 200, method="PUT", token=owner.csrf(),
                    body={**choice["values"], "reviewFiles": series["reviewFiles"], "draftRevision": entry["revision"]}))
                assert result["summary"] == "Keep my edits"
                links = json.loads(owner.request(f"{base}/series/{series['key']}/provider-links", 200))
                assert {"provider": "anilist", "id": "42"} in links
            else:
                assert draft["selected"] == f"pending/anilist/{identifier}"
                assert choice["pendingProvider"] == {"provider": "anilist", "id": str(identifier)}
                assert "providerReview" not in choice["values"]
        assert json.loads(owner.request(existing_url, 200))["metadata"]["summary"] == "Keep Library metadata"


def verify_retired_structure_map_upgrade(app, fresh, data, target_version):
    data.mkdir()
    provider_id = str(uuid4())
    with (closing(sqlite3.connect(fresh / "organizer.sqlite")) as source,
          closing(sqlite3.connect(data / "organizer.sqlite")) as database):
        source.backup(database)
        database.executescript((MIGRATIONS / "0077-series-chapter-volume-map.sql").read_text(encoding="utf-8"))
        drop_chapter_availability_schema(database)
        database.execute("DROP TABLE IF EXISTS chapter_publication_declaration")
        database.execute("DELETE FROM schema_migration WHERE version > 80")
        database.execute("""
            INSERT INTO series_metadata(id, series_key, title, kind, updated_at)
            VALUES ('retired-map-work', 'retired-map-work', 'Retired map', 'manga', '2026-01-01')
            """)
        database.execute("INSERT INTO series_metadata_provider(series_id, provider, external_id) VALUES ('retired-map-work', 'mangadex', ?)", (provider_id,))
        database.execute("INSERT INTO series_provider_chapter_volume VALUES ('retired-map-work', 'mangadex', ?, '9.5', '3')", (provider_id,))
        database.commit()

    run_migrations(app, data)
    verified_snapshot(data, 80, target_version)
    with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
        assert not database.execute("SELECT 1 FROM sqlite_schema WHERE name IN ('series_provider_chapter_volume', 'active_series_provider_chapter_volume')").fetchall()
        assert database.execute("SELECT provider, external_id FROM series_metadata_provider WHERE series_id = 'retired-map-work'").fetchall() == [('mangadex', provider_id)]
        assert database.execute("SELECT label FROM existing_chapter_labels WHERE work_key = 'retired-map-work'").fetchall() == []
        assert database.execute("PRAGMA foreign_key_check").fetchall() == []


def verify_structure_source_upgrade(app, fresh, data, target_version):
    """D02/D03/D06/D12 subset: real offline migration of indexed context."""
    data.mkdir()
    root_a, root_b = str(uuid4()), str(uuid4())
    content = "shared-content"
    files = [
        ("one", root_a, "Harbor Tale/Vol.3/Ch.7 (v02).cbz", "cbz", content, "3", "7"),
        ("copy", root_b, "Harbor Tale/Vol.2/Ch.7.cbz", "cbz", content, "2", "7"),
        ("lower", root_a, "harbor tale/Ch.006.50.cbz", "cbz", None, None, "6.5"),
        ("loose", root_a, "Harbor Tale/Vol.3/Ch.1", "images", None, "3", "1"),
        ("root-file", root_a, "Kaiju No. 8.cbz", "cbz", None, None, None),
        ("bad", root_a, "../unresolved.cbz", "cbz", None, None, None),
    ]
    preserved_queries = {table: f"SELECT * FROM {table} ORDER BY 1"
                         for table in ("library_file", "library_content", "library_root", "file_association_review")}
    preserved_queries["library_folder"] = """
        SELECT root_id, path, name, kind, managed, allow_deletion, import_revision FROM library_folder ORDER BY root_id
        """
    with (closing(sqlite3.connect(fresh / "organizer.sqlite")) as source,
          closing(sqlite3.connect(data / "organizer.sqlite")) as db):
        source.backup(db)
        drop_structure_source_schema(db)
        db.execute("DELETE FROM schema_migration WHERE version >= 85")
        assert db.execute("SELECT MAX(version) FROM schema_migration").fetchone() == (84,)
        for root in (root_a, root_b):
            offline = str(data.parent / ("absent-root-" + root))
            assert not Path(offline).exists()
            db.execute("INSERT INTO library_root(id, path_key, state) VALUES (?, ?, 'unavailable')", (root, offline))
            db.execute("INSERT INTO library_folder(root_id, path, kind) VALUES (?, ?, 'both')", (root, offline))
        db.execute("INSERT INTO library_content(id, sha256) VALUES (?, zeroblob(32))", (content,))
        db.executemany("""
            INSERT INTO library_file(id, root_id, relative_path, extension, size, modified_at,
                content_id, series_key, volume_hint, chapter_hint)
            VALUES (?, ?, ?, ?, 12, '2026-01-01', ?, 'provisional', ?, ?)
            """, files)
        db.execute("INSERT INTO file_association_review(file_id, content_id) VALUES ('one', ?)", (content,))
        for provider in ("mangabaka", "anilist", "manual"):
            db.execute("""
                INSERT INTO series_metadata(id, series_key, title, kind, total_volumes, field_origins, provider_details, updated_at)
                VALUES (?, ?, 'Volume label fixture', 'manga', 7, json_object('volumes', json_object('Source', ?)),
                    '{"Genres":[],"Tags":[],"Credits":[]}', '2026-01-01');
                """, (provider, provider, provider))
        db.execute("""
            INSERT INTO provider_metadata_cache(series_id, provider, field, external_id, fetched_at, value)
            VALUES ('mangabaka', 'mangabaka', 'Listing', '1', 1, '{}'), ('anilist', 'anilist', 'Listing', '2', 1, '{}'),
                   ('manual', 'anilist', 'Listing', '2', 2, '{"newest":true,"Metadata":{"Kind":""}}');
            """)
        db.execute("""
            INSERT INTO series_release_metadata(series_id, volume, chapter, title, summary)
            VALUES ('manual', '3', '7', 'Saved chapter title', 'Saved chapter summary');
            """)
        db.commit()
        preserved = {table: db.execute(query).fetchall() for table, query in preserved_queries.items()}

    run_migrations(app, data)
    backup = verified_snapshot(data, 84, target_version)
    assert entries(backup)[-1][0] == 84
    assert entries(data)[-1][0] == target_version
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
        db.execute("PRAGMA foreign_keys = ON")
        for table, rows in preserved.items():
            assert db.execute(preserved_queries[table]).fetchall() == rows, table
        assert db.execute("PRAGMA foreign_key_check").fetchall() == []
        assert db.execute("""
            SELECT id, total_volumes, json_extract(field_origins, '$.volumes.Source'), json_extract(provider_details, '$.FinalVolumeLabel')
            FROM series_metadata ORDER BY id;
            """).fetchall() == [("anilist", 7, "anilist", None), ("mangabaka", None, None, "7"), ("manual", 7, "manual", None)]
        assert db.execute("SELECT provider, external_id, fetched_at, value FROM provider_listing_cache").fetchall() == [
            ("anilist", "2", 2, '{"newest":true,"Metadata":{"Kind":"manga"}}'),
        ]
        assert db.execute("SELECT count(*) FROM provider_metadata_cache").fetchone() == (0,)
        assert db.execute("SELECT title, summary, title_source FROM series_release_metadata WHERE series_id = 'manual'").fetchall() == [
            ("Saved chapter title", "Saved chapter summary", None),
        ]
        contexts = db.execute("""
            SELECT root_id, relative_path, parent_path, raw_component, completeness
            FROM structure_folder_context
            ORDER BY root_id, relative_path
            """).fetchall()
        by_root = {root: {row[1]: row[2:] for row in contexts if row[0] == root} for root in (root_a, root_b)}
        assert set(by_root[root_a]) == {"", "Harbor Tale", "Harbor Tale/Vol.3", "Harbor Tale/Vol.3/Ch.1", "harbor tale"}, by_root
        assert set(by_root[root_b]) == {"", "Harbor Tale", "Harbor Tale/Vol.2"}, by_root
        assert by_root[root_a]["Harbor Tale/Vol.3/Ch.1"] == ("Harbor Tale/Vol.3", "Ch.1", "unknown")
        assert all(row[-1] == "unknown" for row in contexts)
        stored = db.execute("""
            SELECT s.location_id, s.root_id, s.relative_path, s.observed_content_id,
                   s.legacy_volume_hint, s.legacy_chapter_hint, s.legacy_file_review,
                   s.path_state, folder.relative_path, s.root_state
            FROM structure_current_path_snapshot s
            LEFT JOIN structure_folder_context folder ON folder.id = s.folder_id AND folder.root_id = s.root_id
            ORDER BY s.location_id
            """).fetchall()
        rows = {row[0]: row[1:] for row in stored}
        assert len(rows) == len(files), rows
        assert rows["one"] == (root_a, files[0][2], content, "3", "7", 1, "indexed", "Harbor Tale/Vol.3", "unavailable")
        assert rows["copy"] == (root_b, files[1][2], content, "2", "7", 0, "indexed", "Harbor Tale/Vol.2", "unavailable")
        assert rows["lower"][1] == "harbor tale/Ch.006.50.cbz" and rows["lower"][4] == "6.5"
        assert rows["loose"][-2] == "Harbor Tale/Vol.3/Ch.1"
        assert rows["root-file"][-2] == "" and rows["bad"][-3:-1] == ("unresolved", None)
        assert db.execute("SELECT COUNT(*) FROM structure_current_path_snapshot WHERE root_id = ?", (root_b,)).fetchone() == (1,)
        assert db.execute("SELECT COUNT(DISTINCT folder_id) FROM structure_path_snapshot WHERE observed_content_id = ?", (content,)).fetchone() == (2,)
        # No stale current observation after reassociation, rename or loss
        # of configured root. Raw historical data remains independently stored.
        db.execute("UPDATE library_file SET relative_path = 'Moved.cbz' WHERE id = 'one'")
        assert db.execute("SELECT COUNT(*) FROM structure_current_path_snapshot WHERE location_id = 'one'").fetchone() == (0,)
        assert db.execute("SELECT relative_path FROM structure_path_snapshot WHERE location_id = 'one'").fetchone() == (files[0][2],)
        db.execute("DELETE FROM library_folder WHERE root_id = ?", (root_b,))
        assert db.execute("SELECT COUNT(*) FROM structure_current_path_snapshot WHERE root_id = ?", (root_b,)).fetchone() == (0,)
        db.execute("DELETE FROM library_file WHERE id = 'copy'")
        assert db.execute("SELECT live_file_id, observed_content_id FROM structure_path_snapshot WHERE location_id = 'copy'").fetchone() == (None, content)
        assert db.execute("PRAGMA foreign_key_check").fetchall() == []
        db.rollback()
        snapshots = db.execute("SELECT * FROM structure_path_snapshot ORDER BY id").fetchall()
        folders = db.execute("SELECT * FROM structure_folder_context ORDER BY id").fetchall()
        plans = db.execute("EXPLAIN QUERY PLAN SELECT relative_path FROM structure_folder_context WHERE root_id = ? AND parent_path = ?", (root_a, "Harbor Tale")).fetchall()
        assert any("structure_folder_children" in row[3] for row in plans), plans
        print("T03A1 indexed child query:", plans, flush=True)
    run_migrations(app, data)
    with closing(sqlite3.connect(data / "organizer.sqlite")) as db:
        assert db.execute("SELECT * FROM structure_path_snapshot ORDER BY id").fetchall() == snapshots
        assert db.execute("SELECT * FROM structure_folder_context ORDER BY id").fetchall() == folders
    print("T03A1 offline indexed source/context upgrade, scope, history, FK and replay passed.", flush=True)


def verify_published_cover_upgrade(app, fresh, data, target_version):
    data.mkdir()
    root = str(uuid4())
    with (closing(sqlite3.connect(fresh / "organizer.sqlite")) as source,
          closing(sqlite3.connect(data / "organizer.sqlite")) as database):
        source.backup(database)
        drop_published_cover_schema(database)
        database.execute("DELETE FROM schema_migration WHERE version >= 93")
        database.execute("INSERT INTO library_root(id, path_key) VALUES (?, ?)", (root, str(data)))
        database.execute("INSERT INTO library_folder(root_id, path, kind) VALUES (?, ?, 'both')", (root, str(data)))
        database.execute("""INSERT INTO series_metadata(id, series_key, title, kind, updated_at)
                            VALUES ('work', 'chapter', 'Linked cover', 'manga', '2026-01-01')""")
        database.execute("INSERT INTO series_cover_preference(series_id, label, data) VALUES ('work', 'Existing cover', ?)",
                         (b"cached preference",))
        database.execute("INSERT INTO series_metadata_binding VALUES (?, 'volume', 'work')", (root,))
        for group, path, number in (("chapter", "Blue Box Ch.026.cbz", 26), ("volume", "Aoi Canon v01.cbz", 1)):
            digest = bytes([number]) * 32
            database.execute("INSERT INTO library_content(id, sha256) VALUES (?, ?)", (group, digest))
            database.execute("INSERT INTO content_metadata(content_id, metadata_id) VALUES (?, 'work')", (group,))
            database.execute("""INSERT INTO library_file(id, root_id, relative_path, extension, size, modified_at, content_id, series_key)
                                VALUES (?, ?, ?, 'cbz', 30, '2026-01-01', ?, ?)""", (group, root, path, group, group))
            database.execute("INSERT INTO library_series_cover VALUES (?, ?, ?, 30, '2026-01-01', '001.png', ?)",
                             (root, group, path, digest))
        database.commit()

    run_migrations(app, data)
    verified_snapshot(data, 92, target_version)
    schema = entries(data)
    run_migrations(app, data)
    assert entries(data) == schema
    with closing(sqlite3.connect(data / "organizer.sqlite")) as database:
        assert database.execute("""
            SELECT series_key, canonical_key, metadata_id, relative_path, sha256
            FROM published_series_cover ORDER BY series_key
            """).fetchall() == [("chapter", "chapter", "work", "Aoi Canon v01.cbz", bytes([1]) * 32),
                                ("volume", "chapter", "work", None, None)]
        assert database.execute("SELECT * FROM published_cover_dirty").fetchall() == []
        assert database.execute("SELECT data, etag FROM series_cover_preference WHERE series_id = 'work'").fetchone() == (
            b"cached preference", sha256(b"cached preference").hexdigest())


def verify(app, fixture, previous_app=None):
    fresh = fixture / "fresh"
    run_migrations(app, fresh)
    installed = entries(fresh)
    assert [row[1] for row in installed] == [script.stem for script in sorted(MIGRATIONS.glob("*.sql"))]
    run_migrations(app, fresh)
    assert entries(fresh) == installed
    assert not (fresh / "upgrade-backups").exists()
    # Verify exact collation/order on both fresh and upgraded databases.
    path_upgrade = fixture / "path-order-upgrade"
    path_upgrade.mkdir()
    with (closing(sqlite3.connect(fresh / "organizer.sqlite")) as source,
          closing(sqlite3.connect(path_upgrade / "organizer.sqlite")) as database):
        source.backup(database)
        index = database.execute("PRAGMA index_xinfo(library_file_path_order)").fetchall()
        assert [(row[2], row[4]) for row in index if row[5]] == [
            ("root_id", "BINARY"), ("relative_path", "NOCASE"),
            ("relative_path", "BINARY"), ("id", "BINARY")]
        database.execute("DROP INDEX library_file_path_order")
        drop_native_extension_repository_schema(database)
        database.execute("DELETE FROM schema_migration WHERE version >= 116")
        database.commit()
    run_migrations(app, path_upgrade)
    verified_snapshot(path_upgrade, 115, len(installed))
    with closing(sqlite3.connect(path_upgrade / "organizer.sqlite")) as database:
        assert database.execute("PRAGMA index_xinfo(library_file_path_order)").fetchall() == index
        assert database.execute("PRAGMA integrity_check").fetchone() == ("ok",)
        assert database.execute("PRAGMA foreign_key_check").fetchall() == []
    setting_upgrade = fixture / "extension-setting-upgrade"
    setting_upgrade.mkdir()
    with (closing(sqlite3.connect(fresh / "organizer.sqlite")) as source,
          closing(sqlite3.connect(setting_upgrade / "organizer.sqlite")) as database):
        source.backup(database)
        database.execute("DROP TRIGGER extension_episode_folder_changed")
        database.execute("DROP TRIGGER catalogue_consent_replace")
        database.execute("DROP TRIGGER stock_binding_install")
        database.execute("DROP TRIGGER stock_binding_link")
        database.execute("DROP TABLE extension_catalogue_consent")
        database.execute("DROP TABLE extension_transfer_review")
        database.execute("DROP TABLE extension_archive_intent")
        database.execute("DROP TABLE extension_stock_binding")
        database.execute("DROP TABLE extension_episode_destination")
        database.execute("DROP TABLE extension_chapter_match")
        database.execute("DROP TABLE extension_chapter_snapshot")
        database.execute("DROP TABLE extension_work_link")
        database.execute("ALTER TABLE native_extension_catalog DROP COLUMN icon_url")
        database.execute("DROP TABLE native_extension_settings")
        database.execute("DELETE FROM schema_migration WHERE version >= 118")
        database.commit()
    run_migrations(app, setting_upgrade)
    verified_snapshot(setting_upgrade, 117, len(installed))
    with closing(sqlite3.connect(setting_upgrade / "organizer.sqlite")) as database:
        assert database.execute("SELECT COUNT(*) FROM native_extension_settings").fetchone() == (0,)
    repo_upgrade = fixture / "native-repo-upgrade"
    repo_upgrade.mkdir()
    with (closing(sqlite3.connect(fresh / "organizer.sqlite")) as source,
          closing(sqlite3.connect(repo_upgrade / "organizer.sqlite")) as database):
        source.backup(database)
        drop_native_extension_repository_schema(database)
        database.execute("DELETE FROM schema_migration WHERE version >= 117")
        database.commit()
    run_migrations(app, repo_upgrade)
    verified_snapshot(repo_upgrade, 116, len(installed))
    with closing(sqlite3.connect(repo_upgrade / "organizer.sqlite")) as database:
        for table in ("native_extension_repository", "native_extension_catalog", "native_extension_installed", "native_extension_history"):
            assert database.execute(f"SELECT COUNT(*) FROM {table}").fetchone() == (0,)
        assert database.execute("PRAGMA integrity_check").fetchone() == ("ok",)
        assert database.execute("PRAGMA foreign_key_check").fetchall() == []
    verify_published_cover_upgrade(app, fresh, fixture / "published-cover", len(installed))
    verify_structure_source_upgrade(app, fresh, fixture / "structure-source", len(installed))
    verify_retired_structure_map_upgrade(app, fresh, fixture / "retired-structure-map", len(installed))
    verify_canonical_upgrade(app, fresh, fixture / "pre-canonical", len(installed))
    verify_provider_coverage_upgrade(app, fresh, fixture / "provider-coverage", len(installed))
    verify_import_provider_draft_upgrade(app, fixture / "provider-drafts", len(installed))
    verify_work_crosswalk_upgrade(app, fresh, fixture / "work-crosswalk", len(installed), previous_app)

    # Exercise the exact schema from the previous managed-file preview with an AniList assignment.
    keys = fresh / "keys"
    keys.mkdir()
    (keys / "key-fixture.xml").write_bytes(b"<fixture-key />")
    with closing(sqlite3.connect(fresh / "organizer.sqlite")) as database:
        assert database.execute("PRAGMA journal_mode = WAL").fetchone() == ("wal",)
        database.execute("PRAGMA wal_autocheckpoint = 0")
        drop_admission_and_chapter_schema(database)
        database.execute("DROP TABLE release_alternative")
        database.execute("DROP TABLE managed_trash_entry")
        database.execute("ALTER TABLE file_operation DROP COLUMN trash_retention_days")
        database.execute("ALTER TABLE series_metadata DROP COLUMN summary_markup")
        database.execute("ALTER TABLE series_metadata DROP COLUMN alternate_titles")
        database.execute("DROP TABLE file_association_review")
        database.execute("ALTER TABLE content_metadata DROP COLUMN reviewed_locations_only")
        database.execute("DROP TABLE library_scan_metadata")
        database.execute("DROP TABLE library_scan_checkpoint")
        database.execute("DROP INDEX library_file_series_lookup")
        database.execute("DROP VIEW library_file_numbered")
        database.execute("DROP VIEW active_inferred_volume_chapters")
        database.execute("ALTER TABLE library_content DROP COLUMN manual_volume")
        database.execute("DROP TABLE import_file_split")
        database.execute("DROP TABLE maintenance_reset")
        database.execute("DROP TABLE duplicate_review_decision")
        database.execute("DROP TABLE release_tag")
        database.execute("DROP TABLE library_intake_target")
        database.execute("ALTER TABLE file_operation DROP COLUMN intake_transfer")
        database.execute("DROP TABLE metadata_suggestion")
        database.execute("ALTER TABLE file_operation DROP COLUMN quarantine_keep_root")
        database.execute("ALTER TABLE file_operation DROP COLUMN quarantine_keep_base")
        database.execute("ALTER TABLE file_operation DROP COLUMN quarantine_keep_file")
        database.execute("ALTER TABLE file_operation DROP COLUMN quarantine_keep_path")
        database.execute("DROP TABLE edition_volume_release")
        database.execute("DROP TABLE edition_volume_manifest")
        database.execute("DROP TABLE preferred_chapter_release")
        database.execute("DROP TABLE chapter_completion")
        database.execute("DROP TABLE inferred_volume_chapters")
        database.execute("DROP TABLE series_collection_item")
        database.execute("DROP TABLE series_collection")
        database.execute("DROP TABLE series_cover_preference")
        database.execute("DROP TABLE library_sidecar_stamp")
        database.execute("ALTER TABLE library_file DROP COLUMN scan_stamp")
        database.execute("ALTER TABLE library_file DROP COLUMN scan_chapters")
        database.execute("ALTER TABLE library_file DROP COLUMN scan_chapter_source")
        database.execute("ALTER TABLE library_root DROP COLUMN last_scan")
        database.execute("DROP TABLE series_release_metadata")
        database.execute("DROP TABLE series_identity_alias")
        database.execute("DROP INDEX series_metadata_anilist_id")
        database.execute("DROP INDEX content_metadata_series")
        database.execute("ALTER TABLE series_metadata DROP COLUMN manual_tags")
        database.execute("ALTER TABLE series_metadata DROP COLUMN provider_details")
        database.execute("ALTER TABLE library_settings DROP COLUMN metadata_providers")
        drop_chapter_availability_schema(database)
        database.execute("DROP TABLE IF EXISTS chapter_publication_declaration")
        database.execute("DELETE FROM schema_migration WHERE version >= 9")
        database.execute("""
            INSERT INTO series_metadata(id, series_key, title, kind, provider_id, updated_at, alternate_title)
            VALUES ('saved-series', 'series-key', 'Saved title', 'manga', 123, '2026-01-01', 'A title, with punctuation')
            """)
        database.commit()
        assert (fresh / "organizer.sqlite-wal").stat().st_size > 32
        run_migrations(app, fresh)
    snapshot = verified_snapshot(fresh, 8, len(installed))
    assert (snapshot / "keys" / "key-fixture.xml").read_bytes() == b"<fixture-key />"
    assert entries(snapshot) == installed[:8]
    with closing(sqlite3.connect(snapshot / "organizer.sqlite")) as database:
        assert database.execute("SELECT title, provider_id FROM series_metadata").fetchone() == ("Saved title", 123)
    assert entries(fresh)[:8] == installed[:8]
    with closing(sqlite3.connect(fresh / "organizer.sqlite")) as database:
        assert database.execute("SELECT title, provider_details FROM series_metadata").fetchone() == ("Saved title", None)
        assert database.execute("SELECT series_id, provider, external_id FROM series_metadata_provider").fetchall() == [("saved-series", "anilist", "123")]
        legacy_title, aliases = database.execute("SELECT alternate_title, alternate_titles FROM series_metadata").fetchone()
        assert legacy_title == "A title, with punctuation" and json.loads(aliases) == [legacy_title]

    legacy = fixture / "legacy"
    legacy.mkdir()
    root_id, file_id, owner_id, server_id = (str(uuid4()) for _ in range(4))
    library = str(fixture / "Northbound")
    with closing(sqlite3.connect(legacy / "organizer.sqlite")) as database:
        database.executescript((MIGRATIONS / "0001-foundation.sql").read_text(encoding="utf-8"))
        database.executescript("""
            CREATE TABLE library_folder (
                root_id TEXT NOT NULL PRIMARY KEY REFERENCES library_root(id),
                path TEXT NOT NULL, name TEXT,
                kind TEXT NOT NULL CHECK (kind IN ('library', 'import'))
            );
            """)
        database.execute("INSERT INTO server_identity VALUES (1, ?, ?, 'saved password hash')", (server_id, owner_id))
        database.execute("INSERT INTO library_root(id, path_key, file_count) VALUES (?, ?, 1)", (root_id, library))
        database.execute("INSERT INTO library_folder VALUES (?, ?, 'Northbound', 'import')", (root_id, library))
        database.execute("INSERT INTO library_file VALUES (?, ?, '01.cbz', 'cbz', 5, '2026-01-01 00:00:00+00:00')",
                         (file_id, root_id))
        database.commit()

    blocked = fixture / "blocked"
    blocked.mkdir()
    copyfile(legacy / "organizer.sqlite", blocked / "organizer.sqlite")
    original = (blocked / "organizer.sqlite").read_bytes()
    (blocked / "upgrade-backups").write_text("Occupied backup path", encoding="utf-8")
    refusal = run_migrations(app, blocked, expected=1)
    assert "Database migration failed" in refusal.stderr
    assert (blocked / "organizer.sqlite").read_bytes() == original

    run_migrations(app, legacy)
    snapshot = verified_snapshot(legacy, 0, len(installed))
    with closing(sqlite3.connect(snapshot / "organizer.sqlite")) as database:
        assert database.execute("SELECT name FROM sqlite_schema WHERE name = 'schema_migration'").fetchone() is None
        assert database.execute("SELECT instance_id, owner_id FROM server_identity").fetchone() == (server_id, owner_id)
    if previous_app:
        restored = fixture / "restored"
        restored.mkdir()
        copyfile(snapshot / "organizer.sqlite", restored / "organizer.sqlite")
        with start_app(previous_app, restored, None, None) as url:
            wait_for_server(url)
            with closing(sqlite3.connect(restored / "organizer.sqlite")) as database:
                assert database.execute("SELECT instance_id, owner_id FROM server_identity").fetchone() == (server_id, owner_id)
                assert database.execute("SELECT id, relative_path FROM library_file").fetchone() == (file_id, "01.cbz")
    assert [row[:2] for row in entries(legacy)] == [row[:2] for row in installed]
    with closing(sqlite3.connect(legacy / "organizer.sqlite")) as database:
        assert database.execute("SELECT instance_id, owner_id, password_hash FROM server_identity").fetchone() == (
            server_id, owner_id, "saved password hash")
        assert database.execute("SELECT root_id, path, kind FROM library_folder").fetchone() == (root_id, library, "import")
        assert database.execute("SELECT id, content_id, series_title FROM library_file").fetchone() == (file_id, None, "Northbound")
        database.execute("UPDATE library_folder SET kind = 'both'")
        database.execute("INSERT INTO schema_migration VALUES (9999, 'future-schema', '2026-01-01')")
        database.commit()

    before = entries(legacy)
    refused = run_migrations(app, legacy, expected=1)
    assert "incompatible" in refused.stderr and entries(legacy) == before

    with start_app(app, fixture / "running", None, "migration fixture password") as url:
        wait_for_server(url)
        competing = run_migrations(app, fixture / "running", expected=1)
        assert "Could not lock the server data directory" in competing.stderr
    run_migrations(app, fixture / "running")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    parser.add_argument("--previous-app", type=Path, help="Rehearse an offline restore with a previous server build")
    options = parser.parse_args()
    executable = options.app.resolve()
    with TemporaryDirectory() as fixture:
        verify(executable, Path(fixture), options.previous_app.resolve() if options.previous_app else None)
    print("Passed fresh schema, canonical series consolidation, verified WAL and legacy backups, fail-closed backup errors, idempotence, and future-version protection")
