"""Reusable synthetic T02 audit and numbering-scheme media.

All archives contain valid deterministic PNGs, no private media. Tests use the
real server's scan, catalog, naming, review and reader HTTP APIs. Later scheme
inference is deliberately NOT implemented or simulated by the fixture builder.
"""
import argparse
from dataclasses import dataclass
from hashlib import sha256
import json
from pathlib import Path
from shutil import rmtree
import tempfile
from urllib.parse import urlencode
from uuid import uuid4
from zipfile import ZipFile, ZipInfo


@dataclass(frozen=True)
class Release:
    case: str
    work: str
    name: str
    volume: str | None
    chapter: str | None
    chapters: tuple[str, ...] = ()
    folders: tuple[str, ...] = ()
    preserve_name: bool = False
    preserve_title_only: bool = False
    destination: str | None = None

    @property
    def path(self):
        return self.work + "/" + self.name


# One work per ambiguous expression avoids a sibling-derived association
# accidentally hiding a false parse. Controls use matching explicit syntax.
AUDIT_RELEASES = (
    Release("F01.01", "AuditFixture Convention", "(C101) [Fixture Creator] Harbor Tale.cbz", None, None),
    Release("F01.02", "AuditFixture Convention Chapter", "(C101) [Fixture Artist] Ocean Tale Ch.5.cbz", None, "5", ("5",)),
    Release("F01.03", "AuditFixture Explicit Chapter", "[Ch.101].cbz", None, "101", ("101",)),
    Release("F02.01", "AuditFixture Volume Interval", "Vol.1-3.cbz", None, None, preserve_name=True),
    Release("F02.02", "AuditFixture Volume List", "Vol.1+Vol.3.cbz", None, None, preserve_name=True),
    Release("F02.03", "AuditFixture Edition", "Omnibus 01.cbz", None, None, preserve_name=True),
    Release("F02.04", "AuditFixture Season", "[Season 2] Ep.3.cbz", None, None, preserve_name=True),
    Release("F02.05", "AuditFixture Season Alias", "Ch.8 - [Season 2] Ep.3.cbz", None, "8", ("8",), preserve_name=True),
    Release("F02.06", "AuditFixture Revision", "C37v2.cbz", None, "37", ("37",), preserve_name=True),
    Release("F02.07", "AuditFixture Ambiguous Revision", "Ch.7 (v2).cbz", None, "7", ("7",), preserve_name=True),
    Release("F02.08", "AuditFixture Ordinal Part", "Ch.7 Part 2.cbz", None, "7 Part 2", ("7 Part 2",),
            preserve_title_only=True, destination="Ch.7 Part 2"),
    Release("F02.09", "AuditFixture Named Extra", "Extra - Afterword.cbz", None, "Extra: Afterword", ("Extra: Afterword",),
            preserve_title_only=True, destination="Extra - Afterword"),
    Release("F02.16", "AuditFixture Hash Part", "Ch.7#1.cbz", None, "7#1", ("7#1",),
            preserve_title_only=True, destination="Ch.7#1"),
    Release("F02.19", "AuditFixture Qualified List", "Vol.1 Ch.1+Ch.2 + Vol.2 Ch.3.cbz", None, None,
            preserve_title_only=True, destination="Vol.1 Ch.1-2 + Vol.2 Ch.3"),
    Release("F03.01", "AuditFixture Joined Volume", "Ch.1+Vol.2.cbz", None, "1", ("1",)),
    Release("F03.02", "AuditFixture Joined Mixed", "Ch.1 + Vol.2 Ch.3.cbz", None, None),
    Release("F03.03", "AuditFixture Joined Range", "Ch.1-3 + Vol.2.cbz", None, None),
    Release("F03.04", "AuditFixture Joined Parent", "Vol.9/Ch.1+Vol.2.cbz", None, "1", ("1",)),
    Release("F03.05", "AuditFixture Padded Volume", "Ch.7 (v02).cbz", "2", "7", ("7",)),
    Release("F03.06", "AuditFixture Compact Scope", "Vol_02-Ch_0000.cbz", "2", "0", ("0",)),
    Release("F04.01", "AuditFixture Narrative", "Chapter 5 - Return to Volume 2.cbz", None, "5", ("5",)),
    Release("F04.02", "AuditFixture Lexical Narrative", "Ch.5 Return to Volume 2.cbz", None, "5", ("5",)),
    Release("F04.03", "AuditFixture Scoped Narrative", "Vol.1 Ch.5 - Return to Volume 2.cbz", "1", "5", ("5",)),
    Release("F04.04", "AuditFixture Volume Narrative", "Vol.2 - Return to Chapter 1.cbz", "2", None),
    Release("F05.01", "AuditFixture Long Hash", "Ch.7#10000.cbz", None, None),
    Release("F05.02", "AuditFixture Long Ordinal", "Ch.7 Part 10000.cbz", None, None),
    Release("F05.03", "AuditFixture Invalid Hash", "Ch.7#invalid.cbz", None, None),
    Release("F05.04", "AuditFixture Empty Hash", "Ch.7#.cbz", None, None),
    Release("F05.05", "AuditFixture Fractional Hash", "Ch.7#1.5.cbz", None, None),
    Release("F05.06", "AuditFixture Fractional Part", "Ch.7 Part 2.5.cbz", None, None),
    Release("F06.01", "AuditFixture Bundle", "Ch.5-10 - Reunion.cbz", None, None),
    Release("F06.03", "AuditFixture Bundle Narrative", "Ch.5-10 - Reunion in Volume 2.cbz", None, None),
    Release("F06.control", "AuditFixture Scoped Bundle", "Vol.1 Ch.5-10 - Reunion in Volume 2.cbz", "1", None,
            tuple(str(n) for n in range(5, 11))),
    # Named extras and ambiguous/category folders are NOT eligible legacy spans.
    Release("F07", "AuditFixture Named Folders", "Vol.02.cbz", "2", None, folders=(
        "Chapter Oneshot", "Extra - Author Notes", "Omake", "Chapter One Shot",
        "Ch. Extra", "Extra", "001", "pages")),
    # The provisional parent hint remains visible through the old API, but
    # the underlying typed conflict prevents an exact declaration (A09 unit).
    # Do not claim this is a persisted conflict UI before T03.
    Release("A09", "AuditFixture Parent Conflict", "Vol.3/Ch.7 (v02).cbz", "3", "7", ("7",), preserve_name=True),
)

