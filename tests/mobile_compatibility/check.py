"""Exercise the signed extension and Android releases on an Android emulator."""
import argparse
from contextlib import contextmanager
import io
import json
from pathlib import Path
import re
import subprocess
from tempfile import NamedTemporaryFile, TemporaryDirectory
import time
from uuid import uuid4
from xml.etree import ElementTree
from zipfile import BadZipFile, ZipFile

from PIL import Image

from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, synthetic_png, wait_for_server


TITLE = "Mobile Compatibility"
PASSWORD = "mobile-fixture-owner"
COLORS = [(206, 50, 43), (26, 170, 93), (33, 87, 208)]
SLICES = [synthetic_png(*color, 320, 480) for color in COLORS]
MIHON = "app.mihon"
YOMIFOLD = "app.yomifold"


def adb(*args, timeout=45):
    return subprocess.check_output(["adb", *map(str, args)], stderr=subprocess.STDOUT, timeout=timeout)


class Device:
    def __init__(self, reports):
        self.reports = reports

    def event(self, *args):
        adb("shell", "input", *args)

    def back(self):
        self.event("keyevent", "KEYCODE_BACK")

    def launch(self, package):
        adb("shell", "am", "force-stop", package)
        launch = adb("shell", "cmd", "package", "resolve-activity", "--brief", "-a", "android.intent.action.MAIN",
                     "-c", "android.intent.category.LAUNCHER", package).decode().strip().splitlines()[-1]
        assert launch.startswith(package + "/"), f"No launcher activity for {package}"
        print(adb("shell", "am", "start", "-W", "-n", launch).decode().strip(), flush=True)

    def screenshot(self):
        return adb("exec-out", "screencap", "-p")

    def nodes(self):
        dump = adb("shell", "uiautomator", "dump", "/sdcard/window.xml", timeout=12)
        if b"dumped to" not in dump:
            raise ElementTree.ParseError(dump.decode(errors="replace"))
        tree = ElementTree.fromstring(adb("exec-out", "cat", "/sdcard/window.xml"))
        self.parents = {child: parent for parent in tree.iter("node") for child in parent}
        return list(tree.iter("node"))

    def find(self, *labels, timeout=25, field=None, last=False):
        stop = time.monotonic() + timeout
        while time.monotonic() < stop:
            try:
                nodes = self.nodes()
            except (subprocess.SubprocessError, ElementTree.ParseError):
                continue
            if any(node.get("text") == "New version available!" for node in nodes):
                dismiss = next((node for node in nodes if node.get("text") == "Not now"), None)
                if dismiss is not None:
                    self.tap_node(dismiss)
                    time.sleep(0.5)
                    continue
            if any(node.get("text") == "Pixel Launcher isn't responding" for node in nodes):
                close = next((node for node in nodes if node.get("text") == "Close app"), None)
                if close is not None:
                    self.tap_node(close)
                    continue
            matches = [
                node for node in nodes if node.get("enabled") == "true" and (
                    node.get(field) in labels if field else
                    bool(set(labels) & {node.get("text"), node.get("content-desc")})
                )
            ]
            if matches:
                return matches[-1] if last else matches[0]
        return None

    def tap_node(self, node, *, hold=False):
        candidate = node
        while candidate is not None and candidate.get("clickable") != "true":
            candidate = self.parents.get(candidate)
        if candidate is not None:
            node = candidate
        left, top, right, bottom = map(int, re.findall(r"\d+", node.get("bounds")))
        x, y = (left + right) // 2, (top + bottom) // 2
        if hold:
            self.event("swipe", x, y, x, y, 950)
        else:
            self.event("tap", x, y)

    def tap(self, *labels, hold=False, field=None, last=False, timeout=25):
        node = self.find(*labels, field=field, last=last, timeout=timeout)
        assert node is not None, f"Control not found: {labels}"
        self.tap_node(node, hold=hold)
        time.sleep(0.5)

    def text(self, value):
        self.event("text", value.replace(" ", "%s"))

    def edit(self, value, index=0):
        editors = [node for node in self.nodes() if node.get("class") == "android.widget.EditText"]
        assert len(editors) > index, "Text input missing"
        self.tap_node(editors[index])
        self.text(value)

    def swipe(self, start_x, start_y, end_x, end_y):
        with Image.open(io.BytesIO(self.screenshot())) as image:
            width, height = image.size
        self.event("swipe", int(width * start_x), int(height * start_y), int(width * end_x), int(height * end_y), 390)

    def expect_page(self, index):
        deadline = time.monotonic() + 22
        last = None
        while time.monotonic() < deadline:
            with Image.open(io.BytesIO(self.screenshot())).convert("RGB") as image:
                x, y = image.width // 2, image.height // 2
                last = image.getpixel((x, y))
            if all(abs(actual - expected) < 8 for actual, expected in zip(last, COLORS[index])):
                return
            if all(abs(2 * actual - expected) < 8 for actual, expected in zip(last, COLORS[index])):
                dismiss = self.find("Got it", timeout=3)
                if dismiss is not None:
                    self.tap_node(dismiss)
            time.sleep(0.8)
        raise AssertionError(f"Page {index + 1} color was {last}, expected {COLORS[index]}")

    def pages(self):
        self.expect_page(0)
        # Both clean profiles default to the right-to-left pager.
        direction = (0.18, 0.52, 0.82, 0.52)
        self.swipe(*direction)
        self.expect_page(1)
        return direction

    def record_failure(self, name):
        try:
            self.reports.joinpath(f"{name}.png").write_bytes(self.screenshot())
            nodes = self.nodes()
            self.reports.joinpath(f"{name}-ui.txt").write_text("\n".join(str(node.attrib) for node in nodes))
            labels = [node.get("text") or node.get("content-desc") for node in nodes
                      if node.get("class") != "android.widget.EditText"]
            print("Visible controls:", list(dict.fromkeys(label for label in labels if label)), flush=True)
            print("Action bounds:", [node.attrib for node in nodes if node.get("text") in
                                     {"Next", "Get started", "Select a folder", "Chapter 2"}], flush=True)
        except (subprocess.SubprocessError, ElementTree.ParseError) as error:
            print(f"Unable to capture the accessibility tree: {error}", flush=True)
        finally:
            self.reports.joinpath(f"{name}-crashes.log").write_bytes(adb("logcat", "-d", "-b", "crash"))

    def browse_mihon(self, url, token):
        self.tap("Browse")
        self.tap("Extensions")
        self.tap("Trust")
        self.tap("Trust", "OK", last=True)
        self.tap("Sources")
        self.tap("Yomi Server")
        self.tap("More options")
        self.tap("Source settings", "Settings")
        self.tap("Server address")
        self.edit(url)
        self.tap("OK")
        self.tap("Reader token")
        self.edit(token)
        self.tap("OK")
        self.back()
        if self.find("Retry", timeout=4) is not None:
            self.tap("Retry")
        else:
            self.swipe(0.5, 0.30, 0.5, 0.76)

    def browse_yomifold(self, url):
        self.tap("More")
        self.tap("Settings")
        self.tap("Yomi Server")
        self.tap("Server connection")
        self.edit(url)
        self.edit(PASSWORD, index=1)
        self.back()
        self.tap("Connect")
        self.tap("Browse server library")

    def details(self, chapter):
        self.tap(TITLE)
        assert self.find(chapter) is not None, f"{chapter} missing from the series"

    def refresh(self):
        self.tap("More options")
        self.tap("Refresh")

    def save_in_library(self):
        self.tap("Add to library", "Add to Library")
        if self.find("OK", timeout=4) is not None:
            self.tap("OK")

    def download(self, folder, chapter):
        row = self.find(chapter)
        assert row is not None, f"Chapter to download is missing: {chapter}"
        download = None
        while row is not None and download is None:
            download = next((node for node in row.iter("node")
                             if node.get("content-desc") == "Download" and node.get("enabled") == "true"), None)
            row = self.parents.get(row)
        assert download is not None, "The chapter's download control is missing"
        self.tap_node(download)
        stop = time.monotonic() + 50
        while time.monotonic() < stop:
            files = adb("shell", "find", folder, "-type", "f").decode().splitlines()
            pages = []
            for file in files:
                if any(part.endswith("_tmp") for part in Path(file).parts):
                    continue
                if file.endswith(".cbz"):
                    try:
                        with ZipFile(io.BytesIO(read_device_file(file))) as archive:
                            pages = [archive.read(name) for name in sorted(archive.namelist()) if name.endswith(".png")]
                    except BadZipFile:
                        continue
                    if pages:
                        break
                if file.endswith(".png"):
                    pages.append(read_device_file(file))
            if len(pages) == len(SLICES) and set(pages) == set(SLICES):
                return
            time.sleep(1)
        raise AssertionError(f"Chapter download did not contain all three expected images: {files}")


