namespace MangaOrganizer.Server;

internal sealed class MetadataLookupException(string message, DateTimeOffset? retryAt = null, string kind = "upstream") : Exception(message)
{
    public DateTimeOffset? RetryAt => retryAt;
    public string Kind => retryAt is not null ? "rate-limited" : kind;
}
