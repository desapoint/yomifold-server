using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace MangaOrganizer.Server;

// Trusted host only. No URI, header, or policy comes from the child.
internal static class WorkerMetadata
{
    private const string BaseUrl = "https://www.peppercarrot.com/0_sources/";
    private const string Project = "https://framagit.org/search?project_id=76196&search=core/mod-header.php:4";
    private const int Budget = 212992;
    private static readonly (string Url, string Type, int Limit)[] Plan =
    [
        (BaseUrl + "last_updated.txt", "text/plain", 128),
        (BaseUrl + "episodes.json", "application/json", 49152),
        (Project, "text/html", 163840),
        (BaseUrl + "langs.json", "application/json", 24576),
        (BaseUrl + "last_updated.txt", "text/plain", 128),
        (BaseUrl + "last_updated.txt", "text/plain", 128)
    ];

    internal static CatalogueBatch PopularBatch() => new(Plan.Take(4), Validate);

    // Six sequential requests still share one deadline. Only the fixed project
    // search can consume the longer slice. No retries or extra destinations.
    internal static TimeSpan SlotTimeout(int slot) => TimeoutFor(Plan[slot].Url);
    private static TimeSpan TimeoutFor(string url) => TimeSpan.FromSeconds(url == Project ? 14 : 3);

    internal static Task<byte[]> Fetch(NativeExtensionTransport transport, CancellationToken token,
        Action<string>? report = null) => FetchPlan(Plan, Validate, transport, token, report);

    internal static async Task<byte[]> FetchPlan(IReadOnlyList<(string Url, string Type, int Limit)> resources,
        Action<int, byte[]> validate, NativeExtensionTransport transport, CancellationToken token,
        Action<string>? report = null)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        timer.CancelAfter(TimeSpan.FromSeconds(15));
        using var frame = new MemoryStream();
        int remaining = Budget;
        for (int slot = 0; slot < resources.Count; slot++)
        {
            var (url, type, limit) = resources[slot];
            var destination = new Uri(url);
            using var output = new MemoryStream();
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                await transport.FetchAsync(destination, output, Math.Min(remaining, limit),
                    TimeoutFor(url), timer.Token, requiredMediaType: type);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && timer.IsCancellationRequested)
            {
                throw new NativeExtensionFailure(502, $"Metadata deadline exceeded at slot {slot + 1}.");
            }
            catch (NativeExtensionFailure failure)
            {
                throw new NativeExtensionFailure(failure.Status, $"Metadata slot {slot + 1} ({destination.Host}): {failure.Message}");
            }
            finally
            {
                report?.Invoke($"Metadata slot {slot + 1} ({destination.Host}) {output.Length} bytes in " +
                    $"{System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms.");
            }
            byte[] data = output.ToArray();
            validate(slot, data);
            remaining -= data.Length;
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
            frame.Write(header);
            frame.Write(data);
        }
        timer.Token.ThrowIfCancellationRequested();
        return frame.ToArray();
    }

    internal static async Task<byte[]> Read(Stream input, CancellationToken token)
    {
        using var verified = new MemoryStream();
        int remaining = Budget;
        var header = new byte[4];
        for (int slot = 0; slot < Plan.Length; slot++)
        {
            if (slot == 0)
            {
                if (await input.ReadAsync(header.AsMemory(0, 1), token) == 0)
                    throw new InvalidDataException("No validated metadata from host. Check the upstream fetch failure.");
                await input.ReadExactlyAsync(header.AsMemory(1), token);
            }
            else await input.ReadExactlyAsync(header, token);
            int size = BinaryPrimitives.ReadInt32BigEndian(header);
            if (size < 1 || size > Math.Min(remaining, Plan[slot].Limit)) throw new InvalidDataException();
            remaining -= size;
            var body = new byte[size];
            await input.ReadExactlyAsync(body, token);
            Validate(slot, body);
            verified.Write(header);
            verified.Write(body);
        }
        if (await input.ReadAsync(header, token) != 0) throw new InvalidDataException("Trailing data");
        return verified.ToArray();
    }

    internal static void Validate(int slot, byte[] body)
    {
        var text = new UTF8Encoding(false, true).GetString(body);
        if (slot is 1 or 3)
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
            var root = doc.RootElement;
            if (slot == 1 && root.ValueKind == JsonValueKind.Array && root.GetArrayLength() is > 0 and <= 256 &&
                root.EnumerateArray().All(row => row.ValueKind == JsonValueKind.Object &&
                    row.TryGetProperty("translated_languages", out var list) && list.ValueKind == JsonValueKind.Array &&
                    list.GetArrayLength() <= 256 && list.EnumerateArray().All(l => l.ValueKind == JsonValueKind.String))) return;
            if (slot == 3 && root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() is > 0 and <= 256 &&
                root.EnumerateObject().All(row => row.Value.ValueKind == JsonValueKind.Object &&
                    row.Value.TryGetProperty("local_name", out var name) && name.ValueKind == JsonValueKind.String)) return;
        }
        else if (slot == 2 ? text.Contains("<title>core/mod-header.php:4 · Search · GitLab</title>", StringComparison.Ordinal)
            : Regex.IsMatch(text, @"\A[0-9]{10}\s+\d\d/\d\d/\d{4}\s+\d\d:\d\d:\d\d\s*\z", RegexOptions.NonBacktracking)) return;
        throw new InvalidDataException($"Unexpected metadata for slot {slot + 1}");
    }
}
