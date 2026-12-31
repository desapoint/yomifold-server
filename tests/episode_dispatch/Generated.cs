using MangaOrganizer.Server;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;
using SkiaSharp;
using System.Security.Cryptography;

namespace MangaOrganizer.Server
{
    internal sealed partial class NativeExtensionStore
    {
#if OFFLINE_EPISODE_FIXTURE
        internal const string FixtureLanguage = "fr";
#else
        internal const string FixtureLanguage = "en";
#endif
        internal async Task CheckInterruptedPreparation(EpisodeDispatch request, Guid owner, LibraryStore library)
        {
            var plan = RequireTicket(request,owner,false,default);
            var snapshot = ReadSnapshot(request.Link).Snapshot;
            var grant = ResolveTransfer(new(request.Link,snapshot.RefreshedAt!,request.ReleaseId,plan.Target.Id),
                owner,episodeJournal:true);
            var receipt = new ArchiveReceipt(grant, Guid.Parse(request.Decision),
                RegularFile.DirectoryIdentity(plan.Folder)!,new(1,1,1),100,new string('a',64),
                request.Ticket,request.Fingerprint,Guid.NewGuid());
            RecordIntent(owner,plan.Folder,receipt,default);
            var inspect = new TransferReviewRequest(request.Link,request.ReleaseId,request.Decision,"inspect");
            var offer = TransferReview(inspect,owner,default)!.Intake!;
            if (offer.Action != "retire") throw new InvalidDataException();
            var confirm = new IntakeConfirmation(offer.Confirmation!.Value,offer.Action);
            try
            {
                await ConfirmIntakeAsync(confirm, Guid.NewGuid(),library,null!,default);
                throw new InvalidDataException();
            }
            catch (NativeExtensionFailure) { }
            await ConfirmIntakeAsync(confirm,owner,library,null!,default);
            if (Directory.EnumerateFiles(plan.Folder).Any()) throw new InvalidDataException();
        }

#if OFFLINE_EPISODE_FIXTURE
        internal async Task SeedDisposableEpisode(LibraryStore library, Guid owner)
        {
            var data = new DirectoryInfo(dataDirectory);
            if (data.Name != "data" || data.Parent is not { } temp ||
                !temp.Name.StartsWith("dispatch-") || !File.Exists(Path.Combine(temp.FullName,"fixture.marker")))
                throw new InvalidOperationException();
            var folder = Path.Combine(temp.FullName,"intake");
            var readerInputs = Environment.GetEnvironmentVariable("OFFLINE_READER_INPUTS");
            if (readerInputs != null) stockReaderRoot = readerInputs;
            if (Directory.Exists(folder)) return;
            Directory.CreateDirectory(folder);
            library.SaveFolder(null,new(folder,"Intake","import",true,false));
            var work = Guid.NewGuid().ToString("N");
            var chapter = Guid.NewGuid().ToString("N");
            var apk = Environment.GetEnvironmentVariable("OFFLINE_FIXTURE_APK")!;
            var source = await PrepareTest(apk,work,chapter,owner);
            if (readerInputs != null) await SeedReader(readerInputs,work);
            var link = new ChapterLink(work,source.Package,source.SourceId,FixtureLanguage);
            var session = await GeneratedSession(source,work);
            var saved = await EpisodeAsync(new(session,"save"),owner,default);
            var approval = await EpisodeAsync(new(session,"approve",saved.Folders.Single().Key),owner,default);
            var release = saved.ReleaseId;
            var snapshot = Chapters(link,owner);
            await MatchReleaseAsync(new(link,snapshot.RefreshedAt!,release,null,chapter),owner,default);
        }

#endif
        internal async Task<DiscoverySource> PrepareTest(string path,string work,string chapter,Guid owner)
        {
            var source = InstalledSourceWorker.Profile with { PackageSha256=Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) };
            if (!InstalledSourceWorker.Qualified(source)) throw new InvalidDataException();
            NativeExtensionSource[] rows = [new(source.SourceId,"Pepper&Carrot","all")];
            var entry = new NativeExtensionEntry(source.Package,"Pepper&Carrot",106002,"1.6.2","1.6","https://example.invalid",rows);
            Directory.CreateDirectory(artifacts);
            var apk = ArtifactPath(source.PackageSha256);
            File.Copy(path,apk);
            if (await verifier.VerifyAsync(apk,entry,source.Signer,default)!=source.PackageSha256)
                throw new InvalidDataException();
            using var db=Open();
            Execute(db,null,"""
                INSERT INTO native_extension_settings VALUES(1,1);
                INSERT INTO native_extension_installed VALUES ($pkg,'fixture','https://example.invalid','Pepper&Carrot',106002,'1.6.2','1.6',$signer,$sha,$sources,'now','verified-stored-runtime-unavailable');
                INSERT INTO catalog_work(id,first_key) VALUES ($work,$work);
                INSERT INTO catalog_work_alias VALUES($work,$work);
                INSERT INTO series_metadata(id,series_key,title,kind,updated_at)
                    VALUES($work,'extension/'||$work,'Generated Review','manga','now');
                INSERT INTO extension_work_link VALUES ($pkg,$src,$language,$signer,$sha,$work,'now');
                INSERT INTO canonical_chapter VALUES ($chapter,$work,'','1','3','chapter');
                INSERT INTO chapter_publication_declaration VALUES ($chapter,$owner,1,1,'now');
                """, ("$language",FixtureLanguage),("$pkg",source.Package),("$src",source.SourceId),("$signer",source.Signer),
                ("$sha",source.PackageSha256),("$sources",Serialize(rows)),("$work",work),("$chapter",chapter),("$owner",owner));
            return source;
        }
        internal async Task<Guid> GeneratedSession(DiscoverySource source,string work)
        {
            var selection = Guid.NewGuid();
            selections.Set(selection,new LinkedReading(new(source,FixtureLanguage),work),
                new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(3)));
            var worker = new InstalledSourceWorker(transport,CheckDirect);
            _ = InstalledSourceWorker.Parse(await worker.ExecuteAsync(source,null,null,default));
            Console.WriteLine("Isolated catalog verified");
            var list = await DirectAsync(new(selection),default);
            var chapter = list.Chapters!.Single();
            var pages = await DirectAsync(new(selection,chapter.Id),default);
            if (pages.Sizes?.Length != 3) throw new InvalidDataException();
            return pages.Session!.Value;
        }
    }

    internal sealed class GeneratedEpisodeResponses : HttpMessageHandler
    {
        internal static bool ChangedLayout { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            const string host = "https://www.peppercarrot.com";
            const string language = NativeExtensionStore.FixtureLanguage;
            const string path = "/" + language + "/webcomic/ep01_Generated.html";
            const string cover = host + "/0_sources/ep01_Generated/low-res/" + language + "_Pepper-and-Carrot_by-David-Revoy_E01";
            const string prefix = cover + "P0";
            static HttpContent Text(string body,string type = "text/html") =>
                new StringContent(body,System.Text.Encoding.UTF8,type);
            static HttpContent Image(SKColor color)
            {
                using var bitmap = new SKBitmap(24,24);
                bitmap.Erase(color);
                using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg,90);
                return new ByteArrayContent(data.ToArray()) { Headers = { ContentType = new("image/jpeg") } };
            }
            HttpContent content = request.RequestUri!.AbsoluteUri switch
            {
                host + "/0_sources/last_updated.txt" => Text("1700000000\n14/11/2023\t22:13:20","text/plain"),
                host + "/0_sources/episodes.json" => Text("""[{"name":"test","translated_languages":["en","fr"]}]""","application/json"),
                host + "/0_sources/langs.json" => Text("""{"en":{"local_name":"English","iso_code":"en","translators":[]},"fr":{"local_name":"French","iso_code":"fr","translators":[]}}""","application/json"),
                "https://framagit.org/search?project_id=76196&search=core/mod-header.php:4" =>
                    Text("<title>core/mod-header.php:4 \u00b7 Search \u00b7 GitLab</title><div class='search-results'></div>"),
                host + "/" + language + "/webcomics/peppercarrot.html" =>
                    Text($"<html><figure class='translated'><a href='{host}{path}'><img src='test.jpg' title='Episode 1: Generated (2026-01-01)'></a><figcaption>Generated 2026-01-01</figcaption></figure></html>"),
                host + path => Text("<html><div class='webcomic-page'>" +
                    string.Concat(Enumerable.Range(0,2).Select(i => $"<img src='{prefix}{i}.jpg'>")) + "</div></html>"),
                prefix + "1.jpg" => Image(ChangedLayout ? SKColors.Red : SKColors.Gold),
                cover + ".jpg" => Image(SKColors.Green),
                prefix + "0.jpg" => Image(SKColors.Blue),
                _ => throw new InvalidDataException("Unexpected offline request")
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content=content });
        }
    }
}
