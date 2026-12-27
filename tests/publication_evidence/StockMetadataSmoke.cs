using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MangaOrganizer.Server;
using Microsoft.AspNetCore.Builder;

// Trusted host only. No URI, header, or policy comes from the child.
internal static class StockMetadataSmoke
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

    internal static async Task Controls()
    {
        string[] valid = ["1798377692\n27/12/2026\t14:21:32", "[{\"translated_languages\":[\"fr\"]}]",
            "<title>core/mod-header.php:4 · Search · GitLab</title>", "{\"fr\":{\"local_name\":\"Français\"}}"];
        using var frame = new MemoryStream();
        for (int i = 0; i < Plan.Length; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(valid[i < 4 ? i : 0]);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
            frame.Write(header);
            frame.Write(bytes);
            try { Validate(i, "[]"u8.ToArray()); throw new Exception("Invalid metadata accepted"); }
            catch (InvalidDataException) { }
        }
        var good = frame.ToArray();
        _ = await Read(new MemoryStream(good), default);
        foreach (byte[] bad in new byte[][] { [0, 0, 0, 129], [255, 255, 255, 255], good[..^1], [..good, 1] })
        {
            try { await Read(new MemoryStream(bad), default); throw new Exception("Invalid frame accepted"); }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
        }
        try { await Read(new MemoryStream(good), new CancellationToken(true)); throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) { }
    }

    internal static async Task Fetch()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        var transport = new NativeExtensionTransport(builder.Configuration, builder.Environment);
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var frame = new MemoryStream();
        int remaining = Budget;
        foreach (var (url, type, limit) in Plan)
        {
            using var output = new MemoryStream();
            await transport.FetchAsync(new Uri(url), output, Math.Min(remaining, limit),
                TimeSpan.FromSeconds(5), timer.Token, requiredMediaType: type);
            byte[] data = output.ToArray();
            remaining -= data.Length;
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
            frame.Write(header);
            frame.Write(data);
        }
        frame.Position = 0;
        var verified = await Read(frame, timer.Token);
        timer.Token.ThrowIfCancellationRequested();
        Console.Error.WriteLine($"Validated {Budget - remaining} public metadata bytes.");
        await Console.OpenStandardOutput().WriteAsync(verified, timer.Token);
    }

    internal static async Task<byte[]> Read(Stream input, CancellationToken token)
    {
        using var verified = new MemoryStream();
        int remaining = Budget;
        var header = new byte[4];
        for (int slot = 0; slot < Plan.Length; slot++)
        {
            await input.ReadExactlyAsync(header, token);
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

    private static void Validate(int slot, byte[] body)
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
