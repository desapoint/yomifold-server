using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record DirectRequest(Guid Selection, Guid? Chapter = null, string? Release = null, string? Target = null);
internal sealed record DirectRow(Guid Id, string Title, ReaderReview? Review = null);
internal sealed record DirectResponse(List<DirectRow>? Chapters, Guid? Session, DirectSize[]? Sizes);
internal sealed record DirectSize(int Width, int Height);

internal static class DirectReading
{
    private const string Ack = "\u0001\u0002\u0003\u0004\u0005\u0006\u0007";

    internal static void CheckPath(string language, string path)
    {
        if (language is not ("en" or "fr") || path.Length > 128 ||
            !Regex.IsMatch(path, @"\A/" + language + @"/webcomic/ep[0-9]{2}_[A-Za-z0-9-]{1,96}\.html\z",
                RegexOptions.NonBacktracking)) throw new InvalidDataException();
    }

    internal static Dictionary<string,string> Chapters(string language, string output)
    {
        if (output.Length > 128000) throw new InvalidDataException();
        var fields = output.Split('\t');
        if (fields.Length is < 3 or > 201 || fields.Length % 2 != 1 || fields[0] != Ack + "C1")
            throw new InvalidDataException();
        Dictionary<string,string> rows = new(StringComparer.Ordinal);
        for (int i = 1; i < fields.Length; i += 2)
        {
            CheckPath(language, fields[i]);
            var title = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(fields[i+1]));
            if (string.IsNullOrWhiteSpace(title) || title.Length > 256 || title.Any(char.IsControl) ||
                !rows.TryAdd(fields[i], title)) throw new InvalidDataException();
        }
        return rows;
    }

    internal static Uri[] Pages(string language, string path, string output)
    {
        CheckPath(language, path);
        if (output.Length > 33000) throw new InvalidDataException();
        var fields = output.Split('\t');
        if (fields.Length < 2 || fields.Length > ReviewedPageTransfer.MaxPages + 1 || fields[0] != Ack + "\bP1")
            throw new InvalidDataException();
        var episode = path[(path.LastIndexOf('/') + 1)..^5];
        var prefix = $"https://www.peppercarrot.com/0_sources/{episode}/low-res/{language}_Pepper-and-Carrot_by-David-Revoy_E{episode[2..4]}";
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<Uri> pages = [];
        foreach (var image in fields.Skip(1))
        {
            if (!image.StartsWith(prefix, StringComparison.Ordinal) ||
                !Regex.IsMatch(image[prefix.Length..], @"\A(P[0-9]{2})?\.jpg\z", RegexOptions.NonBacktracking)
                || !seen.Add(image)) throw new InvalidDataException();
            pages.Add(new Uri(image));
        }
        return pages.ToArray();
    }
}

internal sealed partial class NativeExtensionStore
{
    private sealed record ReaderSelection(Guid Owner, ExtensionSelection Hit, BrowseRequest Request, string Scope);
    private sealed record LinkedReading(ExtensionSelection Series, string WorkId);
    private sealed record MatchedReading(Guid Owner, LinkedReading Link, string RefreshedAt);
    private sealed record OpenChapter(Guid Selection, string Path, string Title);
    private sealed record OpenPages(ExtensionSelection Hit, LinkedReading? Link, OpenChapter Episode, byte[][] Images, TransferGrant? Match = null);
    private readonly MemoryCache directPages = new(new MemoryCacheOptions { SizeLimit = 1 });
    private readonly SemaphoreSlim directSlot = new(1, 1);

    private string CheckDirect(DiscoverySource source)
    {
        if (!InstalledSourceWorker.Qualified(source) || !RequireOption(source, true).Isolated)
            throw new NativeExtensionFailure(409, "Direct reading unavailable.");
        return ArtifactPath(source.PackageSha256);
    }

    private void RequireReadingLink(LinkedReading link)
    {
        var source = link.Series.Source;
        using var db = Open();
        using var command = Command(db, null, """
            SELECT 1 FROM extension_work_link l
            LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
            WHERE l.package_name=$package AND l.source_id=$source AND l.remote_id=$remote
                AND l.signer=$signer AND l.package_sha256=$digest
                AND coalesce(r.work_id,l.work_id)=$work
            """, ("$package",source.Package), ("$source",source.SourceId), ("$remote",link.Series.RemoteId),
            ("$signer",source.Signer), ("$digest",source.PackageSha256), ("$work",link.WorkId));
        if (command.ExecuteScalar() == null)
            throw new NativeExtensionFailure(409, "Source link changed. Refresh the series.");
    }

    internal byte[] DirectPage(Guid session, int index, Guid owner = default)
    {
        var cached = directPages.Get(session);
        if (cached is StockPages stock)
        {
            RequireEnabled();
            stock.Consent.Require(owner, new(stock.Consent.Release, ReaderOperation.Image));
            if ((uint)index >= stock.Images.Length) throw new NativeExtensionFailure(410, "Page unavailable.");
            return stock.Images[index];
        }
        if (cached is not OpenPages open || index < 0 || index >= open.Images.Length)
            throw new NativeExtensionFailure(410, "Reading session expired. Open the chapter again.");
        CheckDirect(open.Hit.Source);
        if (open.Link != null) RequireReadingLink(open.Link);
        if (open.Match != null) ValidateReadingMatch(open.Match);
        return open.Images[index];
    }

    private void ValidateReadingMatch(TransferGrant match)
    {
        using var db = Open();
        CheckTransfer(db,null,match);
    }

