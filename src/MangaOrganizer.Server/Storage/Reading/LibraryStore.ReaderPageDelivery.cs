using Microsoft.Data.Sqlite;
using SQLitePCL;
using System.Threading.Channels;

namespace MangaOrganizer.Server;

internal readonly record struct ReaderPageDelivery(string ContentId, int Revision, int PageIndex);

internal sealed class ReaderPageDeliveryQueue
{
    private const int Capacity = 512;
    private readonly HashSet<ReaderPageDelivery> pending = [];
    private readonly Channel<ReaderPageDelivery> channel = Channel.CreateBounded<ReaderPageDelivery>(new BoundedChannelOptions(Capacity)
    {
        SingleReader = true,
    });

    public bool Contains(ReaderPageDelivery delivery)
    {
        lock (pending) return pending.Contains(delivery);
    }

    public void TryEnqueue(ReaderPageDelivery delivery)
    {
        lock (pending)
        {
            // The cap includes the worker's current write while it waits to retry.
            if (pending.Count >= Capacity || !pending.Add(delivery)) return;
            if (!channel.Writer.TryWrite(delivery)) pending.Remove(delivery);
        }
    }

    public IAsyncEnumerable<ReaderPageDelivery> ReadAllAsync(CancellationToken cancellationToken) =>
        channel.Reader.ReadAllAsync(cancellationToken);

    public void Complete(ReaderPageDelivery delivery)
    {
        lock (pending) pending.Remove(delivery);
    }
}

internal sealed partial class LibraryStore
{
    internal ReaderPageDeliveryQueue ReaderPageDeliveries { get; } = new();

    internal bool WasReaderPageDelivered(ReaderPageDelivery delivery)
    {
        if (ReaderPageDeliveries.Contains(delivery)) return true;
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM reader_page_delivery
            WHERE content_id = $content AND revision = $revision AND page_index = $index;
            """;
        command.Parameters.AddWithValue("$content", delivery.ContentId);
        command.Parameters.AddWithValue("$revision", delivery.Revision);
        command.Parameters.AddWithValue("$index", delivery.PageIndex);
        return command.ExecuteScalar() is not null;
    }

    internal bool TryRecordReaderPageDelivery(ReaderPageDelivery delivery)
    {
        using var database = OpenDatabase();
        var handle = database.Handle!;
        // SqliteCommand retries internally and can hold a pending write lock against readers.
        // A native attempt releases the connection before the worker waits to retry.
        var prepared = raw.sqlite3_prepare_v2(handle, """
            INSERT OR IGNORE INTO reader_page_delivery (content_id, revision, page_index)
            SELECT id, ?2, ?3 FROM library_content WHERE id = ?1;
            """, out var statement);
        using (statement)
        {
            if (DatabaseBusy(prepared)) return false;
            SqliteException.ThrowExceptionForRC(prepared, handle);
            SqliteException.ThrowExceptionForRC(raw.sqlite3_bind_text(statement, 1, delivery.ContentId), handle);
            SqliteException.ThrowExceptionForRC(raw.sqlite3_bind_int(statement, 2, delivery.Revision), handle);
            SqliteException.ThrowExceptionForRC(raw.sqlite3_bind_int(statement, 3, delivery.PageIndex), handle);
            var result = raw.sqlite3_step(statement);
            if (DatabaseBusy(result)) return false;
            SqliteException.ThrowExceptionForRC(result, handle);
            return true;
        }
    }

    private static bool DatabaseBusy(int result) => (result & 0xff) is raw.SQLITE_BUSY or raw.SQLITE_LOCKED;
}

internal sealed class ReaderPageDeliveryWorker(LibraryStore store, LibraryScanQueue scans, ILogger<ReaderPageDeliveryWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var delivery in store.ReaderPageDeliveries.ReadAllAsync(stoppingToken))
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested && (scans.HasWork || !store.TryRecordReaderPageDelivery(delivery)))
                    await Task.Delay(TimeSpan.FromMilliseconds(100), stoppingToken);
            }
            catch (SqliteException exception)
            {
                logger.LogWarning(exception, "Could not save a verified reader page delivery");
            }
            finally
            {
                store.ReaderPageDeliveries.Complete(delivery);
            }
        }
    }
}
