import { useEffect, useMemo, useState } from 'react';
import { CoverageFieldInputs, CoverageHelp, saveCoverageChanges } from './FileCoverageEditor';
import { coverageChange, coverageLabels, coverageTarget } from './fileCoverage';
import { AssignVolumeEditor, EditionCoverage, SeriesChapterList } from './EditionCoverage';
import type { ChapterVolumeSelection } from './EditionCoverage';
import { ChapterIdentityReview } from './ChapterMappingEditor';
import { SelectionCheckbox } from './InventorySelection';
import { ROOTS_URL } from './library';
import type { MangaDexChapter, MangaDexPage } from './seriesChapterMap';
import type { Details } from './SeriesInfo';
import { SeriesStructureOverview } from './SeriesStructureOverview';
import { allowedMatch, buildChapterMap, buildSeriesStructure, effectiveChapterVolumes, inheritedFileVolume, localEvidence, mangaDexListedRange, mangaDexVolumeEntries, matchOverrideChapters, mismatchDescriptions, seriesChapterRanges } from './seriesChapterMap';
import type { ChapterVolume, FileMatch, Labels, MapFile, Mismatch } from './seriesChapterMap';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter } from './ui';

export type ChapterMapContext = { view: 'files' | 'structure' | 'editions' | 'sources'; volume?: string; assignment?: ChapterVolumeSelection };

type Props = {
  rootId: string; seriesKey: string; published?: boolean; version?: string;
  onSignedOut: () => void; onChange?: () => void; onClose: () => void;
  initialContext?: ChapterMapContext; volumes?: string[]; details?: Details | null;
};
type Fields = { volume: string; chapters: string; inheritChapters?: boolean; restore?: boolean; filledMismatches?: Mismatch[] };
type SavedMap = { providerId: string | null; entries: ChapterVolume[]; reviewed: ChapterVolume[] };
type FilePage = { items: MapFile[]; total: number };
const empty = { volume: '', chapters: '' };

function fields(labels: Labels, inheritVolume = false): Fields {
  return { ...coverageLabels(labels),
    inheritChapters: inheritVolume && !!labels.volume && !labels.chapters.length };
}

function formatMatch(labels: Labels) {
  return [labels.volume && `Vol. ${labels.volume}`, labels.chapters.length && `Ch. ${labels.chapters.join(', ')}`].filter(Boolean).join(' · ');
}

function filenameOrder(left: string | null, right: string | null) {
  return left === null ? Number(right !== null) : right === null ? -1 : left.localeCompare(right, undefined, { numeric: true });
}