def read_device_file(remote):
    with TemporaryDirectory() as directory:
        local = Path(directory) / "download"
        adb("pull", remote, local)
        return local.read_bytes()


def install(directory, part, *, update=False):
    apk, = (directory / part).glob("*.apk")
    args = ["-r"] if update else []
    print(adb("install", *args, apk).decode().strip(), part, flush=True)


def prepare_storage(package):
    # Seed the throwaway emulator's first-launch storage preference. The signed APK and chapter data stay untouched.
    app = f"/data/user/0/{package}"
    directory = app + "/files/compatibility"
    prefs = app + "/shared_prefs"
    settings = prefs + f"/{package}_preferences.xml"
    owner = adb("shell", "stat", "-c", "%u:%g", app).decode().strip()
    context = adb("shell", "ls", "-Zd", app).decode().split()[0]
    assert re.fullmatch(r"\d+:\d+", owner) and context.startswith("u:object_r:app_data_file:")
    xml = ElementTree.Element("map")
    ElementTree.SubElement(xml, "boolean", name="__APP_STATE_onboarding_complete", value="true")
    ElementTree.SubElement(xml, "string", name="__APP_STATE_storage_dir").text = "file://" + directory
    with NamedTemporaryFile() as file:
        ElementTree.ElementTree(xml).write(file.name, encoding="utf-8", xml_declaration=True)
        adb("push", file.name, "/data/local/tmp/t10-preferences.xml")
    adb("shell", "mkdir", "-p", prefs, directory)
    adb("shell", "cp", "/data/local/tmp/t10-preferences.xml", settings)
    adb("shell", "chown", "-R", owner, prefs, app + "/files")
    adb("shell", "chcon", "-R", context, prefs, app + "/files")
    adb("shell", "chmod", "660", settings)
    adb("shell", "rm", "/data/local/tmp/t10-preferences.xml")
    return directory


