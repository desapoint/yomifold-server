import { useEffect, useRef, useState } from 'react';
import { LibraryCoverFrame } from './LibraryCoverSettings';
import { CoverImage } from './SeriesCover';
import { csrfFetch } from './api';
import { Button, Modal, ModalFooter } from './ui';

type Mode = 'popular' | 'latest' | 'search';
export type BrowseOption = {
  identity: { package: string; signer: string; sourceId: string; packageSha256: string };
  name: string; language: string; modes: Record<Mode, boolean>;
};
type Hit = { selection: string; title: string; remoteId: string; linked: boolean;
  metadata?: { description?: string; year?: number; status?: string; originalLanguage?: string; cover?: string } };
type Page = { status: string; hasNext: boolean; hits: Hit[] };
type Row = { source: BrowseOption; page?: Page };
type Target = { workId: string; title: string };

async function post<T>(path: string, body: unknown, signal?: AbortSignal): Promise<T> {
  const response = await csrfFetch('/api/extensions/' + path, {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), signal
  });
  if (path === 'series' && response.status === 409)
    throw new Error('This title or source already exists, or the selection changed. Review library matches before linking.');
  if (!response.ok) throw new Error(response.status === 409
    ? 'The selection has expired, changed or is already linked elsewhere. Search again.'
    : 'The request failed. Please try again.');
  return response.json();
}

function label(source: BrowseOption) {
  return source.name + ' (' + source.language + ') / ' + source.identity.sourceId;
}

