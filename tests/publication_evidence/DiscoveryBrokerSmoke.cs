using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MangaOrganizer.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;

internal static class DiscoveryBrokerSmoke
{
    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected source request rejection.");
    }

    internal static async Task CheckSlot()
    {
        int calls = 0;
        DiscoveryReplySlot Slot(int size) => new(_ => { calls++; return Task.FromResult(new byte[size]); });
        Task Exchange(DiscoveryReplySlot slot, byte[] message, CancellationToken token = default) =>
            slot.ExchangeAsync(new MemoryStream(message), Stream.Null, token);

        var profile = InstalledSourceWorker.Profile;
        var target = new Uri("https://example.org/search?status=completed");
        DiscoveryReplySlot Bound() => new(profile, target, _ => { calls++; return Task.FromResult(new byte[1]); });
        byte[] Message(string id, string url) =>
            [2, 0, ..SHA256.HashData(Encoding.UTF8.GetBytes($"GET\n{id}\n{url}"))];
        var expected = Message(profile.SourceId, target.AbsoluteUri);
        await Reject<InvalidDataException>(() => Exchange(Bound(), Message("1", target.AbsoluteUri)));
        await Reject<InvalidDataException>(() => Exchange(Bound(), Message(profile.SourceId, target.AbsoluteUri + "&offset=1")));
        await Reject<EndOfStreamException>(() => Exchange(Bound(), expected[..^1]));
        await Reject<InvalidDataException>(() => Exchange(Bound(), [1, 0, ..expected[2..]]));
        await Reject<OperationCanceledException>(() => Exchange(Bound(), expected, new CancellationToken(true)));
        if (calls != 0) throw new Exception("Unapproved source operation reached transport.");
        var bound = Bound();
        await Exchange(bound, expected);
        await Reject<InvalidOperationException>(() => Exchange(bound, expected));
        if (calls != 1) throw new Exception("Source operation replayed.");
        calls = 0;
        await Reject<EndOfStreamException>(() => Exchange(Slot(1), [1]));
        await Reject<InvalidDataException>(() => Exchange(Slot(1), [2, 0]));
        await Reject<InvalidDataException>(() => Exchange(Slot(1), [1, 1]));
        await Reject<OperationCanceledException>(() => Exchange(Slot(1), [1, 0], new CancellationToken(true)));
        if (calls != 0) throw new Exception("Unapproved request reached broker.");
        var valid = Slot(131072);
        await Exchange(valid, [1, 0]);
        await Reject<InvalidOperationException>(() => Exchange(valid, [1, 0]));
        if (calls != 1) throw new Exception("Slot replay reached broker.");
        await Reject<InvalidDataException>(() => Exchange(Slot(0), [1, 0]));
        await Reject<InvalidDataException>(() => Exchange(Slot(131073), [1, 0]));
    }

    internal static async Task<byte[]> Run(DiscoverySource? verified = null, string? sharedTitle = null,
        CancellationToken cancellation = default, DiscoveryQuery? operation = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        // Schannel requires a temporary key container. No certificate store or trust changes.
        using var cert = OperatingSystem.IsWindows()
            ? X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null)
            : generated;
        NativeExtensionTransport Create(string environment)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["YOMIFOLD_EXTENSION_FIXTURE_ORIGIN"] = origin.AbsoluteUri,
                ["YOMIFOLD_EXTENSION_FIXTURE_CA_SHA256"] = Convert.ToHexStringLower(SHA256.HashData(cert.RawData))
            }).Build();
            return new NativeExtensionTransport(config, builder.Environment);
        }
        var source = verified ?? new DiscoverySource("org.synthetic.broker", new string('a', 64), "1", new string('b', 64));
        string title = sharedTitle ?? Guid.NewGuid().ToString("N");
        byte[]? received = null;
        var transport = Create("Development");
        string[] paths = operation is null ? ["search?q=one", "next", "large", "redirect"] :
            [operation.Mode switch {
                DiscoveryMode.Popular => $"popular?page={operation.Page}",
                DiscoveryMode.Latest => $"latest?page={operation.Page}",
                DiscoveryMode.Search => $"search?page={operation.Page}&q={Uri.EscapeDataString(operation.Text)}",
                _ => throw new ArgumentException()
            }];
        var plan = paths.Select(x => new Uri(origin, x)).ToArray();
        using var broker = new DiscoveryRequestBroker(transport, source, origin, plan, token);
        if (operation is null)
        {
            using var production = new DiscoveryRequestBroker(Create("Production"), source, origin, plan, token);
            await Reject<NativeExtensionFailure>(() => production.ReadAsync(source, 0));
            await Reject<InvalidOperationException>(() => broker.ReadAsync(source with { SourceId = "2" }, 0));
            await Reject<InvalidOperationException>(() => broker.ReadAsync(source with { PackageSha256 = new string('c', 64) }, 0));
            await Reject<InvalidOperationException>(() => broker.ReadAsync(source, 1));
            foreach (var invalid in new[] { "https://other.invalid/", "http://127.0.0.1/", origin + "item#fragment",
                         origin.AbsoluteUri.Replace("https://", "https://user@") })
            {
                try { using var bad = new DiscoveryRequestBroker(transport, source, origin, [new Uri(invalid)], token); }
                catch (ArgumentException) { continue; }
                throw new Exception("Invalid destination accepted.");
            }
            if (listener.Pending()) throw new Exception("Unauthorized network activity.");
        }
        plan[0] = new Uri("https://other.invalid/");
        for (int i = 0; i < paths.Length; ++i)
        {
            var read = broker.ReadAsync(source, i);
            using var client = await listener.AcceptTcpClientAsync(token);
            using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, token);
            using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
            if (await reader.ReadLineAsync(token) != $"GET /{paths[i]} HTTP/1.1") throw new Exception("Wrong request.");
            while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
                if (header.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) ||
                    header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Ambient credentials forwarded.");
            await Reject<InvalidOperationException>(() => broker.ReadAsync(source, i + 1));
            var response = i switch
            {
                2 => "200 OK\r\nContent-Length: 131073",
                3 => $"302 Found\r\nLocation: {origin}escape\r\nContent-Length: 0",
                _ => "200 OK\r\nSet-Cookie: private=secret\r\nContent-Length: 32"
            };
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {response}\r\nConnection: close\r\n\r\n" +
                (i < 2 ? title : "")), token);
            if (i >= 2) await Reject<NativeExtensionFailure>(() => read);
            else
            {
                var data = await read;
                if (Encoding.ASCII.GetString(data) != title) throw new Exception("Bad source reply.");
                received ??= data;
            }
            await Reject<InvalidOperationException>(() => broker.ReadAsync(source, i));
        }
        if (operation is not null) return received ?? throw new Exception("No broker reply.");
        await Reject<InvalidOperationException>(() => broker.ReadAsync(source, 4));
        deadline.Cancel();
        await Reject<OperationCanceledException>(() => broker.ReadAsync(source, 4));
        if (listener.Pending()) throw new Exception("Unexpected redirect.");
        Console.WriteLine("Passed source-bound TLS, request sequencing, size, cancellation and redirect checks.");
        return received ?? throw new Exception("Missing response.");
    }
}