export function SeriesChapterMapDialog({ rootId, seriesKey, published = false, version = '', onSignedOut, onChange, onClose,
  initialContext, volumes = [], details }: Props) {
  const linksUrl = `${ROOTS_URL}/${rootId}/series/${seriesKey}/provider-links?published=${published}&allowEmpty=true`;
  const mapUrl = `${ROOTS_URL}/${rootId}/series/${seriesKey}/chapter-volume-map?published=${published}`;
  const [savedMap, setSavedMap] = useState<SavedMap>();
  const [files, setFiles] = useState<MapFile[] | null>(null);
  const [references, setReferences] = useState<MangaDexChapter[]>([]);
  const [providerId, setProviderId] = useState<string>();
  const [linkedProviders, setLinkedProviders] = useState<{ provider: string; id: string }[]>([]);
  const [fileError, setFileError] = useState('');
  const [providerMessage, setProviderMessage] = useState('');
  const [drafts, setDrafts] = useState<Map<string, Fields>>(new Map());
  const [saving, setSaving] = useState(false);
  const [allowedMismatches, setAllowedMismatches] = useState<Set<Mismatch>>(new Set());
  const [loadingReferences, setLoadingReferences] = useState(true);
  const [revision, setRevision] = useState(0);
  const [view, setView] = useState<ChapterMapContext['view']>(initialContext?.view ?? 'structure');
  const [structureView, setStructureView] = useState<'overview' | 'assignments' | 'identities'>(initialContext?.assignment ? 'assignments' : 'overview');
  const [assignment, setAssignment] = useState(initialContext?.assignment);
  const [editionVolume, setEditionVolume] = useState(initialContext?.volume);
  const [editingEdition, setEditingEdition] = useState(false);
  const seriesUrl = `${ROOTS_URL}/${rootId}/series/${seriesKey}`;
  const changed = () => onChange?.();
  const [progress, setProgress] = useState<{ loaded: number; total: number }>();
  const [lookupFailed, setLookupFailed] = useState(false);
  const notify = useToast();
  const liveEntries = useMemo(() => mangaDexVolumeEntries(references), [references]);
  const useLiveMap = !!providerId && liveEntries.length > 0;
  // File associations inherit only the confirmed map, not a live preview.
  const effective = useMemo(() => effectiveChapterVolumes(savedMap?.entries ?? [], savedMap?.reviewed ?? []), [savedMap]);
  const chapterRanges = useMemo(() => seriesChapterRanges(effective), [effective]);
  const fallback = useMemo(() => (savedMap?.entries ?? []).map(entry => ({
    id: entry.chapter, ...entry, title: null, language: null, groups: [], pageCount: null,
  })), [savedMap]);
  const map = useMemo(() => buildChapterMap(useLiveMap ? references : [...references, ...fallback], files ?? [], effective, savedMap?.reviewed),
    [useLiveMap, references, fallback, files, effective, savedMap]);
  const savedVolumes = useMemo(() => new Map(savedMap?.entries.map(entry => [entry.chapter, entry.volume])), [savedMap]);
  const mapChanged = useLiveMap && !!savedMap && (liveEntries.length !== savedMap.entries.length ||
    liveEntries.some(entry => savedVolumes.get(entry.chapter) !== entry.volume));
  const structure = useMemo(() => buildSeriesStructure({ references, saved: savedMap?.entries ?? [], reviewed: savedMap?.reviewed ?? [],
    files: files ?? [], indexedVolumes: details?.volumes ?? volumes, totalVolumes: details?.metadata?.totalVolumes ?? null }),
    [references, savedMap, files, details, volumes]);
  const canUseProviderMatches = !!savedMap && !mapChanged && !loadingReferences;

  useEffect(() => {
    const request = new AbortController();
    setFiles(null);
    setSavedMap(undefined);
    setDrafts(new Map());
    setFileError('');
    setProviderId(undefined);
    setLinkedProviders([]);
    setProviderMessage('');
    setLookupFailed(false);
    setProgress(undefined);
    setReferences([]);
    setLoadingReferences(true);
    async function read<T>(url: string): Promise<T> {
      const response = await fetch(url, { signal: request.signal });
      if (response.status === 401) onSignedOut();
      if (!response.ok) {
        if (response.status === 404 && url === linksUrl)
          throw new Error('Link this series to MangaDex to look up chapter and volume matches.');
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(failure?.message ?? 'The request could not be completed.');
      }
      return response.json() as Promise<T>;
    }
    async function loadFiles() {
      const result: MapFile[] = [];
      const params = new URLSearchParams({ seriesKey, view: published ? 'library' : 'all', includeCoverage: 'true', suggestCoverage: 'true', limit: '250', sort: 'path' });
      for (let offset = 0; ; offset += 250) {
        params.set('offset', String(offset));
        const page = await read<FilePage>(`${ROOTS_URL}/${rootId}/files?${params}`);
        result.push(...page.items);
        if (offset + page.items.length >= page.total || !page.items.length) break;
      }
      if (!request.signal.aborted) setFiles([...new Map(result.map(file => [file.id, file])).values()]);
    }
    async function loadReferences() {
      const links = await read<{ provider: string; id: string }[]>(linksUrl);
      if (!request.signal.aborted) setLinkedProviders(links);
      const link = links.find(entry => entry.provider === 'mangadex');
      if (!link) {
        if (!request.signal.aborted) setProviderMessage('Link this series to MangaDex to look up chapter and volume matches.');
        return;
      }
      const result: MangaDexChapter[] = [];
      for (let offset = 0; ; ) {
        const query = new URLSearchParams({ offset: String(offset), compact: 'true', refresh: String(revision > 0) });
        const page = await read<MangaDexPage>(`/api/metadata/providers/mangadex/${link.id}/chapters?${query}`);
        result.push(...page.items);
        offset += page.limit;
        if (!request.signal.aborted) setProgress({ loaded: Math.min(offset, page.total), total: page.total });
        if (offset >= page.total) break;
        if (offset >= 10000 || page.limit <= 0) throw new Error('This MangaDex listing exceeds the chapter lookup limit.');
      }
      if (!request.signal.aborted) {
        setProviderId(link.id);
        setReferences(result);
        if (!result.length) setProviderMessage('MangaDex has no chapter listings for this series.');
      }
    }
    void loadFiles().catch(() => {
      if (!request.signal.aborted) setFileError('Could not load the series files.');
    });
    void read<SavedMap>(mapUrl).then(result => {
      if (!request.signal.aborted) setSavedMap(result);
    }).catch(() => { if (!request.signal.aborted) setProviderMessage('Could not read the saved series map.'); });
    void loadReferences().catch((failure: unknown) => {
      if (!request.signal.aborted) {
        setLookupFailed(true);
        setProviderMessage(failure instanceof Error ? failure.message : 'Could not load MangaDex chapters.');
      }
    }).finally(() => { if (!request.signal.aborted) setLoadingReferences(false); });
    return () => request.abort();
  }, [linksUrl, mapUrl, onSignedOut, published, revision, rootId, seriesKey, version]);

  const editable = (file: MapFile) => !!file.contentId && !!file.coverage;
  const initial = (file: MapFile) => {
    const evidence = file.coverage?.reviewed ? file.coverage : localEvidence(file);
    return fields({ ...evidence, volume: inheritedFileVolume(evidence, effective) }, file.coverage?.reviewed);
  };
  const keyFor = (file: MapFile) => file.contentId ?? file.id;
  const counts = useMemo(() => {
    const volumes = new Map<string | null, typeof map.rows>();
    for (const row of map.rows) {
      const group = volumes.get(row.volume) ?? [];
      group.push(row);
      volumes.set(row.volume, group);
    }
    return [...volumes].sort(([a], [b]) => filenameOrder(a, b));
  }, [map.rows]);

  const editableFiles = [...new Map((files ?? []).filter(editable).map(file => [keyFor(file), file])).values()];
  const restoring = [...drafts.values()].some(draft => draft.restore);
  const saveSeriesMap = mapChanged;
  const changes = editableFiles.flatMap(file => {
    const original = file.coverage ? fields(file.coverage) : empty;
    const draft = drafts.get(keyFor(file));
    if (!draft) return [];
    const value = draft;
    const defaultVolume = file.coverage ? inheritedFileVolume(file.coverage, effective) ?? '' : '';
    if (!draft?.restore && value.chapters === original.chapters && (value.volume === original.volume || value.volume === defaultVolume) &&
        (value.chapters.length > 0 || !draft || file.coverage?.reviewed || !formatMatch(localEvidence(file))))
      return [];
    const target = coverageTarget(file);
    return target ? [coverageChange(target, draft?.restore ? empty : value)] : [];
  });

  function setRow(file: MapFile, value: Fields) {
    setDrafts(current => new Map(current).set(keyFor(file), value));
  }

  function restoreEvidence(filesToRestore: MapFile[]) {
    setDrafts(current => {
      const updated = new Map(current);
      for (const file of filesToRestore) {
        if (file.coverage?.reviewed) updated.set(keyFor(file), { ...fields(localEvidence(file)), restore: true });
        else updated.delete(keyFor(file));
      }
      return updated;
    });
  }

  function matchedFields(match: FileMatch, chosen: Labels): Fields {
    const override = matchOverrideChapters(match, effective);
    return { ...fields(chosen, !override), ...(override ? { chapters: override } : {}), filledMismatches: match.mismatches };
  }

  function fillAll() {
    if (!canUseProviderMatches) return;
    setDrafts(current => {
      const result = new Map(current);
      for (const file of editableFiles) {
        if (current.has(keyFor(file))) continue;
        const match = map.matches.get(file.id);
        const chosen = allowedMatch(match, allowedMismatches, (current.get(keyFor(file)) ?? initial(file)).volume);
        if (match && chosen) result.set(keyFor(file), matchedFields(match, chosen));
      }
      return result;
    });
  }

  async function confirmStructure() {
    if (saving || !saveSeriesMap || !providerId || drafts.size) return;
    setSaving(true);
    try {
      if (!await saveCoverageChanges(rootId, published, [], onSignedOut, { seriesKey, providerId, entries: liveEntries })) return;
      setSavedMap(current => current && { ...current, entries: liveEntries });
      notify('success', 'Series chapter and volume map saved.');
      onChange?.();
    } catch (failure) {
      notify('error', failure instanceof Error ? failure.message : 'Could not save the series map.');
    } finally { setSaving(false); }
  }

  async function confirm() {
    if (saving || !changes.length) return;
    setSaving(true);
    try {
      const linkedProvider = providerId ?? savedMap?.providerId;
      const seriesMap = !restoring && linkedProvider ? { seriesKey, providerId: linkedProvider } : undefined;
      if (!await saveCoverageChanges(rootId, published, changes, onSignedOut, seriesMap)) return;
      notify('success', `Updated coverage for ${changes.length} ${changes.length === 1 ? 'file' : 'files'}.`);
      onChange?.();
      onClose();
    } catch (failure) {
      notify('error', failure instanceof Error ? failure.message : 'Could not save the file links.');
    } finally {
      setSaving(false);
    }
  }

  const canFill = canUseProviderMatches && editableFiles.some(file => !drafts.has(keyFor(file)) && allowedMatch(map.matches.get(file.id), allowedMismatches,
    initial(file).volume));
  const detectedMismatches = new Set([...map.matches.values()].flatMap(match => match.mismatches));

  const availableVolumes = [...new Set([...volumes, ...structure.volumes.map(item => item.volume)])]
    .sort((left, right) => filenameOrder(left, right));
  const editingStructure = !!assignment && published;
  const editing = saving || editingEdition || editingStructure;

  return <Modal title="Chapter and volume management" wide onClose={() => { if (!editing) onClose(); }}>
    <div className="grid gap-4">
      <div className="action-row" aria-label="Chapter map views">
        <Button variant="secondary" disabled={editing || drafts.size > 0} aria-pressed={view === 'structure'} onClick={() => { setStructureView('overview'); setView('structure'); }}>Series structure</Button>
        <Button variant="secondary" disabled={editing} aria-pressed={view === 'files'} onClick={() => setView('files')}>File associations</Button>
        <Button variant="secondary" disabled={editing || drafts.size > 0} aria-pressed={view === 'editions'} onClick={() => setView('editions')}>Editions</Button>
        <Button variant="secondary" disabled={editing || drafts.size > 0} aria-pressed={view === 'sources'} onClick={() => setView('sources')}>Metadata sources</Button>
      </div>
      {(view === 'files' || view === 'structure' || view === 'sources') && loadingReferences && <p role="status" className="m-0 text-sm text-muted">
        {progress?.total ? `Loading MangaDex chapters… ${progress.loaded.toLocaleString()} of ${progress.total.toLocaleString()} listings`
          : 'Loading MangaDex chapters…'}
      </p>}
      {(view === 'files' || view === 'structure' || view === 'sources') && providerMessage && <p className="m-0 text-sm text-muted">{providerMessage}</p>}
      {view === 'structure' && <>
        <p className="m-0 text-sm text-muted">Review the series independently of local files. Explicit chapter labels and reported publication totals are separate evidence.</p>
        {saveSeriesMap && <div className="grid gap-2 rounded-lg border border-line p-3">
          <p className="m-0 text-sm">New MangaDex chapter assignments are available. Confirming updates only the saved series map, not explicit file assignments.</p>
          <div className="action-row"><Button disabled={saving || !!drafts.size} onClick={() => void confirmStructure()}>Confirm series map</Button></div>
        </div>}
        {fileError && <p role="alert" className="m-0 text-sm text-danger">{fileError}</p>}
        {assignment && published ? <AssignVolumeEditor {...assignment} volumes={availableVolumes} url={seriesUrl}
          onSignedOut={onSignedOut} onChange={changed} onClose={() => setAssignment(undefined)} /> : <>
          <div className="action-row">
            <Button variant="secondary" aria-pressed={structureView === 'overview'} disabled={saving} onClick={() => setStructureView('overview')}>Volume overview</Button>
            <Button variant="secondary" aria-pressed={structureView === 'assignments'} disabled={saving} onClick={() => setStructureView('assignments')}>Chapter assignments</Button>
            <Button variant="secondary" aria-pressed={structureView === 'identities'} disabled={saving} onClick={() => setStructureView('identities')}>Advanced: chapter identities</Button>
          </div>
          {structureView === 'overview' ? <SeriesStructureOverview structure={structure} details={details} files={files}
            onFiles={() => { if (!saving) setView('files'); }} onAssignments={() => { if (!saving) setStructureView('assignments'); }}
            onEditions={volume => { if (!saving) { setEditionVolume(volume); setView('editions'); } }} /> :
          structureView === 'identities' ? <ChapterIdentityReview rootId={rootId} seriesKey={seriesKey} version={version}
            published={published} references={references.length ? references : fallback} onSignedOut={onSignedOut} onChange={onChange} /> :
            <>
              {!published && <p className="m-0 text-sm text-muted">Series chapter assignments are available after publication. Use Files and provider map to review Import coverage.</p>}
              <SeriesChapterList rootId={rootId} seriesKey={seriesKey} url={seriesUrl} version={version}
                onSignedOut={onSignedOut} onChange={changed} published={published} volume={null} canEditDetails={false}
                managementOnly onAssignChapters={setAssignment} />
            </>}
        </>}
      </>}
      {view === 'editions' && <>
        <p className="m-0 text-sm text-muted">Define an edition's volume membership and link verified local releases. This does not set physical chapter page boundaries.</p>
        {editionVolume && <div className="action-row"><strong>Volume {editionVolume}</strong>
          <Button variant="ghost" disabled={editingEdition} onClick={() => setEditionVolume(undefined)}>Show all editions</Button></div>}
        <EditionCoverage key={editionVolume ?? 'all-editions'} url={seriesUrl} version={version} published={published}
          volume={editionVolume} onSignedOut={onSignedOut} onChange={changed} onEditStateChange={setEditingEdition} />
      </>}
      {view === 'sources' && <section className="grid gap-3" aria-label="Structure metadata sources">
        <p className="m-0 text-sm text-muted">Series-level totals come from saved metadata. MangaDex currently supplies chapter release listings; other linked providers may not provide chapter composition.</p>
        <div className="grid gap-2 rounded-lg border border-line p-3">
          <strong>Saved series metadata</strong>
          <span className="text-sm text-muted">Reported volumes: {details?.metadata?.totalVolumes ?? 'Unknown'} · Reported chapter count: {details?.metadata?.totalChapters ?? 'Unknown'}</span>
          <span className="text-sm text-muted">{details?.metadata?.sourceLabel ?? 'Source not recorded'}</span>
        </div>
        {linkedProviders.map(link => <div key={link.provider + ':' + link.id} className="grid gap-1 rounded-lg border border-line p-3">
          <strong className="text-sm">{link.provider === 'mangadex' ? 'MangaDex' : link.provider}</strong>
          <span className="text-xs text-muted wrap-anywhere">{link.id}</span>
          {link.provider === 'mangadex' && <span className="text-sm text-muted">{references.length} live release listings · {savedMap?.entries.length ?? 0} saved chapter-volume assignments</span>}
        </div>)}
        {!linkedProviders.length && <p className="m-0 text-sm text-muted">No linked providers loaded.</p>}
        <div className="action-row"><Button variant="secondary" disabled={saving || loadingReferences || !!drafts.size} onClick={() => setRevision(value => value + 1)}>Refresh provider map</Button>
          {saveSeriesMap && <Button disabled={saving || !!drafts.size} onClick={() => void confirmStructure()}>Confirm series map</Button>}</div>
      </section>}
      {view === 'files' && <>
      {saveSeriesMap && <p className="m-0 text-sm text-muted">Confirm the updated map in Series structure before applying MangaDex matches. Manual file edits can be saved separately.</p>}
      {counts.length > 0 && <details open={files?.length === 0} className="rounded-lg border border-line p-3">
        <summary className="cursor-pointer font-semibold">Series map</summary>
        <div className="mt-2 grid gap-2">
          {counts.map(([volume, rows]) => <details key={volume ?? 'unassigned'} className="rounded border border-line p-2">
            <summary className="cursor-pointer text-sm">{volume ? `Volume ${volume}` : 'Volume unassigned'} · {rows.filter(row => row.chapter).length} chapters</summary>
            <ul className="my-2 grid gap-1 pl-5 text-sm">
              {[...rows].sort((a, b) => filenameOrder(a.chapter, b.chapter)).map(row => <li key={row.chapter ?? 'volume'}>
                {row.chapter ? `Chapter ${row.chapter}` : 'Volume coverage'}
                {' · '}{row.provider ? 'MangaDex' : 'Local'}
                {row.pageCounts.size > 0 && ` · ${[...row.pageCounts].sort((a, b) => a - b).join(' or ')} pages`}
                {' · '}{row.files.size ? `${row.files.size} ${row.files.size === 1 ? 'file' : 'files'}` : 'No linked file'}
              </li>)}
            </ul>
          </details>)}
        </div>
      </details>}
      <div className="action-row">
        <strong>Files {files && `(${files.length})`}</strong>
        <Button variant="secondary" disabled={saving || !canFill} onClick={fillAll}>Apply all MangaDex matches</Button>
        <Button variant="secondary" disabled={saving || !(drafts.size || editableFiles.some(file => file.coverage?.reviewed))}
          onClick={() => restoreEvidence(editableFiles)}>Restore all from local evidence</Button>
        <Button variant="ghost" disabled={saving || loadingReferences || !files || drafts.size > 0} onClick={() => setRevision(value => value + 1)}>Refresh map</Button>
      </div>
      {detectedMismatches.size > 0 && <fieldset className="grid gap-1 rounded-lg border border-line px-3 pb-2">
        <legend className="px-1 text-sm font-semibold">Allow matches with</legend>
        <div className="flex flex-wrap gap-x-5">
          {(Object.keys(mismatchDescriptions) as Mismatch[]).filter(kind => detectedMismatches.has(kind)).map(kind => (
            <SelectionCheckbox key={kind} label={mismatchDescriptions[kind]} checked={allowedMismatches.has(kind)}
              disabled={saving} showLabel className="flex min-h-11 items-center gap-2 text-sm" onChange={() => {
                setAllowedMismatches(previous => {
                  const next = new Set(previous);
                  if (next.has(kind)) next.delete(kind);
                  else next.add(kind);
                  return next;
                });
              }} />
          ))}
        </div>
      </fieldset>}
      {changes.length > 10000 && <p role="alert" className="m-0 text-sm text-danger">This selection exceeds the 10,000-file save limit.</p>}
      {fileError && <p role="alert" className="m-0 text-sm text-danger">{fileError}</p>}
      {!files && !fileError && <p role="status" className="m-0 text-sm text-muted">Loading all series files…</p>}
      {files?.length === 0 && <p className="m-0 text-sm text-muted">This series has no indexed files.</p>}
      {files && files.length > 0 && <><CoverageHelp /><p className="m-0 text-sm text-muted">Identical files share one assignment.</p></>}
      <ul className="m-0 grid list-none gap-3 p-0" aria-label="Series files">
        {files?.map(file => {
          const match = map.matches.get(file.id);
          const value = drafts.get(keyFor(file)) ?? initial(file);
          const inheritedRange = value.inheritChapters ? chapterRanges.get(value.volume) : undefined;
          const locked = saving || !editable(file);
          const chosen = allowedMatch(match, allowedMismatches, value.volume);
          const listedRange = match ? mangaDexListedRange(match) : undefined;
          const filledWithMismatch = !!value.filledMismatches?.length;
          return <li key={file.id} className={`grid gap-3 rounded-lg border p-3 md:grid-cols-[minmax(0,1fr)_minmax(0,1fr)]
            ${filledWithMismatch ? 'border-danger bg-inset' : 'border-line'}`}>
            <div className="min-w-0">
              <strong className="text-sm wrap-anywhere">{file.relativePath}</strong>
              {filledWithMismatch && <span className="ml-2 inline-flex rounded-full border border-danger px-2 py-0.5 text-xs font-semibold text-danger">Filled with mismatch</span>}
              <p className="m-0 text-sm text-muted">{match ? formatMatch(match.labels) : loadingReferences ? 'Checking MangaDex for a match…' :
                lookupFailed || !providerId ? 'MangaDex matches unavailable' : 'No MangaDex match'}</p>
              {value.restore && <p className="m-0 text-sm text-muted">Restoring local evidence on confirm</p>}
              {listedRange && <p className="m-0 text-sm text-muted">MangaDex lists chapters {listedRange}</p>}
              {match?.volumeOptions?.length && !match.labels.volume ? <p className="m-0 text-sm text-muted">Choose a volume from {match.volumeOptions.join(', ')}.</p> : null}
              <p className="m-0 text-xs text-muted">Local pages {file.pageCount ?? 'unknown'} · MangaDex {match && !match.labels.chapters.length ? 'listed volume pages' : 'pages'} {match?.pageCounts.length ? match.pageCounts.join(' or ') : 'unknown'}</p>
              {!!match?.mismatches.length && <p className="m-0 text-sm text-danger">{match.mismatches.map(kind => mismatchDescriptions[kind]).join(' · ')}</p>}
              {!editable(file) && <p className="m-0 text-sm text-muted">File identity unavailable. Scan the folder to enable editing.</p>}
            </div>
            <div className="grid min-w-0 grid-cols-[5rem_minmax(0,1fr)] gap-2">
              <CoverageFieldInputs relativePath={file.relativePath} value={value} disabled={locked} inheritedChapters={inheritedRange}
                onChange={(field, next) => setRow(file, { ...value, [field]: next, restore: false,
                  ...(field === 'chapters' ? { inheritChapters: false } : {}) })} />
              <div className="action-row col-span-2 justify-end">
                <Button variant="ghost" size="compact" disabled={locked} onClick={() => restoreEvidence([file])}>Restore evidence</Button>
                <Button variant="secondary" size="compact" disabled={locked || !chosen || !canUseProviderMatches}
                  onClick={() => { if (match && chosen) setRow(file, matchedFields(match, chosen)); }}>Apply MangaDex match</Button>
              </div>
            </div>
          </li>;
        })}
      </ul>
      </>}
    </div>
    {view === 'files' && <ModalFooter>
      <Button variant="secondary" disabled={saving} onClick={onClose}>Cancel</Button>
      <Button disabled={saving || !changes.length || changes.length > 10000} onClick={() => void confirm()}>
        {saving ? 'Saving…' : changes.length ? `Confirm ${changes.length} ${changes.length === 1 ? 'file' : 'files'}` : 'Confirm'}
      </Button>
    </ModalFooter>}
    {view !== 'files' && <ModalFooter><Button variant="secondary" disabled={editing} onClick={onClose}>Close</Button></ModalFooter>}
  </Modal>;
}
