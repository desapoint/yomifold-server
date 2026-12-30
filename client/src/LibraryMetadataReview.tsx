import { ArrowLeft, ChevronDown, RefreshCw, RotateCcw, Search } from 'lucide-react';
import { memo, useCallback, useEffect, useEffectEvent, useMemo, useRef, useState, type ReactNode } from 'react';
import { csrfFetch, metadataProviderRoutes } from './api';
import { SelectionCheckbox } from './InventorySelection';
import { ROOTS_URL } from './library';
import { CoverImage, CoverPreview } from './SeriesCover';
import { MetadataResultCard, ProviderSearchForm, ProviderSearchProgress, searchProviders, useProviderSearchSession } from './MetadataSearch';
import type { MetadataCandidate, MetadataSearchSettings, ProviderReference } from './MetadataSearch';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter, ProgressBar } from './ui';
import { creditSourceName } from './SeriesStaffFields';
import { providerHasFeature } from './providerPresentation';
import { Select } from './Select';
import type { CreditOrigin, StaffCredit } from './SeriesStaffFields';

type Mode = 'missing' | 'all';
type Source = { id: string; label: string; description: string; canLink: boolean; canRefresh: boolean };
type Column = Pick<Source, 'id' | 'label' | 'canRefresh'>;
type Artwork = { thumbnail: string; large?: string; width?: number; height?: number; localFile?: string; selection?: string };
type Value = { text: string | null; origin: CreditOrigin; artwork?: Artwork; staff?: StaffCredit[] };
export type Field = { key: string; label: string; current: Value; candidates: Record<string, Value>; recommended: string; needsReview: boolean };
type Match = { provider: string; id: string; title: string; artwork?: Artwork; pending: boolean };
type Row = { seriesKey: string; title?: string; status: 'skipped' | 'failed' | 'ready' | 'unchanged' | 'updated'; fields: Field[];
  links?: Match[]; message?: string;
  fieldsUpdated: number; fieldsHeld: number; linksUpdated: number };
type Batch = { id: string; mode: Mode; state: 'checking' | 'ready' | 'applying' | 'complete' | 'failed'; total: number;
  sources: Source[]; matchSources: Source[]; rows: Row[]; error?: string;
  progress?: { stage: 'scan' | 'match' | 'source' | 'apply'; processed: number; total: number } };
type Choices = Record<string, Record<string, string>>;
type FieldSelection = { row: Row; field: Field };
const currentValue = 'current';

function selectedSource(choices: Choices, row: Row, field: Field) {
  return choices[row.seriesKey]?.[field.key] ?? field.recommended;
}

