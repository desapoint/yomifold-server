"""Generated records only. The confined child sees fixed reply slots."""
import hashlib
import json
import struct
import subprocess


def frame(data):
    return struct.pack(">I", len(data)) + data


def replies(language="en", operation=None):
    stamp = "2024-01-01T00:00:00+00:00"
    manga = dict(type="manga", id="11111111-1111-4111-8111-111111111111", relationships=[],
                 attributes=dict(title={"en": "Generated sample"}, altTitles=[], description={"en": "Synthetic fixture"},
                                 isLocked=False, links={}, originalLanguage="en", lastVolume=None, lastChapter=None,
                                 publicationDemographic=None, status="ongoing", year=2024, contentRating="safe",
                                 tags=[], state="published", chapterNumbersResetOnNewVolume=False, createdAt=stamp,
                                 updatedAt=stamp, version=1, availableTranslatedLanguages=["en"], latestUploadedChapter=None))
    chapter = dict(id="22222222-2222-4222-8222-222222222222", type="chapter",
                   attributes=dict(title="Sample", chapter="1", isUnavailable=False, volume=None, pages=2,
                                   translatedLanguage=language, externalUrl=None, version=1, createdAt=stamp,
                                   updatedAt=stamp, publishAt=stamp, readableAt=stamp),
                   relationships=[dict(type="manga", id=manga["id"])])

    def collection(row, size, total=1, offset=0):
        return frame(json.dumps(dict(result="ok", response="collection", data=[row],
                                     total=total, limit=size, offset=offset)).encode())

    item = collection(manga, 20)
    second = dict(manga, id="22222222-2222-4222-8222-222222222222",
                  attributes=dict(manga["attributes"], title={"en": "Second page"}))
    parts = (item, collection(chapter, 100) + collection(manga, 1),
             collection(manga, 20, 21), collection(second, 20, 21, 20))
    if operation in ("reader", "reader-pages"):
        manifest = dict(result="ok", baseUrl="https://pages.example.invalid",
                        chapter=dict(hash="a"*32, data=["one.jpg", "two.jpg"], dataSaver=["a.jpg", "b.jpg"]))
        rows = [dict(chapter, id=f"22222222-2222-4222-8222-{n:012d}",
                     attributes=dict(chapter["attributes"], chapter=str(n))) for n in range(11, 1, -1)] + [chapter]

        def batch(start, limit):
            return frame(json.dumps(dict(result="ok", response="collection", data=rows[start:start + limit],
                                         total=len(rows), limit=limit, offset=start), separators=(",", ":")).encode())

        feed = batch(0, 500) if operation == "reader" else batch(0, 10) + batch(10, 10)
        return item + feed + frame(json.dumps(manifest).encode())
    return b"".join(parts) if operation is None else parts[operation]


def preview_page():
    """Full generated search page, including all DTO fields required by the pinned parser."""
    data = json.loads(replies(operation=2)[4:])
    template, = data["data"]
    data["data"] = [dict(template, id=f"11111111-1111-4111-8111-{i:012d}",
                         attributes=dict(template["attributes"], title={"en": f"Sample {i:02d}"})) for i in range(20)]
    # Split a multi-byte character inside a description to catch per-frame decoding.
    data["data"][13]["attributes"]["description"] = {"en": "boundary-marker"}
    body = json.dumps(data, separators=(",", ":")).encode()
    marker = body.index(b"boundary-marker")
    padding = 8192 - 32 - 1 - marker
    # Locate the marker near the split so padding stays within the two-frame budget.
    if padding < 0:
        raise ValueError("Unexpected fixture layout")
    body = body.replace(b"boundary-marker", b"x" * padding + "\u00e9".encode(), 1)
    if not 8192 < len(body) <= 2 * 8192 - 32:
        raise ValueError("Generated page exceeds paired budget")
    return body


def verbose_page():
    """Exercise the host ceiling with generated multilingual summaries only."""
    page = json.loads(preview_page())
    for row in page["data"]:
        row["attributes"]["description"] = {"en": "Overview " * 500, "fr": "Texte " * 100}
    encoded = json.dumps(page, separators=(",", ":")).encode()
    if not 100000 < len(encoded) <= 128 * 1024:
        raise ValueError("Unexpected broker fixture size")
    return encoded


def reject_bad_pages(run, apk_frame):
    page = preview_page()
    source = "2499283573021220255"
    args = ["FactorySearch", "search", source]
    for denied in ([], ["reader", source], ["approved-search"], ["operation", source, "popular", "1"],
                   ["preview", "search", source], ["search", "+" + source], ["search", "0"]):
        result = run(["FactorySearch", *denied], b"")
        if not result.returncode or result.stdout or b"Unsupported factory request" not in result.stderr:
            raise ValueError("Offline or invalid factory command accepted")
    command = struct.pack(">BBBBBH", 1, 1, 1, 1, 1, 8) + b"Yomifold"
    url = ("https://api.mangadex.org/manga?limit=20&offset=0&includes%5B%5D=cover_art&title=Yomifold"
           "&contentRating%5B%5D=safe&status%5B%5D=ongoing&order%5BlatestUploadedChapter%5D=asc"
           "&includedTagsMode=AND&excludedTagsMode=OR")
    ack = b"\2\0" + hashlib.sha256(f"GET\n{source}\n{url}".encode()).digest() + b"\1"
    for bad in (b"\2" + command[1:], command[:5] + b"\1\1", command[:-1] + b"\xff", command[:-1]):
        result = run(args, apk_frame + bad)
        if not result.returncode or result.stdout:
            raise ValueError("Invalid command reached broker")
    head = frame(hashlib.sha256(page).digest() + page[:8160])
    tail = frame(page[8160:])
    for bad, reason in ((head + tail[:-1], b"Incomplete reply"),
                        (head + tail + b"x", b"Trailing page data"),
                        (head + struct.pack(">I", 8193), b"Invalid continuation size"),
                        (head + frame(page[8160:][::-1]), b"Page digest mismatch")):
        result = run(args, apk_frame + command + bad)
        if not result.returncode or reason not in result.stderr or result.stdout != ack:
            raise ValueError("Unexpected paired response", reason, result.stderr[:400])


