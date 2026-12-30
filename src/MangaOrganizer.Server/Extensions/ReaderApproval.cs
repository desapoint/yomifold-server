using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record ReaderDecision(Guid Offer, ReaderRelease Release, string Action,
    bool Feed = false, bool Manifest = false, bool Images = false);

internal sealed partial class NativeExtensionStore
{
    private sealed record ReaderOffer(Guid Owner, ReaderRelease Release, ReaderConsent Consent,
        Func<ReaderConsent, CancellationToken, Task<ReaderBridge>> Prepare, InstalledSourceWorker Worker,
        ReaderTransport Images)
    {
        internal int Used;
    }

    // Server-only. No live source can issue an offer until its transport profile is qualified.
    internal Guid OfferReader(Guid owner, ReaderRelease release, Action<ReaderPermission> revalidate,
        Func<ReaderConsent, CancellationToken, Task<ReaderBridge>> prepare,
        InstalledSourceWorker worker, ReaderTransport images)
    {
        RequireEnabled();
        if (owner == Guid.Empty || release.Work == Guid.Empty || release.Chapter == Guid.Empty ||
            release.Version <= 0 || release.Pages is < 1 or > ReviewedPageTransfer.MaxPages ||
            release.Language is not ("en" or "fr") || InstalledSourceWorker.FactoryLanguage(release.Source) != release.Language)
            throw ReviewChanged();
        var id = Guid.NewGuid();
        var consent = new ReaderConsent(owner, release,
            [new(release, ReaderOperation.Feed), new(release, ReaderOperation.Manifest), new(release, ReaderOperation.Image)],
            permission =>
            {
                if (selections.Get(id) is not ReaderOffer offer || Volatile.Read(ref offer.Used) != 1)
                    throw ReviewChanged();
                revalidate(permission);
            });
        selections.Set(id, new ReaderOffer(owner, release, consent, prepare, worker, images),
            new MemoryCacheEntryOptions().SetSize(16).SetAbsoluteExpiration(TimeSpan.FromMinutes(15)));
        return id;
    }

    internal async Task<DirectResponse?> DecideReader(Guid owner, ReaderDecision decision, CancellationToken token)
    {
        RequireEnabled();
        if (selections.Get(decision.Offer) is not ReaderOffer offer || owner != offer.Owner ||
            decision.Release != offer.Release) throw ReviewChanged();
        if (decision.Action == "revoke")
        {
            offer.Consent.Revoke();
            selections.Remove(decision.Offer);
            return null;
        }
        token.ThrowIfCancellationRequested();
        if (decision.Action != "approve" || !decision.Feed || !decision.Manifest || !decision.Images ||
            Interlocked.CompareExchange(ref offer.Used, 1, 0) != 0) throw ReviewChanged();
        try
        {
            var bridge = await offer.Prepare(offer.Consent, token);
            if (!ReferenceEquals(bridge.Consent, offer.Consent) || bridge.Release != offer.Release)
                throw ReviewChanged();
            return await OpenGrantedReader(owner, bridge, offer.Worker, offer.Images, token);
        }
        catch
        {
            offer.Consent.Revoke();
            selections.Remove(decision.Offer);
            throw;
        }
    }
}
