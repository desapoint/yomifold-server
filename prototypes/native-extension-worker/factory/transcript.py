"""Generated records only. The confined child sees five fixed reply slots."""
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
    return b"".join(parts) if operation is None else parts[operation]


def preview_page():
    """Full generated search page, including all DTO fields required by the pinned parser."""
    data = json.loads(replies(operation=2)[4:])
    template, = data["data"]
    attributes = {k: template["attributes"][k] for k in (
        "title", "status", "contentRating", "originalLanguage", "description", "year",
        "altTitles", "lastVolume", "lastChapter", "links", "publicationDemographic", "tags")}
    data["data"] = [dict(template, id=f"11111111-1111-4111-8111-{i:012d}",
                         attributes=dict(attributes, title={"en": f"Sample {i:02d}"})) for i in range(20)]
    body = json.dumps(data, separators=(",", ":")).encode()
    if len(body) > 8192:
        raise ValueError("Generated page exceeds broker budget")
    return frame(body)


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
    print("Signed factory passed offline Popular, Latest, search and sorted page checks.")
