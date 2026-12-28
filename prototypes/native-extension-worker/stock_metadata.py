"""Opt-in Linux host check. No child-provided URL, headers, credentials or proxy."""
import ipaddress
import json
import re
import socket
import http.client
import ssl
import time

HOST = "www.peppercarrot.com"
FILES = ("last_updated.txt", "episodes.json", None, "langs.json", "last_updated.txt", "last_updated.txt")
LIMITS = (128, 49152, 163840, 24576, 128, 128)


def validate(slot, body, remaining):
    if not 0 < len(body) <= min(remaining, LIMITS[slot]):
        raise ValueError("Metadata budget exceeded")
    text = body.decode("utf-8")
    if slot == 1:
        rows = json.loads(text)
        if not isinstance(rows, list) or not 0 < len(rows) <= 256 or any(
                not isinstance(row, dict) or not isinstance(row.get("translated_languages"), list)
                or len(row["translated_languages"]) > 256 for row in rows):
            raise ValueError("Invalid episode metadata")
    elif slot == 2:
        if "<title>core/mod-header.php:4 · Search · GitLab</title>" not in text:
            raise ValueError("Unexpected project page")
    elif slot == 3:
        rows = json.loads(text)
        if not isinstance(rows, dict) or not 0 < len(rows) <= 256 or any(
                not isinstance(row, dict) or not isinstance(row.get("local_name"), str)
                for row in rows.values()):
            raise ValueError("Invalid language metadata")
    elif not re.fullmatch(r"[0-9]{10}\s+\d\d/\d\d/\d{4}\s+\d\d:\d\d:\d\d\s*", text):
        raise ValueError("Invalid update timestamp")



def fetch(slot, limit, deadline):
    host = "framagit.org" if slot == 2 else HOST
    path = "/search?project_id=76196&search=core/mod-header.php:4" if slot == 2 else "/0_sources/" + FILES[slot]
    ips = [ipaddress.ip_address(a[4][0]) for a in socket.getaddrinfo(host, 443, socket.AF_INET, socket.SOCK_STREAM)]
    if not ips or any(not ip.is_global or ip.is_multicast or ip.is_reserved for ip in ips):
        raise ValueError("Non-public address")
    timeout = min(14 if slot == 2 else 3, deadline - time.monotonic())
    if timeout <= 0 or limit <= 0:
        raise TimeoutError()
    conn = http.client.HTTPSConnection(host, timeout=timeout)
    try:
        with socket.create_connection((str(ips[0]), 443), timeout=timeout) as sock:
            conn.sock = ssl.create_default_context().wrap_socket(sock, server_hostname=host)
            conn.request("GET", path)
            with conn.getresponse() as response:
                expected = "text/html" if slot == 2 else "application/json" if slot in (1, 3) else "text/plain"
                if (response.status != 200 or len(response.headers.get_all("Content-Type", [])) != 1
                        or len(response.headers.get_all("Content-Length", [])) > 1
                        or (response.getheader("Transfer-Encoding") is not None and
                            (response.getheader("Content-Length") is not None or
                             response.getheader("Transfer-Encoding").lower() != "chunked"))
                        or response.headers.get_content_type() != expected or response.getheader("Content-Encoding")
                        or (response.length is not None and response.length > limit)):
                    raise ValueError("Unexpected metadata headers")
                length = response.length
                body = response.read(limit + 1)
                if length is not None and len(body) != length:
                    raise ValueError("Incomplete response")
                return body
    finally:
        conn.close()


def live():
    remaining = 212992
    deadline = time.monotonic() + 15
    for slot, name in enumerate(FILES):
        body = fetch(slot, min(remaining, LIMITS[slot]), deadline)
        if time.monotonic() >= deadline:
            raise TimeoutError()
        validate(slot, body, remaining)
        remaining -= len(body)
        print(name or "project search", len(body), "bytes, cumulative", 212992 - remaining)
        yield body


def controls():
    validate(0, b"1798377692\n27/12/2026\t14:21:32", 30)
    for slot, body, remaining in ((0, b"oops", 128), (1, b"[{}]", 32), (3, b"[]", 32),
                                  (2, b"<title>Login</title>", 256), (3, b"\xff", 256),
                                  (2, b"x" * 163841, 212992), (0, b"1798377692\n27/12/2026\t14:21:32", 29)):
        try:
            validate(slot, body, remaining)
        except ValueError:
            continue
        raise AssertionError("Malformed or over-budget metadata accepted")
