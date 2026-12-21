import { BookOpen, Check, Files, Layers, Link2, ListOrdered, Pencil, Plus, Trash2 } from 'lucide-react';
import { memo, useCallback, useEffect, useId, useMemo, useState } from 'react';
import type { FormEvent } from 'react';
import { csrfFetch } from './api';
import { comparePublicationLabels } from './publicationLabelOrder.ts';
import { PageControls, useInventoryPage } from './CatalogInventory';
import { DeleteSelectionAction } from './DeleteSelection';
import { InventorySelectionControls, SelectionCheckbox, selectionRangeRow, useInventorySelection } from './InventorySelection';
import { pageCountLabel, seriesReaderHref } from './library';
import { MoreOptions } from './MoreOptions';
import { usePageOffset } from './PageSize';
import { canPreviewChapters, chapterRange } from './provisionalChapters';
import { Select } from './Select';
import type { Details } from './SeriesInfo';
import { useToast } from './Toast';
import { WholeVolumeAssignment } from './WholeVolumeAssignment';
import { ActionLink, Button, FormGroup, Modal, ModalFooter, ProgressBar, SectionHeader, StickyActionBar } from './ui';

type Chapter = Details['chapters'][number];
export type ChapterVolumeSelection = { chapters: Chapter[]; batch: boolean; onApplied?: () => void;
  reportedTotal?: number; targetVolume?: string };
const maxVolumeAssignments = 500;
type Release = { contentId: string; relativePath: string; format: string; pageIndex: number | null; pageCount: number | null;
  unresolvedVolume: boolean; preferred: boolean; openWholeFile?: boolean };
type EditionVolume = {
  id: string; edition: string; volume: string; chapters: string[]; contentIds: string[];
  available: string[]; absoluteNumbering?: boolean; state: 'complete' | 'partial' | 'missing' | 'unknown'; revision: string;
};
type SeriesTools = { url: string; version: string; onSignedOut: () => void; onChange: () => void; published?: boolean; allowDeletion?: boolean };

const availabilityOptions = [
  { value: 'all', label: 'All availability' },
  { value: 'owned', label: 'Owned' },
  { value: 'missing', label: 'Missing' },
  { value: 'multiple', label: 'Multiple releases' },
] as const;
const readingOptions = [
  { value: 'all', label: 'All reading states' },
  { value: 'read', label: 'Read' },
  { value: 'unread', label: 'Unread' },
] as const;
type CoverageFilters = {
  availability: typeof availabilityOptions[number]['value'];
  reading: typeof readingOptions[number]['value'];
};
const defaultCoverageFilters: CoverageFilters = { availability: 'all', reading: 'all' };
function CoverageFilterControls({ filters, onChange }: { filters: CoverageFilters; onChange: (filters: CoverageFilters) => void }) {
  return <>
    <Select label="Availability" className="w-full sm:w-48" value={filters.availability} options={availabilityOptions}
      onChange={availability => onChange({ ...filters, availability })} />
    <Select label="Reading status" className="w-full sm:w-48" value={filters.reading} options={readingOptions}
      onChange={reading => onChange({ ...filters, reading })} />
  </>;
}

function ReadingSelectionBar({ kind, selection, pageIds, rootId, seriesKey, onSignedOut, onChange, allowDeletion, busy, onMark, onAssign,
  provisionalSelected = false, mixedChapterSelection = false }: {
  kind: 'volumes' | 'chapters'; selection: ReturnType<typeof useInventorySelection>; pageIds: string[];
  rootId: string; seriesKey: string; onSignedOut: () => void; onChange: () => void; allowDeletion?: boolean;
  busy: boolean; onMark: (completed: boolean) => void; onAssign?: () => void; provisionalSelected?: boolean;
  mixedChapterSelection?: boolean;
}) {
  const ids = [...selection.selected];
  const disabled = busy || ids.length === 0;
  function clearAfterDelete() {
    selection.stop();
    onChange();
  }
  return <StickyActionBar label={kind === 'volumes' ? 'Volume actions' : 'Chapter actions'}
    trailing={<InventorySelectionControls selection={selection} pageIds={pageIds} disabled={busy} />}>
    <Button variant="secondary" icon={Check} disabled={disabled || mixedChapterSelection} onClick={() => onMark(true)}>Mark selected read</Button>
    <Button variant="secondary" disabled={disabled || mixedChapterSelection} onClick={() => onMark(false)}>Mark selected unread</Button>
    {mixedChapterSelection && <span className="text-sm text-muted">Select provisional or confirmed chapters to mark progress.</span>}
    {onAssign && <Button variant="secondary" icon={Link2} disabled={disabled} onClick={onAssign}>Assign to volume</Button>}
    {allowDeletion && <DeleteSelectionAction rootId={rootId} title={`Delete selected ${kind}`} disabled={busy || provisionalSelected}
      selection={{ scope: kind === 'volumes' ? 'library-volumes' : 'library-chapters', seriesKey, ids }}
      onSignedOut={onSignedOut} onChanged={clearAfterDelete} />}
  </StickyActionBar>;
}

const chapterSelectionId = (chapter: Chapter) => chapter.provisionalSlot == null
  ? `${chapter.volume ?? ''}:${chapter.chapter}` : `provisional:${chapter.provisionalSlot}`;
const canAssignChapterVolume = (chapter: Chapter) => !chapter.volume || chapter.volumeLinked;

function pageProgressLabel(total: number, read?: number) {
  return read == null ? pageCountLabel(total) : `${read.toLocaleString()} / ${pageCountLabel(total)} read`;
}

