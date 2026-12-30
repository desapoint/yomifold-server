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
var inputs = Path.GetDirectoryName(Path.GetFullPath(args.Single()))!;
foreach (var (language, sourceId) in new[] { ("en", "2499283573021220255"), ("fr", "4505830566611664829") })
{
    var pages = await File.ReadAllBytesAsync(Path.Combine(inputs, $"factory-{language}-reader.bin"));
    var bridge = await ReaderPolicySmoke.Transcript(sourceId, pages);
    await ReaderPolicySmoke.VerifyReport(bridge, null, Path.Combine(inputs, "tachiyomi-all.mangadex-v1.6.9.apk"), pages);
    Console.WriteLine($"Packaged signed reader passed for {language}.");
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
    var link = new ChapterLink(work,source.Package,source.SourceId,NativeExtensionStore.FixtureLanguage);
    var session = await store.GeneratedSession(source,work);
    var saved = await store.EpisodeAsync(new(session,"save"),owner,default);
    var approval = await store.EpisodeAsync(new(session,"approve",saved.Folders.Single().Key),owner,default);
    var release = saved.ReleaseId;
    var snapshot = store.Chapters(link,owner);
    await store.MatchReleaseAsync(new(link,snapshot.RefreshedAt!,release,null,chapter),owner,default);
    var matched = store.ReviewReleases(link,owner);
    var opening = new DirectRequest(matched.Reader ?? throw new InvalidDataException(),Release:release,Target:chapter);
    async Task RejectReading(DirectRequest attempt,Guid user)
    {
        try { await store.DirectAsync(attempt,default,user); throw new Exception("Accepted mismatched reading"); }
        catch (NativeExtensionFailure failure) when (failure.Status == 409) { }
    }
    await RejectReading(opening,Guid.NewGuid());
    await RejectReading(opening with { Target=Guid.NewGuid().ToString("N") },owner);
    await RejectReading(opening with { Release=Guid.NewGuid().ToString() },owner);
    await RejectReading(opening with { Chapter=Guid.NewGuid() },owner);
    var first = store.DirectPage(session,0);
    GeneratedEpisodeResponses.ChangedLayout = true;
    try { await RejectReading(opening,owner); }
    finally { GeneratedEpisodeResponses.ChangedLayout = false; }
    if (!ReferenceEquals(first,store.DirectPage(session,0))) throw new InvalidDataException();
    var exact = await store.DirectAsync(opening,default,owner);
    session = exact.Session ?? throw new InvalidDataException();
    if (!first.AsSpan().SequenceEqual(store.DirectPage(session,0))) throw new InvalidDataException();
    Console.WriteLine("Matched signed reader rejected wrong owner, target, release, mixed request and changed layout.");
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
    await store.CheckInterruptedPreparation(request,owner,library);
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
    query.CommandText = "DELETE FROM extension_chapter_match";
    if (query.ExecuteNonQuery() != 1) throw new InvalidDataException();
    try { store.DirectPage(session,0); throw new Exception("Reader survived match withdrawal"); }
    catch (NativeExtensionFailure) { }
    await RejectReading(opening,owner);
    Console.WriteLine("Signed installation, isolated stock catalog, chapter and page list with generated HTTP responses, cancel, revoke, queue, journal, scanner, Import draft and exact reader pages passed.");
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    fixture.Delete(true);
}
