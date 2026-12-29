using System.Globalization;
using System.Runtime.CompilerServices;

namespace MangaOrganizer.Server;

// Construct the enabled set from verified installations and explicit source opt-ins.
// Never populate it from catalog claims or client-supplied capabilities.
internal sealed record DiscoverySource(string Package, string Signer, string SourceId, string PackageSha256);
internal sealed record DiscoveryCapabilities(bool Popular, bool Latest, bool Search, bool Filters);
internal enum DiscoveryMode { Popular, Latest, Search }
internal sealed record DiscoveryQuery(DiscoveryMode Mode, int Page, string Text = "",
    IReadOnlyDictionary<string, string>? Filters = null);
internal sealed record DiscoveryItem(string RemoteId, string Title, SourceMetadata? Metadata = null)
{
    // Host-only provenance. Preview transports must explicitly attest a live result.
    internal bool VerifiedLive { get; init; }
}
internal sealed record SourceMetadata(string? Description, string? Status, int? Year, string? OriginalLanguage, string? Cover);
internal sealed record DiscoveryPage(IReadOnlyList<DiscoveryItem> Items, bool HasNext);
internal enum DiscoveryStatus { Success, Unavailable, Unsupported, Timeout, Failed }
internal sealed record DiscoveryResult(DiscoverySource Source, DiscoveryStatus Status, DiscoveryPage? Page = null)
{
    // Select from the retained server result. Never rebuild provenance from a submitted form.
    internal ExtensionSelection? SelectItem(string remoteId) =>
        Status == DiscoveryStatus.Success && Page != null && Page.Items.Any(item => item.RemoteId == remoteId)
            ? new(Source, remoteId) : null;
}

// Only a trusted, independently isolated transport can implement this boundary.
// The caller owns source identity. Replies cannot substitute another source.
internal interface IDiscoveryTransport
{
    Task<DiscoveryPage> FetchAsync(DiscoverySource source, DiscoveryQuery query, CancellationToken token);
}

internal sealed class ExtensionDiscovery(IDiscoveryTransport transport)
{
    private readonly SemaphoreSlim slots = new(3);
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(8);

    private static bool Valid(string? value, int max) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= max && !value.Any(char.IsControl);

    internal static void Validate(DiscoverySource source)
    {
        if (!Valid(source.Package, 255) || !NativeExtensionCatalog.IsPackage(source.Package) ||
            source.Signer?.Length != 64 || !NativeExtensionCatalog.TrySigner(source.Signer, out var signer) ||
            signer != source.Signer || source.PackageSha256?.Length != 64 ||
            !NativeExtensionCatalog.TrySigner(source.PackageSha256, out var digest) ||
            digest != source.PackageSha256 || !long.TryParse(source.SourceId, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var id) || id == 0 || id.ToString(CultureInfo.InvariantCulture) != source.SourceId)
            throw new ArgumentException("Invalid discovery source.");
    }

    internal async IAsyncEnumerable<DiscoveryResult> BrowseAsync(
        IReadOnlyDictionary<DiscoverySource, DiscoveryCapabilities> enabled,
        IReadOnlyList<DiscoverySource> selected, DiscoveryQuery query,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (selected.Count is < 1 or > 24 || query.Page is < 1 or > 10000 ||
            !Enum.IsDefined(query.Mode) || query.Filters?.Count > 24 ||
            (query.Mode == DiscoveryMode.Search ? !Valid(query.Text, 256) : query.Text != "") ||
            (query.Filters?.Count > 0 && query.Mode != DiscoveryMode.Search) ||
            (selected.Count > 1 && (query.Mode != DiscoveryMode.Search || query.Filters?.Count > 0)))
            throw new ArgumentException("Invalid discovery request.");
        var filters = new Dictionary<string, string>(StringComparer.Ordinal);
        if (query.Filters != null)
            foreach (var (key, value) in query.Filters)
            {
                if (!Valid(key, 80) || !Valid(value, 256)) throw new ArgumentException("Invalid source filter.");
                filters.Add(key, value);
            }
        query = query with { Filters = filters.AsReadOnly() };
        var sources = selected.Distinct().ToArray();
        foreach (var source in sources) Validate(source);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var pending = sources.Select(source => ReadAsync(source, enabled.GetValueOrDefault(source),
                query, lifetime.Token)).ToList();
            while (pending.Count > 0)
            {
                var ready = await Task.WhenAny(pending);
                token.ThrowIfCancellationRequested();
                pending.Remove(ready);
                yield return await ready;
            }
        }
        finally { lifetime.Cancel(); }
    }

    private async Task<DiscoveryResult> ReadAsync(DiscoverySource source, DiscoveryCapabilities? capabilities,
        DiscoveryQuery query, CancellationToken token)
    {
        if (capabilities == null) return new(source, DiscoveryStatus.Unavailable);
        var supported = query.Mode switch
        {
            DiscoveryMode.Popular => capabilities.Popular,
            DiscoveryMode.Latest => capabilities.Latest,
            DiscoveryMode.Search => capabilities.Search && (query.Filters?.Count == 0 || capabilities.Filters),
            _ => false
        };
        if (!supported) return new(source, DiscoveryStatus.Unsupported);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Timeout);
        try
        {
            await slots.WaitAsync(deadline.Token);
            var page = await FetchWithLeaseAsync(source, query, deadline.Token).WaitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (page.Items.Count > 100) return new(source, DiscoveryStatus.Failed);
            var items = new List<DiscoveryItem>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in page.Items)
            {
                if (!Valid(item.RemoteId, 2048) || !Valid(item.Title, 512))
                    return new(source, DiscoveryStatus.Failed);
                if (ids.Add(item.RemoteId)) items.Add(item);
            }
            return new(source, DiscoveryStatus.Success, new(items.AsReadOnly(), page.HasNext));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return new(source, DiscoveryStatus.Timeout);
        }
        catch (Exception) { return new(source, DiscoveryStatus.Failed); }
    }

    private async Task<DiscoveryPage> FetchWithLeaseAsync(DiscoverySource source, DiscoveryQuery query, CancellationToken token)
    {
        // A slow cancellation must not free capacity while the worker is still running.
        try { return await transport.FetchAsync(source, query, token); }
        finally { slots.Release(); }
    }
}