export function SourceBrowser({ sources, builtIn }: { sources: BrowseOption[]; builtIn: boolean }) {
  const [opened, setOpened] = useState(!builtIn);
  const [index, setIndex] = useState(0);
  const [query, setQuery] = useState('');
  const [rows, setRows] = useState<Row[]>([]);
  const [detail, setDetail] = useState<{ hit: Hit; source: BrowseOption }>();
  const [review, setReview] = useState<'add' | 'link'>();
  const [grid, setGrid] = useState(true);
  const opener = useRef<HTMLButtonElement | null>(null);
  function back() {
    setDetail(undefined); setReview(undefined);
    requestAnimationFrame(() => opener.current?.focus());
  }
  const [notice, setNotice] = useState('');
  const [last, setLast] = useState({ mode: 'popular' as Mode, page: 1, text: '' });
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  const selected = sources[index];
  const searchable = sources.filter(s => s.modes.search);

  function browse(mode: Mode, page = 1, text = mode === 'search' ? query.trim() : '') {
    active.current?.abort();
    const controller = new AbortController();
    active.current = controller;
    const group = selected ? [selected] : searchable;
    setRows(group.map(source => ({ source })));
    setLast({ mode, page, text });
    setNotice('');
    let next = 0;
    async function load() {
      while (!controller.signal.aborted && next < group.length) {
        const source = group[next++]!;
        const result = await post<Page>('browse', { identity: source.identity, mode, page, query: text },
          controller.signal).catch(() => ({ status: 'Unavailable', hits: [], hasNext: false }));
        if (!controller.signal.aborted) setRows(current => current.map(r =>
          r.source === source ? { source, page: result } : r));
      }
    }
    for (let i = 0; i < Math.min(3, group.length); i++) void load();
  }

  return <section className="surface grid min-w-0 gap-3 p-4" aria-label="Browse approved sources">
    <h2 className="m-0 text-lg font-semibold">Browse sources</h2>
    {builtIn && <p className="m-0 text-sm text-muted">Built-in MangaDex adapter. Browsing sends your requests and search terms to MangaDex for safe-rated titles. Covers use Library preview settings. The server never runs the APK.</p>}
    {!opened && <Button className="justify-self-start" onClick={() => setOpened(true)}>Browse MangaDex</Button>}
    {opened && <div hidden={!!detail}>
    <div className="grid min-w-0 gap-3">
    <label className="grid gap-1">Source
      <select value={index} onChange={e => {
        active.current?.abort(); setIndex(Number(e.target.value)); setRows([]); setNotice('');
      }}>
        {sources.map((s, i) => <option key={i} value={i}>{label(s)}</option>)}
        {searchable.length > 1 && searchable.length <= 24 && <option value={-1}>All searchable sources</option>}
      </select>
    </label>
    <div className="flex flex-wrap gap-2">
      {selected?.modes.popular && <Button variant="secondary" onClick={() => browse('popular')}>Popular</Button>}
      {selected?.modes.latest && <Button variant="secondary" onClick={() => browse('latest')}>Latest</Button>}
    </div>
    {(!selected || selected.modes.search) && <form className="flex flex-wrap gap-2"
      onSubmit={e => { e.preventDefault(); if (query.trim()) browse('search'); }}>
      <input className="min-w-0 flex-1" type="search" aria-label="Search series" placeholder="Search series"
        maxLength={256} value={query} onChange={e => setQuery(e.target.value)} />
      <Button type="submit" disabled={!query.trim()}>Search</Button>
    </form>}
    {rows.length > 0 && <div className="flex gap-2" role="group" aria-label="Results layout">
      <Button variant="secondary" aria-pressed={grid} onClick={() => setGrid(true)}>Covers</Button>
      <Button variant="secondary" aria-pressed={!grid} onClick={() => setGrid(false)}>List</Button>
    </div>}
    {notice && <p role="status">{notice}</p>}
    {rows.map(({ source, page }, i) => <div key={i} className="grid gap-2">
      <h3 className="m-0 break-all text-sm font-semibold">{label(source)}</h3>
      {!page ? <span role="status">Searching...</span> : page.status !== 'Success'
        ? <span role="status">Source unavailable</span> : <>
          {!page.hits.length && <span>No results</span>}
          <ul role="list" className={grid
            ? 'm-0 grid list-none grid-cols-[repeat(auto-fill,minmax(min(100%,8rem),1fr))] gap-4 p-0 sm:gap-5'
            : 'm-0 grid list-none divide-y divide-line p-0'}>
            {page.hits.map(hit => <li key={hit.selection} className="min-w-0">
              <button type="button" aria-label={'View series ' + hit.title} onClick={e => {
                opener.current = e.currentTarget; setDetail({ hit, source }); setNotice('');
              }} className={'group grid h-full w-full cursor-pointer gap-2 rounded-xl border border-transparent p-1 text-left text-ink hover:border-line hover:bg-panel ' +
                (grid ? 'content-start' : 'grid-cols-[3.5rem_minmax(0,1fr)] items-center')}>
                <Artwork hit={hit} />
                <span className="grid min-w-0 gap-1 px-1">
                  <span className="line-clamp-2 text-sm font-semibold wrap-anywhere">{hit.title}</span>
                  <span className="text-xs text-muted wrap-anywhere">{source.name} / {source.language}</span>
                  {hit.linked && <span className="text-xs font-semibold text-positive">Linked to library</span>}
                </span>
              </button>
            </li>)}
          </ul>
          {selected && <div className="flex gap-2">
            {last.page > 1 && <Button variant="secondary" onClick={() => browse(last.mode, last.page - 1, last.text)}>Previous page</Button>}
            {page.hasNext && <Button variant="secondary" onClick={() => browse(last.mode, last.page + 1, last.text)}>Next page</Button>}
          </div>}
        </>}
    </div>)}
    </div></div>}
    {detail && <SourceDetail key={detail.hit.selection} {...detail} back={back} review={setReview} />}
    {review && detail && <Review {...detail} adding={review === 'add'} close={() => setReview(undefined)} linked={(title, created) => {
      setRows(current => current.map(row => row.page ? { ...row, page: { ...row.page,
        hits: row.page.hits.map(h => h.selection === detail.hit.selection ? { ...h, linked: true } : h)
      } } : row));
      back(); setNotice(created ? 'Added ' + title + ' to Library > Source series' : 'Linked to ' + title);
    }} />}
  </section>;
}

function Artwork({ hit }: { hit: Hit }) {
  const cover = hit.metadata?.cover;
  return <LibraryCoverFrame><CoverImage src={cover?.startsWith('https://') ? cover : undefined}
    className="aspect-[2/3]" gridThumbnail /></LibraryCoverFrame>;
}

