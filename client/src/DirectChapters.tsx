import { useEffect, useRef, useState } from 'react';
import { ReaderCanvas } from './ReaderCanvas';
import { ReaderPagination } from './ReaderPagination';
import { ChapterListFrame } from './ChapterListFrame';
import { Button } from './ui';
import { csrfFetch } from './api';

type Review = {
  offer: string; name: string; version: string; offline: boolean; metadataOrigin: string; imageOrigin: string;
  release: { language: string; version: number; pages: number; source: { packageSha256: string; signer: string } };
};
type Chapter = { id: string; title: string; review?: Review };

async function decide(review: Review, action: 'approve' | 'revoke', signal?: AbortSignal) {
  const grant = action === 'approve';
  const response = await csrfFetch('/api/extensions/direct/approval', {
    method: 'POST', signal, headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ offer: review.offer, release: review.release, action, feed: grant, manifest: grant, images: grant }),
  });
  if (!response.ok) throw new Error();
  return grant ? await response.json() as Session : undefined;
}

function ReaderReview({ chapter, approve, cancel }: { chapter: Chapter & { review: Review }; approve: () => void; cancel: () => void }) {
  const [checks, setChecks] = useState([false, false, false]);
  const { name, version, offline, metadataOrigin, imageOrigin, release } = chapter.review;
  return <fieldset className="grid min-w-0 gap-3 rounded-xl border border-line p-4 text-sm">
    <legend className="px-1 font-semibold">Review reading access</legend>
    <strong>{name} {version} · {release.language} · {chapter.title}</strong>
    <span>Revision {release.version} · {release.pages} pages. Access lasts up to 15 minutes. You can revoke it after reading.</span>
    {offline && <span>Offline qualification using generated responses. No provider requests.</span>}
    {['Check the safe chapter feed', 'Get the ordered page list', 'Load images into server memory'].map((label, i) =>
      <label key={label} className="flex items-start gap-2">
        <input type="checkbox" checked={checks[i]} onChange={() => setChecks(checks.map((v, j) => j === i ? !v : v))} />
        <span className="wrap-anywhere">{label} <small className="block text-muted">{i === 2 ? imageOrigin : metadataOrigin}</small></span>
      </label>)}
    <details className="break-all"><summary>Verified package</summary>
      <p>Signer {release.source.signer}</p><p>APK SHA-256 {release.source.packageSha256}</p>
    </details>
    <div className="action-row"><Button disabled={!checks.every(Boolean)} onClick={approve}>Allow and read</Button>
      <Button variant="secondary" onClick={cancel}>Cancel</Button></div>
  </fieldset>;
}
type Session = { session: string; sizes: { width: number; height: number }[] };
type Open = Session & { chapter: Chapter; page: number };

