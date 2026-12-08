"""Prevent metadata-provider implementation details leaking into shared workflows."""
from pathlib import Path
import re

root = Path(__file__).resolve().parents[1]
server = root / "src/MangaOrganizer.Server"
client = root / "client/src"
provider_ids = re.compile(r'["\'](?:anilist|mangadex|mangabaka|mangaupdates|comicinfo|e-hentai)["\']', re.I)

for file in [
    server / "LibraryStore.LibraryMatches.cs",
    *sorted((server / "Library/Metadata").rglob("*.cs")),
    server / "Providers/Metadata/RankedMetadataCatalog.cs",
    server / "Providers/Metadata/LibraryMetadataSources.cs",
    server / "Providers/Metadata/MetadataProviderEndpoints.cs",
    *[client / name for name in ("MetadataSearch.tsx", "MetadataProviderSettings.tsx", "SeriesInfo.tsx",
                                "SeriesProviderLinks.tsx", "SeriesStaffFields.tsx", "ProviderReferenceDialogs.tsx",
                                "LibraryMetadataReview.tsx")],
]:
    assert file.is_file(), file
    assert not provider_ids.search(file.read_text(encoding="utf-8")), f"Provider ID leaked into generic workflow: {file}"

for old in ("RemoteMetadataProviders.cs", "MetadataAgent.cs", "MetadataAgent.Covers.cs",
            "ProviderProgressSync.cs", "MetadataTitlePreferences.cs", "ProviderIdentities.cs"):
    assert not (server / old).exists(), old
assert "ReadArchives(" not in (server / "Providers/Metadata/ComicInfo/LibraryComicInfoMetadata.cs").read_text()
assert "ProviderMedia" not in (server / "Providers/AniList/AniListClient.cs").read_text()
assert "Request<TData>" in (server / "Providers/AniList/AniListClient.cs").read_text()
for migration in ("LegacyImportProviderDraftMigration.cs", "LegacyProviderSuggestionMigration.cs"):
    assert (server / "Providers/Metadata/AniList/Legacy" / migration).is_file()
for folder in ("Providers", "Library/Metadata", "Media/Formats"):
    assert f"!src/MangaOrganizer.Server/{folder}/**/*.cs" in (root / ".dockerignore").read_text()
print("Metadata architecture checks passed")