def qualify(stage, java, env, apk, signer, digest):
    def run(args, data):
        return subprocess.run(java + args, cwd=stage, input=data, env=env, capture_output=True, timeout=20)

    for key in ("0" * 64, signer):
        result = run(["VerifyPackage", key, "eu.kanade.tachiyomi.extension.all.mangadex", "106009", "1.6.9"], apk)
        if key == signer:
            if result.returncode or result.stdout.strip() != digest.encode():
                raise ValueError("Factory signer or digest mismatch")
        elif not result.returncode:
            raise ValueError("Wrong factory signer accepted")
    body = frame(apk)
    reject_bad_pages(run, body)
    source = "2499283573021220255"
    for invalid in ([], ["reader", source], ["read", "0"], ["read", source, "extra"]):
        result = run(["FactoryReader", *invalid], b"")
        if not result.returncode or result.stdout or b"Unsupported reader request" not in result.stderr:
            raise ValueError("Invalid reader command accepted")
    chapter = bytes.fromhex("22222222222242228222222222222222")
    header = struct.pack(">BQ16s16sIBB", 1, int(source), b"w" * 16, chapter, 1, 2, 1) + chapter
    extra = header + frame(b"{}") * 3 + b"x"
    trailing = struct.pack(">I", len(extra)) + hashlib.sha256(extra).digest() + extra
    for invalid, reason in ((trailing, b"Trailing reader data"),
                            (struct.pack(">I", 16353), b"Reader length"),
                            (struct.pack(">I", 80) + bytes(112), b"Reader integrity"),
                            (struct.pack(">I", 80) + hashlib.sha256(bytes(80)).digest() + bytes(80), b"Reader source")):
        result = run(["FactoryReader", "read", source], body + invalid)
        if not result.returncode or result.stdout or reason not in result.stderr:
            raise ValueError("Reader packet denial missing", result.stderr[-300:])
    reader = replies("en", "reader")
    for invalid in (replies("fr", "reader"), reader + b"x",
                    reader.replace(b'["one.jpg", "two.jpg"]', b'["two.jpg", "one.jpg"]'),
                    reader.replace(b"pages.example.invalid", b"other.example.invalid")):
        result = run(["FactoryProbe", "reader", "2499283573021220255"], body + invalid)
        if not result.returncode or result.stdout or b"Unexpected reader transcript" not in result.stderr:
            raise ValueError("Reader transcript rejection missing", result.stderr[:400])
    for data, reason in ((frame(b"x" + apk[1:]), b"Unreviewed APK"),
                         (body + struct.pack(">I", 8193), b"Invalid reply size"),
                         (body + replies()[:-1], b"Incomplete reply")):
        result = run(["FactoryProbe"], data)
        if not result.returncode or reason not in result.stderr:
            raise ValueError("Missing factory rejection", reason, result.stderr[:500])
    result = run(["FactoryProbe"], body + replies())
    if result.returncode or result.stdout != bytes(range(1, 6)) + b"factory=62":
        raise ValueError("Unexpected factory response", result.stderr[:500])
    for source, language in (("2499283573021220255", "en"), ("4505830566611664829", "fr")):
        result = run(["FactoryProbe", "reader", source], body + replies(language, "reader"))
        prefix = b"/data/" + b"a" * 32
        expected = b"\t".join((b"\1\2\3R1", language.encode(), b"/manga/11111111-1111-4111-8111-111111111111",
                               b"/chapter/22222222-2222-4222-8222-222222222222", prefix + b"/one.jpg",
                               prefix + b"/two.jpg", b"factory=62"))
        if result.returncode or result.stdout != expected:
            raise ValueError("Reader identity or ordering failed", language, result.stderr[-500:])
        for index, (mode, page) in enumerate((("popular", "1"), ("latest", "1"), ("ongoing", "1"), ("ongoing", "2"))):
            result = run(["FactoryProbe", "operation", source, mode, page], body + replies(language, index))
            ack = b"\1\2" if index == 1 else b"\1"
            key = b"22222222-2222-4222-8222-222222222222" if index == 3 else b"11111111-1111-4111-8111-111111111111"
            expected = ack + b"/manga/" + key + (b":true:" if index == 2 else b":false:") + b"factory=62"
            if result.returncode or result.stdout != expected:
                raise ValueError("Operation failed", language, mode, page, result.stdout[:100], result.stderr[-550:])
    for source, mode, page in (("1", "popular", "1"), ("2499283573021220255", "ongoing", "3"),
                               ("4505830566611664829", "unknown", "1")):
        result = run(["FactoryProbe", "operation", source, mode, page], body)
        if not result.returncode or result.stdout or b"Unsupported" not in result.stderr:
            raise ValueError("Invalid operation accepted")
    print("Signed factory passed offline catalog, chapter and page manifest checks.")