def fixture(address, media):
    owner = Browser(address)
    owner.sign_in(PASSWORD)
    root = next(item["id"] for item in owner.roots() if Path(item["path"]) == media)
    owner.scan(root)
    volume, = owner.files(root, "?view=all")["items"]
    scope = f"{LIBRARY_ROOTS}/{root}/series/{volume['seriesKey']}"
    metadata = {"title": TITLE, "kind": "manga", "totalChapters": 2}
    owner.request(scope + "/metadata", 200, method="PUT", token=owner.csrf(), body=metadata)
    api = f"/api/yomi/v1/series/{root}/{volume['seriesKey']}"
    token = json.loads(owner.request("/api/yomi/reader-token", 200, method="POST", token=owner.csrf()))["token"]
    chapter = next(row for row in json.loads(owner.request(api, 200))["chapters"] if row["chapter"] == "2")
    chapter_path = f"/api/yomi/v1/chapters/{root}/{chapter['contentId']}"
    reader = Browser(address)
    manifest = json.loads(reader.request(chapter_path, 200, bearer=token))
    assert manifest["pageCount"] == len(SLICES), manifest
    for index, image in enumerate(SLICES):
        page = f"{chapter_path}/pages/{index}?revision={manifest['pageRevision']}"
        assert reader.request(page, 200, bearer=token) == image
    assert any(row["contentId"] == chapter["contentId"] for row in
               json.loads(reader.request(api, 200, bearer=token))["chapters"])
    print("Server fixture exposes a three-page bounded Chapter 2 with the expected bytes", flush=True)
    return owner, scope, metadata, api, chapter, token, volume


@contextmanager
def offline(port):
    adb("reverse", "--remove", f"tcp:{port}")
    try:
        yield
    finally:
        adb("reverse", f"tcp:{port}", f"tcp:{port}")


def verify_client(device, directory, package, address, state):
    owner, scope, metadata, api, chapter, token, volume = state
    label = chapter["title"]
    install(directory, "mihon" if package == MIHON else "yomifold-before")
    folder = prepare_storage(package)
    device.launch(package)
    assert device.find("Library") is not None, "The app did not open the library"
    if package == MIHON:
        device.browse_mihon(address, token)
    else:
        device.browse_yomifold(address)
    device.details(label)
    print(f"{package}: opened the server series and found the bounded chapter", flush=True)
    device.save_in_library()
    device.tap(label)
    direction = device.pages()
    device.back()
    assert device.find(label) is not None
    device.download(folder, label)
    print(f"{package}: opened the bounded chapter and downloaded the exact images", flush=True)
    if package == YOMIFOLD:
        install(directory, "yomifold", update=True)
    summary = f"Refreshed compatibility fixture for {package}"
    owner.request(scope + "/metadata", 200, method="PUT", token=owner.csrf(),
                  body={**metadata, "summary": summary})
    chapters = json.loads(owner.request(api, 200))["chapters"]
    assert [row["contentId"] for row in chapters if row["chapter"] == "2"] == [chapter["contentId"]]

    device.launch(package)
    device.tap("Library")
    device.details(label)
    device.refresh()
    assert device.find(summary) is not None, "The refreshed catalog summary did not appear"
    assert len([node for node in device.nodes() if node.get("text") == label]) == 1
    with offline(address.rsplit(":", 1)[-1]):
        adb("shell", "am", "force-stop", package)
        adb("shell", "rm", "-rf", f"/data/user/0/{package}/cache")
        device.launch(package)
        device.tap("Library")
        device.details(label)
        device.tap(label)
        device.expect_page(1)
        device.swipe(*direction)
        device.expect_page(2)
        device.back()
    print(f"{package}: refresh kept one chapter, and offline reopening restored page 2 then displayed page 3", flush=True)
    if package == MIHON:
        verify_stock_export(device, owner, scope, api, token, volume, direction)


