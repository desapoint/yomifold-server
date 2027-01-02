#!/usr/bin/env bash
set -euo pipefail

stable_pattern='^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$'
publish=false
prerelease=true
number=''
merged=''

# Inputs outside packaging/ compiled or bundled by apk-verifier/{build,worker_stage}.py.
# Share the pathspecs between main publication and full PR package qualification.
worker=prototypes/native-extension-worker
worker_inputs=(
  ":(glob)$worker/abi/*.java" ":(exclude)$worker/abi/SyntheticSource.java"
  ":(glob)$worker/factory/*.java" ":(exclude)$worker/factory/FactoryCheck.java" ":(exclude)$worker/factory/FactoryProbe.java"
  "$worker"/{StockProbe.java,StockConversion.java,source_api.py,stock_probe.py,stock_abi.py}
  "$worker"/{build_converter.py,converter.sha256,CONVERTER-NOTICE.txt,Apache-2.0.txt}
)

# Compare the whole push so a batch ending in a documentation merge still builds server changes.
if [[ "$GITHUB_EVENT_NAME" == push && "$GITHUB_REF" == refs/heads/* && "${PUSH_BEFORE:-}" =~ ^[0-9a-f]{40}$ ]] &&
  git cat-file -e "$PUSH_BEFORE^{commit}" 2>/dev/null &&
  git diff --quiet --no-ext-diff "$PUSH_BEFORE" "$GITHUB_SHA" -- \
    src/ client/ packaging/ "${worker_inputs[@]}" Dockerfile .dockerignore LICENSE THIRD-PARTY-NOTICES.txt docs/INSTALL.md .github/workflows/release.yml; then
  echo 'No server release inputs changed.'
  echo 'build=false' >> "$GITHUB_OUTPUT"
  exit 0
fi

if [[ "$GITHUB_EVENT_NAME" == push && "$GITHUB_REF" == refs/tags/* ]]; then
  tag=$GITHUB_REF_NAME
  if [[ ! "$tag" =~ $stable_pattern ]]; then
    echo 'build=false' >> "$GITHUB_OUTPUT"
    exit 0
  fi
  publish=true
  prerelease=false
else
  base=0.1.0
  # Once a stable version exists, the main branch snapshots are candidates for its next patch.
  latest=$(git tag --merged "$GITHUB_SHA" | awk '/^v[0-9]+\.[0-9]+\.[0-9]+$/' | sort -V | tail -n 1)
  if [[ "$latest" =~ $stable_pattern ]] && [[ "$(printf '%s\n' "v$base" "$latest" | sort -V | tail -n 1)" == "$latest" ]]; then
    IFS=. read -r major minor patch <<<"${latest#v}"
    base="$major.$minor.$((patch + 1))"
  fi

  if [[ "$GITHUB_EVENT_NAME" == push ]]; then
    # The association can lag the push event. A direct push has no matching merged PR.
    for attempt in {1..6}; do
      pulls=$(gh api --paginate --slurp "repos/$GITHUB_REPOSITORY/commits/$GITHUB_SHA/pulls")
      record=$(jq -r --arg sha "$GITHUB_SHA" --arg base "$GITHUB_REF_NAME" '
        [.[][] | select(.base.ref == $base and .merged_at != null and .merge_commit_sha == $sha)]
        | first | select(. != null) | [.number, .merged_at] | @tsv' <<<"$pulls")
      if [[ -n "$record" ]]; then
        IFS=$'\t' read -r number merged <<<"$record"
        break
      fi
      if (( attempt < 6 )); then sleep 3; fi
    done
    if [[ -z "$number" ]]; then
      echo "No merged pull request is associated with this commit."
      echo 'build=false' >> "$GITHUB_OUTPUT"
      exit 0
    fi
    timestamp=$(date -u -d "$merged" '+%Y%m%d%H%M%S')
    tag="v$base-snapshot.$timestamp.$number"
    publish=true
  else
    tag="v$base-preview.$GITHUB_RUN_NUMBER"
  fi
fi

native_targets='["win-x64","linux-x64","linux-arm64"]'
docker_targets='["amd64","arm64"]'
if [[ "$GITHUB_EVENT_NAME" == pull_request ]]; then
  # Linux PR verification uses its own build and regression jobs.
  native_targets='["win-x64"]'
  docker_targets='["amd64"]'
  # Compare the tested merge ref with its base. Run Windows checks if the base is unavailable.
  if [[ "${PR_BASE_SHA:-}" =~ ^[0-9a-f]{40}$ ]] &&
    git diff --quiet --no-ext-diff "$PR_BASE_SHA" "$GITHUB_SHA" -- \
      .github/workflows/release.yml packaging/windows/ packaging/release-plan.sh packaging/portable-manifest.py docs/INSTALL.md \
      src/MangaOrganizer.Server/Scanning/ src/MangaOrganizer.Server/Storage/Scanning/ \
      src/MangaOrganizer.Server/LibraryStore.cs src/MangaOrganizer.Server/LibraryStore.Settings.cs \
      src/MangaOrganizer.Server/LibraryEndpoints.cs src/MangaOrganizer.Server/Program.cs \
      src/MangaOrganizer.Server/MangaOrganizer.Server.csproj src/MangaOrganizer.Server/packages.lock.json \
      ':(glob)src/MangaOrganizer.Server/Windows*' ':(glob)src/MangaOrganizer.Server/*Update*.cs' \
      tests/windows_update_smoke.py tests/t05_scan_evidence.py; then
    native_targets='[]'
  fi
  # Exercise all final packages when the verifier or distribution path changes.
  if [[ "${PR_BASE_SHA:-}" =~ ^[0-9a-f]{40}$ ]] &&
    ! git diff --quiet --no-ext-diff "$PR_BASE_SHA" "$GITHUB_SHA" -- Dockerfile .github/workflows/release.yml .github/workflows/private-verifier.yml packaging/apk-verifier/ src/MangaOrganizer.Server/Extensions/ "${worker_inputs[@]}"; then
    native_targets='["win-x64","linux-x64","linux-arm64"]'
    docker_targets='["amd64","arm64"]'
  fi
fi

{
  echo 'build=true'
  echo "publish=$publish"
  echo "native_targets=$native_targets"
  echo "docker_targets=$docker_targets"
  echo "prerelease=$prerelease"
  echo "tag=$tag"
  echo "pr=$number"
  echo "merged=$merged"
  # The image name is part of the installed Compose and Unraid configurations.
  owner=${GITHUB_REPOSITORY%%/*}
  echo "image=ghcr.io/${owner,,}/manga-organizer"
} >> "$GITHUB_OUTPUT"
