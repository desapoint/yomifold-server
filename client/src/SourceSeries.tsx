import { useEffect, useState } from 'react';
import DirectChapters, { MatchedReader } from './DirectChapters';
import { ChapterListFrame } from './ChapterListFrame';
import { csrfFetch } from './api';
import { ActionLink, Button } from './ui';

type SavedLink = { workId: string; title: string; package: string; sourceId: string; remoteId: string; reader?: string; readerReview?: boolean; language?: string };
type SavedPage = { items: SavedLink[]; hasNext: boolean; summary?: string; status?: string };

type IdentityReview = { identityMatches: boolean; decision?: string; fingerprint: string; message: string; language: string; linkedRevision: string; installedRevision?: string };
function ReviewIdentity({ link }: { link: SavedLink }) {
  const [report, setReport] = useState<IdentityReview>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState(false);
  async function decide(current: IdentityReview) {
    const { workId, sourceId, package: pkg, remoteId } = link;
    setBusy(true); setError(false);
    try {
      const response = await csrfFetch('/api/extensions/link/identity', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ link: { workId, sourceId, package: pkg, remoteId },
          action: current.decision ? 'revoke' : 'bind', fingerprint: current.fingerprint,
          expected: current.decision ?? null })
      });
      if (!response.ok) throw new Error();
      setReport(await response.json());
    } catch { setReport(undefined); setError(true); }
    finally { setBusy(false); }
  }
  async function inspect() {
    setBusy(true); setReport(undefined); setError(false);
    try {
      const { workId, sourceId, package: pkg, remoteId } = link;
      const response = await fetch('/api/extensions/link/identity?' +
        new URLSearchParams({ workId, package: pkg, sourceId, remoteId }), { cache: 'no-store' });
      if (!response.ok) throw new Error();
      setReport(await response.json());
    } catch { setError(true); }
    finally { setBusy(false); }
  }
  return <div className="grid gap-2 text-sm">
    <Button className="justify-self-start" variant="secondary" disabled={busy} onClick={() => void inspect()}>
      {busy ? 'Checking link…' : 'Review extension identity'}
    </Button>
    {error && <p role="alert">Could not check the saved link. Refresh the series and try again.</p>}
    {report && <div role="status" className="grid gap-1">
      <strong>{report.message}</strong>
      <span>Saved language — {report.language}</span>
      <span>Linked APK SHA-256 — {report.linkedRevision}</span>
      <span>Installed APK SHA-256 — {report.installedRevision ?? 'Unavailable'}</span>
      {report.identityMatches && <>
        <span>{report.decision ? 'Identity binding saved.' : 'Save this source identity for the existing series?'}</span>
        <span>This leaves your chapters, cover and reading progress unchanged.</span>
        <Button className="justify-self-start" variant="secondary" disabled={busy} onClick={() => void decide(report)}>
          {report.decision ? 'Remove identity binding' : 'Save identity binding'}
        </Button>
      </>}
    </div>}
  </div>;
}