def verify_stock_export(device, owner, scope, api, token, volume, direction):
    layouts = scope + "/release-layouts"
    content = volume["contentId"]
    source = json.loads(owner.request(f"{layouts}/source/{content}?file={volume['id']}", 200))
    spans = {span["chapter"]: span for span in source["spans"]}
    first = spans["2"]["firstPage"]
    last = spans["2"]["lastPage"]
    items = []
    for label, title, pages in (
        ("2", "Exported opening", [last, first]),
        ("1", "Exported ending", [spans["1"]["firstPage"]]),
    ):
        node = uuid4().hex
        items.append({"id": node, "kind": "chapter", "label": label, "title": title})
        for index in pages:
            items.append({"id": uuid4().hex, "kind": "page", "parentId": node, "page": {
                "contentId": content, "manifest": source["manifestFingerprint"], "index": index,
            }})
    release = uuid4().hex
    owner.request(f"{layouts}/{release}", 200, method="PUT", token=owner.csrf(),
                  body={"revision": 0, "layout": {"name": "Compatibility export", "items": items}})
    owner.request(layouts + "/mihon", 204, method="PUT", token=owner.csrf(),
                  body={"export": {"releaseId": release, "order": "layout", "numbering": "release"}})
    labels = ["Chapter 1 · Exported ending", "Chapter 2 · Exported opening"]
    exported = json.loads(Browser(owner.url).request(api, 200, bearer=token))["chapters"]
    assert [chapter["title"] for chapter in exported] == labels
    assert all(chapter["title"] not in labels for chapter in json.loads(owner.request(api, 200))["chapters"])
    device.refresh()
    assert device.find(labels[-1]) is not None, "The stock Mihon catalog did not refresh the custom export"
    assert [node.get("text") for node in device.nodes() if node.get("text") in labels] == labels
    device.tap(labels[-1])
    device.expect_page(2)
    device.swipe(*direction)
    device.expect_page(0)
    print("app.mihon: respected the custom source order and displayed the reordered physical pages", flush=True)


def main(directory, client):
    reports = directory / "reports"
    reports.mkdir(exist_ok=True)
    device = Device(reports)
    executable, = (directory / "server").rglob("MangaOrganizer.Server")
    with TemporaryDirectory(prefix="mobile-compatibility-") as temp:
        workspace = Path(temp)
        primary = workspace / "primary"
        primary.mkdir()
        with ZipFile(primary / f"{TITLE} Vol.01.cbz", "w") as archive:
            archive.writestr("cover.png", synthetic_png(230, 200, 20, 320, 480))
            archive.writestr("Ch.01/01.png", synthetic_png(180, 40, 180, 320, 480))
            for index, image in enumerate(SLICES):
                archive.writestr(f"Ch.02/{index + 1:02}.png", image)
        with start_app(executable.resolve(), workspace / "data", workspace, PASSWORD) as address:
            wait_for_server(address)
            state = fixture(address, primary)
            adb("root")
            adb("wait-for-device")
            assert adb("shell", "id", "-u").strip() == b"0", "The emulator image must support root for fixture setup"
            adb("shell", "wm", "size", "720x1280")
            adb("shell", "wm", "density", "300")
            adb("shell", "settings", "put", "secure", "immersive_mode_confirmations", "confirmed")
            adb("shell", "input", "keyevent", "KEYCODE_WAKEUP")
            adb("shell", "wm", "dismiss-keyguard")
            adb("shell", "svc", "power", "stayon", "true")
            adb("reverse", f"tcp:{address.rsplit(':', 1)[-1]}", f"tcp:{address.rsplit(':', 1)[-1]}")
            install(directory, "extension")
            package = MIHON if client == "mihon" else YOMIFOLD
            try:
                verify_client(device, directory, package, address, state)
            except Exception:
                device.record_failure(package)
                raise


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("artifacts", type=Path)
    parser.add_argument("--client", required=True, choices=("mihon", "yomifold"))
    args = parser.parse_args()
    main(args.artifacts, args.client)