RESET = (
    Release("C08a.v1", "AuditFixture Reset", "Vol.01.cbz", "1", None, ("1", "2"), ("Ch.01", "Ch.02")),
    Release("C08a.v2", "AuditFixture Reset", "Vol.02.cbz", "2", None, ("1", "2"), ("Ch.01", "Ch.02")),
)
CONTINUATION = (
    Release("C08b.v1", "AuditFixture Continuation", "Vol.01.cbz", "1", None, ("1", "2"), ("Ch.01", "Ch.02")),
    Release("C08b.v2", "AuditFixture Continuation", "Vol.02.cbz", "2", None, ("3", "4"), ("Ch.03", "Ch.04")),
)
EVOLVING = (
    Release("C08c.v1c1", "AuditFixture Evolving", "Vol.1/Ch.1.cbz", "1", "1", ("1",)),
    Release("C08c.v1c2", "AuditFixture Evolving", "Vol.1/Ch.2.cbz", "1", "2", ("2",)),
    Release("C08c.v2c3", "AuditFixture Evolving", "Vol.2/Ch.3.cbz", "2", "3", ("3",)),
    Release("C08c.v2c4", "AuditFixture Evolving", "Vol.2/Ch.4.cbz", "2", "4", ("4",)),
)
LATER = Release("C08c.arrival", "AuditFixture Evolving", "Vol.2/Ch.1.cbz", "2", "1", ("1",))

# The pre-T02A gate includes both the known original subtitle regression and
# representative corrected audit cases. Baseline interpretation is logged,
# not presumed; the final rescan must meet the independently approved outputs.
HISTORICAL = (
    Release("E19", "AuditFixture Historical Subtitle", "Volume 16/Chapter 154 - 15-Year Lie.cbz", "16", "154", ("154",)),
    *tuple(case for case in AUDIT_RELEASES if case.case in {
        "F01.01", "F02.01", "F03.01", "F04.03", "F05.05", "F06.control", "F07", "A09"
    }),
)