function SourceDetail({ hit, source, back, review }: { hit: Hit; source: BrowseOption; back: () => void;
  review: (mode: 'add' | 'link') => void }) {
  const info = hit.metadata;
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => { heading.current?.focus(); }, []);
  return <article className="grid min-w-0 gap-4" aria-label="Source series details">
    <Button className="justify-self-start" variant="secondary" onClick={back}>Back to results</Button>
    <div className="grid min-w-0 grid-cols-[5rem_minmax(0,1fr)] items-start gap-4 sm:grid-cols-[11rem_minmax(0,1fr)]">
      <Artwork hit={hit} />
      <div className="grid min-w-0 gap-2">
        <span className="text-xs font-semibold tracking-wide text-accent uppercase wrap-anywhere">{source.name} / {source.language}</span>
        <h3 ref={heading} tabIndex={-1} className="m-0 text-xl font-bold tracking-tight wrap-anywhere sm:text-3xl">{hit.title}</h3>
        <span className="text-sm text-muted">{[info?.year, info?.status, info?.originalLanguage].filter(Boolean).join(' / ')}</span>
        {hit.linked && <strong className="text-positive">Linked to library</strong>}
      </div>
    </div>
    {!hit.linked && <div className="flex flex-wrap gap-2">
      {hit.title.length <= 256 && <Button onClick={() => review('add')}>Add to library</Button>}
      <Button variant="secondary" onClick={() => review('link')}>Link to existing series</Button>
    </div>}
    {info?.description && <p className="m-0 max-w-prose whitespace-pre-line wrap-anywhere">{info.description}</p>}
    <details className="break-all text-sm text-muted"><summary>Source information</summary>
      {label(source)}<br />{source.identity.package}<br />{hit.remoteId}</details>
  </article>;
}

function Review({ source, hit, close, linked, adding }: { adding: boolean; source: BrowseOption; hit: Hit; close: () => void; linked: (title: string, created?: boolean) => void }) {
  const [text, setText] = useState(hit.title.slice(0, 256));
  const [targets, setTargets] = useState<Target[]>();
  const [create, setCreate] = useState(adding);
  const [choice, setChoice] = useState<Target>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => {
    const controller = new AbortController();
    const timer = setTimeout(() => {
      post<Target[]>('review', { selection: hit.selection, query: text }, controller.signal)
        .then(data => { if (!controller.signal.aborted) setTargets(data); })
        .catch(e => { if (!controller.signal.aborted) setError(e.message); });
    }, 250);
    return () => { clearTimeout(timer); controller.abort(); };
  }, [hit.selection, text]);
  async function link() {
    if ((!create && !choice) || busy) return;
    setBusy(true);
    try {
      if (create) {
        const saved = await post<Target>('series', { selection: hit.selection, confirmNew: true });
        linked(saved.title, true);
      } else if (choice) {
        await post('link', { selection: hit.selection, workId: choice.workId });
        linked(choice.title);
      }
    } catch (e) { setError((e as Error).message); setBusy(false); }
  }
  return <Modal title="Review source link" onClose={() => { if (!busy) close(); }}>
    <div className="grid min-w-0 gap-3">
      <strong className="break-words">{hit.title}</strong>
      <div className="break-all text-sm text-muted">{label(source)}<br />{source.identity.package}<br />{hit.remoteId}</div>
      <details className="break-all text-xs"><summary>Verified package</summary>
        Signer SHA-256 {source.identity.signer}<br />APK SHA-256 {source.identity.packageSha256}</details>
      <label className="grid gap-1">Find an existing library series
        <input type="search" maxLength={256} disabled={busy} value={text}
          onChange={e => { setText(e.target.value); setCreate(false); setTargets(undefined); setChoice(undefined); setError(''); }} />
      </label>
      {targets?.length === 0 && <span>No matches. Try another title.</span>}
      {targets?.map(t => <label key={t.workId} className="flex items-center gap-2">
        <input type="radio" name="work" disabled={busy} checked={choice?.workId === t.workId} onChange={() => { setChoice(t); setCreate(false); setError(''); }} />
        <span className="break-all">{t.title} <small>{t.workId}</small></span>
      </label>)}
      {targets && hit.title.length <= 256 && <label className="flex items-start gap-2">
        <input type="radio" name="work" disabled={busy} checked={create}
          onChange={() => { setChoice(undefined); setCreate(true); setError(''); }} />
        <span>Add new series to Library <strong className="break-words">{hit.title}</strong></span>
      </label>}
      {create && <p className="text-sm">Save the title and source under Library &gt; Source series. Check for alternate titles before creating a new work.</p>}
      <p className="text-sm text-muted">Linking keeps your local files, metadata and reading position. No chapters will be downloaded.</p>
      {error && <p role="alert">{error}</p>}
    </div>
    <ModalFooter>
      <Button variant="secondary" disabled={busy} onClick={close}>Cancel</Button>
      <Button disabled={!targets || (!choice && !create) || busy} onClick={link}>{create ? 'Confirm add to library' : 'Link to series'}</Button>
    </ModalFooter>
  </Modal>;
}
