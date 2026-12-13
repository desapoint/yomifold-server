#!/usr/bin/env bash
set -euo pipefail

destination=$1
mkdir -p "$destination"/{server,mihon,extension,yomifold-before,yomifold,reports}

download() {
    local repo=$1 tag=$2 filename=$3 directory=$4
    shift 4
    gh release download "$tag" --repo "$repo" --pattern "$filename" --dir "$directory" "$@"
    if [[ -f "$directory/SHA256SUMS.txt" ]]; then
        (cd "$directory" && grep -F "  $filename" SHA256SUMS.txt | sha256sum --check --strict)
    fi
}

download mihonapp/mihon v0.21.3 mihon-x86_64-v0.21.3.apk "$destination/mihon"
download desapoint/yomifold-server mihon-1.6.3-20261204175832 yomifold-mihon.apk "$destination/extension" --pattern SHA256SUMS.txt
download desapoint/yomifold-android v0.1.0-beta.2026120501 yomifold-x86_64-v0.1.0-beta.2026120501.apk "$destination/yomifold-before" --pattern SHA256SUMS.txt
download desapoint/yomifold-android v0.1.0-beta.2026121201 yomifold-x86_64-v0.1.0-beta.2026121201.apk "$destination/yomifold" --pattern SHA256SUMS.txt
download desapoint/yomifold-server v0.1.0-snapshot.20261213025949.193 MangaOrganizer-linux-x64.tar.gz "$destination/server" --pattern SHA256SUMS.txt
tar -xzf "$destination/server/MangaOrganizer-linux-x64.tar.gz" -C "$destination/server"
