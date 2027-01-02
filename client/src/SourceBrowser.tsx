import { MetadataDraftDialog, MetadataSearchAction, type Metadata } from './SeriesInfo';
import { SavedSeriesRows, type SavedSeriesMatch } from './LibraryAssociation';
import { ArrowLeft, Link2, Pencil } from 'lucide-react';
import { Select } from './Select';
import { defaultCoverColumns } from './LibraryCoverSettings';
import { InventoryHeading, CatalogMessage, CatalogRow, CatalogSearch, CatalogShell, CoverCard, coverCardStyle, PageStep, SeriesGrid, SeriesHero, SeriesList } from './CatalogPresentation';
import { lazy, Suspense, useEffect, useRef, useState } from 'react';
import { LibraryCoverFrame } from './LibraryCoverSettings';
import { CoverImage } from './SeriesCover';
import { usePageSize } from './PageSize';
import { csrfFetch } from './api';
import { ActionLink, Button, Modal, ModalFooter } from './ui';

const SavedSources = lazy(() => import('./SourceSeries').then(module => ({ default: module.SourceSeries })));
const DirectChapters = lazy(() => import('./DirectChapters'));

type Mode = 'popular' | 'latest' | 'search';
export type BrowseOption = {
  identity: { package: string; signer: string; sourceId: string; packageSha256: string };
  searchFilters?: { key: string; label: string; any: string; values: string[] }[];
  name: string; language: string; maxPage?: number; catalogueGrant?: string; metadataProvider?: boolean; approvalScope?: string; ownerSearch?: boolean; isolated?: boolean; executionNotice?: string; directReading?: boolean; preview?: boolean; twoPagePreview?: boolean; aggregate?: boolean; resultLanguages?: string[]; statusOptions?: string[]; modes: Record<Mode, boolean>;
};
type Hit = { readerReview?: boolean; reviewed?: { workId: string; decision: string }; reviewable?: boolean; language?: string; selection: string; title: string; remoteId: string; linked: boolean;
  metadata?: { description?: string; year?: number; status?: string; originalLanguage?: string; cover?: string } };
type Page = { status: string; hasNext: boolean; hits: Hit[] };
type Row = { source: BrowseOption; page?: Page; busy?: boolean; paused?: boolean; failed?: boolean };
type Cursor = {
  next: number; offset: number; hits: Hit[]; seen: Map<string, number>; more: boolean;
  query: { mode: Mode; query: string; runIsolated?: boolean; filters?: Record<string, string>; status?: string };
};
type Target = { workId: string; title: string; kind?: 'manga' | 'doujin'; preferred?: boolean };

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
  return source.name + ' (' + source.language + ')';
}

type SourceState = { candidates?: BrowseOption[]; enabled: boolean; builtIn: boolean; installed: number; sources: BrowseOption[] };

