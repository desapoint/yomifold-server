"""Exercise release triggers and version planning without contacting GitHub."""

import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path
from xml.etree import ElementTree

PLAN = Path(__file__).resolve().parents[1] / "packaging" / "release-plan.sh"
NOTES = PLAN.with_name("release-notes.py")
BUNDLE = PLAN.parent / "docker" / "bundle.py"


def git(repo, *args):
    return subprocess.check_output(["git", "-C", repo, *args], text=True).strip()


def plan(repo, env, event, ref, prs=(), before="", base=""):
    output = Path(repo, "plan.txt")
    output.unlink(missing_ok=True)
    subprocess.run(["bash", PLAN], cwd=repo, check=True, env={
        **env, "GITHUB_EVENT_NAME": event, "GITHUB_REF": ref, "GITHUB_REF_NAME": ref.rsplit("/", 1)[-1],
        "GITHUB_OUTPUT": str(output), "FIXTURE_PRS": json.dumps([prs]), "PUSH_BEFORE": before, "PR_BASE_SHA": base,
    })
    return dict(line.split("=", 1) for line in output.read_text().splitlines())


def verify(repo):
    git(repo, "init", "-q")
    git(repo, "-c", "user.name=Release Test", "-c", "user.email=test@example.invalid",
        "commit", "--allow-empty", "-qm", "Release fixture")
    sha = git(repo, "rev-parse", "HEAD")
    gh = Path(repo, "gh")
    gh.write_text('#!/bin/sh\nprintf "%s\\n" "$FIXTURE_PRS"\n')
    gh.chmod(0o755)
    env = {
        **os.environ, "PATH": f"{repo}:{os.environ['PATH']}",
        "GITHUB_REPOSITORY": "desapoint/yomifold-server", "GITHUB_RUN_NUMBER": "77", "GITHUB_SHA": sha,
    }

    def merged(number, timestamp):
        return {"number": number, "merged_at": timestamp, "base": {"ref": "main"}, "merge_commit_sha": sha}

    earlier = plan(repo, env, "push", "refs/heads/main", [merged(110, "2026-12-02T01:02:03Z")])
    later = plan(repo, env, "push", "refs/heads/main", [merged(94, "2026-12-03T01:02:03Z")])
    assert earlier["tag"] == "v0.1.0-snapshot.20261202010203.110"
    assert later["tag"] == "v0.1.0-snapshot.20261203010203.94"
    assert later["tag"] > earlier["tag"] and later["publish"] == later["prerelease"] == "true"
    assert later["pr"] == "94"
    assert later["image"] == "ghcr.io/desapoint/manga-organizer"
    project_url = "https://github.com/desapoint/yomifold-server"
    image = f"{later['image']}:{later['tag']}"
    bundle = Path(repo, "bundle")
    subprocess.run([sys.executable, BUNDLE, bundle, image, image, project_url], check=True)
    template = ElementTree.parse(bundle / "MangaOrganizer-unraid.xml")
    assert template.findtext("Repository") == image
    assert template.findtext("Registry") == f"{project_url}/pkgs/container/manga-organizer"
    assert template.findtext("Icon") == f"{project_url}/raw/refs/heads/main/client/public/yomifold.png"
    assert json.loads(later["native_targets"]) == ["win-x64", "linux-x64", "linux-arm64"]
    assert json.loads(later["docker_targets"]) == ["amd64", "arm64"]
    preview = plan(repo, env, "workflow_dispatch", "refs/heads/main")
    assert preview["publish"] == "false" and preview["native_targets"] == later["native_targets"]
    pr = plan(repo, env, "pull_request", "refs/pull/95/merge")
    assert pr["publish"] == "false" and json.loads(pr["docker_targets"]) == ["amd64"]
    assert json.loads(pr["native_targets"]) == ["win-x64"]
    assert plan(repo, env, "push", "refs/tags/v0.1.0-prerelease.12") == {"build": "false"}

    git(repo, "tag", "v0.1.0")
    stable = plan(repo, env, "push", "refs/tags/v0.1.0")
    assert stable["tag"] == "v0.1.0" and stable["publish"] == "true" and stable["prerelease"] == "false"
    assert stable["native_targets"] == later["native_targets"] and stable["docker_targets"] == later["docker_targets"]
    snapshot = plan(repo, env, "push", "refs/heads/main", [merged(95, "2026-12-04T01:02:03Z")])
    assert snapshot["tag"] == "v0.1.1-snapshot.20261204010203.95"

    worker = "prototypes/native-extension-worker/"
    packaged_worker = [worker + path for path in (
        "abi/CatalogueProfile.java", "factory/FactoryCatalogue.java", "factory/BrokerSearch.java",
        "StockConversion.java", "StockProbe.java", "source_api.py", "stock_probe.py", "stock_abi.py",
        "build_converter.py", "converter.sha256", "CONVERTER-NOTICE.txt",
    )]
    before_changes = sha
    for filename, build, windows in (
        *((path, True, True) for path in packaged_worker),
        (worker + "README.md", False, False),
        (worker + "abi/SyntheticSource.java", False, False),
        (worker + "factory/FactoryCheck.java", False, False),
        (worker + "factory/FactoryProbe.java", False, False),
        ("docs/ROADMAP.md", False, False),
        ("extensions/mihon/build.gradle.kts", False, False),
        ("tests/foundation_smoke.py", False, False),
        ("client/src/main.tsx", True, False),
        ("src/MangaOrganizer.Server/Program.cs", True, True),
        ("src/MangaOrganizer.Server/Scanning/LibraryScanner.cs", True, True),
        ("src/MangaOrganizer.Server/PortableUpdate.cs", True, True),
        ("src/MangaOrganizer.Server/WindowsAppLauncher.cs", True, True),
        ("src/MangaOrganizer.Server/Providers/Metadata/MangaDex/MangaDexMetadataProvider.cs", True, False),
        ("packaging/windows/installer.iss", True, True),
        ("docs/INSTALL.md", True, True),
        ("THIRD-PARTY-NOTICES.txt", True, False),
        ("Dockerfile", True, True),
        ("packaging/apk-verifier/build.py", True, True),
        ("README.md", False, False),
    ):
        before = sha
        target = Path(repo, filename)
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text("Changed release fixture\n")
        git(repo, "add", "--", filename)
        git(repo, "-c", "user.name=Release Test", "-c", "user.email=test@example.invalid",
            "commit", "-qm", "Change " + filename)
        sha = git(repo, "rev-parse", "HEAD")
        event_env = {**env, "GITHUB_SHA": sha}
        result = plan(repo, event_env, "push", "refs/heads/main", [merged(101, "2026-12-04T01:02:03Z")], before)
        if build:
            assert result["build"] == result.get("publish") == "true", (filename, result)
        else:
            assert result == {"build": "false"}, (filename, result)
        result = plan(repo, event_env, "pull_request", "refs/pull/95/merge", base=before)
        full = filename in packaged_worker or filename in ("Dockerfile", "packaging/apk-verifier/build.py")
        expected = ["win-x64", "linux-x64", "linux-arm64"] if full else ["win-x64"] if windows else []
        assert json.loads(result["native_targets"]) == expected, (filename, result)
        assert json.loads(result["docker_targets"]) == (["amd64", "arm64"] if full else ["amd64"])

    # A push can combine several commits and finish with a change that does not affect the server.
    assert plan(repo, event_env, "push", "refs/heads/main", [merged(101, "2026-12-04T01:02:03Z")], before_changes)["build"] == "true"
    assert plan(repo, event_env, "push", "refs/heads/main", [merged(101, "2026-12-04T01:02:03Z")], "a" * 40)["build"] == "true"
    assert plan(repo, event_env, "push", "refs/tags/v0.1.1", before=sha)["publish"] == "true"
    git(repo, "reset", "--hard", before_changes)

    for subject, body in (
        ("Add scan queue (#95)", "Keep the reviewed files in the queued request."),
        ("Add update review (#96)", "Display the changelog before installing."),
        ("Fix stale selections", "Leave an item pending when its content ID has changed."),
    ):
        git(repo, "-c", "user.name=Release Test", "-c", "user.email=test@example.invalid",
            "commit", "--allow-empty", "-qm", subject, "-m", body)
    git(repo, "-c", "user.name=Release Test", "-c", "user.email=test@example.invalid",
        "commit", "--allow-empty", "-qm", "Reuse versioned reader pages")
    gh.write_text(r"""#!/bin/sh
case "$2" in
  */95) printf '%s\n' '{"title":"Queue scan actions","body":"## New features\n\nApply the reviewed files after scanning.\n\n### Queue details\n\nKeep the original selection.\n\n## Fixes\n\nKeep replacements out of the action.\n\n## Validation\n\nTest report."}' ;;
  */96) printf '%s\n' '{"title":"Add release review","body":"Show release details.","labels":[{"name":"enhancement"}]}' ;;
esac
""")
    changelog = subprocess.check_output([
        sys.executable, NOTES, "--commit", "HEAD", "--previous", "v0.1.0",
        "--repo", "desapoint/yomifold-server", "--url", "https://github.com/desapoint/yomifold-server",
    ], cwd=repo, env=env, text=True)
    assert "Apply the reviewed files after scanning." in changelog
    assert "Display the changelog before installing." in changelog
    assert "Leave an item pending when its content ID has changed." in changelog
    assert "Reuse versioned reader pages" in changelog
    assert changelog.index("PR #95") < changelog.index("PR #96")
    assert [line for line in changelog.splitlines() if line.startswith("## ")] == ["## New features", "## Changes", "## Fixes"]
    new, remainder = changelog.split("## Changes", 1)
    changed, fixed = remainder.split("## Fixes", 1)
    assert "Keep the original selection." in new
    assert "Display the changelog before installing." in changed
    assert "Keep replacements out of the action." in fixed
    assert "Test report." not in changelog
    assert "Release fixture" not in changelog

    bodyless = git(repo, "rev-parse", "HEAD")
    fixture = json.dumps([{"number": 97, "merge_commit_sha": bodyless, "merged_at": "2026-12-04T04:03:00Z",
                           "title": "Reader image cache", "body": "## Changes\n\nInclude notes from the associated PR."}])
    gh.write_text(f"""#!/bin/sh
case "$2" in
  */commits/{bodyless}/pulls)
    printf '%s\n' '{fixture}' ;;
esac
""")
    associated = subprocess.check_output([
        sys.executable, NOTES, "--commit", "HEAD", "--previous", "HEAD^",
        "--repo", "desapoint/yomifold-server", "--url", "https://github.com/desapoint/yomifold-server",
    ], cwd=repo, env=env, text=True)
    assert "PR #97" in associated and "Include notes from the associated PR." in associated

    gh.write_text("""#!/bin/sh
case "$2" in
  */commits/*/pulls) echo '[]' ;;
  *) printf '%s\\n' '{"title":"Update the API","body":"## Breaking changes\\n\\nUpdate old clients before using the new API."}' ;;
esac
""")
    breaking = subprocess.check_output([
        sys.executable, NOTES, "--commit", "HEAD", "--previous", "v0.1.0",
        "--repo", "desapoint/yomifold-server", "--url", "https://github.com/desapoint/yomifold-server",
    ], cwd=repo, env=env, text=True)
    assert "\n## Breaking changes\n" in breaking and "Update old clients" in breaking


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as repo:
        verify(repo)
    print("Passed server release input filtering, timestamped development versions, and stable tags.")
