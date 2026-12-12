using System.Security.Cryptography;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record ReleaseDeletionItem(string Path, long Size, string? Protection, bool Unassigned);
internal sealed record ReleaseDeletionPreview(string Token, string Name, long Revision, bool MihonExport, int Revisions,
    int VirtualEntries, int ReadingPositions, int Preferences, int Unavailable, ReleaseDeletionItem[] Files);
internal sealed record ReleaseDeletionResult(IReadOnlyList<DeletionResult> Files, ReleaseDeletionItem[] Skipped, int Unavailable);

internal sealed partial class ManagedFileOperations
{
    public ReleaseDeletionPreview? PreviewReleaseDeletion(Guid root, string series, string id)
    {
        var selection = store.ReadReleaseDeletion(root, series, id);
        return selection is null ? null : InspectReleaseDeletion(root, series, id, selection, out _);
    }

    public async Task<ReleaseDeletionResult> DeleteRelease(Guid root, string series, string id, string token, bool removeFiles,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var selection = store.ReadReleaseDeletion(root, series, id) ??
                throw new FileOperationException("This release is no longer available.");
            var preview = InspectReleaseDeletion(root, series, id, selection, out var verifiedFiles);
            if (preview.Token != token)
                throw new FileOperationException("The release or its files changed. Review a fresh deletion preview.");
            if (preview.MihonExport)
                throw new FileOperationException("Choose a different Mihon export before deleting this release.");
            if (removeFiles && verifiedFiles.Count == 0)
                throw new FileOperationException("There are no eligible files to move to managed trash.");

            FileOperation[] operations = removeFiles
                ? selection.Sources.Where(source => verifiedFiles.ContainsKey(source.Asset.FileId!))
                    .Select(source => NewDeletionOperation(root, selection.RootPath!, source.Asset, "file")).ToArray()
                : [];
            foreach (var operation in operations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Matches(Source(operation), operation))
                    throw new FileOperationException("An eligible file no longer matches its indexed contents. Rescan and review it again.");
            }

            store.BeginReleaseDeletion(root, series, id, selection, operations);
            return new(ApplyDeletions(operations, [], verifiedFiles),
                removeFiles ? preview.Files.Where(file => file.Protection is not null).ToArray() : [], preview.Unavailable);
        }
        finally { gate.Release(); }
    }

    private static ReleaseDeletionPreview InspectReleaseDeletion(Guid root, string series, string id, ReleaseDeletionSelection selection,
        out Dictionary<string, (PhysicalFile Identity, DateTime ModifiedAt)> verifiedFiles)
    {
        verifiedFiles = new(StringComparer.Ordinal);
        var files = new List<ReleaseDeletionItem>(selection.Sources.Length);
        foreach (var (asset, modifiedAt, protection, unassigned) in selection.Sources)
        {
            var reason = protection;
            if (reason is null && selection.RootPath is { } path)
            {
                var physical = MediaFiles.Resolve(path, asset.RelativePath) is { } file
                    ? RegularFile.Identity(file, asset.Size, modifiedAt) : null;
                if (physical is null) reason = "The indexed file is missing, changed, or its physical identity could not be verified.";
                else if (physical.Links != 1) reason = "The file has hardlink aliases.";
                else verifiedFiles.Add(asset.FileId!, (physical, modifiedAt));
            }
            files.Add(new(asset.RelativePath, asset.Size, reason, unassigned));
        }
        var identities = verifiedFiles.Select(file => new { file.Key, file.Value.Identity });
        var snapshot = new { root, series, id, selection, files, identities };
        var token = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
        return new(token, selection.Name, selection.Revision, selection.MihonExport, selection.Revisions, selection.VirtualEntries,
            selection.ReadingPositions, selection.Preferences, selection.Unavailable, [.. files]);
    }
}