export function MetadataRefreshAction({ rootId, keys, visible, onSignedOut, onChanged, action, onClose, initialReviewId }: {
  rootId: string; keys: string[]; visible: boolean; onSignedOut: () => void; onChanged: () => void;
  action?: (button: ReactNode) => ReactNode; onClose?: () => void; initialReviewId?: string;
}) {
  const url = `${ROOTS_URL}/${rootId}/metadata-refresh`;
  const [batch, setBatch] = useState<Batch | null>(null);
  const [sources, setSources] = useState<Source[] | null>(null);
  const [allowed, setAllowed] = useState<string[]>([]);
  const [lead, setLead] = useState('');
  const [includeArtwork, setIncludeArtwork] = useState(false);
  const [unattended, setUnattended] = useState(false);
  const [refreshProviders, setRefreshProviders] = useState(false);
  const [open, setOpen] = useState(!action);
  const [reviewId, setReviewId] = useState<string | null>(initialReviewId ?? null);
  const [sending, setSending] = useState(false);
  const [error, setError] = useState('');
  const [choices, setChoices] = useState<Choices>({});
  const [reviewOnly, setReviewOnly] = useState(false);
  const readyStart = useRef<{url: string; id: string} | null>(null);
  const notify = useToast();
  const active = batch?.state === 'checking' || batch?.state === 'applying';
  const review = batch && batch.id === reviewId ? batch : null;
  const reviewing = review?.state === 'ready';
  const complete = review?.state === 'complete' || review?.state === 'failed';
  const pending = useMemo(() => reviewing ? review.rows.flatMap(row => {
    const fields = Object.fromEntries(row.fields.flatMap(field => {
      const source = selectedSource(choices, row, field);
      return source !== currentValue && field.candidates[source] ? [[field.key, source]] : [];
    }));
    const link = !!row.links?.some(match => match.pending);
    return Object.keys(fields).length || link ? [{seriesKey: row.seriesKey, fields, link}] : [];
  }) : [], [review, reviewing, choices]);
  const fieldCount = pending.reduce((sum, row) => sum + Object.keys(row.fields).length, 0);
  const linkCount = reviewing ? review.rows.reduce((sum, row) => sum + (row.links?.filter(match => match.pending).length ?? 0), 0) : 0;
  const refreshDone = useEffectEvent((status: Batch) => {
    const updated = status.rows.filter(row => row.status === 'updated').length;
    if (updated) onChanged();
    if (status.state === 'failed' || status.rows.some(row => row.status === 'failed'))
      notify('error', `${updated.toLocaleString()} series updated. See the review for errors.`);
    else if (updated) notify('success', `Updated metadata for ${updated.toLocaleString()} series.`);
  });

  useEffect(() => {
    if ((!visible && !active && !open) || sending) return;
    // The start response already supplied this review. Later opens still fetch status.
    const started = readyStart.current;
    readyStart.current = null;
    if (started?.url === url && started.id === batch?.id) return;
    const request = new AbortController();
    let timer: number | undefined;
    async function poll() {
      try {
        const response = await fetch(url, { signal: request.signal, cache: 'no-store' });
        if (response.status === 401) return onSignedOut();
        if (!response.ok) throw new Error();
        const status = response.status === 204 ? null : await response.json() as Batch;
        if (request.signal.aborted) return;
        if (status?.id !== batch?.id) setChoices({});
        setBatch(status);
        if (active && status?.id === batch?.id && (status?.state === 'complete' || status?.state === 'failed')) refreshDone(status);
        if (status?.state === 'checking' || status?.state === 'applying') {
          timer = window.setTimeout(poll, 1000);
        }
      } catch {
        if (!request.signal.aborted) timer = window.setTimeout(poll, 3000);
      }
    }
    void poll();
    return () => { request.abort(); window.clearTimeout(timer); };
  }, [url, visible, active, batch?.id, batch?.state, open, sending, onSignedOut]);

  useEffect(() => {
    if (!open || review || sources !== null) return;
    const request = new AbortController();
    void Promise.all([
      fetch(`${url}/sources`, { signal: request.signal }),
      fetch(metadataProviderRoutes.settings, { signal: request.signal, cache: 'no-store' }),
    ]).then(async ([response, preferenceResponse]) => {
      if (request.signal.aborted) return;
      if (response.status === 401 || preferenceResponse.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const [available, preferences] = await Promise.all([
        response.json() as Promise<Source[]>,
        preferenceResponse.ok ? preferenceResponse.json() as Promise<MetadataSearchSettings> : null,
      ]);
      if (!request.signal.aborted) {
        const enabled = preferences?.providers.filter(provider => provider.enabled) ?? [];
        const ranked = enabled.flatMap(provider => available.filter(source => source.id === provider.id));
        const combined = available.filter(source => source.id === 'combined');
        setSources(preferences ? [...combined, ...ranked] : available);
        setAllowed(preferences ? (preferences.mode === 'combined' ? [...combined, ...ranked] : ranked.slice(0, 1)).map(source => source.id)
          : available.slice(0, 1).map(source => source.id));
      }
    }).catch(() => { if (!request.signal.aborted) setError('Could not load metadata sources.'); });
    return () => request.abort();
  }, [open, review, sources, url, onSignedOut]);

  const send = useCallback(async (path: string, data: object, target?: {key: string; source: string}, refreshedSource?: string) => {
    setSending(true);
    setError('');
    try {
      const response = await csrfFetch(url + path, { method: 'POST',
        headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(data) });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const issue = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(issue?.message ?? 'Could not update library metadata.');
      }
      const next = await response.json() as Batch;
      if (target) setChoices(previous => ({...previous, [target.key]: Object.fromEntries(
        Object.entries(previous[target.key] ?? {}).filter(([, source]) => source !== target.source && source !== 'combined'))}));
      if (refreshedSource) setChoices(previous => Object.fromEntries(Object.entries(previous).map(([key, fields]) =>
        [key, Object.fromEntries(Object.entries(fields).filter(([, source]) => source !== refreshedSource))])));
      if (!path) {
        if (next.state === 'ready') readyStart.current = {url, id: next.id};
        setChoices({});
        setReviewOnly(false);
      }
      setBatch(next);
      setReviewId(next.id);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not update library metadata.');
    } finally {
      setSending(false);
    }
  }, [url, onSignedOut]);
  const matchProvider = useCallback((row: Row, reference: ProviderReference) => {
    if (reviewId) void send(`/${reviewId}/series/${row.seriesKey}/match`, reference, {key: row.seriesKey, source: reference.provider});
  }, [reviewId, send]);

  function show() {
    setReviewId(null);
    setSources(null);
    setAllowed([]);
    setLead('');
    setIncludeArtwork(false);
    setUnattended(false);
    setRefreshProviders(false);
    setChoices({});
    setReviewOnly(false);
    setError('');
    setOpen(true);
  }

  function close() {
    if (sending || batch?.state === 'applying' && !action) return;
    setOpen(false);
    onClose?.();
  }

  function start(mode: Mode) { void send('', {mode, sources: allowed, seriesKeys: keys, includeArtwork, unattended, refreshProviders,
    waitForReview: keys.length === 1,
    lead: allowed.includes('combined') && lead && (allowed.length === 1 || allowed.includes(lead)) ? lead : null}); }
  const reviewCount = review?.rows.flatMap(row => row.fields).filter(field => field.needsReview).length ?? 0;
  const allowStart = !sending && !active && keys.length > 0 && sources?.some(source => allowed.includes(source.id));
  const finished = batch?.state === 'complete' || batch?.state === 'failed';

  return <>
    {action?.(<Button variant="secondary" icon={RefreshCw} disabled={!keys.length && !batch} onClick={show}>
      {active ? 'Metadata update in progress' : 'Update metadata'}
    </Button>)}
    {open && <Modal title={complete ? 'Metadata update results' : 'Update series metadata'} wide
      className={reviewing ? 'w-[min(76rem,calc(100%-2rem))]' : undefined}
      bodyClassName={reviewing ? 'flex flex-col' : undefined} scrollBody={!reviewing} onClose={close}>
      {(error || review?.error) && <p role="alert" className="my-1 shrink-0 text-sm text-danger">{error || review?.error}</p>}
      {!review ? <fieldset className="m-0 grid min-w-0 gap-2 border-0 p-0">
        <legend className="mb-2 font-semibold">Metadata sources <span className="ms-2 text-sm font-normal text-muted">{keys.length} selected series</span></legend>
        {!sources && !error && <p role="status" className="m-0 text-sm text-muted">Loading sources…</p>}
        <div className="grid min-w-0 gap-2 sm:grid-cols-2">
        {sources?.map(source => <SelectionCheckbox key={source.id} label={source.label} checked={allowed.includes(source.id)} showLabel
          onChange={() => setAllowed(ids => ids.includes(source.id) ? ids.filter(id => id !== source.id) :
            [...ids, source.id])}
          className="grid min-h-12 grid-cols-[auto_minmax(0,1fr)] items-center gap-x-3 gap-y-0.5 rounded-lg border border-line bg-inset px-3 py-2 hover:border-control">
          <span className="col-start-2 text-xs text-muted">{source.description}</span>
        </SelectionCheckbox>)}
        </div>
        {allowed.includes('combined') && <Select label="Lead provider" value={lead && (allowed.length === 1 || allowed.includes(lead)) ? lead : 'priority'} onChange={value => setLead(value === 'priority' ? '' : value)}
          options={[{ value: 'priority', label: 'Settings priority' }, ...(sources ?? []).filter(source => source.id !== 'combined' && (allowed.length === 1 || allowed.includes(source.id)))
            .map(source => ({ value: source.id, label: source.label }))]} />}
        <div className="mt-2 grid gap-2 rounded-xl border border-line bg-inset p-3 sm:grid-cols-2">
          <SelectionCheckbox label="Include cover artwork" checked={includeArtwork} showLabel onChange={() => setIncludeArtwork(value => !value)} />
          <SelectionCheckbox label="Run unattended" checked={unattended} showLabel onChange={() => setUnattended(value => !value)} />
          <SelectionCheckbox label="Fetch live provider results" checked={refreshProviders} showLabel onChange={() => setRefreshProviders(value => !value)}
            className="grid min-h-11 grid-cols-[auto_minmax(0,1fr)] items-center gap-x-2 gap-y-0.5 sm:col-span-2">
            <span className="col-start-2 text-xs text-muted">Fetch fresh listings when cached results are available.</span>
          </SelectionCheckbox>
          <p className="m-0 text-xs text-muted sm:col-span-2">
            {unattended ? 'Apply recommended updates automatically and leave conflicting or protected values for review later.' :
              'Compare proposed updates and choose which changes to apply.'}
          </p>
        </div>
        {batch && (active || finished) && <Button variant="ghost" className="mt-1 justify-self-start" onClick={() => setReviewId(batch.id)}>
          {active ? 'View running update' : 'View last results'}
        </Button>}
      </fieldset> : reviewing ?
        <MetadataComparison key={review.id} batch={review} choices={choices} onChoose={setChoices}
          fieldCount={fieldCount} linkCount={linkCount} reviewCount={reviewCount}
          reviewOnly={reviewOnly} onToggleReview={() => setReviewOnly(value => !value)} locked={sending} onSignedOut={onSignedOut}
          onRefresh={source => void send(`/${review.id}/sources/${source}/refresh`, {}, undefined, source)}
          onMatch={matchProvider} />
        : complete ? <MetadataResults batch={review} /> : <MetadataProgress batch={review} />}
      <ModalFooter>
        <Button variant="ghost" disabled={sending || batch?.state === 'applying' && !action} onClick={close}>Close</Button>
        {!review ? <>
          <Button variant="secondary" disabled={!allowStart} onClick={() => start('all')}>Refresh all</Button>
          <Button disabled={!allowStart} onClick={() => start('missing')}>Fill in missing</Button>
        </> : !active && <>
          <Button variant="secondary" icon={ArrowLeft} disabled={!keys.length || sending} onClick={() => { setError(''); setReviewId(null); }}>Sources</Button>
          {reviewing && <Button disabled={sending || pending.length === 0}
            onClick={() => void send(`/${review.id}/apply`, {selections: pending})}>Apply updates</Button>}
        </>}
      </ModalFooter>
    </Modal>}
  </>;
}

