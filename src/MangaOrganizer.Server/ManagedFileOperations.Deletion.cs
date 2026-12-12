using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record DeletionItem(string Path, long Size, bool Cover);
internal sealed record DeletionPreview(string Revision, string RootPath, DeletionItem[] Items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DeletionExclusion[]? Exclusions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Series);
internal sealed record DeletionResult(string Path, bool Removed, string? Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OperationId = null);

internal sealed partial class ManagedFileOperations
{
    public DeletionPreview PreviewDeletion(Guid root, string scope, string[] ids)
    {
        var selection = InspectDeletion(root, scope, ids);
        return new(DeletionRevision(selection, scope, ids), selection.RootPath,
            selection.Media.Select(file => new DeletionItem(file.RelativePath, file.Size, false))
                .Concat(selection.Covers.Select(file => new DeletionItem(file.RelativePath, file.Size, true))).ToArray(),
            selection.Exclusions, selection.Series);
    }

    public async Task<IReadOnlyList<DeletionResult>> Delete(Guid root, string scope, string[] ids, string revision, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var selection = InspectDeletion(root, scope, ids);
            if (DeletionRevision(selection, scope, ids) != revision)
                throw new FileOperationException("The files or covers changed since preview. Review the selection again.");

            if (selection.Media.Length == 0) throw new FileOperationException("There are no eligible files to move to trash.");
            var operations = selection.Covers.Select(cover => NewDeletionOperation(root, selection.RootPath, cover, "cover"))
                .Concat(selection.Media.Select(file => NewDeletionOperation(root, selection.RootPath, file,
                    scope is "library-series" or "import-series" ? "series" : "file"))).ToArray();
            foreach (var operation in operations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Matches(Source(operation), operation))
                    throw new FileOperationException("A selected file changed or is unavailable. Rescan the folder and preview again.");
            }
            var selectedPaths = selection.Media.Select(file => SourcePath(selection.RootPath, file.RelativePath))
                .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            return ApplyDeletions(store.BeginDeletion(root, scope, ids, selection, operations), selectedPaths);
        }
        finally
        {
            gate.Release();
        }
    }

    private IReadOnlyList<DeletionResult> ApplyDeletions(FileOperation[] operations, HashSet<string> selectedPaths,
        IReadOnlyDictionary<string, (PhysicalFile Identity, DateTime ModifiedAt)>? verifiedFiles = null)
    {
        var result = new List<DeletionResult>(operations.Length);
        foreach (var item in operations)
        {
            try
            {
                if (verifiedFiles is not null && (!verifiedFiles.TryGetValue(item.FileId, out var verified) ||
                    RegularFile.Identity(Source(item), item.Size, verified.ModifiedAt) != verified.Identity))
                    throw new FileOperationException("The file changed or acquired another hardlink. Check the operation history.");
                ApplyDeletion(item, selectedPaths);
                result.Add(new(item.SourcePath, true, null, verifiedFiles is null ? null : item.Id));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                Microsoft.Data.Sqlite.SqliteException or FileOperationException)
            {
                var message = error is FileOperationException operationError ? operationError.Message :
                    "Could not finish the deletion. Check the file operation history for recovery.";
                store.ReviewFileOperation(item.Id, message);
                result.Add(new(item.SourcePath, false, message, verifiedFiles is null ? null : item.Id));
            }
        }
        return result;
    }

    private DeletionSelection InspectDeletion(Guid root, string scope, string[] ids)
    {
        var selection = store.ReadDeletionSelection(root, scope, ids);
        LibraryScanner.RequireRoot(selection.RootPath);
        var selectedPaths = selection.Media.Select(file => SourcePath(selection.RootPath, file.RelativePath))
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var covers = new List<DeletionAsset>();
        foreach (var cover in selection.Covers.DistinctBy(item => item.RelativePath))
        {
            if (MediaFiles.Resolve(selection.RootPath, cover.RelativePath) is not { Exists: true } file ||
                !CoverDirectoryIsExclusive(file, selectedPaths)) continue;
            if (!Matches(file, file.Length, cover.Hash!))
                throw new FileOperationException("A standalone cover changed. Rescan this folder and review the selection again.");
            covers.Add(cover with { Size = file.Length });
        }
        return selection with { Covers = covers.ToArray() };
    }

    private static string SourcePath(string root, string relativePath) =>
        MediaFiles.Resolve(root, relativePath)?.FullName ?? throw new FileOperationException("The selected path is invalid.");

    private static bool CoverDirectoryIsExclusive(FileInfo cover, HashSet<string> selectedPaths)
    {
        try
        {
            LibraryScanner.RequireRoot(cover.DirectoryName!);
            return Directory.EnumerateFiles(cover.DirectoryName!, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false,
            }).Where(path => LibraryScanner.IsMediaExtension(Path.GetExtension(path)) ||
                (RasterImage.IsPageName(path) && CoverArt.SidecarNumber(Path.GetFileName(path)) is null)).All(selectedPaths.Contains);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string DeletionRevision(DeletionSelection selection, string scope, string[] ids) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { scope, ids, selection })));

    private static FileOperation NewDeletionOperation(Guid root, string path, DeletionAsset file, string kind)
    {
        var id = Guid.NewGuid();
        var source = MediaFiles.Resolve(path, file.RelativePath) ?? throw new FileOperationException("The selected path is invalid.");
        // An adjacent trash name stays on the same filesystem, including within a mounted child directory.
        var targetPath = Relative(path, ParkPath(source, id, "deleted"));
        return new(id, "applying", root, root, path, path, file.RelativePath, targetPath,
            file.FileId ?? id.ToString("N"), file.ContentId ?? "", file.Size, file.Hash!, file.SeriesKey, file.Title,
            file.Volume, file.Chapter, null, [], TrashRetentionDays: 0, DeletionKind: kind);
    }

    private void ApplyDeletion(FileOperation operation, HashSet<string> selectedPaths)
    {
        ValidateRoots(operation);
        var original = Source(operation);
        var target = Target(operation);
        if (operation.DeletionKind == "cover" ? !CoverDirectoryIsExclusive(original, selectedPaths) : !store.IsDeletionFileCurrent(operation))
            throw new FileOperationException("The indexed file or cover ownership changed. Create a new deletion preview.");
        MoveDeletionFile(original, target, operation);
        Finish(operation, target, restore: false, retainTarget: false);
    }

    private void RestoreDeletion(FileOperation operation)
    {
        var original = Source(operation);
        var target = Target(operation);
        if (PathExists(original.FullName))
        {
            if (!Matches(original, operation))
                throw new FileOperationException("The original path is occupied by different content.");
        }
        else
        {
            MoveDeletionFile(target, original, operation);
        }
        Finish(operation, original, restore: true, retainTarget: PathExists(target.FullName));
    }

    private static void MoveDeletionFile(FileInfo from, FileInfo to, FileOperation operation)
    {
        if (!Matches(from, operation))
            throw new FileOperationException("The file does not match the operation record. Check its original and trash paths.");
        LibraryScanner.RequireRoot(from.DirectoryName!);
        File.Move(from.FullName, to.FullName, overwrite: false);
        if (Matches(to, operation)) return;
        if (!PathExists(from.FullName)) File.Move(to.FullName, from.FullName, overwrite: false);
        throw new FileOperationException("The file changed during the operation. Check its original and trash paths in the operation history.");
    }
}
