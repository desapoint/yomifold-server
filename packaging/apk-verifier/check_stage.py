"""Check the qualified payload before embedding its manifest and after publish."""
import hashlib
from pathlib import Path
import sys

stage = Path(sys.argv[1])
root = Path(sys.argv[2]) if len(sys.argv) == 3 else stage
lines = (stage / "files.sha256").read_text(encoding="utf8").splitlines()
actual = []
for path in root.rglob("*"):
    if path.is_symlink():
        raise SystemExit("Unexpected link in verifier")
    if path.is_file() and path != stage / "files.sha256":
        with path.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        actual.append(f"{digest} {path.relative_to(root).as_posix()}")
if not lines or sorted(actual) != sorted(lines):
    raise SystemExit("Published verifier differs from qualified stage")
