"""Qualify T03 on one library built by the exact merged T02 server."""
import argparse
from pathlib import Path
from tempfile import TemporaryDirectory

from foundation_smoke import verify_scan_checkpoints
from migrations_smoke import entries, run_migrations, verified_snapshot
from publication_structure_parity import verify_indexed_library
from t02_consumer_qualification import scan_workload


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", required=True, type=Path)
    parser.add_argument("--candidate", required=True, type=Path)
    args = parser.parse_args()
    baseline, candidate = str(args.baseline.resolve()), str(args.candidate.resolve())
    with TemporaryDirectory() as directory:
        fixture = Path(directory)
        schema_probe = fixture / "exact-baseline-schema"
        run_migrations(baseline, schema_probe)
        assert entries(schema_probe)[-1][0] == 84, "Use the packaged merged T02 baseline"
        verify_indexed_library(baseline, candidate, fixture, qualify_source_context=True)
        data = fixture / "parity-data"
        target_schema = entries(data)[-1][0]
        assert target_schema >= 88
        backup = verified_snapshot(data, 84, target_schema)
        assert entries(backup)[-1][0] == 84
        verify_scan_checkpoints(baseline, fixture, resume_executable=candidate)
        scan_workload(baseline, candidate, fixture)
        print(f"T03C: schema 84 to {target_schema}, verified backup, existing API/reader parity, and unchanged scan counters passed.", flush=True)


if __name__ == "__main__":
    main()