function useSeriesList<T>(url: string, version: string, onSignedOut: () => void) {
  const [stored, setStored] = useState<{ url: string; items: T[] }>();
  const [error, setError] = useState(false);
  useEffect(() => {
    setError(false);
    if (!url) return;
    const request = new AbortController();
    void (async () => {
      const response = await fetch(url, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const items = await response.json() as T[];
      if (!request.signal.aborted) setStored({ url, items });
    })().catch(() => { if (!request.signal.aborted) setError(true); });
    return () => request.abort();
  }, [url, version, onSignedOut]);
  return { items: stored?.url === url ? stored.items : null, error };
}

async function saveSeries(url: string, data: object, onSignedOut: () => void) {
  const response = await csrfFetch(url, { method: 'PUT', headers: {
    'Content-Type': 'application/json',
  }, body: JSON.stringify(data) });
  if (response.status === 401) onSignedOut();
  if (!response.ok) {
    const failure = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(failure?.message ?? 'Could not save this series change.');
  }
}

type ReleaseLabel = { volume?: string | null; chapter?: string };
type ChapterTitleSource = { kind: string; releasePath: string; memberPath: string | null; language: string | null };
type ChapterTitleOption = { title: string; sources: ChapterTitleSource[] };
type ReleaseMetadata = {
  title: string | null; summary: string | null; titleSources?: ChapterTitleSource[]; chapterId?: string;
  titleReview?: { revision: string; options: ChapterTitleOption[]; incomplete: boolean };
};
const releaseLabel = ({ volume, chapter }: ReleaseLabel) => chapter ? `chapter ${chapter}${volume ? ` (volume ${volume})` : ''}` : `volume ${volume}`;

function ChapterTitleSources({ sources }: { sources: ChapterTitleSource[] }) {
  return <ul className="m-0 grid list-none gap-1 p-0 text-xs text-muted">
    {sources.map(source => <li key={JSON.stringify(source)} className="wrap-anywhere">
      <span className="font-medium">{source.kind}{source.language && ` · ${source.language}`}</span>
      {' · '}{source.releasePath}{source.memberPath && ` › ${source.memberPath}`}
    </li>)}
  </ul>;
}

function ReleaseMetadataDialog({ url, label, onSignedOut, onChange, onClose }: Pick<SeriesTools, 'url' | 'onSignedOut' | 'onChange'> & {
  label: ReleaseLabel; onClose: () => void;
}) {
  const path = url + '/release-metadata?' + new URLSearchParams({ volume: label.volume ?? '', chapter: label.chapter ?? '' });
  const reviewPath = label.chapter ? `${path}&includeTitleReview=true` : path;
  const detailsForm = useId();
  const [current, setCurrent] = useState<ReleaseMetadata | null>(null);
  const [draft, setDraft] = useState<ReleaseMetadata | null>(null);
  const [selected, setSelected] = useState<number | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const review = current?.titleReview;
  const titleChanged = (draft?.title?.trim() || null) !== (current?.title ?? null);
  const summaryChanged = (draft?.summary?.trim() || null) !== (current?.summary ?? null);
  useEffect(() => {
    const request = new AbortController();
    void (async () => {
      const response = await fetch(reviewPath, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const metadata = await response.json() as ReleaseMetadata;
      if (!request.signal.aborted) {
        setCurrent(metadata);
        setDraft(metadata);
        setSelected(null);
      }
    })().catch(() => { if (!request.signal.aborted) setError('Could not load these details.'); });
    return () => request.abort();
  }, [reviewPath, onSignedOut]);

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!draft || !current || busy) return;
    const titleSelection = selected !== null && review ? { revision: review.revision, option: selected } : undefined;
    if (!titleSelection && !titleChanged && !summaryChanged) return;
    setBusy(true);
    setError('');
    try {
      await saveSeries(path, {
        titleSelection,
        edits: {
          chapterId: current.chapterId,
          title: !titleSelection && titleChanged ? { value: draft.title, expected: current.title } : undefined,
          summary: summaryChanged ? { value: draft.summary, expected: current.summary } : undefined,
        },
      }, onSignedOut);
      onChange();
      onClose();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not save these details.');
    } finally {
      setBusy(false);
    }
  }

  return <Modal title={`Edit ${releaseLabel(label)} details`} onClose={() => { if (!busy) onClose(); }}>
    {!draft && !error && <p role="status">Loading details…</p>}
    {error && <p role="alert" className="text-danger">{error}</p>}
    {draft && <form id={detailsForm} onSubmit={save} className="grid gap-4">
      <label className="grid gap-1">Title
        <input value={draft.title ?? ''} maxLength={300} disabled={busy}
          onChange={event => {
            setDraft({ ...draft, title: event.target.value });
            setSelected(null);
          }} />
      </label>
      {review && (review.options.length > 0 || review.incomplete) && <section className="grid gap-2 rounded-lg border border-line p-3" aria-label="Chapter title suggestions">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <strong>Title suggestions</strong>
          {(draft.title !== current?.title || selected !== null) && <Button type="button" variant="ghost" size="compact" disabled={busy}
            onClick={() => { setDraft({ ...draft, title: current?.title ?? null }); setSelected(null); }}>Keep current title</Button>}
        </div>
        <p className="m-0 text-sm text-muted">Current title · {current?.title ?? 'None'}</p>
        {current?.titleSources && <ChapterTitleSources sources={current.titleSources} />}
        {review.incomplete && <p className="m-0 text-sm text-muted">Showing suggestions from a limited set of releases.</p>}
        <ul className="m-0 list-none divide-y divide-line p-0">
          {review.options.map((option, index) => <li key={option.title} className="flex flex-wrap items-start justify-between gap-2 py-2">
            <div className="grid min-w-0 flex-1 gap-1">
              <strong className="wrap-anywhere">{option.title}</strong>
              {!current?.title && review.options.length === 1 && !review.incomplete && <span className="text-xs text-positive">Recommended</span>}
              <ChapterTitleSources sources={option.sources} />
            </div>
            <Button type="button" variant="secondary" size="compact" icon={selected === index ? Check : undefined}
              aria-pressed={selected === index} aria-label={`Use title ${option.title}`} disabled={busy}
              onClick={() => { setDraft({ ...draft, title: option.title }); setSelected(index); }}>
              {selected === index ? 'Selected' : 'Use title'}
            </Button>
          </li>)}
        </ul>
      </section>}
      {current?.titleSources && !review?.options.length && !review?.incomplete && <ChapterTitleSources sources={current.titleSources} />}
      <label className="grid gap-1">Summary
        <textarea className="rounded-lg border border-control bg-field p-3" value={draft.summary ?? ''} maxLength={8000} disabled={busy}
          onChange={event => setDraft({ ...draft, summary: event.target.value })} />
      </label>
      <ModalFooter>
        <Button type="submit" form={detailsForm} disabled={busy || selected === null && !titleChanged && !summaryChanged}>Save details</Button>
      </ModalFooter>
    </form>}
  </Modal>;
}

function VolumeReleasePicker({ volume, rootId, seriesKey, url, version, onSignedOut, onClose, published }: Omit<SeriesTools, 'onChange'> & {
  volume: string; rootId: string; seriesKey: string; onClose: () => void;
}) {
  const { items, error } = useSeriesList<Release>(url + '/volume-releases?' + new URLSearchParams({ volume, published: String(!!published) }), version, onSignedOut);
  return <Modal title={`Read volume ${volume}`} onClose={onClose}>
    {error && <p role="alert" className="text-danger">Could not load volume files.</p>}
    {!items && !error && <p role="status">Loading volume files…</p>}
    {items?.length === 0 && <p>No readable volume archive is indexed. Check the volume’s files for individual chapters or other formats.</p>}
    {items && items.length > 0 && <ul className="m-0 grid list-none divide-y divide-line p-0" role="list">
      {items.map(file => <li key={file.contentId} className="flex flex-wrap items-center justify-between gap-2 py-3">
        <div className="min-w-0 wrap-anywhere">
          <code>{file.relativePath}</code>
          <p className="m-0 text-sm text-muted">{file.format.toUpperCase()}{file.preferred && ' · Preferred file'}{file.unresolvedVolume && ' · Chapter coverage unknown'}
            {file.pageIndex !== null ? ` · Page ${file.pageIndex + 1} of ${file.pageCount}` : file.pageCount != null && ` · ${pageCountLabel(file.pageCount)}`}</p>
        </div>
        <ActionLink href={seriesReaderHref(file.contentId, rootId, seriesKey, published === false, { volume, whole: file.openWholeFile })} icon={BookOpen} variant="secondary"
          onClick={onClose}>{file.pageIndex === null ? 'Open file' : 'Resume file'}</ActionLink>
      </li>)}
    </ul>}
  </Modal>;
}

type VolumeListItem = {
  volume: string; reading?: Details['volumeReading'][number]; coverage?: Details['volumeCoverage'][string];
  owned: boolean; completed: boolean; title?: string;
};

