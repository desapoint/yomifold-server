"""Run the real Playwright metadata snapshot regression with a packaged binary."""
import argparse
import os
from pathlib import Path
import subprocess
from zipfile import ZipFile
from foundation_smoke import Browser, LIBRARY_ROOTS, start_app, synthetic_png, wait_for_server

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--app", type=Path, required=True)
parser.add_argument("--fixture", type=Path, required=True)
parser.add_argument("--output", type=Path, required=True)
parser.add_argument("--script", type=Path, default=Path(__file__).with_name("ui_metadata_saved_snapshot.cjs"))
args = parser.parse_args()
fixture = args.fixture.resolve()
primary = fixture / "media" / "primary"
primary.mkdir(parents=True)
(fixture / "media" / "archive").mkdir()
with ZipFile(primary / "Editor fixture Ch.01.cbz", "w") as archive:
    for i in range(3):
        archive.writestr(f"{i}.png", synthetic_png(100, 100, i + 20, 120, 180))
password = "Synthetic-fixture-20261225-only"
with start_app(str(args.app.resolve()), fixture / "data", fixture / "media", password) as address:
    wait_for_server(address)
    owner = Browser(address)
    owner.sign_in(password)
    root = owner.roots()[0]["id"]
    owner.scan(root)
    row = owner.series(root)["items"][0]
    key = row["key"]
    payload = {"title": row["title"], "kind": "manga", "totalChapters": 1,
               "staff": [{"name": f"Fixture Creator {i+1:03}",
                          "role": "Story & Art" if i == 0 else "Assistant"} for i in range(175)]}
    owner.request(f"{LIBRARY_ROOTS}/{root}/series/{key}/metadata", 200,
                  method="PUT", token=owner.csrf(), body=payload)
    subprocess.run(["node", str(args.script.resolve()), address, password, root, key,
                    str(args.output.resolve())], env=os.environ, check=True)