function MetadataProgress({ batch }: { batch: Batch }) {
  const progress = batch.progress;
  const message = !progress ? 'Starting update…' : progress.stage === 'match' ? 'Refreshing match…'
    : `${{ scan: 'Checked', apply: 'Processed', source: 'Refreshed' }[progress.stage]} ${progress.processed.toLocaleString()} of ${progress.total.toLocaleString()} ${progress.stage === 'apply' ? 'updates' : 'series'}…`;
  return <div className="grid gap-2 py-4">
    <p role="status" className="m-0 text-sm text-muted">{message}</p>
    <ProgressBar aria-label="Metadata update progress" variant="striped" animated
      value={progress?.stage !== 'match' && progress?.total ? progress.processed : undefined} max={progress?.total || 1} />
  </div>;
}

function MetadataResults({ batch }: { batch: Batch }) {
  const counts = { updated: 0, unchanged: 0, skipped: 0, failed: 0 };
  let fields = 0;
  let held = 0;
  let links = 0;
  for (const row of batch.rows) {
    if (row.status !== 'ready') counts[row.status]++;
    fields += row.fieldsUpdated;
    held += row.fieldsHeld;
    links += row.linksUpdated;
  }
  const unprocessed = batch.total - Object.values(counts).reduce((sum, count) => sum + count, 0);
  const stats = [
    { label: 'Updated', count: counts.updated }, { label: 'Unchanged', count: counts.unchanged },
    { label: 'Missed', count: counts.skipped }, { label: 'Failed', count: counts.failed },
  ];
  const details = batch.rows.filter(row => row.message || row.fieldsHeld > 0);
  return <div className="grid gap-3">
    <dl className="m-0 grid grid-cols-2 gap-2 sm:grid-cols-4" aria-label="Series results">
      {stats.map(({label, count}) => <div key={label} className="grid gap-0.5 rounded-lg border border-line bg-inset px-3 py-2">
        <dt className="text-sm text-muted">{label}</dt><dd className="m-0 text-lg font-semibold tabular-nums">{count.toLocaleString()}</dd>
      </div>)}
    </dl>
    <p role="status" className="m-0 text-sm text-muted">
      {fields.toLocaleString()} {fields === 1 ? 'field' : 'fields'} updated
      {links > 0 && ` · ${links.toLocaleString()} ${links === 1 ? 'link' : 'links'} updated`}
      {held > 0 && ` · ${held.toLocaleString()} ${held === 1 ? 'field' : 'fields'} held for review`}
      {unprocessed > 0 && ` · ${unprocessed.toLocaleString()} series left unprocessed`}
    </p>
    {batch.state === 'failed' && <p role="alert" className="m-0 text-sm text-danger">The update stopped before finishing.</p>}
    {details.length > 0 && <details className="rounded-lg border border-line bg-inset p-3">
      <summary className="cursor-pointer text-sm font-semibold">Result details ({details.length.toLocaleString()})</summary>
      <ul className="m-0 mt-2 grid list-none gap-2 p-0 text-sm">
        {details.map(row => <li key={row.seriesKey} className="grid gap-0.5 wrap-anywhere">
          <strong>{row.title ?? 'Series unavailable'}</strong>
          {row.message && <span className={row.status === 'failed' ? 'text-danger' : 'text-muted'}>{row.message}</span>}
          {row.fieldsHeld > 0 && <span className="text-muted">{row.fieldsHeld.toLocaleString()} {row.fieldsHeld === 1 ? 'field' : 'fields'} held for review</span>}
        </li>)}
      </ul>
    </details>}
  </div>;
}