const VolumeRow = memo(function VolumeRow({ item, rootId, seriesKey, published, canEditDetails, checked, marking, onToggle,
  onMark, onAttach, onEdit, onChooseRelease, onBrowse, onManageVolume, onMapPages, onAssignRange }: {
  item: VolumeListItem; rootId: string; seriesKey: string; published?: boolean; canEditDetails: boolean;
  checked?: boolean; marking: boolean; onToggle: (id: string, extend?: boolean) => void;
  onMark: (volumes: string[], completed: boolean) => Promise<void>; onAttach: (volume: string) => void;
  onEdit: (label: ReleaseLabel) => void; onChooseRelease: (volume: string) => void;
  onBrowse: (kind: 'chapters' | 'files', volume: string) => void; onManageVolume: (volume: string) => void;
  onMapPages?: (volume: string) => void; onAssignRange?: (volume: string) => void;
}) {
  const { volume, reading, coverage, owned, completed, title } = item;
  const chapterCount = coverage?.chapterCount;
  const pages = reading?.pageCount ?? coverage?.pageCount;
  return <li className="flex flex-wrap items-center justify-between gap-2 px-4 py-2"
    {...selectionRangeRow(checked !== undefined && !marking ? () => onToggle(volume, true) : undefined)}>
    <div className="flex min-w-0 items-center gap-3">
      {checked !== undefined && <SelectionCheckbox label={`Select volume ${volume}`} checked={checked}
        disabled={marking} onChange={() => onToggle(volume)} onRangeSelect={() => onToggle(volume, true)} />}
      <div className="grid min-w-0"><strong>Volume {volume}</strong>
        <span className="text-sm text-muted">
          {[
            completed ? 'Read' : 'Unread', owned ? '' : 'Missing local file',
            chapterCount == null ? '' : `${chapterCount.toLocaleString()} ${chapterCount === 1 ? 'chapter' : 'chapters'}`,
            pages == null ? '' : pageProgressLabel(pages, reading?.pagesRead),
          ].filter(Boolean).join(' · ')}
        </span>
        {title && <span className="wrap-anywhere text-sm text-muted">{title}</span>}
      </div>
    </div>
    <div className="action-row">
      {reading && <ActionLink variant="ghost" icon={BookOpen} className={reading.openWholeFile ? undefined : 'size-11 px-0 py-0'}
        aria-label={`Read volume ${volume}`} title={`Read volume ${volume}`}
        href={seriesReaderHref(reading.contentId, rootId, seriesKey, published === false, { volume, whole: reading.openWholeFile })}>
        {reading.openWholeFile && 'Read volume'}
      </ActionLink>}
      {published && !reading && <Button variant="secondary" size="compact" onClick={() => onAttach(volume)}
        aria-label={`Attach file to Volume ${volume}`}>Attach file</Button>}
      {published && <Button variant="ghost" icon={completed ? undefined : Check} disabled={marking}
        onClick={() => void onMark([volume], !completed)}>{completed ? 'Mark unread' : 'Mark read'}</Button>}
      {canEditDetails && <Button variant="ghost" icon={Pencil} aria-label={`Edit volume ${volume} details`}
        title={`Edit volume ${volume} details`} className="size-11 px-0 py-0" onClick={() => onEdit({ volume })} />}
      <MoreOptions label={`More options for volume ${volume}`} options={[
        ...(reading && reading.releaseCount > 1 ? [{
          label: `Choose release (${reading.releaseCount})`, icon: Layers, onSelect: () => onChooseRelease(volume),
        }] : []),
        ...(published && reading ? [{ label: 'Add alternate file', icon: Files, onSelect: () => onAttach(volume) }] : []),
        { label: 'Verified editions', icon: Layers, onSelect: () => onManageVolume(volume) },
        ...(onMapPages ? [{ label: 'Refine mapping', icon: ListOrdered, onSelect: () => onMapPages(volume) }] : []),
        ...(onAssignRange ? [{ label: 'Assign chapter range', icon: ListOrdered, onSelect: () => onAssignRange(volume) }] : []),
        { label: 'View chapters', icon: ListOrdered, onSelect: () => onBrowse('chapters', volume) },
        { label: 'View files', icon: Files, onSelect: () => onBrowse('files', volume) },
      ]} />
    </div>
  </li>;
});

export const SeriesVolumeList = memo(function SeriesVolumeList({ details, rootId, seriesKey, onBrowse, onManageVolume, onMapPages, onAssignRange, ...tools }: SeriesTools & {
  details: Details; rootId: string; seriesKey: string; onBrowse: (kind: 'chapters' | 'files', volume: string) => void;
  onManageVolume: (volume: string) => void;
  onMapPages?: (volume: string) => void;
  onAssignRange?: (volume: string) => void;
}) {
  const { offset, setOffset, pageSize } = usePageOffset();
  const [filters, setFilters] = useState(defaultCoverageFilters);
  const [releaseVolume, setReleaseVolume] = useState<string | null>(null);
  const [attachVolume, setAttachVolume] = useState<string | null>(null);
  const [editing, setEditing] = useState<ReleaseLabel | null>(null);
  const [marking, setMarking] = useState(false);
  const [error, setError] = useState('');
  const { url, onSignedOut, onChange, published } = tools;
  const totalVolumes = details.metadata?.totalVolumes ?? 0;
  const volumes = useMemo(() => {
    const released = Array.from({ length: totalVolumes }, (_, index) => String(index + 1));
    return [...new Set([...details.volumes, ...released])].sort(comparePublicationLabels);
  }, [details.volumes, totalVolumes]);
  const volumesWithCoverage = useMemo(() => {
    const readings = new Map(details.volumeReading.map(item => [item.volume, item]));
    const ownedVolumes = new Set(details.ownedVolumes);
    return volumes.map(volume => {
      const reading = readings.get(volume);
      const coverage = details.volumeCoverage[volume];
      return { volume, reading, coverage, owned: ownedVolumes.has(volume) || !!reading || !!coverage?.owned,
        completed: details.volumeStatus[volume] ?? false, title: details.volumeTitles[volume] };
    });
  }, [details, volumes]);
  const items = useMemo(() => volumesWithCoverage.filter(item =>
    (filters.availability === 'all' || filters.availability === 'owned' && item.owned ||
    filters.availability === 'missing' && !item.owned || filters.availability === 'multiple' && (item.reading?.releaseCount ?? 0) > 1) &&
    (filters.reading === 'all' || item.completed === (filters.reading === 'read'))), [volumesWithCoverage, filters]);
  const pageOffset = Math.min(offset, Math.max(0, Math.floor((items.length - 1) / pageSize) * pageSize));
  const pageItems = useMemo(() => items.slice(pageOffset, pageOffset + pageSize), [items, pageOffset, pageSize]);
  const pageIds = useMemo(() => pageItems.map(item => item.volume), [pageItems]);
  const selection = useInventorySelection(`${seriesKey}:${filters.availability}:${filters.reading}:${pageOffset}`, pageIds, !!published);
  const { stop } = selection;

  const mark = useCallback(async (volumes: string[], completed: boolean, batch = false) => {
    setMarking(true);
    setError('');
    try {
      await saveSeries(url + (batch ? '/volume-progress/batch' : '/volume-progress'),
        batch ? { volumes, completed } : { volume: volumes[0], completed }, onSignedOut);
      if (batch) stop();
      onChange();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not save volume progress.');
    } finally {
      setMarking(false);
    }
  }, [url, onSignedOut, onChange, stop]);

  if (!volumes.length) return <p className="m-0 p-4 text-sm text-muted">No volume numbers are known for this series.</p>;

  return <>
    {published && <div className="flex flex-wrap items-end gap-3 p-4">
      <CoverageFilterControls filters={filters} onChange={next => { setFilters(next); setOffset(0); }} />
    </div>}
    {published && pageIds.length > 0 && <ReadingSelectionBar kind="volumes" selection={selection} pageIds={pageIds}
      rootId={rootId} seriesKey={seriesKey} onChange={tools.onChange} onSignedOut={tools.onSignedOut}
      allowDeletion={tools.allowDeletion} busy={marking} onMark={completed => void mark([...selection.selected], completed, true)} />}
    {error && <p role="alert" className="px-4 text-danger">{error}</p>}
    {items.length === 0 && <p className="m-0 p-4 text-sm text-muted">No matching volumes.</p>}
    <ul aria-label="Series volumes" role="list" className="m-0 list-none divide-y divide-line p-0">
      {pageItems.map(item => <VolumeRow key={item.volume} item={item} rootId={rootId} seriesKey={seriesKey}
        published={published} canEditDetails={!!details.metadata} checked={selection.enabled ? selection.selected.has(item.volume) : undefined}
        marking={marking} onToggle={selection.toggleRow} onMark={mark} onAttach={setAttachVolume} onEdit={setEditing}
        onChooseRelease={setReleaseVolume} onBrowse={onBrowse} onManageVolume={onManageVolume}
        onMapPages={onMapPages} onAssignRange={onAssignRange} />)}
    </ul>
    <div className="px-4"><PageControls label="Volume pages" offset={pageOffset}
      count={pageItems.length} total={items.length} onChange={setOffset} /></div>
    {releaseVolume && <VolumeReleasePicker {...tools} volume={releaseVolume} rootId={rootId} seriesKey={seriesKey}
      onClose={() => setReleaseVolume(null)} />}
    {attachVolume && <WholeVolumeAssignment rootId={rootId} seriesKey={seriesKey} targetVolume={attachVolume} volumes={volumes}
      version={tools.version} onSignedOut={tools.onSignedOut} onSaved={tools.onChange} onClose={() => setAttachVolume(null)} />}
    {editing && <ReleaseMetadataDialog {...tools} label={editing} onClose={() => setEditing(null)} />}
  </>;
});