def write_release(root, release, png, seed):
    """Return exact page bytes keyed by archive entry, independent of ZIP order."""
    target = root / release.path
    target.parent.mkdir(parents=True, exist_ok=True)
    assert not target.exists(), target
    entries = {}
    for i, folder in enumerate(release.folders or ("",)):
        for page in range(2):
            name = (folder + "/" if folder else "") + f"{page + 1:03}.png"
            # Globally distinct deterministic page bytes, portable ZIP timestamps.
            entries[name] = png(seed % 251, (seed // 251 + i + 30) % 251, page + 80,
                                width=12 + i, height=18 + page)
    with ZipFile(target, "w") as archive:
        for name, body in reversed(list(entries.items())):
            archive.writestr(ZipInfo(name, (2020, 1, 1, 0, 0, 0)), body)
        archive.comment = release.case.encode("ascii")
    assert len(set(entries.values())) == len(entries)
    return entries


def inventory(owner, root, paths, *, include=True, suggest=False):
    """Read real paginated inventory, avoiding grouping/search heuristics."""
    result = {}
    offset = 0
    while True:
        query = urlencode({"view": "all", "includeCoverage": str(include).lower(),
                           "suggestCoverage": str(suggest).lower(), "limit": 100, "offset": offset})
        response = owner.files(root, "?" + query)
        rows = response["items"]
        for row in rows:
            if row["relativePath"] in paths:
                assert row["relativePath"] not in result, row
                result[row["relativePath"]] = row
        offset += len(rows)
        if offset >= response["total"]:
            break
        assert rows, response
    assert set(result) == set(paths), (set(paths) - set(result), set(result) - set(paths))
    return result


def json_get(owner, url):
    return json.loads(owner.request(url, 200))


def group_url(library_roots, root, row):
    return f"{library_roots}/{root}/series/{row['seriesKey']}"


def observed(row):
    return {"volume": row["volume"], "chapter": row["chapter"],
            "coverage": {"volume": row["coverage"]["volume"], "chapters": row["coverage"]["chapters"],
                         "reviewed": bool(row["coverage"].get("reviewed"))}}


def assert_projection(case, row):
    expected = {"volume": case.volume, "chapter": case.chapter,
                "coverage": {"volume": case.volume, "chapters": list(case.chapters), "reviewed": False}}
    assert observed(row) == expected, (case.case, case.path, expected, observed(row))


def stable_file(row):
    return {key: row[key] for key in ("id", "contentId", "seriesKey", "relativePath", "sha256", "volume", "chapter", "coverage")}


def read_pages(owner, row, entries):
    reader = f"/api/reader/{row['contentId']}"
    manifest = json_get(owner, reader)
    assert manifest["pageCount"] == len(entries), (row["relativePath"], manifest)
    # Compare bytes, not just 200 responses. Complex folder order is the
    # existing reader order; verify it remains identical across rescans.
    pages = [owner.request(reader + f"/pages/{i}", 200) for i in range(len(entries))]
    assert sorted(pages) == sorted(entries.values()), (row["relativePath"], "lost or duplicate page")
    if not any("/" in name for name in entries):
        assert pages == [entries[name] for name in sorted(entries)], row["relativePath"]
    return (manifest["pageRevision"], tuple(sha256(page).hexdigest() for page in pages))


def references(owner, base):
    rows = json_get(owner, base + "/chapter-model?published=true")["items"]
    return {row["id"]: (row["canonicalId"], row["workId"], row["volume"], row["label"],
                         row["completed"], row["preferredContentId"]) for row in rows}


def verify_audit_fixtures(owner, root, path, png, library_roots, *, cleanup_scan=True):
    """Invoked by the existing foundation smoke on Windows/Linux and Docker."""
    cases = (*AUDIT_RELEASES, *RESET, *CONTINUATION, *EVOLVING)
    entries = {case.path: write_release(path, case, png, 1200 + i * 17) for i, case in enumerate(cases)}
    named_works = ("AuditFixture Harbor Tale", "AuditFixture Hillside Story")
    named_paths = {}
    for seed, work in enumerate(named_works, 2300):
        chapter = Release("F07.grouping", work, "Chapter Oneshot.cbz", None, "Oneshot")
        archive_pages = write_release(path, chapter, png, seed)
        loose = path / work / "Chapter Oneshot"
        loose.mkdir()
        for name, page in archive_pages.items():
            (loose / name).write_bytes(page)
        named_paths[chapter.path] = work
        named_paths[loose.relative_to(path).as_posix()] = work
    naming = f"{library_roots}/{root}/intake-naming"
    settings = json_get(owner, naming)
    work_urls = {}
    try:
        owner.scan(root)
        rows = inventory(owner, root, entries)
        named_rows = inventory(owner, root, named_paths)
        for relative_path, row in named_rows.items():
            assert row["seriesTitle"] == named_paths[relative_path] and row["chapter"] == "Oneshot", row
            assert row["extension"] == ("cbz" if relative_path.endswith(".cbz") else "images"), row
            assert row["pageCount"] == 2, row
        named_keys = [{row["seriesKey"] for relative_path, row in named_rows.items() if named_paths[relative_path] == work}
                      for work in named_works]
        assert all(len(keys) == 1 for keys in named_keys) and named_keys[0].isdisjoint(named_keys[1]), named_keys
        named_ids = {relative_path: stable_file(row) for relative_path, row in named_rows.items()}
        failures = []
        for case in cases:
            row = rows[case.path]
            print("T02 INITIAL", case.case, json.dumps({"path": case.path, **observed(row),
                  "seriesKey": row["seriesKey"]}), flush=True)
            try:
                assert_projection(case, row)
            except AssertionError as error:
                failures.append(error.args)
        assert not failures, failures
        for case in cases:
            base = group_url(library_roots, root, rows[case.path])
            if case.work in work_urls:
                assert work_urls[case.work] == base, (case.path, base, work_urls[case.work])
            else:
                # Establish a reviewed series title, not reviewed numbering.
                assert base not in work_urls.values(), (case.path, base)
                owner.request(base + "/metadata", 200, method="PUT", token=owner.csrf(),
                              body={"title": case.work, "kind": "manga"})
                work_urls[case.work] = base

        def snapshot(cases_to_check, expected_entries):
            rows = inventory(owner, root, expected_entries)
            identities, pages = {}, {}
            for case in cases_to_check:
                row = rows[case.path]
                assert_projection(case, row)
                identities[case.path] = stable_file(row)
                pages[case.path] = read_pages(owner, row, expected_entries[case.path])
                print("T02 fixture", case.case, json.dumps({"path": case.path, **observed(row)}, ensure_ascii=True), flush=True)
            return rows, identities, pages

        rows, ids, pages = snapshot(cases, entries)
        # Check the real catalog, not merely parser observations. The two
        # volume-relative chapter 1 references must not collapse into one ID.
        for pair in (RESET, CONTINUATION):
            base = work_urls[pair[0].work]
            refs = references(owner, base)
            for case in pair:
                assert {(ref[2], ref[3]) for ref in refs.values()} >= {
                    (case.volume, label) for label in case.chapters
                }, (case.case, refs)
            if pair == RESET:
                for label in ("1", "2"):
                    per_volume = [{ref[0] for ref in refs.values() if ref[2] == v and ref[3] == label}
                                  for v in ("1", "2")]
                    assert all(per_volume) and per_volume[0].isdisjoint(per_volume[1]), (label, refs)
        # Prohibit phantom catalog members for each independent fixture.
        # Historical aliases can be retained elsewhere, but these are fresh works.
        for case in AUDIT_RELEASES:
            details = json_get(owner, work_urls[case.work] + "/details?published=true")
            assert details["availableChapters"] == len(case.chapters), (case.case, details)
        # F07: exercise a real archive with named and category folders. The
        # legacy mobile reader must expose one whole-file release, not slices.
        extra = next(case for case in cases if case.case == "F07")
        extra_row = rows[extra.path]
        mobile = json_get(owner, f"/api/yomi/v1/series/{root}/{extra_row['seriesKey']}")["chapters"]
        assert [item["contentId"] for item in mobile] == [extra_row["contentId"]], mobile
        endpoint = f"/api/yomi/v1/chapters/{root}/{extra_row['contentId']}"
        assert json_get(owner, endpoint)["pageCount"] == len(entries[extra.path])
        assert tuple(sha256(owner.request(endpoint + f"/pages/{i}", 200)).hexdigest()
                     for i in range(len(entries[extra.path]))) == pages[extra.path][1]

        # F02 through the real naming API, not the linked DTO test double.
        owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"blocks": settings["defaultBlocks"]})
        rows = inventory(owner, root, entries)
        without_coverage = inventory(owner, root, entries, include=False)
        # The real API admits a preview only for an eligible numbered or
        # reviewed release. A blocked preview is not an offered rename:
        # the pure PathFor tests separately require original-path fallback.
        def expected_destination(case, title_only=False, reviewed=False):
            if not reviewed and case.volume is None and case.chapter is None and not case.chapters:
                return None
            if case.preserve_name or title_only and case.preserve_title_only:
                return case.path
            return f"{case.work}/{case.work} - {case.destination}.cbz"

        failures = []
        for case in AUDIT_RELEASES:
            if not (case.preserve_name or case.destination):
                continue
            expected = expected_destination(case)
            actual = (rows[case.path]["intakePath"], without_coverage[case.path]["intakePath"])
            print("T02 NAMING", case.case, json.dumps({"template": "default", "expected": expected,
                  "actual": actual}), flush=True)
            if actual != (expected, expected):
                failures.append((case.case, expected, actual))
        assert not failures, failures
        owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"pattern": "{title}"})
        rows = inventory(owner, root, entries)
        for case in AUDIT_RELEASES:
            if case.preserve_title_only or case.preserve_name:
                expected = expected_destination(case, title_only=True)
                assert rows[case.path]["intakePath"] == expected, (case.case, expected, rows[case.path])
        owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"blocks": settings["defaultBlocks"]})

        # Qualified unreviewed declaration is a suggestion, not automatic
        # published membership. Review the exact pairs through the real API
        # before asserting the lossless normalization and lossy-template guard.
        qualified = next(case for case in AUDIT_RELEASES if case.case == "F02.19")
        row = inventory(owner, root, [qualified.path], suggest=True)[qualified.path]
        assert row["intakePath"] is None and not row["coverage"].get("reviewed"), row
        proposal = row["coverage"].get("suggestion")
        assert proposal and set(proposal["chapters"]) == {"1:1", "1:2", "2:3"}, row
        owner.request(f"{library_roots}/{root}/file-coverage?published=true", 204, method="PUT", token=owner.csrf(),
                      body={"changes": [{"fileId": row["id"], "contentId": row["contentId"],
                                        "seriesKey": row["seriesKey"], "revision": row["coverage"]["revision"],
                                        "volume": "", "chapters": ["Vol.1 Ch.1+Ch.2 + Vol.2 Ch.3"]}]})
        reviewed = inventory(owner, root, [qualified.path], suggest=True)[qualified.path]
        assert reviewed["coverage"]["reviewed"] and set(reviewed["coverage"]["chapters"]) == {"1:1", "1:2", "2:3"}, reviewed
        assert reviewed["intakePath"] == expected_destination(qualified, reviewed=True), reviewed
        owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"pattern": "{title}"})
        assert inventory(owner, root, [qualified.path])[qualified.path]["intakePath"] == qualified.path
        owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"blocks": settings["defaultBlocks"]})
        reviewed_states = {qualified.path: stable_file(inventory(owner, root, [qualified.path])[qualified.path])}
        # Existing foundation's reviewed rename fixture covers actual moves.

        # C08c: an explicit reviewed scheme and content-level progress survive
        # new contradictory evidence. The fixture builder itself makes no
        # automatic absolute/relative prediction (later T04-T06).
        reviewed_case = EVOLVING[2]
        base = work_urls[reviewed_case.work]
        rows = inventory(owner, root, entries)
        reviewed_row = rows[reviewed_case.path]
        content = reviewed_row["contentId"]
        owner.request(base + "/coverage", 204, method="PUT", token=owner.csrf(),
                      body={"contentId": content, "volume": "2", "chapters": ["3"]})
        owner.request(base + "/edition-volumes?published=true", 204, method="PUT", token=owner.csrf(),
                      body={"edition": "Reviewed fixture", "volume": "2", "chapters": ["3", "4"],
                            "contentIds": [rows[case.path]["contentId"] for case in EVOLVING[2:]],
                            "absoluteNumbering": True})
        owner.request(base + "/chapter-progress?published=true", 204, method="PUT", token=owner.csrf(),
                      body={"volume": "2", "chapter": "3", "completed": True})
        owner.request(base + "/chapter-preference?published=true", 204, method="PUT", token=owner.csrf(),
                      body={"volume": "2", "chapter": "3", "contentId": content})
        reader = f"/api/reader/{content}"
        owner.request(reader + "/progress", 200, method="PUT", token=owner.csrf(),
                      body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1})
        manifest_before = json_get(owner, base + "/edition-volumes?published=true")
        refs_before = references(owner, base)
        resume_before = json_get(owner, reader)["progress"]
        reviewed_before = inventory(owner, root, [reviewed_case.path])[reviewed_case.path]
        reviewed_states[reviewed_case.path] = stable_file(reviewed_before)
        reviewed_evidence = inventory(owner, root, [reviewed_case.path], suggest=True)[reviewed_case.path]
        assert reviewed_evidence["coverage"]["reviewed"] and resume_before["pageIndex"] == 1
        assert any(ref[4] and ref[5] == content for ref in refs_before.values()), refs_before
        assert any(item["absoluteNumbering"] and item["edition"] == "Reviewed fixture"
                   for item in manifest_before), manifest_before

        entries[LATER.path] = write_release(path, LATER, png, 2100)
        cases = (*cases, LATER)
        for full in (False, True, False):
            owner.scan(root, full=full)
            rows = inventory(owner, root, entries)
            assert {relative_path: stable_file(row) for relative_path, row in inventory(owner, root, named_paths).items()} == named_ids
            for case in cases:
                row = rows[case.path]
                if case.path in reviewed_states:
                    assert stable_file(row) == reviewed_states[case.path], (case.case, row)
                else:
                    assert_projection(case, row)
                    if case.path in ids:
                        assert stable_file(row) == ids[case.path], (case.path, row)
                actual_pages = read_pages(owner, row, entries[case.path])
                if case.path in pages:
                    assert actual_pages == pages[case.path], (case.path, "page order or revision changed")
                else:
                    pages[case.path] = actual_pages
                    ids[case.path] = stable_file(row)
            for reviewed_path, evidence in inventory(owner, root, reviewed_states, suggest=True).items():
                assert evidence["coverage"]["reviewed"], (reviewed_path, evidence)
            assert rows[LATER.path]["seriesKey"] == reviewed_row["seriesKey"], rows[LATER.path]
            assert json_get(owner, base + "/edition-volumes?published=true") == manifest_before
            assert json_get(owner, reader)["progress"] == resume_before
            refs_after = references(owner, base)
            assert all(refs_after.get(key) == value for key, value in refs_before.items()), (refs_before, refs_after)
            first_labels = [{ref[0] for ref in refs_after.values() if ref[2] == v and ref[3] == "1"}
                            for v in ("1", "2")]
            assert all(first_labels) and first_labels[0].isdisjoint(first_labels[1]), refs_after
        print(f"T02 audit integration: {len(cases)} real CBZ fixtures; initial, incremental, full and repeated scans; "
              "catalog, naming, pages and reviewed multi-volume state passed.", flush=True)
    finally:
        owner.request(naming, 204, method="PUT", token=owner.csrf(), body={"blocks": settings["blocks"]})
        for work in sorted({case.work for case in cases}.union(named_works)):
            rmtree(path / work)
        if cleanup_scan:
            owner.scan(root)