function MetadataComparison({ batch, choices, onChoose, fieldCount, linkCount, reviewCount, reviewOnly, onToggleReview, locked, onSignedOut, onMatch, onRefresh }: {
  batch: Batch; choices: Choices; onChoose: (update: (previous: Choices) => Choices) => void;
  fieldCount: number; linkCount: number; reviewCount: number; reviewOnly: boolean; onToggleReview: () => void;
  locked: boolean; onSignedOut: () => void; onMatch: (row: Row, reference: ProviderReference) => void;
  onRefresh: (source: string) => void;
}) {
  const [expanded, setExpanded] = useState<{ title: string; value: Value } | null>(null);
  const [page, setPage] = useState(0);
  const [matchSearch, setMatchSearch] = useState<{ row: Row; source: Source }>();
  const scrollArea = useRef<HTMLDivElement>(null);
  const columns = useMemo<Column[]>(() => [{id: currentValue, label: 'Current value', canRefresh: false}, ...batch.sources], [batch.sources]);
  const rows = reviewOnly ? batch.rows.filter(row => row.links?.some(match => match.pending) || row.fields.some(field => field.needsReview)) : batch.rows;
  const fieldsFor = (row: Row) => reviewOnly ? row.fields.filter(field => field.needsReview) : row.fields;
  const visible = rows.flatMap(row => fieldsFor(row).map(field => ({row, field})));
  const pageSize = 12;
  const lastPage = Math.max(0, Math.ceil(rows.length / pageSize) - 1);
  const pageNumber = Math.min(page, lastPage);
  function toggleReview() {
    setPage(0);
    setExpanded(null);
    setMatchSearch(undefined);
    scrollArea.current?.scrollTo(0, 0);
    onToggleReview();
  }

  const choose = useCallback((source: string, updates: FieldSelection[], clear = false) => {
    onChoose(previous => {
      const next = {...previous};
      for (const {row, field} of updates) {
        next[row.seriesKey] = {...next[row.seriesKey], [field.key]: clear ? currentValue : source};
      }
      return next;
    });
  }, [onChoose]);

  return <>
    <div className="mb-2 flex shrink-0 flex-wrap items-center justify-between gap-2">
      <p role="status" className="m-0 text-sm text-muted">{batch.rows.length} series · {fieldCount} field {fieldCount === 1 ? 'change' : 'changes'}
        {linkCount > 0 && ` · ${linkCount} pending ${linkCount === 1 ? 'link' : 'links'}`}</p>
      {reviewCount > 0 && <Button size="compact" variant={reviewOnly ? 'secondary' : 'ghost'}
        aria-pressed={reviewOnly} onClick={toggleReview}>Needs review ({reviewCount})</Button>}
    </div>
    {lastPage > 0 && <nav aria-label="Metadata review pages" className="mb-2 flex shrink-0 flex-wrap items-center justify-end gap-2 text-sm">
      <span className="mr-auto text-muted">{pageNumber * pageSize + 1}–{Math.min((pageNumber + 1) * pageSize, rows.length)} of {rows.length} series</span>
      <Button size="compact" variant="secondary" disabled={pageNumber === 0} onClick={() => setPage(pageNumber - 1)}>Previous</Button>
      <Button size="compact" variant="secondary" disabled={pageNumber === lastPage} onClick={() => setPage(pageNumber + 1)}>Next</Button>
    </nav>}
    <div ref={scrollArea} className="metadata-comparison-scrollbar min-h-0 max-w-full flex-auto contain-paint overflow-scroll overscroll-contain rounded-lg border border-line"
      tabIndex={0} role="region" aria-label="Metadata comparison table">
      <table className="w-full table-fixed border-separate border-spacing-0 text-sm" style={{minWidth: `${9 + columns.length * 14}rem`}}>
        <colgroup><col className="w-36" />{columns.map(column => <col key={column.id} className="w-56" />)}</colgroup>
        <thead className="sticky top-0 z-3 bg-elevated text-start">
          <tr>
            <th scope="col" className="sticky start-0 z-2 w-36 border-e border-b border-line bg-elevated px-3 py-2 text-start">Field</th>
            {columns.map(column => {
              const eligible = visible.filter(({field}) => column.id === currentValue || field.candidates[column.id]);
              const selected = eligible.filter(({row, field}) => selectedSource(choices, row, field) === column.id).length;
              const all = selected > 0 && selected === eligible.length;
              return <th key={column.id} scope="col" className="border-b border-s border-line px-2 text-start">
                <div className="flex items-center justify-between gap-1">
                  <SelectionCheckbox label={column.label} showLabel checked={all ? true : selected ? 'mixed' : false}
                    disabled={locked || eligible.length === 0} onChange={() => choose(column.id, eligible, all && column.id !== currentValue)} />
                  {column.canRefresh && <Button variant="ghost" size="icon" icon={RefreshCw} disabled={locked}
                    aria-label={`Refresh ${column.label} results`} title={`Refresh ${column.label} results`}
                    onClick={() => onRefresh(column.id)} />}
                </div>
              </th>;
            })}
          </tr>
        </thead>
        {rows.slice(pageNumber * pageSize, (pageNumber + 1) * pageSize).map(row => <tbody key={row.seriesKey}>
          <MetadataSeriesHeading row={row} columns={columns} matchSources={batch.matchSources}
            locked={locked} onSearch={setMatchSearch} onMatch={onMatch} />
          {fieldsFor(row).map(field => <MetadataFieldRow key={field.key} row={row} field={field}
            source={selectedSource(choices, row, field)} columns={columns} sources={batch.sources} locked={locked}
            onChoose={choose} onExpand={setExpanded} />)}
        </tbody>)}
      </table>
    </div>
    {matchSearch && <ReviewProviderMatch {...matchSearch} locked={locked} onSignedOut={onSignedOut}
      onClose={() => setMatchSearch(undefined)} onPick={reference => {
        onMatch(matchSearch.row, reference);
        setMatchSearch(undefined);
      }} />}
    {expanded && <Modal title={expanded.title} onClose={() => setExpanded(null)}>
      {expanded.value.staff?.length ? <ul className="m-0 grid gap-2 ps-4">
        {expanded.value.staff.map((credit, index) => <li key={index}>{credit.name}{credit.role ? ` (${credit.role})` : ''}
          <ValueOrigin origin={credit.origin} sources={batch.sources} /></li>)}
      </ul> : expanded.value.origin.items?.length ? <ul className="m-0 grid gap-2 ps-4">
        {expanded.value.origin.items.map(item => <li key={item.value}>{item.value}
          <ValueOrigin origin={{ source: 'combined', sources: item.sources }} sources={batch.sources} /></li>)}
      </ul> : <p className="m-0 whitespace-pre-wrap wrap-anywhere">{expanded.value.text}</p>}
      <ValueOrigin origin={expanded.value.origin} sources={batch.sources} />
    </Modal>}
  </>;
}