export function SourceSeries({ work, preferred }: { work?: string; preferred?: Pick<SavedLink, 'package' | 'sourceId' | 'remoteId'> }) {
  const [queued, setQueued] = useState(false);
  const [manual, choose] = useState<number>();
  const [snapshotVersion, refreshSaved] = useState(0);
  const [page, setPage] = useState(1);
  const [query, setQuery] = useState('');
  const [result, setResult] = useState<SavedPage>();
  const [error, setError] = useState('');
  useEffect(() => {
    const controller = new AbortController();
    const timer = setTimeout(async () => {
      try {
        const response = await fetch('/api/extensions/series?' + new URLSearchParams({ page: String(page), query, ...(work ? { work } : queued ? { queued: "true" } : {}) }),
          { signal: controller.signal, cache: 'no-store' });
        if (!response.ok) throw new Error();
        const data: SavedPage = await response.json();
        if (!controller.signal.aborted) setResult(data);
      } catch {
        if (!controller.signal.aborted) setError('Unable to load source series. Sign in as the server owner.');
      }
    }, 200);
    return () => { clearTimeout(timer); controller.abort(); };
  }, [query, page, work, queued]);
  const chosen = manual ?? (preferred && result ? result.items.findIndex(item =>
    item.workId === work && item.package === preferred.package && item.sourceId === preferred.sourceId &&
    item.remoteId === preferred.remoteId) : 0);
  const selected = result?.items[chosen];
  if (chosen < 0) return <p role="alert">This source link is no longer available. Refresh Browse and try again.</p>;
  function changePage(value: number) { choose(0); setPage(value); setResult(undefined); setError(''); }
  return <section aria-label="Source series" className="surface grid min-w-0 gap-3 p-4">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h2 className="m-0 text-lg font-semibold">{work ? 'Chapters' : 'Source series'}</h2>
      <ActionLink href="/browse" variant="secondary">Browse extensions</ActionLink>
    </div>
    {!work && result?.status && <span className="text-sm text-muted">{result.status}</span>}
    {!work && result?.summary && <p className="m-0 whitespace-pre-line wrap-anywhere">{result.summary}</p>}
    {!work && <p className="m-0 text-sm text-muted">Saved source links. Local files remain in their library folders.</p>}
    {!work && <label className="flex items-center gap-2 text-sm">
      <input type="checkbox" checked={queued} onChange={event => {
        setResult(undefined); setQueued(event.target.checked); changePage(1);
      }} />Only series in the transfer review queue
    </label>}
    {!work && <input type="search" aria-label="Find saved source series" placeholder="Search saved titles"
      maxLength={256} value={query} onChange={e => { setQuery(e.target.value); changePage(1); }} />}
    {error ? <p role="alert">{error}</p> : !result ? <p role="status">Loading saved links.</p> : <>
      {!result.items.length && <span>{query ? 'No matches.' : queued ? 'No saved transfer reviews.' : 'No linked series yet.'}</span>}
      {work && selected && <>
        <label className="grid gap-1 text-sm">Chapter source
          <select className="min-w-0 max-w-full" value={chosen} onChange={e => choose(Number(e.target.value))}>
            {result.items.map((item, index) => <option key={index} value={index}>
              {item.package.split('.').pop()} · {['en', 'fr'].includes(item.remoteId) ? item.remoteId : item.language ?? 'Unknown language'}
            </option>)}
          </select>
        </label>
        {selected.reader ? <DirectChapters reviewOnly={selected.readerReview} onSaved={() => refreshSaved(v => v + 1)} key={selected.reader} request={async (chapter, signal) => {
          const response = await csrfFetch('/api/extensions/direct', { method: 'POST', signal,
            headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ selection: selected.reader, chapter }) });
          if (!response.ok) throw new Error();
          return response.json();
        }} /> : <Chapters key={chosen} link={selected} />}
      </>}
      {work && selected?.reader && <Chapters key={selected.reader + snapshotVersion} link={selected} />}
      {(work ? result.items.slice(chosen, chosen + 1) : result.items).map(item => <details className="min-w-0 break-all border-t border-line py-2"
        key={JSON.stringify([item.package, item.sourceId, item.remoteId])}>
        <summary className="cursor-pointer">{work ? "Source information" : item.title} <small className="text-muted">{item.package.split('.').pop()}
          {item.language && ' / ' + (item.language === 'all' && ['en', 'fr'].includes(item.remoteId) ? item.remoteId : item.language)}</small></summary>
        <dl className="grid gap-1 text-sm">
          <dt>Library work</dt><dd>{item.workId}</dd>
          <dt>Source ID</dt><dd>{item.sourceId}</dd>
          <dt>Package</dt><dd>{item.package}</dd>
          <dt>Source entry</dt><dd>{item.remoteId}</dd>
        </dl>
        {item.package === 'eu.kanade.tachiyomi.extension.all.mangadex' &&
          <ReviewIdentity key={item.workId} link={item} />}
        {!work && <Chapters link={item} />}
      </details>)}
      {(page > 1 || result.hasNext) && <div className="flex gap-2">
        <Button variant="secondary" disabled={page === 1} onClick={() => changePage(page - 1)}>Previous</Button>
        <Button variant="secondary" disabled={!result.hasNext} onClick={() => changePage(page + 1)}>Next</Button>
      </div>}
    </>}
  </section>;
}

