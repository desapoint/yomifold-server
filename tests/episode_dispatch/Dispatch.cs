using MangaOrganizer.Server;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;
using SkiaSharp;
using System.Security.Cryptography;

// Standalone offline qualification. No HTTP listener, external requests or existing library.
if (args is ["--recover"])
{
    // A new process has neither the reader cache nor the original archive.
    var name = Console.ReadLine()!;
    if (name != Path.GetFileName(name) || !name.StartsWith("dispatch-", StringComparison.Ordinal))
        throw new InvalidDataException();
    var path = Path.Combine(Path.GetTempPath(),name,"data");
    var host = WebApplication.CreateBuilder(Array.Empty<string>());
    using var fresh = new NativeExtensionStore(path,host.Configuration,host.Environment,
        MangaDexDiscovery.Create(new NativeExtensionTransport(host.Configuration,host.Environment)));
    var result = fresh.RecoverEpisode(Guid.Parse(Console.ReadLine()!),Guid.Parse(Console.ReadLine()!),
        Console.ReadLine()!,default);
    if (result.Digest != Console.ReadLine()) throw new InvalidDataException();
    Console.WriteLine("Recovered from SQLite in a fresh process without the session.");
    return;
}
var fixture = Directory.CreateTempSubdirectory("dispatch-");
try
{
    string data = fixture.CreateSubdirectory("data").FullName;
    var folder = fixture.CreateSubdirectory("intake").FullName;
    DatabaseMigrations.Apply(data);
    var library = new LibraryStore(data, () => []);
    var root = library.SaveFolder(null, new(folder,"Intake","import",true,false))!;
    var builder = WebApplication.CreateBuilder(Array.Empty<string>());
    NativeExtensionStore Store() => new(data,builder.Configuration,builder.Environment,
        MangaDexDiscovery.Create(new NativeExtensionTransport(builder.Configuration,builder.Environment)));
    var owner = Guid.NewGuid();
    var work = Guid.NewGuid().ToString("N");
    var chapter = Guid.NewGuid().ToString("N");
    using var store = Store();
    var source = await store.PrepareTest(args.Single(),work,chapter,owner);
    var link = new ChapterLink(work,source.Package,source.SourceId,"en");
    var session = store.GeneratedSession(source,work);
    var saved = await store.EpisodeAsync(new(session,"save"),owner,default);
    var approval = await store.EpisodeAsync(new(session,"approve",saved.Folders.Single().Key),owner,default);
    var release = saved.ReleaseId;
    var snapshot = store.Chapters(link,owner);
    await store.MatchReleaseAsync(new(link,snapshot.RefreshedAt!,release,null,chapter),owner,default);
    var inspect = new TransferReviewRequest(link,release,approval.Decision!,"inspect");
    var plan = store.TransferReview(inspect,owner,default)!;
    var add = inspect with { Action="queue", Expected=plan.Fingerprint };
    var ticket = store.TransferReview(add,owner,default)!.Ticket!;
    var request = new EpisodeDispatch(link,release,approval.Decision!,ticket,plan.Fingerprint,session);
    async Task Deny(EpisodeDispatch invalid)
    {
        try { await store.DispatchEpisodeAsync(invalid,owner,default); throw new Exception("Unexpected acceptance"); }
        catch (NativeExtensionFailure) { }
    }
    await Deny(request with { Ticket=Guid.NewGuid().ToString() });
    await Deny(request with { Session=Guid.NewGuid() });
    using var cancel = new CancellationTokenSource(200);
    try { await store.DispatchEpisodeAsync(request,owner,cancel.Token); throw new Exception("Ignored cancellation"); }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    var pending = store.DispatchEpisodeAsync(request,owner,default);
    store.TransferReview(inspect with { Action="cancel", Expected=ticket },owner,default);
    try { await pending; throw new Exception("Ignored removal"); } catch (NativeExtensionFailure) { }
    if (Directory.EnumerateFiles(folder).Any()) throw new Exception("Unexpected file");
    var next = store.TransferReview(add,owner,default)!;
    request = request with { Ticket=next.Ticket! };
    var receipt = await store.DispatchEpisodeAsync(request,owner,default);
    await Deny(request);
    using (var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
        Environment.ProcessPath!, "--recover") { UseShellExecute=false, RedirectStandardInput=true, CreateNoWindow=true })!)
    {
        child.StandardInput.WriteLine(fixture.Name);
        child.StandardInput.WriteLine(owner);
        child.StandardInput.WriteLine(receipt.Decision);
        child.StandardInput.WriteLine(request.Ticket);
        child.StandardInput.WriteLine(receipt.Digest);
        child.StandardInput.Close();
        if (!child.WaitForExit(60000)) { child.Kill(true); throw new TimeoutException(); }
        if (child.ExitCode != 0) throw new InvalidDataException();
    }
    var restart = new LibraryStore(data, () => []);
    if (!restart.TryQueue(root.Id)) throw new InvalidDataException();
    restart.Refresh(new(root.Id, folder),new ScanProgress(true),false,default);
    using var reopened = Store();
    if (reopened.RecoverIntent(owner,folder,receipt.Decision,receipt.Grant.Key,default) != receipt)
        throw new InvalidDataException();
    using var db = ServerStore.CreateConnection(data);
    db.Open();
    using var query = db.CreateCommand();
    query.CommandText="SELECT id,content_id FROM library_file WHERE root_id=$root";
    query.Parameters.AddWithValue("$root",root.Id);
    using var row = query.ExecuteReader();
    if (!row.Read()) throw new InvalidDataException();
    var review = new ArchiveImportReview(row.GetString(0),row.GetString(1),plan.Target);
    if (row.Read()) throw new InvalidDataException();
    row.Close();
    query.Parameters.Clear();
    query.Parameters.AddWithValue("$file",review.FileId);
    query.Parameters.AddWithValue("$content",review.ContentId);
    query.CommandText = "INSERT INTO import_file_coverage VALUES ($file,$content,'manual','[]',0)";
    query.ExecuteNonQuery();
    void Stage() => reopened.StageReviewedArchive(owner,folder,receipt.Decision,receipt.Grant.Key,review,default);
    try { Stage(); throw new Exception("Overwrote owner draft"); } catch (NativeExtensionFailure) { }
    query.CommandText = "DELETE FROM import_file_coverage WHERE file_id=$file AND volume='manual'";
    if (query.ExecuteNonQuery() != 1) throw new InvalidDataException();
    Stage();
    try { Stage(); throw new Exception("Repeated draft"); } catch (NativeExtensionFailure) { }
    reopened.TransferReview(inspect with { Action="cancel", Expected=request.Ticket },owner,default);
    try { reopened.RecoverEpisode(owner,receipt.Decision,request.Ticket,default); throw new Exception("Stale ticket"); }
    catch (NativeExtensionFailure) { }
    try { reopened.RecoverIntent(owner,folder,receipt.Decision,receipt.Grant.Key,default); throw new Exception("Removed ticket"); }
    catch (NativeExtensionFailure) { }
    using var reader = new BookReader(restart);
    for(int i=0;i<3;i++)
    {
        var page = reader.Page(review.ContentId,i,default,out var count);
        if (count!=3 || page == null || !page.Bytes.AsSpan().SequenceEqual(store.DirectPage(session,i)))
            throw new InvalidDataException();
    }
    Console.WriteLine("Signed installation, generated linked session, cancel, revoke, queue, journal, scanner, Import draft and exact reader pages passed.");
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    fixture.Delete(true);
}

namespace MangaOrganizer.Server
{
    internal sealed partial class NativeExtensionStore
    {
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
