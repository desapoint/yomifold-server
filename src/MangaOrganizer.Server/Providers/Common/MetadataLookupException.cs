namespace MangaOrganizer.Server;

internal sealed class MetadataLookupException(string message, DateTimeOffset? retryAt = null) : Exception(message)
{
    public DateTimeOffset? RetryAt => retryAt;
}