const MetadataSeriesHeading = memo(function MetadataSeriesHeading({ row, columns, matchSources, locked, onSearch, onMatch }: {
  row: Row; columns: Column[]; matchSources: Source[]; locked: boolean;
  onSearch: (target: {row: Row; source: Source}) => void; onMatch: (row: Row, reference: ProviderReference) => void;
}) {
  function matchingSources(column: string) {
    if (column === 'combined' && columns.length === 2) return matchSources;
    return matchSources.filter(source => source.id === column);
  }

  return <tr className="bg-nav-active/75">
    <th scope="rowgroup" className="sticky start-0 z-1 border-e border-b border-line bg-nav-active px-3 py-2 text-start align-top">
      <strong className="wrap-anywhere">{row.title ?? 'Series unavailable'}</strong>
      <span className="block text-xs font-normal text-muted" role={row.status === 'failed' ? 'status' : undefined}>
        {row.message ?? (row.fields.length ? `${row.fields.length} fields to compare` : 'No field differences')}
      </span>
    </th>
    {columns.map(column => <td key={column.id} className="border-b border-s border-line px-2 py-1.5 align-top">
      {row.links && <div className="grid gap-1">
        {matchingSources(column.id).map(source => {
          const match = row.links?.find(item => item.provider === source.id);
          return <div key={source.id} className="flex gap-1">
            <Button variant="secondary" className="min-w-0 flex-1 justify-start gap-2 px-2 text-start" disabled={locked}
              aria-label={`Find ${source.label} match for ${row.title ?? 'series'}`} onClick={() => onSearch({row, source})}>
              {match ? <CoverImage src={match.artwork?.thumbnail} fallbackSrc={match.artwork?.large} className="h-9 w-6 shrink-0 rounded" />
                : <Search className="size-4 shrink-0 text-muted" aria-hidden="true" />}
              <span className="grid min-w-0 flex-1 text-xs">
                <span className="truncate">{match?.title ?? 'Find match'}</span>
                <span className="truncate font-normal text-muted">{match?.pending ? `${source.label} · Link on apply`
                  : match ? `Linked to ${source.label}` : source.label}</span>
              </span>
              {match && <ChevronDown className="size-4 shrink-0 text-muted" aria-hidden="true" />}
            </Button>
            {match?.pending && <Button icon={RotateCcw} variant="ghost" size="icon"
              aria-label={`Undo ${source.label} match for ${row.title}`} title="Undo match change" disabled={locked}
              onClick={() => onMatch(row, {provider: source.id, id: null})} />}
          </div>;
        })}
      </div>}
    </td>)}
  </tr>;
});