export default function DirectChapters({ request, onSaved, reviewOnly }: {
  reviewOnly?: boolean;
  onSaved?: () => void;
  request: (chapter: string | undefined, signal: AbortSignal) => Promise<Session & { chapters: Chapter[] }>;
}) {
  const [reviewing, review] = useState<Chapter & { review: Review }>();
  const [rows, setRows] = useState<Chapter[]>([]);
  const [active, setActive] = useState<Open>();
  const [visible, show] = useState(false);
  const [pending, setPending] = useState<AbortController>();
  const [error, fail] = useState('');
  useEffect(() => () => pending?.abort(), [pending]);
  async function access(chapter: Chapter, revoke = false) {
    if (!chapter.review || pending) return;
    const controller = new AbortController();
    setPending(controller);
    review(undefined);
    fail('');
    try {
      const session = await decide(chapter.review, revoke ? 'revoke' : 'approve', controller.signal);
      if (controller.signal.aborted) return;
      if (session) { setActive({ ...session, chapter, page: 1 }); show(true); }
      else { setActive(undefined); setRows([]); }
    } catch {
      if (controller.signal.aborted && !revoke) {
        setRows([]);
        void decide(chapter.review, 'revoke').catch(() => {});
      } else if (!controller.signal.aborted) {
        if (!revoke) setRows([]);
        fail(revoke ? 'Could not confirm revocation. Retry.' : 'Access unavailable. Reload the chapter list.');
      }
    } finally { setPending(undefined); }
  }
  async function load(chapter?: Chapter) {
    const controller = new AbortController();
    setPending(controller);
    fail('');
    try {
      const data = await request(chapter?.id, controller.signal);
      if (controller.signal.aborted) return;
      if (chapter) {
        setActive({ ...data, chapter, page: 1 });
        show(true);
      } else setRows(data.chapters);
    } catch {
      if (!controller.signal.aborted) fail('Unable to open this source. Refresh the series and try again.');
    } finally { setPending(undefined); }
  }
  return <section className="grid gap-3 rounded-xl border border-line p-4">
    <h2 className="m-0 text-lg font-semibold">Read from source</h2>
    {!reviewOnly && <p className="m-0 text-sm text-muted">Pepper&amp;Carrot by David Revoy, CC BY 4.0 · www.peppercarrot.com</p>}
    {reviewOnly ? <p className="m-0 text-sm text-muted">Review access before loading pages into server memory.
      Reading won’t save files, link a series, or change your Library position.</p> :
    <p className="m-0 text-sm text-muted">Run the installed extension to list chapters and load a chapter into server memory.
      Only the current chapter keeps your place while these details stay open. {onSaved ? 'Reading does not save a local copy.' : 'Nothing is added to Library.'}</p>}
    {pending && <div className="action-row"><span role="status">Loading from source…</span>
      <Button variant="secondary" onClick={() => pending.abort()}>Cancel</Button></div>}
    {error && <p role="alert">{error}</p>}
    {!rows.length && !pending && <Button className="justify-self-start" onClick={() => void load()}>Load chapters</Button>}
    {reviewing && <ReaderReview key={reviewing.id} chapter={reviewing} approve={() => void access(reviewing)} cancel={() => review(undefined)} />}
    {active?.chapter.review && !visible && <Button disabled={!!pending} variant="secondary"
      onClick={() => void access(active.chapter, true)}>Revoke reading access</Button>}
    {onSaved && !reviewOnly && active && !visible && !pending && <EpisodePanel onSaved={onSaved} key={active.session} current={active} />}
    {!!rows.length && <ChapterListFrame>{rows.map(row => <li key={row.id} className="action-row py-3">
      <span className="min-w-0 flex-1 wrap-anywhere">{row.title}</span>
      <Button variant="secondary" disabled={!!pending || !!reviewing} aria-label={'Read ' + row.title}
        onClick={() => active?.chapter.id === row.id ? show(true) : row.review ? review({ ...row, review: row.review }) : void load(row)}>
        {active?.chapter.id === row.id ? 'Resume' : 'Read'}
      </Button>
    </li>)}</ChapterListFrame>}
    {visible && active && <DirectReader current={active} move={page => setActive({ ...active, page })}
      close={() => show(false)} expired={() => { show(false); setActive(undefined); if (reviewOnly) setRows([]); fail('Page unavailable. Reopen this chapter.'); }} />}
  </section>;
}

export function MatchedReader({ selection, release, target, title }: {
  selection: string; release: string; target: string; title: string;
}) {
  const [pending, setPending] = useState<AbortController>();
  const [current, setCurrent] = useState<Open>();
  const [visible, show] = useState(false);
  const [error, fail] = useState(false);
  useEffect(() => () => pending?.abort(), [pending]);
  async function open() {
    if (current) { show(true); return; }
    const controller = new AbortController();
    setPending(controller);
    fail(false);
    try {
      const result = await csrfFetch('/api/extensions/direct', { method: 'POST', signal: controller.signal,
        headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ selection, release, target }) });
      if (!result.ok) throw new Error();
      const data: Session = await result.json();
      if (!controller.signal.aborted) {
        setCurrent({ ...data, chapter: { id: release, title }, page: 1 });
        show(true);
      }
    } catch { if (!controller.signal.aborted) fail(true); }
    finally { setPending(undefined); }
  }
  return <div className="grid gap-1">
    <span>Run the signed source to load this edition. Your local position stays unchanged.</span>
    {pending ? <Button onClick={() => pending.abort()}>Cancel loading</Button>
      : <Button variant="secondary" onClick={() => void open()}>{current ? 'Resume this release' : 'Read this release'}</Button>}
    {error && <span role="alert">Release unavailable or changed. Reopen the chapter list and review the match.</span>}
    {visible && current && <DirectReader current={current} move={page => setCurrent({ ...current, page })}
      close={() => show(false)} expired={() => { setCurrent(undefined); show(false); fail(true); }} />}
  </div>;
}

