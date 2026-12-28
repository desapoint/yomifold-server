using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MangaOrganizer.Server;
using Microsoft.AspNetCore.Builder;

internal static class StockMetadataSmoke
{
    internal static async Task Controls()
    {
        string[] valid = ["1798377692\n27/12/2026\t14:21:32", "[{\"translated_languages\":[\"fr\"]}]",
            "<title>core/mod-header.php:4 · Search · GitLab</title>", "{\"fr\":{\"local_name\":\"Français\"}}"];
        using var frame = new MemoryStream();
        for (int i = 0; i < 6; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(valid[i < 4 ? i : 0]);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
            frame.Write(header);
            frame.Write(bytes);
            try { WorkerMetadata.Validate(i, "[]"u8.ToArray()); throw new Exception("Invalid metadata accepted"); }
            catch (InvalidDataException) { }
        }
        if (Enumerable.Range(0, 6).Sum(i => WorkerMetadata.SlotTimeout(i).TotalSeconds) > 30 ||
            Enumerable.Range(0, 6).Any(i => WorkerMetadata.SlotTimeout(i).TotalSeconds > (i == 2 ? 14 : 3)))
            throw new Exception("Metadata request budget exceeded");
        var good = frame.ToArray();
        _ = await WorkerMetadata.Read(new MemoryStream(good), default);
        foreach (byte[] bad in new byte[][] { [], [0], [0, 0, 0, 129], [255, 255, 255, 255], good[..^1], [..good, 1] })
        {
            try { await WorkerMetadata.Read(new MemoryStream(bad), default); throw new Exception("Invalid frame accepted"); }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
        }
        try { await WorkerMetadata.Read(new MemoryStream(good), new CancellationToken(true)); throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) { }
    }

    internal static async Task Fetch()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        var transport = new NativeExtensionTransport(builder.Configuration, builder.Environment);
        var verified = await WorkerMetadata.Fetch(transport, CancellationToken.None, Console.Error.WriteLine);
        Console.Error.WriteLine($"Validated {verified.Length - 24} public metadata bytes.");
        await Console.OpenStandardOutput().WriteAsync(verified);
    }
}