function ReleasePicker({ chapter, rootId, seriesKey, url, version, onSignedOut, onChange, onClose, published }: SeriesTools & {
  chapter: Chapter; rootId: string; seriesKey: string; onClose: () => void;
}) {
  const query = new URLSearchParams({ chapter: chapter.chapter, volume: chapter.volume ?? '', published: String(!!published) });
  const chapterPath = chapter.chapterId ? `/chapter-model/${chapter.chapterId}` : null;
  const { items, error } = useSeriesList<Release>(url + (chapterPath ? chapterPath + '/releases?' : '/chapter-releases?') + query, version, onSignedOut);
  const [busy, setBusy] = useState(false);
  const [preferenceError, setPreferenceError] = useState('');

  async function prefer(file: Release) {
    setBusy(true);
    setPreferenceError('');
    try {
      await saveSeries(url + (chapterPath ? chapterPath + '/preference' : '/chapter-preference') + (published ? '?published=true' : ''), { volume: chapter.volume, chapter: chapter.chapter,
        contentId: file.preferred ? null : file.contentId }, onSignedOut);
      onChange();
    } catch (reason) {
      setPreferenceError(reason instanceof Error ? reason.message : 'Could not save the preferred release.');
    } finally {
      setBusy(false);
    }
  }

  return <Modal title={`Releases for chapter ${chapter.chapter}`} onClose={() => { if (!busy) onClose(); }}>
    {error && <p role="alert" className="text-danger">Could not load releases.</p>}
    {preferenceError && <p role="alert" className="text-danger">{preferenceError}</p>}
    {!items && !error && <p role="status">Loading releases…</p>}
    {items?.length === 0 && <p>No readable release is indexed for this chapter.</p>}
    {items && items.length > 0 && <>
      <p className="m-0 mb-3 text-sm text-muted">Each file opens at its own saved page. A volume can contain several chapters.</p>
      <ul className="m-0 grid list-none divide-y divide-line p-0" role="list">
        {items.map(file => <li key={file.contentId} className="flex flex-wrap items-center justify-between gap-2 py-3">
          <div className="min-w-0">
            <code>{file.relativePath}</code>
            <p className="m-0 text-sm text-muted">{file.format.toUpperCase()}{file.pageIndex !== null ? ` · Page ${file.pageIndex + 1} of ${file.pageCount}` : file.pageCount != null && ` · ${pageCountLabel(file.pageCount)}`}</p>
            {file.preferred && <p className="m-0 text-sm text-positive">Preferred release</p>}
          </div>
          <div className="action-row">
            <ActionLink href={seriesReaderHref(file.contentId, rootId, seriesKey, published === false, chapter)} icon={BookOpen} variant="secondary"
              onClick={onClose}>{file.pageIndex === null ? 'Open file' : 'Resume file'}</ActionLink>
            <Button variant="ghost" disabled={busy} onClick={() => void prefer(file)}>{file.preferred ? 'Clear preference' : 'Prefer this release'}</Button>
          </div>
        </li>)}
      </ul>
    </>}
  </Modal>;
}

export function AssignVolumeEditor({ chapters, batch, reportedTotal, targetVolume, volumes, url, onSignedOut, onChange, onClose, onApplied }:
  Pick<SeriesTools, 'url' | 'onSignedOut' | 'onChange'> & ChapterVolumeSelection & { volumes: string[]; onClose: () => void }) {
  const chapter = batch ? undefined : chapters[0];
  const [selection, select] = useState(targetVolume ?? chapter?.volume ?? (volumes.length ? 'choose' : 'new'));
  const [draft, setDraft] = useState('');
  const [first, setFirst] = useState('1');
  const [last, setLast] = useState(reportedTotal?.toString() ?? '');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const target = selection === 'new' ? draft.trim() : selection;
  const range = reportedTotal ? chapterRange(first, last, reportedTotal, maxVolumeAssignments) : null;
  const valid = /^\d{1,6}(\.\d{1,6})?$/.test(target) && (reportedTotal ? !!range : chapters.some(chapter => chapter.volume !== target));
  const options = [{ value: 'choose', label: 'Choose a volume' },
    ...volumes.map(value => ({ value, label: `Volume ${value}` })), { value: 'new', label: 'Enter a volume number' }];

  async function assign(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!valid || busy) return;
    setBusy(true);
    setError('');
    try {
      const assignment = range ? { positions: { first: range.first, last: range.last } } : {
        chapters: chapters.map(({ chapter, volume }) => ({ chapter, expectedVolume: volume })),
        includeProvisional: chapters.some(chapter => chapter.provisional),
      };
      await saveSeries(url + '/chapter-volume/batch', { volume: target, ...assignment }, onSignedOut);
      onApplied?.();
      onChange();
      onClose();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not save volume assignments.');
    } finally {
      setBusy(false);
    }
  }

  const title = reportedTotal ? 'Assign a chapter range to a volume' : chapter
    ? chapter.volumeLinked ? `Change volume for chapter ${chapter.chapter}` : `Assign ${releaseLabel(chapter)} to a volume`
    : `Assign ${chapters.length} selected ${chapters.length === 1 ? 'chapter' : 'chapters'} to a volume`;
  return <Modal title={title} onClose={() => { if (!busy) onClose(); }}>
    <form onSubmit={assign}>
      {reportedTotal && <div className="grid gap-2 pb-3">
        <div className="grid grid-cols-2 gap-2">
          <label className="grid gap-1">First chapter position <input type="number" min={1} max={reportedTotal} value={first}
            required disabled={busy} onChange={event => { setFirst(event.target.value); setError(''); }} /></label>
          <label className="grid gap-1">Last chapter position <input type="number" min={1} max={reportedTotal} value={last}
            required disabled={busy} onChange={event => { setLast(event.target.value); setError(''); }} /></label>
        </div>
        <p className="m-0 text-sm text-muted">Positions include any corrected chapter numbers.</p>
        <p className="m-0 text-sm text-muted">{range ? `${range.length.toLocaleString()} chapters selected.`
          : `Enter up to ${maxVolumeAssignments.toLocaleString()} consecutive chapters within 1–${reportedTotal.toLocaleString()}.`}</p>
      </div>}
      {(reportedTotal || chapters.some(chapter => chapter.provisional)) && <p className="m-0 pb-3 text-sm text-muted">
        Saving records reviewed volume membership. Assign files and starting pages separately.
      </p>}
      {volumes.length > 0 && <Select label="Volume" value={selection} options={options} disabled={busy} onChange={select} />}
      {selection === 'new' && <label className="grid gap-1">Volume number
        <input value={draft} inputMode="decimal" maxLength={13} required disabled={busy} onChange={event => setDraft(event.target.value)} />
      </label>}
      {error && <p role="alert" className="m-0 text-danger">{error}</p>}
      <div className="action-row justify-end"><Button type="submit" disabled={!valid || busy}>{busy ? 'Assigning…' : 'Assign to volume'}</Button>
        <Button variant="secondary" disabled={busy} onClick={onClose}>Cancel</Button></div>
    </form>
  </Modal>;
}

