using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed class SimpleChapterMappingWorker(LibraryStore store, BookReader books, ILogger<SimpleChapterMappingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            try
            {
                foreach (var (root, series) in store.ReadPendingSimpleChapterMappings())
                    books.RebuildSimpleChapterMapping(root, series, stoppingToken);
            }
            catch (SqliteException error)
            {
                logger.LogWarning(error, "Could not rebuild saved chapter mappings. The pending rebuild will be retried.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