export function Browse({ onSignedOut }: { onSignedOut: () => void }) {
  const [state, setState] = useState<SourceState>();
  const [error, setError] = useState('');
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    fetch('/api/extensions/sources', { cache: 'no-store', signal: controller.signal })
      .then(async response => {
        if (response.status === 401 || response.status === 403) throw new Error('Sign in as the server owner to browse extensions.');
        if (!response.ok) throw new Error('Could not load installed sources.');
        const next: SourceState = await response.json();
        if (!controller.signal.aborted) setState({ ...next, sources: [...next.sources, ...(next.candidates ?? [])] });
      }).catch(e => { if (!controller.signal.aborted) setError(e.message); });
    return () => controller.abort();
  }, [attempt]);
  if (!error && state?.sources.length) return <SourceBrowser {...state} onSignedOut={onSignedOut} />;
  return <CatalogShell section="Library" title="Browse" actions={
    <ActionLink className="justify-self-start" variant="secondary" href="/tools/extensions">Manage extensions</ActionLink>}>
    {error ? <div role="alert">{error} <Button onClick={() => { setError(''); setAttempt(attempt + 1); }}>Retry</Button></div>
      : !state ? <p role="status">Loading installed sources...</p>
      : !state.sources.length ? <section className="surface grid gap-3 p-5">
        <h2 className="m-0 text-lg font-semibold">No sources available</h2>
        <p className="m-0 text-muted">{!state.enabled ? 'Enable the repository manager in Tools to get started.'
          : state.installed ? 'Your installed packages have no supported browsing sources. Verification alone does not enable execution.'
          : 'Install a supported extension in Tools to browse its series.'}</p>
      </section> : null}
  </CatalogShell>;

}
function SourceBrowser({ sources, builtIn, onSignedOut }: SourceState & { onSignedOut: () => void }) {
  const [filterText, setFilterText] = useState('');
  const [filterLimit, setFilterLimit] = useState(8);
  const [filters, setFilters] = useState<Record<string, string>>({});
  const [pkg, setPkg] = useState('*');
  const [sourceId, setSourceId] = useState('*');
  const [language, setLanguage] = useState('*');
  const [columns, setColumns] = useState(defaultCoverColumns);
  const [query, setQuery] = useState('');
  const [rows, setRows] = useState<Row[]>([]);
  const [detail, setDetail] = useState<{ hit: Hit; source: BrowseOption }>();
  const [review, setReview] = useState(false);
  const [grid, setGrid] = useState(true);
  const opener = useRef<HTMLButtonElement | null>(null);
  function back() {
    setDetail(undefined); setReview(false);
    requestAnimationFrame(() => opener.current?.focus());
  }
  const [notice, setNotice] = useState('');
  const libraryPageSize = usePageSize();
  const cursors = useRef(new Map<BrowseOption, Cursor>());
  const [last, setLast] = useState({ mode: 'popular' as Mode, page: 1, text: '' });
  const active = useRef<AbortController | null>(null);
  useEffect(() => () => active.current?.abort(), []);
  useEffect(() => {
    active.current?.abort();
    cursors.current.clear();
    setRows([]);
  }, [libraryPageSize]);
  const key = (s: BrowseOption) => JSON.stringify([s.identity.package, s.identity.signer, s.identity.packageSha256]);
  const packages = Array.from(new Map(sources.map(s => [key(s), s.name])));
  const group = sources.filter(s => pkg === '*' || key(s) === pkg);
  const languages = [...new Set(group.flatMap(s => s.resultLanguages ?? [s.language]))].filter(lang => lang !== 'all');
  const languageOptions = [{ value: '*', label: 'All languages' }, ...languages.map(value => ({
    value, label: value === 'en' ? 'English' : value === 'fr' ? 'French' : value
  }))];
  const choices = group.filter(s => language !== '*' ? s.language === language || s.resultLanguages?.includes(language) :
    s.language === 'all' || !group.some(other => key(other) === key(s) && other.name === s.name && other.aggregate));
  const filtered = choices.filter(s => sourceId === '*' || s.identity.sourceId === sourceId);
  function sourceLabel(source: BrowseOption) {
    const peers = choices.filter(s => key(s) === key(source) && label(s) === label(source));
    return label(source) + (peers.length > 1 ? ' · Source ' + (peers.indexOf(source) + 1) : '');
  }
  const selected = pkg !== '*' && filtered.length === 1 ? filtered[0] : undefined;
  const searchFilters = selected?.searchFilters ?? (selected?.statusOptions?.length
    ? [{ key: 'status', label: 'Search status', any: 'Any publication status', values: selected.statusOptions }]
    : []);
  const unavailable = (['popular', 'latest', 'search'] as const)
    .filter(mode => !filtered.some(source => source.modes[mode]))
    .map(mode => mode[0]!.toUpperCase() + mode.slice(1));
  const [approved, setApproved] = useState<string[]>([]);
  const approvalKey = (s: BrowseOption) => s.approvalScope || JSON.stringify([key(s), s.identity.sourceId, s.language, s.catalogueGrant]);
  const grants = useRef(new Map<string, { approval: string; title: string }>());
  const [changing, setChanging] = useState(false);
  async function decide(source: BrowseOption, id: string, allow: boolean) {
    clearResults();
    if (source.approvalScope) {
      setChanging(true);
      try {
        const reply = await post<{ approval?: string }>('factory-approval', {
          identity: source.identity, scope: source.approvalScope, action: allow ? 'approve' : 'revoke',
          approval: grants.current.get(id)?.approval, query: allow ? query.trim() : undefined
        });
        if (allow && !reply.approval) throw new Error();
        if (reply.approval) grants.current.set(id, { approval: reply.approval, title: query.trim() });
        else grants.current.delete(id);
      } catch {
        setNotice('Could not confirm permission. Refresh Browse and try again.');
        return;
      } finally { setChanging(false); }
    }
    setApproved(values => allow ? [...values, id] : values.filter(value => value !== id));
  }
  const workers = Array.from(new Map(filtered.filter(s => s.isolated && s.executionNotice && (!s.ownerSearch || selected === s)).map(s => [approvalKey(s), s])));
  function available(mode: Mode) {
    return filtered.filter(s => s.modes[mode] &&
      (!s.ownerSearch || (selected === s && grants.current.get(approvalKey(s))?.title === query.trim())) && (!s.isolated || (s.executionNotice && approved.includes(approvalKey(s)))));
  }
  function clearResults() {
    active.current?.abort(); cursors.current.clear(); setRows([]); setNotice('');
  }
  function reset() {
    clearResults(); setApproved([]); setFilters({}); setFilterText(''); setFilterLimit(8);
  }
  function open(button: HTMLButtonElement, hit: Hit, source: BrowseOption) {
    opener.current = button; setDetail({ hit, source }); setNotice('');
  }
  function summary(hit: Hit, source: BrowseOption) {
    return <>{source.name} / {hit.language ?? source.language}{hit.linked && <strong className="block text-positive">Linked to library</strong>}</>;
  }

  // Keep provider boundaries independent from the Library page size. Never skip
  // the overflow from a batch, or advance a failed/cancelled provider cursor.
  async function fill(source: BrowseOption, page: number, signal: AbortSignal) {
    const cursor = cursors.current.get(source);
    if (!cursor || signal.aborted) return;
    const bounded = source.preview && source.twoPagePreview;
    const pageSize = bounded || source.approvalScope ? 20 : libraryPageSize;
    const end = page * pageSize;
    const start = end - pageSize;
    if (start < cursor.offset) {
      // Replay an older page from its provider batch. Keep only the identity
      // prefix so a batch straddling two pages cannot repeat earlier hits.
      const prior = Array.from(cursor.seen);
      cursor.next = prior[start]![1];
      cursor.seen = new Map(prior.slice(0, start));
      cursor.hits = [];
      cursor.offset = start;
      cursor.more = true;
    }
    // Keep the current and previous page plus the tail of the last provider batch.
    if (start - pageSize > cursor.offset) {
      cursor.hits.splice(0, start - pageSize - cursor.offset);
      cursor.offset = start - pageSize;
    }
    const boundary = end - cursor.offset;
    const update = (busy: boolean, failed = false) => {
      if (signal.aborted || cursors.current.get(source) !== cursor) return;
      const hits = cursor.hits.slice(start - cursor.offset, boundary);
      const paused = !busy && cursor.more && cursor.hits.length < boundary;
      const hasNext = cursor.hits.length > boundary || (cursor.more && cursor.hits.length >= boundary);
      setRows(current => current.map(row => row.source !== source ? row : {
        source, busy, paused, failed, page: !hits.length && busy ? undefined :
          { hits, status: failed && !hits.length ? 'Unavailable' : 'Success', hasNext }
      }));
    };
    // One bounded burst per action. A federated query shares three execution slots.
    let remaining = selected ? 20 : 4;
    while (cursor.more && cursor.hits.length < boundary && remaining-- > 0) {
      update(true);
      const batch = await post<Page>('browse', { identity: source.identity, ...cursor.query, catalogueGrant: source.catalogueGrant, approval: grants.current.get(approvalKey(source))?.approval,
        page: cursor.next }, signal).catch(() => undefined);
      if (signal.aborted || cursors.current.get(source) !== cursor) return;
      if (batch?.status !== 'Success') {
        if (source.approvalScope) setNotice('Search unavailable or approval expired. Uncheck and approve this source again.');
        update(false, true);
        return;
      }
      // Reject an inconsistent signed-source batch before changing the cursor.
      // Owner searches can finish with a short page, including no matches.
      if ((bounded || source.ownerSearch) && (batch.hits.length > pageSize ||
        ((bounded || batch.hasNext) && batch.hits.length !== pageSize) ||
        (bounded && cursor.next === 1 && !batch.hasNext) ||
        new Set(batch.hits.map(hit => hit.remoteId)).size !== batch.hits.length ||
        batch.hits.some(hit => !hit.remoteId || cursor.seen.has(hit.remoteId)))) {
        update(false, true);
        return;
      }
      for (const hit of batch.hits) {
        if (source.resultLanguages && language !== '*' && hit.language !== language) continue;
        if (cursor.seen.has(hit.remoteId)) continue;
        cursor.seen.set(hit.remoteId, cursor.next);
        cursor.hits.push(hit);
      }
      cursor.next++;
      cursor.more = batch.hasNext && cursor.next <= Math.min(source.maxPage ?? 10000, bounded || source.approvalScope ? 2 : 10000);
    }
    update(false);
  }
  function browse(mode: Mode, page = 1, text = mode === 'search' ? query.trim() : '', paging = false) {
    active.current?.abort();
    const controller = new AbortController();
    active.current = controller;
    const group = available(mode);
    if (!group.length || group.length > 24) return;
    if (!paging) {
      cursors.current.clear();
      for (const source of group) cursors.current.set(source, {
        next: 1, offset: 0, hits: [], seen: new Map(), more: true,
        query: { mode, query: text, ...(source.isolated ? { runIsolated: approved.includes(approvalKey(source)) } : {}),
          ...(mode === 'search' && (source.twoPagePreview || source.approvalScope) ? { status: source.statusOptions?.[0] }
            : mode === 'search' && selected && Object.keys(filters).length
              ? selected.searchFilters ? { filters } : { status: filters.status }
              : {}) }
      });
    }
    setRows(group.map(source => ({ source })));
    setLast({ mode, page, text });
    setNotice('');
    // The server admits one isolated worker. Keep other providers progressive
    // while sharing the existing three-request limit across this search.
    const pending = [...group];
    let workerBusy = false;
    async function load() {
      while (!controller.signal.aborted) {
        const index = pending.findIndex(source => !source.isolated || !workerBusy);
        if (index < 0) return;
        const source = pending.splice(index, 1)[0]!;
        if (source.isolated) workerBusy = true;
        try { await fill(source, page, controller.signal); }
        finally { if (source.isolated) workerBusy = false; }
      }
    }
    for (let i = 0; i < Math.min(3, group.length); i++) void load();
  }

  const matchingFilters = searchFilters.filter(f => f.label.toLowerCase().includes(filterText.trim().toLowerCase()));
  const activeCount = Object.keys(filters).length;
  const showFilters = !selected?.twoPagePreview && !selected?.approvalScope;
  return <section aria-label="Browse approved sources">
    <div hidden={!!detail}>
    <CatalogShell section="Library" title="Browse" actions={
      <ActionLink className="justify-self-start" variant="secondary" href="/tools/extensions">Manage extensions</ActionLink>}>
    <div className="grid min-w-0 gap-3">
      <InventoryHeading title="Discover series" view={grid ? 'covers' : 'series'} coverView
        columns={columns} onColumns={setColumns} onSignedOut={onSignedOut}
        options={[{ value: 'covers', label: 'Covers' }, { value: 'series', label: 'Series' }]}
        onChange={view => setGrid(view === 'covers')}>
          {(['popular', 'latest'] as const).map(mode => !!available(mode).length &&
            <Button key={mode} variant="secondary" aria-pressed={!!rows.length && last.mode === mode}
              disabled={available(mode).length > 24} onClick={() => browse(mode)}>{mode === 'popular' ? 'Popular' : 'Latest'}</Button>)}
      </InventoryHeading>
      <div className="flex min-w-0 flex-wrap items-end gap-3">
        <Select label="Extension" className="flex-[1_1_13rem]" value={pkg} onChange={value => {
          reset(); setPkg(value); setLanguage('*'); setSourceId('*');
        }} options={[{ value: '*', label: 'All extensions' }, ...packages.map(([value, name]) => ({ value, label: name }))]} />
        {pkg !== '*' && (languages.length > 1 || (languages.length > 0 && group.some(s => s.aggregate))) && <Select label="Language" className="flex-[1_1_10rem]"
          value={language} options={languageOptions} onChange={v => { reset(); setLanguage(v); setSourceId('*'); }} />}
        {pkg !== '*' && choices.length > 1 && <Select label="Source" className="flex-[1_1_13rem]" value={sourceId}
          onChange={v => { reset(); setSourceId(v); }} options={[{ value: '*', label: 'All sources' },
            ...choices.map(s => ({ value: s.identity.sourceId, label: sourceLabel(s) }))]} />}
        {(selected?.ownerSearch || !!available('search').length) && <form className="flex min-w-0 gap-2"
          onSubmit={e => { e.preventDefault(); if (query.trim()) browse('search'); }}>
          <CatalogSearch value={query} onChange={value => {
            if (selected?.ownerSearch && approved.includes(approvalKey(selected)) && !changing)
              void decide(selected, approvalKey(selected), false);
            setQuery(value);
          }} maxLength={256} />
          <Button type="submit" disabled={!query.trim() || !available('search').length || changing || available('search').length > 24}>Search</Button>
        </form>}
      </div>
      {pkg !== '*' && unavailable.length > 0 &&
        <p className="m-0 text-sm text-muted">Unavailable for this selection: {unavailable.join(', ')}</p>}
      {showFilters && searchFilters.length > 8 && <div className="flex flex-wrap items-center gap-2">
        <input type="search" aria-label="Find filters" placeholder="Find filters" className="min-w-0 rounded border bg-transparent p-2"
          value={filterText} onChange={e => { setFilterText(e.target.value); setFilterLimit(8); }} />
        <span className="text-sm text-muted" aria-live="polite">{matchingFilters.length} matching, {activeCount} of 24 selected</span>
        {activeCount > 0 && <Button onClick={() => { clearResults(); setFilters({}); }}>Reset filters</Button>}
      </div>}
      {showFilters && matchingFilters.slice(0, filterLimit).map(filter =>
        <Select key={filter.key} label={filter.label} className="sm:max-w-xs"
          disabled={activeCount >= 24 && !filters[filter.key]}
          value={filters[filter.key] ?? '*'} onChange={value => {
            clearResults();
            const next = { ...filters };
            if (value === '*') delete next[filter.key];
            else next[filter.key] = value;
            setFilters(next);
          }}
          options={[{ value: '*', label: filter.any }, ...filter.values.map(value => ({ value, label: value }))]} />)}
      {showFilters && matchingFilters.length > filterLimit &&
        <Button onClick={() => setFilterLimit(limit => limit + 8)}>Show more filters</Button>}
      {!selected && sources.length > 24 && <p>Choose one extension for actions with more than 24 sources.</p>}
      {!selected && filtered.some(s => s.ownerSearch) && <p className="text-sm text-muted">Select an extension and language to approve a native title search.</p>}
      {workers.map(([id, source]) => <label key={id} className="flex items-start gap-2 text-sm">
        <input type="checkbox" disabled={changing || (!!source.ownerSearch && !query.trim() && !approved.includes(id))} checked={approved.includes(id)}
          onChange={e => void decide(source, id, e.target.checked)} />
        {source.executionNotice}
        {source.ownerSearch && <span className="break-all">{query.trim() ? 'Title: ' + query.trim() : 'Enter a title first.'}</span>}
        {source.approvalScope && ' ' + source.language + ' - Two pages within five minutes. Uncheck to revoke. Check again for a new search.'}
      </label>)}
      {builtIn && (selected ? !selected.isolated : sources.some(s => !s.isolated)) && <p className="m-0 text-sm text-muted">The built-in MangaDex adapter sends searches to MangaDex for safe-rated titles. Covers use Library preview settings. Adapter requests do not execute an APK.</p>}
      {!rows.length && !selected?.ownerSearch && <p className="m-0 text-sm text-muted">Choose a view or search to discover series. Only reviewed additions appear in your library.</p>}
    {notice && <p role="status">{notice}</p>}
    {rows.map(({ source, page, busy, paused, failed }, i) => <div key={i} className="grid min-w-0 gap-2">
      <h3 className="m-0 break-all text-sm font-semibold">{sourceLabel(source)}</h3>
      {!page ? <CatalogMessage loading>Searching...</CatalogMessage> : page.status !== 'Success'
        ? <span role="status">Source unavailable</span> : <>
          {!page.hits.length && !paused && <CatalogMessage>No results</CatalogMessage>}
          {grid ? <SeriesGrid coverColumns={columns}>
            {page.hits.map(hit => <li key={hit.remoteId} className="min-w-0">
              <button type="button" aria-label={'View series ' + hit.title} onClick={e => open(e.currentTarget, hit, source)}
                className={coverCardStyle + ' w-full cursor-pointer text-start'}>
                <CoverCard cover={<Artwork hit={hit} />} title={hit.title} summary={summary(hit, source)} />
              </button>
            </li>)}
          </SeriesGrid> : <SeriesList>
            {page.hits.map(hit => <CatalogRow key={hit.remoteId} title={hit.title} summary={summary(hit, source)}
              cover={<div className="w-10"><Artwork hit={hit} /></div>} onOpen={e => open(e.currentTarget, hit, source)} />)}
          </SeriesList>}
          {selected && (last.page > 1 || page.hasNext) && <nav className="flex items-center justify-end gap-1" aria-label="Series pages">
            <PageStep disabled={last.page === 1} onClick={() => browse(last.mode, last.page - 1, last.text, true)} />
            <span className="px-2 text-sm">{last.page}</span>
            <PageStep next disabled={!page.hasNext || !!busy} onClick={() => browse(last.mode, last.page + 1, last.text, true)} />
          </nav>}
        </>}
      {busy && page && <p role="status">Loading more results…</p>}
      {paused && <Button variant="secondary" className="justify-self-start"
        onClick={() => void fill(source, last.page, active.current!.signal)}>
        {failed ? 'Retry source' : 'Load more results'}
      </Button>}
    </div>)}
    </div>
    </CatalogShell></div>
    {detail && <SourceDetail key={detail.hit.selection} {...detail} back={back} review={() => setReview(true)} />}
    {review && detail && <Review {...detail} onSignedOut={onSignedOut} close={() => setReview(false)} linked={(title, created) => {
      const cursor = cursors.current.get(detail.source);
      if (cursor) cursor.hits = cursor.hits.map(hit => hit.selection === detail.hit.selection ? { ...hit, linked: true } : hit);
      setRows(current => current.map(row => row.page ? { ...row, page: { ...row.page,
        hits: row.page.hits.map(h => h.selection === detail.hit.selection ? { ...h, linked: true } : h)
      } } : row));
      back(); setNotice(created ? 'Added ' + title + ' to Library' : 'Linked to ' + title);
    }} />}
  </section>;
}