export function ExtensionFieldReview({ fields, title, provider, locked, apply, cancel }: {
  fields: Field[]; title: string; provider: string; locked: boolean;
  apply: (keys: string[]) => void; cancel: () => void;
}) {
  const [keys, select] = useState<string[]>([]);
  const [expanded, expand] = useState<{ title: string; value: Value }>();
  const columns = [{ id: currentValue, label: 'Current', canRefresh: false }, { id: 'extension', label: provider, canRefresh: true }];
  const row: Row = { seriesKey: '', title, status: 'ready', fields, fieldsHeld: 0, fieldsUpdated: 0, linksUpdated: 0 };
  return <div className="grid min-w-0 gap-3">
    {!fields.length ? <p>No changes to synopsis or status.</p> : <>
      <p>Choose fields to update for {title}. Other values stay unchanged.</p>
      <div className="overflow-x-auto"><table className="w-full text-sm">
        <thead><tr><th>Field</th>{columns.map(c => <th key={c.id}>{c.label}</th>)}</tr></thead>
        <tbody>{fields.map(field => <MetadataFieldRow key={field.key} row={row} field={field} sources={[]}
          columns={columns} locked={locked} source={keys.includes(field.key) ? 'extension' : currentValue}
          onChoose={id => select(list => id === currentValue ? list.filter(k => k !== field.key)
            : [...new Set([...list, field.key])])} onExpand={expand} />)}</tbody>
      </table></div>
      {expanded && <section className="wrap-anywhere"><strong>{expanded.title}</strong>
        <p className="whitespace-pre-line">{expanded.value.text}</p></section>}
      <Button disabled={locked || !keys.length} onClick={() => apply(keys)}>Apply selected fields</Button>
    </>}
    <Button variant="secondary" disabled={locked} onClick={cancel}>Back to results</Button>
  </div>;
}