function DirectReader({ current, move, close, expired }: {
  current: Open; move: (page: number) => void; close: () => void; expired: () => void;
}) {
  const { page, sizes, session } = current;
  const dialog = useRef<HTMLDialogElement>(null);
  const viewport = useRef<HTMLDivElement>(null);
  const canvas = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(false);
  useEffect(() => {
    const node = dialog.current!;
    node.showModal();
    return () => node.close();
  }, []);
  function go(value: number) {
    const target = Math.max(1, Math.min(sizes.length, value));
    move(target);
    return target;
  }
  return <dialog ref={dialog} aria-label="Source reader" onCancel={close}
    className="m-0 h-dvh max-h-none w-screen max-w-none bg-sidebar p-0 text-inherit open:flex open:flex-col"
    onKeyDown={event => {
      if (event.target instanceof HTMLInputElement) return;
      if (event.key === 'ArrowRight' || event.key === 'ArrowLeft') {
        event.preventDefault();
        go(page + (event.key === 'ArrowRight' ? 1 : -1));
      }
    }}>
    <header className="action-row p-2"><Button onClick={close}>Back to chapters</Button>
      <strong className="min-w-0 flex-1 truncate">{current.chapter.title}</strong>
      <Button variant="secondary" onClick={() => setWidth(!width)}>{width ? 'Fit page' : 'Fit width'}</Button></header>
    <div key={page} ref={viewport} className="relative min-h-0 flex-1 overflow-auto overscroll-contain [container-type:size]">
      <ReaderCanvas viewport={viewport} canvas={canvas} pageUrl={index => '/api/extensions/direct/' + session + '/' + index}
        first={page - 1} last={page - 1} pageSizes={sizes} direction="ltr" fit={width ? 'width' : 'page'}
        zoom={100} onSettled={ok => { if (!ok) expired(); }} />
    </div>
    <ReaderPagination first={page} last={page} count={sizes.length} direction="ltr" spread={false}
      onPage={go} onMove={step => go(page + step)} nextLabel="Next page" nextDisabled={page === sizes.length}
      atEnding={false}>{null}</ReaderPagination>
  </dialog>;
}

type ReviewState = {
  saved: boolean; fileName: string; decision?: string; approvedFolder?: string;
  folders: { key: string; path: string }[];
};

function EpisodePanel({ current, onSaved }: { current: Open; onSaved: () => void }) {
  const [state, setState] = useState<ReviewState>();
  const [folder, select] = useState('');
  const [busy, setBusy] = useState(false);
  const [failed, fail] = useState(false);
  async function submit(action: 'inspect' | 'save' | 'approve' | 'revoke') {
    setBusy(true);
    fail(false);
    try {
      const response = await csrfFetch('/api/extensions/episodes', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ session: current.session, action, expected: state?.decision,
          folder: action === 'approve' ? folder : undefined })
      });
      if (!response.ok) throw new Error();
      setState(await response.json());
      if (action === 'save') onSaved();
      select('');
    } catch { fail(true); setState(undefined); select(''); }
    finally { setBusy(false); }
  }
  const approved = state?.folders.find(f => f.key === state.approvedFolder);
  return <section aria-label="Episode review" className="grid min-w-0 gap-2 border-t border-line py-3 text-sm" aria-busy={busy}>
    <strong>{current.chapter.title}</strong>
    <p>Save this edition, approve an Import folder, then match a missing chapter in Saved episodes. Only a separate transfer confirmation writes the archive.</p>
    {failed && <p role="alert">Unable to verify this episode or folder. Reopen the chapter and check again.</p>}
    {!state ? <Button disabled={busy} variant="secondary" onClick={() => void submit('inspect')}>Review episode</Button>
      : !state.saved ? <Button disabled={busy} onClick={() => void submit('save')}>Save episode for matching</Button>
      : <>
        <p role="status">Episode saved. Use Saved episodes below to review chapter matches.</p>
        {state.decision && <>
          <p className="break-all">{approved ? 'Approved Import folder for this edition: ' + approved.path : 'Approved folder unavailable or filename already in use.'}</p>
          <Button disabled={busy} variant="secondary" onClick={() => void submit('revoke')}>Revoke folder approval</Button>
        </>}
        {!state.decision && !!state.folders.length && <>
          <label className="grid min-w-0 gap-1">Optional Import folder for this edition
            <select className="min-w-0 max-w-full" value={folder} disabled={busy} onChange={e => select(e.target.value)}>
              <option value="">Choose a folder</option>
              {state.folders.map(f => <option key={f.key} value={f.key}>{f.path}</option>)}
            </select>
          </label>
          {folder && <p className="break-all">{state.folders.find(f => f.key === folder)?.path} / {state.fileName}</p>}
          <Button disabled={!folder || busy} onClick={() => void submit('approve')}>Approve folder for this episode</Button>
        </>}
        {!state.decision && !state.folders.length && <p>No eligible managed Import-only folder is available.</p>}
      </>}
  </section>;
}