function Artwork({ hit }: { hit: Hit }) {
  const cover = hit.metadata?.cover;
  return <LibraryCoverFrame><CoverImage src={cover?.startsWith('https://') ? cover : undefined}
    className="aspect-[2/3]" gridThumbnail /></LibraryCoverFrame>;
}

function SourceDetail({ hit, source, back, review }: { hit: Hit; source: BrowseOption; back: () => void;
  review: () => void }) {
  const info = hit.metadata;
  const [saved, setSaved] = useState<'closed' | 'checking' | 'open' | 'changed'>('closed');
  async function openSaved() {
    if (!hit.reviewed) return;
    setSaved('checking');
    try {
      const { package: pkg, sourceId, packageSha256 } = source.identity;
      const response = await fetch('/api/extensions/link/identity?' + new URLSearchParams({
        package: pkg, sourceId, remoteId: hit.remoteId, workId: hit.reviewed.workId
      }), { cache: 'no-store' });
      if (!response.ok) throw new Error();
      const current = await response.json();
      if (!current.identityMatches || current.decision !== hit.reviewed.decision ||
          current.installedRevision !== packageSha256 || current.language !== source.language) throw new Error();
      setSaved('open');
    } catch { setSaved('changed'); }
  }
  const heading = useRef<HTMLElement>(null);
  useEffect(() => { heading.current?.focus(); }, []);
  return <article ref={heading} tabIndex={-1} className="workspace-page" aria-label="Source series details">
    <Button className="justify-self-start" variant="ghost" icon={ArrowLeft} onClick={back}>Back to results</Button>
    <SeriesHero title={hit.title} section={source.name + ' / ' + (hit.language ?? source.language)}
      cover={<div className="w-24 sm:w-37"><Artwork hit={hit} /></div>}>
      <span className="text-sm text-muted">{[info?.year, info?.status, info?.originalLanguage].filter(Boolean).join(' / ')}</span>
      {source.ownerSearch ? <strong>{hit.linked ? 'Linked to library' : 'Read-only search result'}</strong>
        : source.preview && !hit.reviewable ? <strong>Qualification preview only</strong>
        : hit.linked ? <strong className="text-positive">Linked to library</strong>
        : <div className="action-row"><Button icon={Link2} onClick={review}>Link to library</Button></div>}
    </SeriesHero>
    {hit.reviewed && hit.linked && <div>
      <Button disabled={saved === 'checking'} onClick={() => saved === 'open' ? setSaved('closed') : void openSaved()}>
        {saved === 'open' ? 'Hide Library sources' : 'View Library sources'}
      </Button>
      {saved === 'changed' && <p role="alert">Could not confirm this Library link. Refresh results and try again.</p>}
      {saved === 'open' && <Suspense fallback={<p>Loading saved links.</p>}><SavedSources work={hit.reviewed.workId}
        preferred={{ package: source.identity.package, sourceId: source.identity.sourceId, remoteId: hit.remoteId }} /></Suspense>}
    </div>}
    {info?.description && <p className="m-0 max-w-prose whitespace-pre-line wrap-anywhere">{info.description}</p>}
    {((source.isolated && source.directReading) || hit.readerReview) && <Suspense fallback={<p>Loading reader…</p>}>
      <DirectChapters reviewOnly={hit.readerReview} key={hit.selection} request={(chapter, signal) =>
        post('direct', { selection: hit.selection, chapter }, signal)} />
    </Suspense>}
    <details className="break-all text-sm text-muted"><summary>Source information</summary>
      {label(source)}<br />{source.identity.package}<br />Source ID {source.identity.sourceId}<br />{hit.remoteId}</details>
  </article>;
}

