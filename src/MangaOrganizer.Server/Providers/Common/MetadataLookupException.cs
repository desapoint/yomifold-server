namespace MangaOrganizer.Server;

internal sealed class MetadataLookupException(string message, DateTimeOffset? retryAt = null, string? kind = null) : Exception(message)
{
    public DateTimeOffset? RetryAt => retryAt;
    public string Kind => kind ?? (retryAt is not null ? "rate-limited" : "upstream");
}
