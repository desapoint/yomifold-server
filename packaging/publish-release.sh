#!/usr/bin/env bash
set -euo pipefail

artifacts=${1:?Pass the directory containing the packaged release assets}

if existing=$(gh release view "$TAG" --json isDraft,tagName --jq '.isDraft' 2>/dev/null) && [[ "$existing" == false ]]; then
  actual_sha=$(gh api "repos/$GITHUB_REPOSITORY/commits/$TAG" --jq .sha)
  [[ "$actual_sha" == "$GITHUB_SHA" ]]
  echo "The release $TAG already exists."
  exit 0
fi

test -s "$artifacts/Yomifold-verifier-sources.zip"
refs=()
for architecture in amd64 arm64; do
  docker load --input "$artifacts/MangaOrganizer-docker-$architecture.tar.gz"
  arch_ref="$IMAGE:$TAG-$architecture"
  docker tag "$IMAGE:$TAG" "$arch_ref"
  docker push "$arch_ref"
  digest_ref=$(docker image inspect --format '{{index .RepoDigests 0}}' "$arch_ref")
  refs+=("$digest_ref")
done
docker buildx imagetools create --tag "$IMAGE:$TAG" "${refs[@]}"
manifest=$(docker buildx imagetools inspect "$IMAGE:$TAG" --format '{{json .Manifest}}')
digest=$(jq -er '
  select(([.manifests[].platform | select(.os == "linux") | .architecture] | sort) == ["amd64", "arm64"])
  | .digest | select(test("^sha256:[a-f0-9]{64}$"))' <<<"$manifest")

python packaging/docker/bundle.py "$artifacts" "$IMAGE:$TAG@$digest" "$IMAGE:$TAG" "$GITHUB_SERVER_URL/$GITHUB_REPOSITORY"
jq -n --arg image "$IMAGE:$TAG@$digest" '{image: $image}' > "$artifacts/MangaOrganizer-release.json"
cp docs/INSTALL.md "$artifacts/INSTALL.md"

notes=$(mktemp)
trap 'rm -f "$notes"' EXIT
when=$(TZ=UTC git show -s --date=format-local:'%Y-%m-%d %H:%M:%S UTC' --format=%cd "$GITHUB_SHA")
title="$when · Yomifold Server $TAG"
flags=()
repo_url="$GITHUB_SERVER_URL/$GITHUB_REPOSITORY"
if [[ "$RELEASE_PRERELEASE" == true ]]; then
  flags+=(--prerelease)
  when=$(date -u -d "$RELEASE_MERGED" '+%Y-%m-%d %H:%M:%S UTC')
  title="$when · Yomifold Server · PR #$RELEASE_PR"
  printf '**Development build** · merged %s\n\n' "$when" > "$notes"
  previous=$(git describe --first-parent --tags --match 'v[0-9]*' --exclude "$TAG" --abbrev=0 "$GITHUB_SHA" 2>/dev/null || true)
else
  printf '**Stable release** · %s\n\n' "$TAG" > "$notes"
  previous=$(git tag --merged "$GITHUB_SHA" | awk -v current="$TAG" '
    /^v[0-9]+\.[0-9]+\.[0-9]+$/ && $0 != current' | sort -V | tail -n 1)
fi
python packaging/release-notes.py --commit "$GITHUB_SHA" --previous "$previous" \
  --repo "$GITHUB_REPOSITORY" --url "$repo_url" --pr "${RELEASE_PR:-}" >> "$notes"
cat >> "$notes" <<EOF

**Install or update**

- Windows x64 can update from Settings or use \`MangaOrganizer-Setup-win-x64.exe\`.
- Linux uses the self-contained archive for x64 or ARM64.
- Docker and Unraid can use the bundle, template, or pinned image in the assets.
- Keep the existing application data directory when upgrading. Verify manually downloaded assets with \`SHA256SUMS.txt\`.

[Install guide]($repo_url/blob/$GITHUB_SHA/docs/INSTALL.md) · [Source commit]($repo_url/commit/$GITHUB_SHA)
EOF
if [[ $(wc -c < "$notes") -gt 120000 ]]; then
  cp "$notes" "$artifacts/CHANGELOG.md"
  printf '**Full changelog**\n\n[Read the complete changes](%s/releases/download/%s/CHANGELOG.md).\n\n[Install guide](%s/blob/%s/docs/INSTALL.md)\n' \
    "$repo_url" "$TAG" "$repo_url" "$GITHUB_SHA" > "$notes"
fi
printf '\n[Verifier source kit](%s/releases/download/%s/Yomifold-verifier-sources.zip) (sources only, no installation required).\n' "$repo_url" "$TAG" >> "$notes"
(
  cd "$artifacts"
  assets=(*.zip *.tar.gz *.exe *.xml MangaOrganizer-release.json INSTALL.md)
  if [[ -f CHANGELOG.md ]]; then assets+=(CHANGELOG.md); fi
  sha256sum -- "${assets[@]}" > SHA256SUMS.txt
)

if [[ "${existing:-}" == true ]]; then
  gh release edit "$TAG" --title "$title" --notes-file "$notes"
else
  gh release create "$TAG" --target "$GITHUB_SHA" --draft "${flags[@]}" --title "$title" --notes-file "$notes"
fi
gh release upload "$TAG" "$artifacts"/* --clobber
if [[ "$RELEASE_PRERELEASE" == true ]]; then
  gh release edit "$TAG" --draft=false --prerelease --latest=false
else
  gh release edit "$TAG" --draft=false --prerelease=false
fi