const MetadataFieldRow = memo(function MetadataFieldRow({ row, field, source, columns, sources, locked, onChoose, onExpand }: {
  row: Row; field: Field; source: string; columns: Column[]; sources: Source[]; locked: boolean;
  onChoose: (source: string, updates: FieldSelection[]) => void; onExpand: (value: {title: string; value: Value}) => void;
}) {
  return <tr className="bg-panel hover:bg-inset/70">
    <th scope="row" className="sticky start-0 z-1 border-e border-b border-line bg-panel px-3 py-2 text-start align-top">
      {field.label}{field.needsReview && <span className="block text-xs font-normal text-warning">Needs review</span>}
    </th>
    {columns.map(column => {
      const value = column.id === currentValue ? field.current : field.candidates[column.id];
      const selected = source === column.id;
      return <td key={column.id} className={`border-b border-s border-line px-2 py-1 align-top ${selected ? 'bg-nav-active/45' : ''}`}>
        {value ? <div className="flex items-start gap-2">
          <SelectionCheckbox label={`${row.title} · ${field.label} · ${column.label}`} checked={selected} disabled={locked}
            onChange={() => onChoose(column.id, [{row, field}])} className="grid size-8 shrink-0 place-items-center" />
          <div className="grid min-w-0 flex-1 gap-1 py-1">
            {value.artwork ? <>
              <CoverPreview title={row.title ?? field.label} source={column.label} src={value.artwork.thumbnail}
                largeSrc={value.artwork.large} className="h-16 w-11 rounded" />
              {value.artwork.localFile && <span className="text-xs text-muted wrap-anywhere">Local file · {value.artwork.localFile}</span>}
              {value.artwork.selection && <span className="text-xs text-muted">{value.artwork.selection}</span>}
              {value.artwork.width && value.artwork.height && <span className="text-xs text-muted">
                {value.artwork.width} × {value.artwork.height}
              </span>}
            </>
              : value.staff?.length ? <ul className="m-0 grid gap-1.5 p-0">
                {value.staff.slice(0, 2).map((credit, index) => <li key={index}>
                  <span className="wrap-anywhere">{credit.role ? `${credit.name} (${credit.role})` : credit.name}</span>
                  <ValueOrigin origin={credit.origin} sources={sources} />
                </li>)}
              </ul> : <span className="line-clamp-3 wrap-anywhere">{value.text ?? 'Empty'}</span>}
            {!value.artwork && ((value.staff?.length ?? 0) > 0 || (value.text?.length ?? 0) > 30 ||
              (value.origin.items?.length ?? 0) > 0) && <Button variant="ghost" size="compact" className="justify-self-start px-1"
              onClick={() => onExpand({ title: `${field.label} · ${column.label}`, value })}>View full value</Button>}
            {!value.staff?.length && (value.text || value.artwork || value.origin.source === 'manual') &&
              <ValueOrigin origin={value.origin} sources={sources} />}
          </div>
        </div> : <span className="block px-1 py-2 text-xs text-muted">Unavailable</span>}
      </td>;
    })}
  </tr>;
});