type DeclarationPreview = { revision: string; workId: string | null; volume: string | null; chapter: string;
  referenceId: string | null; canonicalId: string | null; alreadyDeclared: boolean; active: boolean; otherScopes: string[] };

function ChapterDeclarationEditor({ url, onSignedOut, onChange, onClose, initialVolume }: {
  url: string; onSignedOut: () => void; onChange: () => void; onClose: () => void; initialVolume: string | null;
}) {
  const [chapter, setChapter] = useState('');
  const [volume, setVolume] = useState(initialVolume ?? '');
  const [active, setActive] = useState(true);
  const [preview, setPreview] = useState<DeclarationPreview | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const target = { chapter: chapter.trim(), volume: volume.trim() || null, active };
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setBusy(true); setError('');
    try {
      if (preview) {
        await saveSeries(url + '/chapter-declaration', { ...target, revision: preview.revision }, onSignedOut);
        onChange(); onClose();
      } else {
        const response = await csrfFetch(url + '/chapter-declaration/preview', { method: 'POST', headers: {
          'Content-Type': 'application/json',
        }, body: JSON.stringify(target) });
        if (response.status === 401) { onSignedOut(); return; }
        if (!response.ok) {
          const failure = await response.json().catch(() => null) as { message?: string } | null;
          throw new Error(failure?.message ?? 'Could not preview this chapter declaration.');
        }
        setPreview(await response.json() as DeclarationPreview);
      }
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not save the declaration.');
      setPreview(null);
    } finally { setBusy(false); }
  }
  return <Modal title="Declare a chapter" onClose={() => { if (!busy) onClose(); }}>
    <form onSubmit={event => void submit(event)} className="grid gap-3">
      <p className="m-0 text-sm text-muted">Record an exact publication label based on your knowledge, even without a local file.
        This does not create file coverage or mark a chapter read. Historical reading records are retained when a declaration is withdrawn.</p>
      <label className="grid gap-1">Chapter label
        <input required maxLength={80} value={chapter} disabled={busy} placeholder="0, 6.5, or Extra: Afterword"
          onChange={event => { setChapter(event.target.value); setPreview(null); }} />
      </label>
      <label className="grid gap-1">Volume (optional)
        <input maxLength={25} value={volume} disabled={busy} placeholder="Leave blank for work scope"
          onChange={event => { setVolume(event.target.value); setPreview(null); }} />
      </label>
      <label className="flex items-center gap-2 text-sm">
        <input type="checkbox" checked={!active} disabled={busy} onChange={event => { setActive(!event.target.checked); setPreview(null); }} />
        Withdraw my existing publication assertion (keep reading history)
      </label>
      {preview && <div className="grid gap-1 rounded-lg border border-line p-3 text-sm">
        <strong>Review: {preview.chapter}{preview.volume ? ` · Volume ${preview.volume}` : ' · Work scope'}</strong>
        <span>{preview.active ? preview.alreadyDeclared ? 'Already declared; no change' : preview.referenceId ? 'Reuse existing reference' : 'Create an explicit reference' : 'Withdraw the declaration'}</span>
        {preview.otherScopes.length > 0 && <span className="text-warning">Other observed scopes: {preview.otherScopes.join(', ')}. They will not be moved.</span>}
        <span className="text-muted">No files or saved reading positions will be changed.</span>
      </div>}
      {error && <p role="alert" className="m-0 text-danger">{error}</p>}
      <div className="action-row justify-end"><Button variant="secondary" disabled={busy} onClick={onClose}>Cancel</Button>
        <Button type="submit" disabled={busy || !chapter.trim()}>{preview ? 'Confirm declaration' : 'Preview declaration'}</Button></div>
    </form>
  </Modal>;
}

function ProvisionalNumberEditor({ chapter, url, onSignedOut, onChange, onClose }:
  Pick<SeriesTools, 'url' | 'onSignedOut' | 'onChange'> & { chapter: Chapter; onClose: () => void }) {
  const formId = useId();
  const [label, setLabel] = useState(chapter.chapter);
  const [mode, setMode] = useState<'single' | 'shift'>('single');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const valid = /^\d{1,6}(\.\d{1,6})?$/.test(label.trim()) && label.trim() !== chapter.chapter;

  async function apply(event: FormEvent) {
    event.preventDefault();
    if (!valid || busy) return;
    setBusy(true);
    setError('');
    try {
      await saveSeries(url + '/provisional-chapters/number', {
        target: { slot: chapter.provisionalSlot, chapter: chapter.chapter }, label: label.trim(), shiftFollowing: mode === 'shift',
      }, onSignedOut);
      onChange();
      onClose();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not change the chapter number.');
    } finally {
      setBusy(false);
    }
  }

  return <Modal title={'Renumber chapter ' + chapter.chapter} onClose={() => { if (!busy) onClose(); }}>
    <form id={formId} className="grid gap-3" onSubmit={apply}>
      <label className="grid gap-1">Chapter number
        <input value={label} inputMode="decimal" maxLength={13} required disabled={busy}
          onChange={event => { setLabel(event.target.value); setError(''); }} />
      </label>
      <Select<'single' | 'shift'> label="Numbering" value={mode} disabled={busy}
        options={[{ value: 'single', label: 'Rename this chapter only' }, { value: 'shift', label: 'Shift following provisional numbers' }]}
        onChange={next => { setMode(next); setError(''); }} />
      <p className="m-0 text-sm text-muted">{mode === 'shift'
        ? 'Following provisional whole numbers continue from the new label. Saved progress follows each entry.'
        : 'Other chapter numbers stay the same. Saved progress follows this entry.'}</p>
      {error && <p role="alert" className="m-0 text-danger">{error}</p>}
    </form>
    <ModalFooter>
      <Button variant="secondary" disabled={busy} onClick={onClose}>Cancel</Button>
      <Button type="submit" form={formId} disabled={!valid || busy}>{busy ? 'Saving…' : 'Save number'}</Button>
    </ModalFooter>
  </Modal>;
}