type Release = { id: string; revision: number; language: string; pages: number;
  number?: string; volume?: string; title?: string };
type Snapshot = { transferReviews?: Record<string, string>; destinationDecisions?: Record<string, string>; refreshedAt?: string; currentPackage: boolean; canRefresh: boolean;
  feed: { partial: boolean; releases: Release[] } };

type Target = { id: string; label: string; volume: string; edition: string; local: boolean };
type Review = { reader?: string; refreshedAt: string; targets: Target[]; matches: Record<string, string> };
function describe(t: Target) {
  return [t.edition, t.volume && 'Vol. ' + t.volume, 'Ch. ' + t.label,
    t.local ? 'Local first' : 'Gap candidate', t.id].filter(Boolean).join(' / ');
}

function Chapters({ link }: { link: SavedLink }) {
  const [snapshot, setSnapshot] = useState<Snapshot>();
  const [plan, setPlan] = useState<{ releaseId: string; folder: string; fileName: string;
    target: Target; fingerprint: string; stale: boolean;
    intake?: { action: string; revision: string; confirmation?: string } }>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [review, setReview] = useState<Review>();
  const [editing, setEditing] = useState('');
  const [target, setTarget] = useState('');
  const key = { workId: link.workId, package: link.package, sourceId: link.sourceId, remoteId: link.remoteId };

  async function reviewMatches(save = false) {
    setBusy(true);
    setError('');
    try {
      if (save) {
        const response = await csrfFetch('/api/extensions/chapters/match', { method: 'POST',
          headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({
            link: key, refreshedAt: snapshot?.refreshedAt, releaseId: editing,
            expected: review?.matches[editing] ?? null, chapterId: target || null
          }) });
        if (!response.ok) throw new Error();
      }
      const response = await fetch('/api/extensions/chapters/review?' + new URLSearchParams(key), { cache: 'no-store' });
      if (!response.ok) throw new Error();
      const data: Review = await response.json();
      if (data.refreshedAt !== snapshot?.refreshedAt) throw new Error();
      setReview(data);
    } catch {
      setReview(undefined);
      setError('Unable to confirm current matches. Close and reopen the chapter list.');
    } finally { setEditing(''); setBusy(false); }
  }

  const [saveCover, setSaveCover] = useState<boolean>();
  async function revoke(releaseId: string) {
    const decision = snapshot?.destinationDecisions?.[releaseId];
    if (!decision) return;
    setBusy(true);
    setError('');
    try {
      const response = await csrfFetch('/api/extensions/episodes/revoke', { method: 'POST',
        headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ link: key, releaseId, decision }) });
      if (!response.ok) throw new Error();
      await load(false);
    } catch {
      setError('Could not confirm revocation. Reopen the saved list to check the current approval.');
    } finally { setBusy(false); }
  }
  const [transfer, setTransfer] = useState<{ controller: AbortController; releaseId: string }>();
  async function confirmIntake() {
    if (!plan?.intake?.confirmation || busy) return;
    const { action, confirmation } = plan.intake;
    const controller = new AbortController();
    setTransfer({ controller, releaseId: plan.releaseId });
    setBusy(true);
    setPlan(undefined);
    setError('');
    try {
      const result = await csrfFetch('/api/extensions/episodes/intake', {
        method: 'POST', signal: controller.signal, headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ action, confirmation })
      });
      if (!result.ok) throw new Error();
      await transferReview(plan.releaseId, 'inspect');
    } catch {
      setError('Reopen the review to check placement. Existing files and manual drafts are never replaced.');
    } finally {
      setTransfer(undefined);
      setBusy(false);
    }
  }

  async function transferReview(releaseId: string, action: 'inspect' | 'queue' | 'cancel') {
    const decision = snapshot?.destinationDecisions?.[releaseId];
    if (!decision) return;
    const expected = action === 'cancel' ? snapshot?.transferReviews?.[releaseId] : plan?.fingerprint;
    setBusy(true);
    setPlan(undefined);
    setError('');
    try {
      const response = await csrfFetch('/api/extensions/episodes/review', { method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ link: key, releaseId, decision, action, expected }) });
      if (!response.ok) throw new Error();
      if (action === 'inspect') setPlan({ ...await response.json(), releaseId });
      else await load(false);
    } catch {
      setError('Could not verify this review. Check the destination and match the episode to a missing chapter, then reopen the list.');
    } finally { setBusy(false); }
  }
  async function load(refresh: boolean) {
    setPlan(undefined);
    setBusy(true);
    setError('');
    setReview(undefined); setEditing('');
    try {
      const response = refresh
        ? await csrfFetch('/api/extensions/chapters/refresh', { method: 'POST',
          headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ ...key, saveSourceCover: saveCover }) })
        : await fetch('/api/extensions/chapters?' + new URLSearchParams(key), { cache: 'no-store' });
      if (!response.ok) throw new Error();
      setSnapshot(await response.json());
    } catch {
      setError(refresh ? 'Refresh failed. The saved list may be out of date.' : 'Unable to load saved chapters.');
    } finally { setBusy(false); }
  }
  return <div className="grid gap-2 text-sm" aria-busy={busy}>
    <Button variant="secondary" disabled={busy} onClick={() => snapshot ? setSnapshot(undefined) : void load(false)}>
      {snapshot ? 'Hide chapters' : link.reader ? 'Saved episodes' : 'Chapters'}
    </Button>
    {error && <span role="alert">{error}</span>}
    {snapshot && <>
      {snapshot.canRefresh && !link.reader && <label className="flex items-center gap-2">
        <input type="checkbox" checked={saveCover ?? false} onChange={event => setSaveCover(event.target.checked)} />
        Request a missing source cover even when automatic metadata is off
      </label>}
      {snapshot.canRefresh ? <Button disabled={busy} onClick={() => void load(true)}>
        {busy ? 'Refreshing...' : 'Refresh chapters'}
      </Button> : !link.reader && <span>Refresh requires a supported, verified installation.</span>}
      {snapshot.refreshedAt ? <>
        <span>Saved {new Date(snapshot.refreshedAt).toLocaleString()} &middot; Metadata only</span>
        {!snapshot.currentPackage && <strong>Source unavailable or changed. Showing saved releases.</strong>}
        {snapshot.feed.partial && <span>{link.reader ? 'Only episodes you saved are listed.' : 'Only the newest releases are listed.'}</span>}
        {!snapshot.feed.releases.length && <span>No eligible releases in this feed.</span>}
        {snapshot.currentPackage && snapshot.feed.releases.length > 0 && !review &&
          <Button disabled={busy} onClick={() => void reviewMatches()}>Review chapter matches</Button>}
        {review && <p>{review.targets.length
          ? 'Match only the same chapter. A match never moves your reading position or downloads pages.'
          : 'No identified or declared chapters for this work yet.'}</p>}
        <ChapterListFrame>
          {snapshot.feed.releases.map(r => <li key={r.id} className="border-t border-line py-2">
            {r.volume && 'Vol. ' + r.volume + ' / '}{r.number ? 'Ch. ' + r.number : 'Unnumbered'}
            {r.title && ' - ' + r.title} ({r.language}, {r.pages} pages)
            <small className="block text-muted">{r.id} &middot; revision {r.revision}</small>
            {snapshot.destinationDecisions?.[r.id] && <div className="flex flex-wrap items-center gap-2">
              <span>{snapshot.transferReviews?.[r.id] ? 'Saved for transfer review.' : 'Destination approval recorded.'} No download scheduled.</span>
              <Button variant="secondary" disabled={busy} onClick={() => void transferReview(r.id, 'inspect')}>
                Review transfer
              </Button>
              {snapshot.transferReviews?.[r.id] && <Button variant="secondary" disabled={busy}
                onClick={() => void transferReview(r.id, 'cancel')}>Remove from review queue</Button>}
              {transfer && transfer.releaseId === r.id && <Button variant="secondary" onClick={() => transfer.controller.abort()}>Cancel request</Button>}
              {plan?.releaseId === r.id && <div className="grid w-full gap-2 rounded border border-line p-3">
                <strong>{link.title} · {[plan.target.edition, plan.target.volume && 'Vol. ' + plan.target.volume,
                  'Ch. ' + plan.target.label].filter(Boolean).join(' / ')}</strong>
                <span>Approved Import folder: {plan.folder}</span>
                <span>Archive: {plan.fileName}</span>
                {!plan.intake && <span>Saving a review does not write a file. Reopen the review to check eligibility.</span>}
                {plan.intake?.action === 'publish' && <span>Save the open episode to this folder without replacing files. This scans the folder. Library import requires separate review.</span>}
                {plan.stale ? <span role="alert">The chapter changed. Remove the saved review and review again.</span>
                  : !snapshot.transferReviews?.[r.id] && <Button disabled={busy}
                    onClick={() => void transferReview(r.id, 'queue')}>Save for transfer review</Button>}
                {plan.intake && <>
                  <span className="break-all">Signed revision SHA-256 {plan.intake.revision}</span>
                  {plan.intake.action === 'submitted' && <ActionLink href="/intake">Review staged draft in Import</ActionLink>}
                  {plan.intake.action === 'reopen' && <span>Open this linked episode in the reader first.</span>}
                  {plan.intake.action === 'scan' && <span>Check again after scanning. A missing or changed archive cannot be staged.</span>}
                  {plan.intake.confirmation && <Button disabled={busy} onClick={() => void confirmIntake()}>
                    {({ publish: 'Save CBZ to Import and scan folder', stage: 'Stage Import draft',
                      scan: 'Verify archive and rescan folder', retire: 'Discard interrupted preparation' } as Record<string, string>)[plan.intake.action]}
                  </Button>}
                </>}
                <Button variant="secondary" disabled={busy} onClick={() => setPlan(undefined)}>Close review</Button>
              </div>}
              <Button variant="secondary" disabled={busy}
                onClick={() => void revoke(r.id)}>Revoke destination approval</Button>
            </div>}
            {review && review.targets.length > 0 && <div className="grid min-w-0 gap-2 py-1">
              {review.targets.filter(t => t.id === review.matches[r.id]).map(t =>
                <div key={t.id}>
                  <strong>{describe(t)}</strong>
                  {review.reader && <MatchedReader key={review.reader} selection={review.reader}
                    release={r.id} target={t.id} title={r.title ?? t.label} />}
                </div>)}
              {editing === r.id ? <>
                <select className="min-w-0 max-w-full" aria-label="Library chapter" disabled={busy}
                  value={target} onChange={e => setTarget(e.target.value)}>
                  <option value="">No match</option>
                  {review.targets.map(t => <option key={t.id} value={t.id}>{describe(t)}</option>)}
                </select>
                <Button disabled={busy || target === (review.matches[r.id] ?? '')}
                  onClick={() => void reviewMatches(true)}>{target ? 'Confirm match' : 'Remove match'}</Button>
                <Button variant="secondary" disabled={busy} onClick={() => setEditing('')}>Cancel</Button>
              </> : <Button variant="secondary" disabled={busy} onClick={() => {
                setTarget(review.matches[r.id] ?? ''); setEditing(r.id);
              }}>{review.matches[r.id] ? 'Change match' : 'Match chapter'}</Button>}
            </div>}
          </li>)}
        </ChapterListFrame>
      </> : <span>No chapter list saved yet.</span>}
    </>}
  </div>;
}