function Review({ source, hit, close, linked, onSignedOut }: {
  source: BrowseOption; hit: Hit; close: () => void; onSignedOut: () => void;
  linked: (title: string, created?: boolean) => void;
}) {
  const [matches, setMatches] = useState<SavedSeriesMatch[]>();
  const [saveCover, setSaveCover] = useState(true);
  const [choice, select] = useState<SavedSeriesMatch>();
  const [draft, edit] = useState<Metadata>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const selection = hit.selection;
  async function find(query: string, signal: AbortSignal, automatic = false) {
    const found = await post<Target[]>('review', { selection, query, automatic }, signal);
    const items = found.map(t => ({ id: t.workId, title: t.title, kind: t.kind ?? 'manga',
      preferred: t.preferred, alternateTitles: [], providerLinks: [] }));
    return { items, total: items.length };
  }
  useEffect(() => {
    const controller = new AbortController();
    void find(hit.title.slice(0, 256), controller.signal, true)
      .then(page => { if (!controller.signal.aborted) setMatches(page.items); })
      .catch(reason => { if (!controller.signal.aborted) setError(reason.message); });
    return () => controller.abort();
  }, [selection, hit.title]);
  const initial: Metadata = { title: hit.title, kind: 'manga', alternateTitle: null, alternateTitles: [],
    summary: hit.metadata?.description ?? null, status: hit.metadata?.status ?? null,
    totalChapters: null, totalVolumes: null, providerDetails: null, tags: [] };
  const context = {
    rootId: '', seriesKey: selection, title: hit.title, onSignedOut, onChange: close,
    remote: { search: find, select, edit, save: async (edited: object) => {
      const saved = await post<Target>('series', { selection, confirmNew: true, edited, saveSourceCover: !!hit.metadata?.cover && saveCover });
      linked(saved.title, true);
    } }
  };
  async function link() {
    if (!choice || busy) return;
    setBusy(true);
    try {
      await post('link', { selection, workId: choice.id });
      linked(choice.title);
    } catch (reason) { setError((reason as Error).message); setBusy(false); }
  }
  if (draft) {
    const origin = { source: label(source) };
    const reviewOrigins = Object.fromEntries((['title', 'summary', 'status'] as const)
      .filter(field => draft[field] && draft[field] === initial[field]).map(field => [field, origin]));
    return <MetadataDraftDialog {...context} metadata={draft} reviewOrigins={reviewOrigins} onClose={() => edit(undefined)} />;
  }
  return <Modal title="Link to library" wide onClose={() => { if (!busy) close(); }}>
    <div className="grid min-w-0 gap-3">
      <div className="action-row">
        <strong className="min-w-0 grow wrap-anywhere">{hit.title}</strong>
        <MetadataSearchAction {...context} initialLibraryMatches={matches} disabled={busy} iconOnly />
        <Button icon={Pencil} variant="secondary" disabled={busy || !matches} onClick={() => edit(initial)}>Review new series</Button>
      </div>
      {hit.metadata?.cover && <label className="flex items-center gap-2 text-sm">
        <input type="checkbox" checked={saveCover} onChange={event => setSaveCover(event.target.checked)} />
        Download and save the source cover for a new series
      </label>}
      <details className="break-all text-sm text-muted"><summary>{label(source)}</summary>
        {source.identity.package}<br />Source ID {source.identity.sourceId}<br />{source.identity.signer}<br />{source.identity.packageSha256}<br />{hit.remoteId}</details>
      {!matches && !error && <CatalogMessage loading>Checking Library matches...</CatalogMessage>}
      {matches?.length === 0 && <CatalogMessage>No existing match found. Search before creating a new series.</CatalogMessage>}
      {!!matches?.length && <SavedSeriesRows label="Existing Library matches" matches={matches} actions={item =>
        <Button variant="secondary" disabled={busy} onClick={() => select(item)}>
          {item.preferred ? 'Review suggested match' : 'Review attachment'}</Button>} />}
      {choice && <strong className="wrap-anywhere">Link this source to {choice.title}?</strong>}
      <p className="text-sm text-muted">Linking preserves existing files, metadata and reading positions.</p>
      {error && <p role="alert">{error}</p>}
    </div>
    <ModalFooter>
      <Button variant="secondary" disabled={busy} onClick={close}>Cancel</Button>
      <Button disabled={!choice || busy} onClick={link}>Confirm link</Button>
    </ModalFooter>
  </Modal>;
}
