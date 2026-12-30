using MangaOrganizer.Server;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;
using SkiaSharp;
using System.Security.Cryptography;

namespace MangaOrganizer.Server
{
    internal sealed partial class NativeExtensionStore
    {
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
            IntakeEnabled = true;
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
            IntakeEnabled = false;
        }

        internal async Task SeedDisposableEpisode(LibraryStore library, Guid owner)
        {
            var data = new DirectoryInfo(dataDirectory);
            if (data.Name != "data" || data.Parent is not { } temp ||
                !temp.Name.StartsWith("dispatch-") || !File.Exists(Path.Combine(temp.FullName,"fixture.marker")))
                throw new InvalidOperationException();
            IntakeEnabled = true;
            var folder = Path.Combine(temp.FullName,"intake");
            if (Directory.Exists(folder)) return;
            Directory.CreateDirectory(folder);
            library.SaveFolder(null,new(folder,"Intake","import",true,false));
            var work = Guid.NewGuid().ToString("N");
            var chapter = Guid.NewGuid().ToString("N");
            var apk = Environment.GetEnvironmentVariable("OFFLINE_FIXTURE_APK")!;
            var source = await PrepareTest(apk,work,chapter,owner);
            var link = new ChapterLink(work,source.Package,source.SourceId,"en");
            var session = GeneratedSession(source,work);
            var saved = await EpisodeAsync(new(session,"save"),owner,default);
            var approval = await EpisodeAsync(new(session,"approve",saved.Folders.Single().Key),owner,default);
            var release = saved.ReleaseId;
            var snapshot = Chapters(link,owner);
            await MatchReleaseAsync(new(link,snapshot.RefreshedAt!,release,null,chapter),owner,default);
        }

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
                INSERT INTO extension_work_link VALUES ($pkg,$src,'en',$signer,$sha,$work,'now');
                INSERT INTO canonical_chapter VALUES ($chapter,$work,'','1','3','chapter');
                INSERT INTO chapter_publication_declaration VALUES ($chapter,$owner,1,1,'now');
                """, ("$pkg",source.Package),("$src",source.SourceId),("$signer",source.Signer),
                ("$sha",source.PackageSha256),("$sources",Serialize(rows)),("$work",work),("$chapter",chapter),("$owner",owner));
            return source;
        }
        internal Guid GeneratedSession(DiscoverySource source,string work)
        {
            var hit = new ExtensionSelection(source,"en");
            using var bitmap = new SKBitmap(24,24);
            var pages = new[] { SKColors.Gold,SKColors.Green,SKColors.Blue }.Select(color =>
            {
                bitmap.Erase(color);
                using var data=bitmap.Encode(SKEncodedImageFormat.Jpeg,90);
                return data.ToArray();
            }).ToArray();
            var id=Guid.NewGuid();
            directPages.Set(id,new OpenPages(hit,new(hit,work),new(Guid.NewGuid(),"/en/webcomic/ep01_Generated.html","Generated"),pages),
                new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(2)));
            return id;
        }
    }
}