function ValueOrigin({ origin, sources }: { origin: CreditOrigin; sources: Source[] }) {
  if (origin.source === 'extension') {
    let label = 'Extension';
    try {
      const info = JSON.parse(origin.reference ?? '');
      if (typeof info?.Name === 'string' && typeof info.Language === 'string') label = info.Name + ' · ' + info.Language;
    } catch { /* An older attribution may only identify the source type. */ }
    return <span className="text-xs text-muted wrap-anywhere">{label}</span>;
  }
  const name = sources.find(source => source.id === origin.source)?.label ??
    (origin.source === 'automatic' ? 'Automatic cover' : creditSourceName(origin.source));
  const date = origin.observedAt ? new Date(origin.observedAt) : null;
  return <div className="text-xs text-muted wrap-anywhere">
    {origin.sources?.length ? <span className="flex flex-wrap gap-x-2">
      {origin.sources.map(link => {
        const label = sources.find(source => source.id === link.source)?.label ?? creditSourceName(link.source);
        return link.reference?.startsWith('https://') ? <a key={link.source + link.reference} className="text-accent-readable"
          href={link.reference} target="_blank" rel="noreferrer">{label}</a> : <span key={link.source}>{label}</span>;
      })}
    </span> : origin.reference?.startsWith('https://') ? <a className="text-accent-readable" href={origin.reference} target="_blank" rel="noreferrer">{name}</a>
      : <span title={origin.reference || undefined} className={origin.source === 'manual' ? 'text-warning' : ''}>{name}</span>}
    {date && <time className="block" dateTime={origin.observedAt} title={date.toLocaleString()}>{date.toLocaleDateString()}</time>}
    {providerHasFeature(origin.source, 'embedded-metadata') && origin.reference && <span className="block truncate" title={origin.reference}>{origin.reference}</span>}
  </div>;
}

function ReviewProviderMatch({ row, source, locked, onSignedOut, onPick, onClose }: {
  row: Row; source: Source; locked: boolean; onSignedOut: () => void;
  onPick: (reference: ProviderReference) => void; onClose: () => void;
}) {
  const [query, setQuery] = useState(row.title ?? '');
  const [matches, setMatches] = useState<MetadataCandidate[]>();
  const searchSession = useProviderSearchSession();
  const lastSearch = useRef<{ query: string; exact: boolean } | null>(null);
  const [error, setError] = useState('');
  const match = row.links?.find(item => item.provider === source.id);

  async function load(exact: boolean, searchQuery = query, retry = false) {
    const { controller, resume } = searchSession.begin(retry ? source.id : undefined);
    lastSearch.current = { query: searchQuery, exact };
    setError('');
    if (!retry) setMatches(undefined);
    let interrupted = false;
    try {
      const result = await searchProviders(searchQuery, source.id, {}, onSignedOut, exact, (snapshot, pending, token) => {
        if (searchSession.accept(controller, snapshot, pending, source.id, token))
          setMatches(snapshot.matches.filter(candidate => candidate.id && candidate.provider === source.id));
      }, controller.signal, resume);
      if (result && searchSession.accept(controller, result, [], source.id))
        setMatches(result.matches.filter(candidate => candidate.id && candidate.provider === source.id));
    } catch (reason) {
      interrupted = true;
      if (searchSession.current(controller)) setError(reason instanceof Error ? reason.message : `Could not search ${source.label}.`);
    } finally {
      searchSession.finish(controller, interrupted);
    }
  }

  return <Modal title={`Find match on ${source.label}`} wide onClose={() => { searchSession.cancel(); onClose(); }}>
    <div className="mb-3">
      <ProviderSearchForm query={query} setQuery={setQuery} busy={false} searching={searchSession.searching} onCancel={searchSession.cancel}
        onSubmit={(_, exact) => void load(exact)} onSignedOut={onSignedOut} fixedProvider={source.id} />
    </div>
    {error && <p role="alert">{error}</p>}
    <ProviderSearchProgress statuses={searchSession.statuses} searching={searchSession.searching}
      onRetry={searchSession.canRetry ? () => { if (lastSearch.current) void load(lastSearch.current.exact, lastSearch.current.query, true); } : undefined} />
    {matches && (matches.length ? <ul className="m-0 grid list-none gap-2 p-0">
      {matches.map(candidate => <MetadataResultCard key={candidate.provider + '/' + candidate.id} candidate={candidate}
        actions={<Button disabled={locked || match?.id === candidate.id}
          onClick={() => { searchSession.cancel(); onPick({ provider: candidate.provider, id: candidate.id }); }}>
          {match?.id === candidate.id ? 'Current match' : 'Use in review'}
        </Button>} />)}
    </ul> : !searchSession.searching && searchSession.statuses.every(item => item.state === 'complete') && <p role="status">No matches found.</p>)}
  </Modal>;
}