const ChapterRow = memo(function ChapterRow({ chapter, id, rootId, seriesKey, published, relative, canEditDetails,
  checked, busy, onToggle, onMark, onChoose, onRename, onEdit, onAssignChapters }: {
  chapter: Chapter; id: string; rootId: string; seriesKey: string; published?: boolean; relative: boolean; canEditDetails: boolean;
  checked?: boolean; busy: boolean; onToggle: (id: string, extend?: boolean) => void;
  onMark: (chapters: Chapter[], completed: boolean) => Promise<void>; onChoose: (chapter: Chapter) => void;
  onRename: (chapter: Chapter) => void; onEdit: (label: ReleaseLabel) => void;
  onAssignChapters: (assignment: ChapterVolumeSelection) => void;
}) {
  return <li
    className="flex flex-wrap items-center justify-between gap-2 px-4 py-2"
    {...selectionRangeRow(checked !== undefined && !busy ? () => onToggle(id, true) : undefined)}>
    <div className="flex min-w-0 items-center gap-3">
      {checked !== undefined && <SelectionCheckbox label={`Select ${releaseLabel(chapter)}`}
        checked={checked} disabled={busy}
        onChange={() => onToggle(id)}
        onRangeSelect={() => onToggle(id, true)} />}
      <div className="grid min-w-0"><strong>{/^\d/.test(chapter.chapter)
        ? `Chapter ${(relative ? chapter.volumeChapter : null) ?? chapter.absoluteChapter ?? chapter.chapter}` : chapter.chapter}</strong>
        {chapter.title && <span className="wrap-anywhere">{chapter.title}</span>}
        {chapter.provisional ? <span className="text-sm text-muted">Provisional · {chapter.completed ? 'Read' : 'Unread'}</span> : <span className="text-sm text-muted">
          {chapter.volume || chapter.fromVolumeArchive ? <>
            {chapter.volume ? `Volume ${chapter.volume}` : 'Bundle'}
            {chapter.fromVolumeArchive && chapter.pageCount != null && ` (${pageCountLabel(chapter.pageCount)})`}{' · '}
          </> : null}
          {chapter.completed ? 'Read' : 'Unread'}
          {!chapter.fromVolumeArchive && chapter.pageCount != null && ` · ${pageProgressLabel(chapter.pageCount, chapter.pagesRead)}`}
          {chapter.missing ? ' · Missing local file' : chapter.readableFiles === 0 && ' · No readable file'}
        </span>}
      </div>
    </div>
    <div className="action-row">
      {!chapter.provisional && <>
      {chapter.preferredContentId && chapter.readableFiles > 1 && <ActionLink icon={BookOpen} variant="secondary"
        href={seriesReaderHref(chapter.preferredContentId, rootId, seriesKey, published === false, chapter)}>Read preferred</ActionLink>}
      {chapter.mapped || chapter.readableFiles > 1 ? <Button variant="secondary" onClick={() => onChoose(chapter)}>
        {chapter.mapped ? 'Choose release' : `Choose release (${chapter.readableFiles})`}
      </Button> :
        chapter.contentId && <ActionLink variant="ghost" icon={BookOpen} href={seriesReaderHref(chapter.contentId, rootId, seriesKey, published === false, chapter)}>
          {published === false ? 'Read file' : 'Read chapter'}</ActionLink>}
      </>}
      <Button variant="ghost" icon={chapter.completed ? undefined : Check} disabled={busy}
        onClick={() => void onMark([chapter], !chapter.completed)}>{chapter.completed ? 'Mark unread' : 'Mark read'}</Button>
      {chapter.provisional && <Button variant="ghost" icon={Pencil} disabled={busy}
        aria-label={'Renumber ' + releaseLabel(chapter)} title="Renumber chapter" onClick={() => onRename(chapter)} />}
      {published && canAssignChapterVolume(chapter) && <Button variant="ghost" icon={Link2}
        aria-label={chapter.volumeLinked ? `Change volume for chapter ${chapter.chapter}` : `Assign ${releaseLabel(chapter)} to a volume`}
        title={chapter.volumeLinked ? 'Change volume' : 'Assign to volume'}
        onClick={() => onAssignChapters({ chapters: [chapter], batch: false })} />}
      {canEditDetails && !chapter.provisional && <Button variant="ghost" icon={Pencil} aria-label={`Edit ${releaseLabel(chapter)} details`} onClick={() => onEdit(chapter)} />}
    </div>
  </li>;
});

const noChapters: Chapter[] = [];