    internal async Task<DirectResponse> DirectAsync(DirectRequest request, CancellationToken token, Guid owner = default)
    {
        if (!await directSlot.WaitAsync(0, token)) throw new NativeExtensionFailure(429, "Another chapter is loading.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            var ct = deadline.Token;
            var selection = selections.Get(request.Selection);
            if (selection is ReaderSelection result)
            {
                if (request.Chapter != null || request.Release != null || request.Target != null ||
                    owner != result.Owner || ReaderProfileFor(result.Hit) is not { } approved) throw ReviewChanged();
                void CheckResult()
                {
                    var option = RequireOption(result.Hit.Source);
                    if (!ReferenceEquals(selection, selections.Get(request.Selection)) || option.ApprovalScope != result.Scope)
                        throw ReviewChanged();
                    searchApprovals.RequireResult(owner, option, result.Request, result.Hit.RemoteId);
                }
                CheckResult();
                return ReviewReader(owner, result.Hit, approved, CheckResult);
            }
            var mapped = selection as MatchedReading;
            if (mapped == null && (request.Release != null || request.Target != null)) throw ReviewChanged();
            var link = mapped?.Link ?? selection as LinkedReading;
            TransferGrant? match = null;
            var hit = link?.Series ?? Selection(request.Selection).Selection;
            void Revalidate()
            {
                if (link != null)
                {
                    if (match != null) ValidateReadingMatch(match);
                    if (!ReferenceEquals(selections.Get(request.Selection), selection))
                        throw new NativeExtensionFailure(409, "Linked selection expired. Refresh the series.");
                    RequireReadingLink(link);
                }
                else if (Selection(request.Selection).Selection != hit) throw new InvalidDataException();
            }
            Revalidate();
            if (mapped == null && request.Chapter == null && ReaderProfileFor(hit) is { } profile)
                return ReviewReader(owner, hit, profile, Revalidate);
            CheckDirect(hit.Source);
            OpenChapter? episode = null;
            if (mapped != null)
            {
                if (owner != mapped.Owner || request.Chapter != null || string.IsNullOrEmpty(request.Target) ||
                    !Guid.TryParseExact(request.Release,"D",out _)) throw ReviewChanged();
                var key = new ChapterLink(mapped.Link.WorkId,hit.Source.Package,hit.Source.SourceId,hit.RemoteId);
                var (source,snapshot) = ReadSnapshot(key);
                if (source != hit.Source || !snapshot.CurrentPackage || snapshot.RefreshedAt != mapped.RefreshedAt)
                    throw ReviewChanged();
                using (var db = Open())
                using (var tx = db.BeginTransaction(deferred:true))
                    if (ReviewState(tx,key,owner,source,snapshot).Matches.GetValueOrDefault(request.Release) != request.Target)
                        throw ReviewChanged();
                var saved = snapshot.Feed.Releases.SingleOrDefault(r => r.Id == request.Release);
                if (saved?.EpisodePath == null || saved.Title == null || saved.Language != hit.RemoteId ||
                    saved.LayoutDigest is not { Length: 64 }) throw ReviewChanged();
                match = new(new(key,mapped.RefreshedAt,saved.Id,request.Target),source,saved);
                ValidateReadingMatch(match);
                episode = new(request.Selection,saved.EpisodePath,saved.Title);
            }
            else if (request.Chapter is { } id)
            {
                if (selections.Get<OpenChapter>(id) is not { } row || row.Selection != request.Selection)
                    throw new NativeExtensionFailure(409, "Refresh the chapter list.");
                episode = row;
            }
            var worker = new InstalledSourceWorker(transport, CheckDirect);
            var output = await worker.ExecuteAsync(hit.Source, hit.RemoteId, episode?.Path, ct);
            Revalidate();
            if (episode == null)
            {
                List<DirectRow> rows = [];
                foreach (var (key, title) in DirectReading.Chapters(hit.RemoteId, output))
                {
                    var chapter = Guid.NewGuid();
                    selections.Set(chapter, new OpenChapter(request.Selection, key, title), new MemoryCacheEntryOptions()
                        .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(10)));
                    rows.Add(new(chapter, title));
                }
                return new(rows, null, null);
            }
            var pages = DirectReading.Pages(hit.RemoteId, episode.Path, output);
            var images = new byte[pages.Length][];
            var sizes = new DirectSize[pages.Length];
            int remaining = ReviewedPageTransfer.ChapterLimit;
            for (int i = 0; i < pages.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                Revalidate();
                CheckDirect(hit.Source);
                using var body = new MemoryStream();
                if (remaining <= 0) throw new InvalidDataException();
                await transport.FetchAsync(pages[i], body, Math.Min(ReviewedPageTransfer.PageLimit, remaining),
                    TimeSpan.FromSeconds(8), ct, requiredMediaType: "image/jpeg");
                images[i] = body.ToArray();
                ReviewedPageTransfer.Validate(images[i], "image/jpeg");
                var size = RasterImage.Inspect(images[i]) ?? throw new InvalidDataException();
                sizes[i] = new(size.Width, size.Height);
                remaining -= images[i].Length;
            }
            ct.ThrowIfCancellationRequested();
            Revalidate();
            CheckDirect(hit.Source);
            if (match != null && EpisodeRelease(hit,episode.Path,episode.Title,images) != match.Release)
                throw ReviewChanged();
            var session = Guid.NewGuid();
            directPages.Clear();
            directPages.Set(session, new OpenPages(hit, link, episode, images,match), new MemoryCacheEntryOptions()
                .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromHours(1)));
            return new(null, session, sizes);
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is OperationCanceledException or
            InvalidDataException or ArgumentException or FormatException or InvalidOperationException or HttpRequestException)
        {
            throw new NativeExtensionFailure(502, "The source could not provide a verified chapter. Try again later.");
        }
        finally { directSlot.Release(); }
    }
}
