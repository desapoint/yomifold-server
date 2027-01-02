"""Compile reviewed release data, never repository metadata or an installed APK."""
import hashlib
import json
from pathlib import Path
import re

HERE = Path(__file__).resolve().parent
TEMPLATE = HERE.parents[1] / "prototypes/native-extension-worker/factory/FactoryInventory.java"


def require(condition):
    if not condition:
        raise ValueError("Invalid catalogue review")


def unique(items):
    require(len(dict(items)) == len(items))
    return dict(items)


def release():
    raw = (HERE / "catalogues.json").read_bytes()
    require(len(raw) <= 131072)
    return json.loads(raw, object_pairs_hook=unique)


def compile_reviews(records):
    require(type(records) is list and len(records) <= 64)
    rows, code, seen = [], [], set()
    for record in records:
        require(set(record) == set("package signer sha size code version library dex entry inventory operations filters".split()))
        for key in ("signer", "sha", "dex"):
            require(re.fullmatch("[0-9a-f]{64}", record[key]))
        require(record["sha"] not in seen)
        seen.add(record["sha"])
        require(type(record["size"]) is int and 0 < record["size"] <= 524288)
        require(type(record["code"]) is int and 0 < record["code"] <= 2147483647)
        require(record["library"] == "1.6" and re.fullmatch(r"1\.6\.[0-9]{1,8}", record["version"]))
        require(re.fullmatch(r"[a-zA-Z][a-zA-Z0-9_]*(\.[a-zA-Z][a-zA-Z0-9_]*)+", record["package"]))
        classes = record["inventory"]
        require(type(classes) is list and 1 <= len(classes) <= 32 and len(set(classes)) == len(classes))
        for name in classes:
            require(len(name) <= 256 and re.fullmatch(r"[A-Za-z_$][A-Za-z0-9_$]*(/[A-Za-z_$][A-Za-z0-9_$]*)*", name))
        entry = record["entry"]
        require("/" not in entry and entry.replace(".", "/") in classes)
        inventory = hashlib.sha256("\n".join(sorted(classes)).encode("ascii")).hexdigest()
        ops = record["operations"]
        require(type(ops) is dict and ops and set(ops) <= {"popular", "latest", "search"})
        require(type(record["filters"]) is bool and (not record["filters"] or "search" in ops))
        for mode, route in ops.items():
            if route is None:  # explicitly offline
                continue
            require(set(route) == {"host", "path", "includeLanguage", "omitDefaults"})
            require(type(route["includeLanguage"]) is bool and type(route["omitDefaults"]) is bool)
            require(mode == "search" or not route["omitDefaults"])
            labels = route["host"].split(".")
            require(len(route["host"]) <= 200 and len(labels) >= 2 and labels[-1].isalpha())
            require(all(re.fullmatch("[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", part) for part in labels))
            require(len(route["path"]) <= 200 and re.fullmatch("(/[a-zA-Z0-9_-]+)+", route["path"]))
        row = {k:v for k,v in record.items() if k != "inventory"}
        row.update(count=len(classes), inventoryHash=inventory)
        rows.append(row)
        args = [record["dex"], entry, str(len(classes)), inventory]
        code.append('        if (sha.equals("' + record["sha"] + '")) return new String[]{' +
                    ','.join(map(json.dumps, args)) + '};')
    payload = json.dumps(rows, sort_keys=True, separators=(",", ":")).encode("ascii")
    require(len(payload) <= 131072)
    stamp = hashlib.sha256(payload).hexdigest()
    source = TEMPLATE.read_text().replace("// REVIEW_DIGEST", 'static final String REVIEW = "' + stamp + '";')
    source = source.replace("        // REVIEW_ROWS", "\n".join(code))
    return payload, source.encode("ascii")