export const SeriesChapterList = memo(function SeriesChapterList({ volume, rootId, seriesKey, url, version, onSignedOut, onChange, published, canEditDetails, allowDeletion,
  onAssignChapters, onBrowseFiles, reportedTotal, onReady }: SeriesTools & {
  volume: string | null; rootId: string; seriesKey: string; canEditDetails: boolean;
  onAssignChapters: (assignment: ChapterVolumeSelection) => void; onBrowseFiles?: () => void;
  reportedTotal?: number | null; onReady?: () => void;
}) {
  const [chosen, setChosen] = useState<Chapter | null>(null);
  const [declaring, setDeclaring] = useState(false);
  const [editing, setEditing] = useState<ReleaseLabel | null>(null);
  const [renaming, setRenaming] = useState<Chapter | null>(null);
  const [filter, setFilter] = useState('');
  const [relative, setRelative] = useState(false);
  const [filters, setFilters] = useState(defaultCoverageFilters);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const hasReportedNumbers = !!published && canPreviewChapters(reportedTotal);
  const params = new URLSearchParams({ search: filter.trim(), published: String(!!published) });
  if (hasReportedNumbers && !volume) params.set('includeProvisional', 'true');
  if (volume) params.set('volume', volume);
  if (filters.availability !== 'all') params.set('availability', filters.availability);
  if (filters.reading !== 'all') params.set('reading', filters.reading);
  const query = useInventoryPage<Chapter>(url + '/chapters', version, onSignedOut, params);
  const ready = query.page !== null || query.error;
  useEffect(() => { if (ready) onReady?.(); }, [ready, onReady]);

  const pageItems = query.page?.items ?? noChapters;
  const pageIds = useMemo(() => pageItems.map(chapterSelectionId), [pageItems]);
  const selection = useInventorySelection(`${seriesKey}:${params}:${query.offset}`, pageIds, !!published);
  const { stop } = selection;
  const selectedChapters = pageItems.filter(chapter => selection.selected.has(chapterSelectionId(chapter)));
  const provisionalSelected = selectedChapters.some(chapter => chapter.provisional);

  function assignSelected() {
    if (selectedChapters.some(chapter => !canAssignChapterVolume(chapter))) {
      setError('Deselect chapters whose volumes are already set by file coverage or a verified chapter list.');
      return;
    }
    setError('');
    onAssignChapters({ chapters: selectedChapters, batch: true, onApplied: stop });
  }

  const mark = useCallback(async (chapters: Chapter[], completed: boolean, batch = false) => {
    setBusy(true);
    setError('');
    try {
      if (chapters.every(chapter => chapter.provisional)) {
        await saveSeries(url + '/provisional-chapters/progress', {
          chapters: chapters.map(({ provisionalSlot: slot, chapter }) => ({ slot, chapter })), completed,
        }, onSignedOut);
      } else {
        const targets = chapters.map(({ volume, chapter }) => ({ volume, chapter }));
        await saveSeries(url + (batch ? '/chapter-progress/batch' : '/chapter-progress' + (published ? '?published=true' : '')),
          batch ? { chapters: targets, completed } : { ...targets[0], completed }, onSignedOut);
      }
      if (batch) stop();
      onChange();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not save chapter progress.');
    } finally {
      setBusy(false);
    }
  }, [url, published, onSignedOut, onChange, stop]);

  return <>
    <div className="flex flex-wrap items-end gap-3 p-4">
      <label className="grid w-full max-w-xs gap-1 sm:w-72">Find a chapter
        <input value={filter} maxLength={25} onChange={event => { setFilter(event.target.value); query.setOffset(0); }}
          placeholder="Title, chapter or volume number" />
      </label>
      {published && <CoverageFilterControls filters={filters} onChange={next => { setFilters(next); query.setOffset(0); }} />}
      {volume && (relative || pageItems.some(chapter => chapter.volumeChapter != null)) &&
        <Button variant="secondary" aria-pressed={relative} onClick={() => setRelative(value => !value)}>Relative to volume</Button>}
      {hasReportedNumbers && <Button variant="secondary" icon={Link2}
        onClick={() => onAssignChapters({ chapters: [], batch: true, reportedTotal, targetVolume: volume ?? undefined })}>Assign chapter range</Button>}
      {published && <Button variant="secondary" icon={Plus} onClick={() => setDeclaring(true)}>Declare chapter</Button>}
    </div>
    {hasReportedNumbers && !volume && filters.availability === 'all' && filters.reading === 'all' && <p className="m-0 px-4 pb-3 text-sm text-muted">
      Provisional numbering starts with the reported total of {reportedTotal.toLocaleString()} chapters.
    </p>}
    {declaring && <ChapterDeclarationEditor url={url} initialVolume={volume} onSignedOut={onSignedOut}
      onChange={onChange} onClose={() => setDeclaring(false)} />}
    {published && pageIds.length > 0 && <ReadingSelectionBar kind="chapters" selection={selection} pageIds={pageIds}
      rootId={rootId} seriesKey={seriesKey} onChange={onChange} onSignedOut={onSignedOut}
      allowDeletion={allowDeletion} busy={busy} provisionalSelected={provisionalSelected}
      mixedChapterSelection={provisionalSelected && selectedChapters.some(chapter => !chapter.provisional)}
      onMark={completed => void mark(selectedChapters, completed, true)} onAssign={assignSelected} />}
    {error && <p role="alert" className="px-4 text-danger">{error}</p>}
    {query.error && <div className="action-row px-4 pb-4"><p role="alert" className="m-0 text-danger">Could not load chapters.</p>
      <Button variant="secondary" onClick={query.retry}>Retry</Button></div>}
    {!query.page && !query.error && <p role="status" className="p-4">Loading chapters…</p>}
    {query.page?.items.length ? <ul aria-label="Series chapters" role="list" className="m-0 list-none divide-y divide-line p-0">
      {pageItems.map(chapter => {
        const id = chapterSelectionId(chapter);
        return <ChapterRow key={id} id={id} chapter={chapter} rootId={rootId} seriesKey={seriesKey}
          published={published} relative={relative} canEditDetails={canEditDetails}
          checked={selection.enabled ? selection.selected.has(id) : undefined} busy={busy}
          onToggle={selection.toggleRow} onMark={mark} onChoose={setChosen} onRename={setRenaming} onEdit={setEditing}
          onAssignChapters={onAssignChapters} />;
      })}
    </ul> : query.page && <div className="action-row p-4">
      <p className="m-0 text-sm text-muted">{filter || volume || filters !== defaultCoverageFilters
        ? 'No matching chapters.'
        : onBrowseFiles ? 'No chapter numbers are known. You can still open the complete files.' : 'No chapter numbers are known for this series.'}</p>
      {onBrowseFiles && !filter && filters === defaultCoverageFilters && <Button variant="secondary" onClick={onBrowseFiles}>Browse files</Button>}
    </div>}
    {query.page && <div className="px-4"><PageControls label="Chapter pages" offset={query.offset}
      count={query.page.items.length} total={query.page.total} onChange={query.setOffset} /></div>}
    {renaming && <ProvisionalNumberEditor chapter={renaming} url={url} onSignedOut={onSignedOut}
      onChange={onChange} onClose={() => setRenaming(null)} />}
    {editing && <ReleaseMetadataDialog url={url} onSignedOut={onSignedOut} onChange={onChange} label={editing} onClose={() => setEditing(null)} />}
    {chosen && <ReleasePicker chapter={chosen} rootId={rootId} seriesKey={seriesKey} url={url} published={published}
      version={version} onSignedOut={onSignedOut} onChange={onChange} onClose={() => setChosen(null)} />}
  </>;
});

const states = { complete: 'Complete', partial: 'Partial', missing: 'Missing', unknown: 'Unknown' } as const;
const statusClasses = {
  complete: 'border-positive/45 bg-positive/10 text-positive', partial: 'border-warning/45 bg-warning/10 text-warning',
  missing: 'border-danger/45 bg-danger/10 text-danger', unknown: 'border-line bg-inset text-muted',
} as const;

function ManifestEditor({ initial, volume: initialVolume, url, version, onChange, onSignedOut, onClose, published }: SeriesTools & {
  initial?: EditionVolume; volume?: string; onClose: () => void;
}) {
  const manifestForm = useId();
  const [edition, setEdition] = useState(initial?.edition ?? (initialVolume ? 'Default' : ''));
  const [volume, setVolume] = useState(initial?.volume ?? initialVolume ?? '');
  const [chapters, setChapters] = useState(initial?.chapters.join(', ') ?? '');
  const [ids, setIds] = useState(initial?.contentIds ?? []);
  const [absoluteNumbering, setAbsoluteNumbering] = useState(initial?.absoluteNumbering ?? false);
  const [full, setFull] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const valid = /^\d{1,6}(\.\d{1,6})?$/.test(volume.trim());
  const files = useSeriesList<Release>(valid ? url + '/edition-candidates?' + new URLSearchParams({ volume: volume.trim(), published: String(!!published) }) : '', version, onSignedOut);

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setBusy(true);
    setError('');
    try {
      await saveSeries(url + '/edition-volumes' + (published ? '?published=true' : ''), { edition, volume: volume.trim(), chapters: chapters.split(/[,\n]/).map(item => item.trim()).filter(Boolean),
        contentIds: ids, fullVolumeContentId: full, absoluteNumbering }, onSignedOut);
      onChange();
      onClose();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not save the edition coverage.');
    } finally {
      setBusy(false);
    }
  }

  return <section aria-label={initial ? 'Edit verified volume' : 'Add verified volume'} className="grid gap-3 rounded-lg border border-line p-3">
    <h3 className="m-0 text-base font-semibold">{initial ? 'Edit verified volume' : 'Add verified volume'}</h3>
    <form id={manifestForm} onSubmit={save}>
      <label className="grid gap-1">Edition <input disabled={!!initial} value={edition} maxLength={120} required
        placeholder="English digital edition" onChange={event => setEdition(event.target.value)} /></label>
      <label className="grid gap-1">Volume <input disabled={!!initial || !!initialVolume} value={volume} maxLength={13} required inputMode="decimal"
        onChange={event => { setVolume(event.target.value); setIds([]); setFull(null); }} /></label>
      <label className="grid gap-1">Verified chapters <textarea required value={chapters} maxLength={8000}
        onChange={event => setChapters(event.target.value)} placeholder="1-5, 5.5, Extra: Afterword" className="rounded-lg border border-control bg-field p-3" /></label>
      <p className="m-0 text-sm text-muted">Enter chapter labels or whole-number ranges such as 1-5. Enter decimal chapters separately. Select local files to link them to the edition.</p>
      <SelectionCheckbox label="Use absolute chapter numbers" showLabel checked={absoluteNumbering} onChange={() => setAbsoluteNumbering(value => !value)} />
      <p className="m-0 text-sm text-muted">Use this when the edition follows the series’ chapter numbering across volumes.</p>
      {files.error && <p role="alert" className="m-0 text-danger">Could not load indexed releases for this volume.</p>}
      {valid && !files.items && !files.error && <p role="status">Loading indexed files…</p>}
      {files.items && files.items.length > 0 && <FormGroup label="Indexed files in this edition">
        {files.items.map(file => <div key={file.contentId} className="min-w-0 rounded-lg border border-line bg-panel p-2.5">
          <label className="flex min-w-0 items-center gap-2 wrap-anywhere"><input type="checkbox" className="shrink-0"
            checked={ids.includes(file.contentId)} onChange={event => {
            setIds(current => event.target.checked ? [...current, file.contentId] : current.filter(id => id !== file.contentId));
            if (!event.target.checked && full === file.contentId) setFull(null);
          }} /><code>{file.relativePath}</code></label>
          {file.unresolvedVolume && ids.includes(file.contentId) && <label className="flex items-center gap-2">
            <input type="checkbox" checked={full === file.contentId} onChange={event => setFull(event.target.checked ? file.contentId : null)} />
            I verified this file contains every listed chapter
          </label>}
        </div>)}
      </FormGroup>}
      {error && <p role="alert" className="m-0 text-danger">{error}</p>}
      <div className="action-row justify-end">
        <Button variant="secondary" disabled={busy} onClick={onClose}>Cancel</Button>
        <Button type="submit" form={manifestForm} disabled={!valid || busy}>{busy ? 'Saving…' : 'Save verified volume'}</Button>
      </div>
    </form>
  </section>;
}

