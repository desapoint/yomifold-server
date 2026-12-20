using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private sealed record ScanHashInput(string Path, long Size, DateTimeOffset Modified, string Format, string? VolumePath,
        IndexedDigest? Cached, bool RefreshEvidence, bool AlreadyIndexed)
    {
        public bool CanPair => !AlreadyIndexed && Cached is null && Format != LooseImagePages.Format && ArchivePages.Supports(Format);
        public bool MayNeedSolidExtraction => Size >= 1024 * 1024 && Format is "cbr" or "rar" or "cb7" or "7z";
    }

    private static void StageHashes(SqliteConnection database, LibraryRoot root, ScanProgress scan, bool resume, MemoryCache loosePageDigests,
        CancellationToken cancellationToken, string? retryPath = null)
    {
        scan.StartPhase("hashing");
        // Keep the file walk on temporary tables so archive reads leave the catalog available for writes.
        using var snapshot = database.CreateCommand();
        snapshot.CommandText = """
            CREATE TEMP TABLE scan_cached_hash AS
            SELECT f.relative_path, saved.scan_stamp, content.sha256, saved.scan_chapters, saved.scan_chapter_source
            FROM scan_file f
            JOIN library_file saved ON saved.root_id = $root AND saved.relative_path = f.relative_path
                AND saved.scan_stamp IS NOT NULL AND saved.size = f.size AND saved.modified_at = f.modified_at
                AND saved.volume_hint IS f.volume_hint
                AND (f.volume_hint IS NULL OR (saved.chapter_hint IS NULL) = (f.chapter_hint IS NULL))
            JOIN library_content content ON content.id = saved.content_id
            WHERE $reuse;
            CREATE UNIQUE INDEX temp.scan_cached_hash_path ON scan_cached_hash(relative_path);
            INSERT OR REPLACE INTO scan_cached_hash
            SELECT file.relative_path, saved.value ->> 8, unhex(saved.value ->> 5), saved.value ->> 6, saved.value ->> 7
            FROM library_scan_checkpoint checkpoint, json_each(checkpoint.digests) saved
            JOIN scan_file file ON file.relative_path = saved.value ->> 0
                AND file.size = saved.value ->> 1 AND file.modified_at = saved.value ->> 2
                AND file.volume_hint IS saved.value ->> 3
                AND (file.volume_hint IS NULL OR (file.chapter_hint IS NULL) = (saved.value ->> 4 IS NULL))
            WHERE checkpoint.root_id = $root AND $checkpoint;

            CREATE TEMP TABLE scan_hash_input AS
            SELECT f.relative_path, f.size, f.modified_at, f.extension, f.volume_hint, f.chapter_hint,
                saved.scan_stamp, saved.sha256, saved.scan_chapters, saved.scan_chapter_source,
                COALESCE(previous.refresh_import_evidence, 0) AS refresh_evidence, previous.id IS NOT NULL AS already_indexed
            FROM scan_file f
            LEFT JOIN scan_cached_hash saved ON saved.relative_path = f.relative_path
            LEFT JOIN main.library_file previous ON previous.root_id = $root AND previous.relative_path = f.relative_path
            WHERE $path IS NULL OR f.relative_path = $path;
            DROP TABLE temp.scan_cached_hash;
            """;
        snapshot.Parameters.AddWithValue("$root", root.Id);
        snapshot.Parameters.AddWithValue("$reuse", retryPath is null && !scan.Full);
        snapshot.Parameters.AddWithValue("$checkpoint", retryPath is null && (resume || !scan.Full));
        snapshot.Parameters.AddWithValue("$path", (object?)retryPath ?? DBNull.Value);
        snapshot.ExecuteNonQuery();
        if (retryPath is null) StageReusableArchiveEvidence(database, cancellationToken);
        using var transaction = database.BeginTransaction(deferred: true);
        using var query = database.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "SELECT * FROM temp.scan_hash_input ORDER BY relative_path;";
        using var insert = database.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO scan_hash VALUES ($path, $sha256, $chapters, $source, $stamp, $observation, $reused);";
        var path = insert.Parameters.Add("$path", SqliteType.Text);
        var sha256 = insert.Parameters.Add("$sha256", SqliteType.Blob);
        var chapters = insert.Parameters.Add("$chapters", SqliteType.Text);
        var source = insert.Parameters.Add("$source", SqliteType.Text);
        var stamp = insert.Parameters.Add("$stamp", SqliteType.Text);
        var observation = insert.Parameters.Add("$observation", SqliteType.Text);
        var reused = insert.Parameters.Add("$reused", SqliteType.Integer);
        insert.Prepare();

        using var cachedExtraction = database.CreateCommand();
        cachedExtraction.Transaction = transaction;
        cachedExtraction.CommandText = """
            SELECT EXISTS(SELECT 1 FROM temp.scan_archive_extraction WHERE sha256 = $digest)
                OR EXISTS(SELECT 1 FROM temp.scan_cached_extraction WHERE sha256 = $digest);
            """;
        var lookupDigest = cachedExtraction.Parameters.Add("$digest", SqliteType.Blob);
        cachedExtraction.Prepare();

        using var stageExtraction = database.CreateCommand();
        stageExtraction.Transaction = transaction;
        stageExtraction.CommandText = "INSERT INTO scan_archive_extraction VALUES ($digest, $evidence, $fingerprint, $pages);";
        var stageDigest = stageExtraction.Parameters.Add("$digest", SqliteType.Blob);
        var evidence = stageExtraction.Parameters.Add("$evidence", SqliteType.Text);
        var fingerprint = stageExtraction.Parameters.Add("$fingerprint", SqliteType.Text);
        var pages = stageExtraction.Parameters.Add("$pages", SqliteType.Text);
        stageExtraction.Prepare();

        bool NeedsExtraction(byte[] digest)
        {
            lookupDigest.Value = digest;
            return (long)cachedExtraction.ExecuteScalar()! == 0;
        }

        var buffer = new byte[64 * 1024];
        var pairArchives = retryPath is null && !resume && Environment.ProcessorCount >= 2;
        var secondBuffer = pairArchives ? new byte[buffer.Length] : buffer;
        try
        {
            using var rows = query.ExecuteReader();
            ScanHashInput? pending = null;
            while (rows.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = rows.GetString(0);
                var format = rows.GetString(3);
                var volumePath = ArchivePages.Supports(format) && !rows.IsDBNull(4) && rows.IsDBNull(5) ? relativePath : null;
                var cached = rows.IsDBNull(7) || rows.IsDBNull(6) ? null : new IndexedDigest(rows.GetFieldValue<byte[]>(7), rows.GetString(6),
                    ReadText(rows, 8), ReadText(rows, 9));
                var input = new ScanHashInput(relativePath, rows.GetInt64(1), rows.GetDateTimeOffset(2), format,
                    volumePath, cached, rows.GetBoolean(10), rows.GetBoolean(11));
                if (pairArchives && input.CanPair)
                {
                    if (pending is not null && (pending.MayNeedSolidExtraction || input.MayNeedSolidExtraction))
                    {
                        ReadPair(pending, input);
                        pending = null;
                    }
                    else
                    {
                        if (pending is not null) ReadSerial(pending);
                        pending = input;
                    }
                    continue;
                }

                if (pending is not null) ReadSerial(pending);
                pending = null;
                ReadSerial(input);
            }
            if (pending is not null) ReadSerial(pending);
        }
        catch (OperationCanceledException) when (scan.RequestedAction is not null)
        {
            transaction.Commit();
            throw;
        }

        transaction.Commit();
        snapshot.CommandText = "DROP TABLE temp.scan_hash_input;";
        snapshot.ExecuteNonQuery();

        IndexedDigest? ReadInput(ScanHashInput input, byte[] readBuffer, CancellationToken token, Func<byte[], bool> needsExtraction)
        {
            token.ThrowIfCancellationRequested();
            scan.BeginFile(input.Path);
            var file = MediaFiles.Resolve(root.Path, input.Path);
            if (file is null) return null;
            return input.Format == LooseImagePages.Format
                ? ReadLoose(file, input.Size, input.Modified, token, scan, loosePageDigests, needsExtraction)
                : LibraryFileHasher.ReadForIndex(file, input.Size, input.Modified.UtcDateTime, readBuffer, token,
                    scan.ReadBytes, input.VolumePath, input.Cached, input.RefreshEvidence, needsExtraction);
        }

        void ReadSerial(ScanHashInput input) => Record(input, ReadInput(input, buffer, cancellationToken, NeedsExtraction));

        void Record(ScanHashInput input, IndexedDigest? result)
        {
            if (retryPath is not null && result is null) throw new ScanSourceChangedException();
            path.Value = input.Path;
            sha256.Value = (object?)result?.Digest ?? DBNull.Value;
            chapters.Value = (object?)result?.Chapters ?? DBNull.Value;
            source.Value = (object?)result?.ChapterSource ?? DBNull.Value;
            stamp.Value = (object?)result?.Stamp ?? DBNull.Value;
            observation.Value = (object?)result?.ObservationStamp ?? DBNull.Value;
            reused.Value = result?.Reused == true;
            insert.ExecuteNonQuery();
            if (result?.Extraction is { } extraction)
            {
                var payload = SerializePageManifest(extraction.PageManifest);
                stageDigest.Value = result.Digest;
                evidence.Value = (object?)SerializeArchiveExtraction(extraction) ?? DBNull.Value;
                fingerprint.Value = payload is null ? DBNull.Value : extraction.PageManifest!.Fingerprint;
                pages.Value = (object?)payload ?? DBNull.Value;
                stageExtraction.ExecuteNonQuery();
            }
            scan.FinishedFile(result is not null, result?.Reused == true);
        }

        void ReadPair(ScanHashInput first, ScanHashInput second)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = lifetime.Token;
            var firstRead = new ScanHashWorker(check => ReadInput(first, buffer, token, check), token);
            var secondRead = new ScanHashWorker(check => ReadInput(second, secondBuffer, token, check), token);
            var firstRecorded = false;
            var checkpoint = false;
            try
            {
                var firstDigest = firstRead.Digest.WaitAsync(token).GetAwaiter().GetResult();
                firstRead.AllowExtraction(firstDigest is not null && NeedsExtraction(firstDigest));
                var secondDigest = secondRead.Digest.WaitAsync(token).GetAwaiter().GetResult();
                // Equal content uses the first staged extraction. If that read could not extract it, the second can retry.
                if (firstDigest is not null && secondDigest is not null && firstDigest.AsSpan().SequenceEqual(secondDigest))
                    RecordFirst();
                secondRead.AllowExtraction(secondDigest is not null && NeedsExtraction(secondDigest));
                if (!firstRecorded) RecordFirst();
                Record(second, secondRead.Result.GetAwaiter().GetResult());
            }
            catch (OperationCanceledException) when (scan.RequestedAction is not null && cancellationToken.IsCancellationRequested)
            {
                checkpoint = true;
                throw;
            }
            finally
            {
                // Join both workers before reusing buffers or saving a checkpoint.
                lifetime.Cancel();
                try { Task.WhenAll(firstRead.Result, secondRead.Result).GetAwaiter().GetResult(); }
                catch (Exception) { /* The writer propagates the read or cancellation that ended the pair. */ }
                if (checkpoint)
                {
                    if (!firstRecorded && firstRead.Result.IsCompletedSuccessfully) RecordFirst();
                    if (secondRead.Result.IsCompletedSuccessfully) Record(second, secondRead.Result.GetAwaiter().GetResult());
                }
            }

            void RecordFirst()
            {
                Record(first, firstRead.Result.GetAwaiter().GetResult());
                firstRecorded = true;
            }
        }
    }

    private sealed class ScanHashWorker
    {
        private readonly TaskCompletionSource<byte[]?> digest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> extract = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ScanHashWorker(Func<Func<byte[], bool>, IndexedDigest?> read, CancellationToken token)
        {
            Result = Task.Run(() =>
            {
                try
                {
                    // Keep the validated handle open while the scan thread checks the extraction cache.
                    return read(hash =>
                    {
                        digest.SetResult(hash);
                        return extract.Task.WaitAsync(token).GetAwaiter().GetResult();
                    });
                }
                finally { digest.TrySetResult(null); }
            });
        }

        public Task<byte[]?> Digest => digest.Task;
        public Task<IndexedDigest?> Result { get; }
        public void AllowExtraction(bool allowed) => extract.SetResult(allowed);
    }

    private static IndexedDigest? ReadLoose(FileInfo path, long size, DateTimeOffset modified, CancellationToken cancellationToken,
        ScanProgress scan, MemoryCache loosePageDigests, Func<byte[], bool> needsExtraction)
    {
        using var archive = LooseImagePages.Open(path, size, modified, cancellationToken, out var digest, scan.ReadBytes, pageDigests: loosePageDigests);
        if (archive is null || digest is null) return null;
        return new(digest, null, null, null)
        {
            Extraction = needsExtraction(digest) ? ArchiveStructureExtractor.Read(archive, cancellationToken) : null,
        };
    }

    private static void VerifyStagedSources(SqliteConnection database, LibraryRoot root, MemoryCache loosePageDigests, CancellationToken cancellationToken)
    {
        using var query = database.CreateCommand();
        query.CommandText = """
            SELECT f.relative_path, f.size, f.modified_at, f.extension, h.sha256, h.stamp, h.observation_stamp
            FROM scan_file f JOIN scan_hash h USING (relative_path);
            """;
        var buffer = new byte[64 * 1024];
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = rows.GetString(0);
            var file = MediaFiles.Resolve(root.Path, relative);
            var size = rows.GetInt64(1);
            var modified = rows.GetDateTimeOffset(2);
            var loose = rows.GetString(3) == LooseImagePages.Format;
            if (file is null) throw new ScanSourceChangedException();
            if (rows.IsDBNull(4))
            {
                var same = loose ? LooseImagePages.Describe(file, relative) is { } current && current.Size == size && current.ModifiedAt == modified :
                    file.Exists && file.Length == size && file.LastWriteTimeUtc == modified.UtcDateTime;
                if (!same) throw new ScanSourceChangedException();
                continue;
            }

            var digest = rows.GetFieldValue<byte[]>(4);
            if (loose)
            {
                using var archive = LooseImagePages.Open(file, size, modified, cancellationToken, out var currentDigest, pageDigests: loosePageDigests);
                if (archive is null || !currentDigest.AsSpan().SequenceEqual(digest)) throw new ScanSourceChangedException();
            }
            else if (!LibraryFileHasher.MatchesObservation(file, size, modified.UtcDateTime, buffer, cancellationToken,
                digest, ReadText(rows, 5), ReadText(rows, 6)))
                throw new ScanSourceChangedException(relativePath: relative);
        }
    }
}
