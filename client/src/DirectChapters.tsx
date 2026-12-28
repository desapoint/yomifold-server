import { useEffect, useRef, useState } from 'react';
import { ReaderCanvas } from './ReaderCanvas';
import { ReaderPagination } from './ReaderPagination';
import { ChapterListFrame } from './ChapterListFrame';
import { Button } from './ui';

type Chapter = { id: string; title: string };
type Session = { session: string; sizes: { width: number; height: number }[] };
type Open = Session & { chapter: Chapter; page: number };

export default function DirectChapters({ request }: {
  request: (chapter: string | undefined, signal: AbortSignal) => Promise<Session & { chapters: Chapter[] }>;
}) {
  const [rows, setRows] = useState<Chapter[]>([]);
  const [active, setActive] = useState<Open>();
  const [visible, show] = useState(false);
  const [pending, setPending] = useState<AbortController>();
  const [error, fail] = useState('');
  useEffect(() => () => pending?.abort(), [pending]);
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
      if (!controller.signal.aborted) fail('Unable to open this source. Retry or refresh Popular.');
    } finally { setPending(undefined); }
  }
  return <section className="grid gap-3 rounded-xl border border-line p-4">
    <h2 className="m-0 text-lg font-semibold">Read from source</h2>
    <p className="m-0 text-sm text-muted">Pepper&amp;Carrot by David Revoy, CC BY 4.0 · www.peppercarrot.com</p>
    <p className="m-0 text-sm text-muted">Run the installed extension to list chapters and load a chapter into server memory.
      Only the current chapter keeps your place while these details stay open. Nothing is added to Library.</p>
    {pending && <div className="action-row"><span role="status">Loading from source…</span>
      <Button variant="secondary" onClick={() => pending.abort()}>Cancel</Button></div>}
    {error && <p role="alert">{error}</p>}
    {!rows.length && !pending && <Button className="justify-self-start" onClick={() => void load()}>Load chapters</Button>}
    {!!rows.length && <ChapterListFrame>{rows.map(row => <li key={row.id} className="action-row py-3">
      <span className="min-w-0 flex-1 wrap-anywhere">{row.title}</span>
      <Button variant="secondary" disabled={!!pending} aria-label={'Read ' + row.title}
        onClick={() => active?.chapter.id === row.id ? show(true) : void load(row)}>
        {active?.chapter.id === row.id ? 'Resume' : 'Read'}
      </Button>
    </li>)}</ChapterListFrame>}
    {visible && active && <DirectReader current={active} move={page => setActive({ ...active, page })}
      close={() => show(false)} expired={() => { show(false); setActive(undefined); fail('Page unavailable. Reopen this chapter.'); }} />}
  </section>;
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