export function EditionCoverage({ url, version, onSignedOut, onChange, onBrowse, volume, editable = true, published, onEditStateChange, onReady }: SeriesTools & {
  onBrowse?: (number: string) => void; volume?: string; editable?: boolean; onEditStateChange?: (editing: boolean) => void; onReady?: () => void;
}) {
  const endpoint = url + '/edition-volumes';
  const { items, error } = useSeriesList<EditionVolume>(endpoint + (published ? '?published=true' : ''), version, onSignedOut);
  const ready = items !== null || error;
  useEffect(() => { if (ready) onReady?.(); }, [ready, onReady]);
  const [selectedId, setSelectedId] = useState('');
  const [editing, setEditing] = useState<'new' | EditionVolume | null>(null);
  const [removing, setRemoving] = useState<EditionVolume | null>(null);
  const [busy, setBusy] = useState(false);
  const [removeError, setRemoveError] = useState('');
  const notify = useToast();
  const visible = items?.filter(item => !volume || item.volume === volume);
  const selected = visible?.find(item => item.id === selectedId) ?? visible?.find(item => item.edition === 'Default') ?? visible?.[0];
  function edit(item: 'new' | EditionVolume | null) {
    setEditing(item);
    onEditStateChange?.(item !== null);
  }

  async function remove(item: EditionVolume) {
    if (busy) return;
    setBusy(true);
    setRemoveError('');
    try {
      const params = new URLSearchParams({ revision: item.revision, published: String(!!published) });
      const response = await csrfFetch(`${endpoint}/${item.id}?${params}`, {
        method: 'DELETE',
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(failure?.message ?? 'Could not remove the verified volume.');
      }
      setRemoving(null);
      setSelectedId('');
      notify('success', 'Verified volume removed.');
      onChange();
    } catch (failure) {
      setRemoveError(failure instanceof Error ? failure.message : 'Could not remove the verified volume.');
    } finally { setBusy(false); }
  }

  if (editing) return <ManifestEditor key={editing === 'new' ? 'new' : editing.id} initial={editing === 'new' ? undefined : editing}
    volume={volume} url={url} version={version} published={published} onChange={onChange}
    onSignedOut={onSignedOut} onClose={() => edit(null)} />;

  return <section aria-label="Volume coverage" className="surface grid gap-3 p-4">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <SectionHeader title={volume ? `Volume ${volume} editions` : 'Volume coverage'} />
      {editable && <Button variant="secondary" icon={Plus} onClick={() => edit('new')}>Add verified volume</Button>}
    </div>
    {error && <p role="alert" className="m-0 text-danger">Could not load volume coverage.</p>}
    {!items && !error && <p role="status">Loading edition volumes…</p>}
    {visible?.length === 0 && <p className="m-0 text-sm text-muted">Coverage is unknown until an edition has a verified chapter list.</p>}
    {visible && visible.length > 0 && <div className="action-row" aria-label="Verified volume map">
      {visible.map(item => <Button key={item.id} variant="secondary" aria-pressed={selected?.id === item.id} onClick={() => setSelectedId(item.id)}
        className={`${statusClasses[item.state]} aria-pressed:ring-2 aria-pressed:ring-accent`}>{item.edition} · Vol. {item.volume} · {states[item.state]}</Button>)}
    </div>}
    {selected && <div className="grid gap-2 rounded-lg border border-line bg-inset p-3">
      <strong>{selected.edition} · Volume {selected.volume}</strong>
      <ProgressBar value={selected.available.length} max={selected.chapters.length}
        aria-label="Verified chapter coverage" />
      <p className="m-0 text-sm text-muted">{selected.available.length} of {selected.chapters.length} verified chapters indexed</p>
      <details>
        <summary className="min-h-11 cursor-pointer py-2 text-sm font-semibold">Show chapter coverage</summary>
        <ul aria-label="Expected chapters" role="list" className="m-0 flex list-none flex-wrap gap-2 p-0">
          {selected.chapters.map(chapter => {
            const present = selected.available.includes(chapter);
            const status = present ? 'Indexed' : selected.state === 'unknown' ? 'Unknown' : 'Missing';
            return <li key={chapter} className={`rounded-md border px-2 py-1 text-xs ${present ? statusClasses.complete :
              selected.state === 'unknown' ? statusClasses.unknown : statusClasses.missing}`}>Ch. {chapter} · {status}</li>;
          })}
        </ul>
      </details>
      <div className="action-row">{onBrowse && <Button variant="ghost" onClick={() => onBrowse(selected.volume)}>View chapters</Button>}
        {editable && <>
          <Button variant="ghost" icon={Pencil} onClick={() => edit(selected)}>Edit verified volume</Button>
          <Button variant="ghost" icon={Trash2} className="text-danger"
            onClick={() => { setRemoveError(''); setRemoving(selected); }}>Remove verified volume</Button>
        </>}
      </div>
    </div>}
    {removing && <Modal title="Remove verified volume" onClose={() => { if (!busy) setRemoving(null); }}>
      <p className="m-0 wrap-anywhere">Remove Volume {removing.volume} from <strong>{removing.edition}</strong>?
        This removes the verified chapter list and edition links. Your files, file coverage, and reading progress are kept.</p>
      {removeError && <p role="alert" className="mb-0 text-sm text-danger">{removeError}</p>}
      <ModalFooter>
        <Button variant="ghost" disabled={busy} onClick={() => setRemoving(null)}>Cancel</Button>
        <Button variant="secondary" icon={Trash2} className="text-danger" disabled={busy} onClick={() => void remove(removing)}>
          {busy ? 'Removing…' : 'Remove verified volume'}
        </Button>
      </ModalFooter>
    </Modal>}
  </section>;
}