def verify_historical_corrections(baseline, candidate, fixture):
    from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, wait_for_server, synthetic_png
    media, data = fixture / "historical-media", fixture / "historical-data"
    primary = media / "primary"
    primary.mkdir(parents=True)
    (media / "archive").mkdir()
    entries = {case.path: write_release(primary, case, synthetic_png, 3100 + i * 17)
               for i, case in enumerate(HISTORICAL)}
    password = uuid4().hex
    with start_app(baseline, data, media, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        root = owner.roots()[0]["id"]
        owner.scan(root, full=True)
        before = inventory(owner, root, entries)
        before_pages = {path: read_pages(owner, row, entries[path]) for path, row in before.items()}
        server = owner.server_id()
        for case in HISTORICAL:
            print("HISTORICAL BEFORE", case.case, json.dumps(observed(before[case.path])), flush=True)
        # Keep a real resume on one affected content. Do not assert the old
        # numbering was correct; reviewed-state parity is separately RF09.
        content = before[HISTORICAL[0].path]["contentId"]
        reader = f"/api/reader/{content}"
        owner.request(reader + "/progress", 200, method="PUT", token=owner.csrf(),
                      body={"updateId": str(uuid4()), "baseRevision": 0, "pageIndex": 1})
        resume = json_get(owner, reader)["progress"]
        assert resume["pageIndex"] == 1, resume

    with start_app(candidate, data, media, None) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        assert owner.server_id() == server and owner.roots()[0]["id"] == root
        immediate = inventory(owner, root, entries)
        for path, row in immediate.items():
            for key in ("id", "contentId", "sha256", "relativePath"):
                assert row[key] == before[path][key], (path, key, before[path], row)
            assert read_pages(owner, row, entries[path]) == before_pages[path], path
        assert json_get(owner, reader)["progress"] == resume
        # Old cached observations may still exist before a full rescan.
        # Do not require erroneous old coverage to remain equal after it.
        owner.scan(root, full=True)
        after = inventory(owner, root, entries)
        for case in HISTORICAL:
            row = after[case.path]
            assert_projection(case, row)
            for key in ("id", "contentId", "sha256", "relativePath"):
                assert row[key] == before[case.path][key], (case.case, key, row)
            assert read_pages(owner, row, entries[case.path]) == before_pages[case.path], case.case
            print("HISTORICAL AFTER", case.case, json.dumps(observed(row)), flush=True)
        assert json_get(owner, reader)["progress"] == resume
        owner.scan(root)
        assert {path: stable_file(row) for path, row in inventory(owner, root, entries).items()} == {
            path: stable_file(row) for path, row in after.items()
        }
    print(f"T02 historical corrections: {len(HISTORICAL)} real archives, preserved IDs/content/page bytes/resume, corrected full rescan passed.", flush=True)


def verify_fresh_fixtures(candidate, fixture):
    # Fast independent execution on a newly published candidate, in addition
    # to the same test being invoked inside each full foundation smoke.
    from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, wait_for_server, synthetic_png
    media, data = fixture / "fixture-media", fixture / "fixture-data"
    for name in ("primary", "archive", "intake"):
        (media / name).mkdir(parents=True)
    password = uuid4().hex
    with start_app(candidate, data, media, password) as url:
        wait_for_server(url)
        owner = Browser(url)
        owner.sign_in(password)
        added = json.loads(owner.request(LIBRARY_ROOTS, 200, method="POST", token=owner.csrf(),
                         body={"path": str(media / "intake"), "name": "Audit intake", "kind": "both"}))
        # Temporary fresh database is discarded on exit; an empty-root
        # rescan would deliberately require emptyReview and mask failures.
        verify_audit_fixtures(owner, added["id"], media / "intake", synthetic_png, LIBRARY_ROOTS, cleanup_scan=False)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path)
    parser.add_argument("--candidate", required=True, type=Path)
    args = parser.parse_args()
    candidate = str(args.candidate.resolve())
    if args.baseline is None:
        with tempfile.TemporaryDirectory() as directory:
            verify_fresh_fixtures(candidate, Path(directory))
        return
    from foundation_smoke import verify_scan_checkpoints
    from publication_structure_parity import verify_indexed_library
    baseline = str(args.baseline.resolve())
    with tempfile.TemporaryDirectory() as directory:
        fixture = Path(directory)
        # Reuse existing strict same-database state and checkpoint assertions;
        # do not loosen them to accommodate an unverified historical change.
        verify_indexed_library(baseline, candidate, fixture)
        verify_scan_checkpoints(baseline, fixture, resume_executable=candidate)
        verify_historical_corrections(baseline, candidate, fixture)
    print("Pre-T02A historical upgrade, preserved reviewed state and corrected observations passed.", flush=True)


if __name__ == "__main__":
    main()
