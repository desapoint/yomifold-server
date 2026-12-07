import { useEffect, useMemo, useState } from 'react';
import { getCsrfToken } from './api';
import { ChapterIdentityReview } from './ChapterMappingEditor';
import { SelectionCheckbox } from './InventorySelection';
import { ROOTS_URL } from './library';
import type { MangaDexChapter, MangaDexPage } from './seriesChapterMap';
import { allowedMatch, buildChapterMap, effectiveChapterVolumes, inheritedFileVolume, localEvidence, mangaDexListedRange, mangaDexVolumeEntries, matchOverrideChapters, mismatchDescriptions, seriesChapterRanges } from './seriesChapterMap';
import type { ChapterVolume, FileMatch, Labels, MapFile, Mismatch } from './seriesChapterMap';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter } from './ui';

type Props = {
  rootId: string; seriesKey: string; published?: boolean; version?: string;
  onSignedOut: () => void; onChange?: () => void; onClose: () => void;
};
type Fields = { volume: string; chapters: string; inheritChapters?: boolean; restore?: boolean; filledMismatches?: Mismatch[] };
type SavedMap = { providerId: string | null; entries: ChapterVolume[]; reviewed: ChapterVolume[] };
type FilePage = { items: MapFile[]; total: number };
const empty = { volume: '', chapters: '' };

function fields(labels: Labels, inheritVolume = false): Fields {
  return { volume: labels.volume ?? '', chapters: labels.chapters.join(', '),
    inheritChapters: inheritVolume && !!labels.volume && !labels.chapters.length };
}

function formatMatch(labels: Labels) {
  return [labels.volume && `Vol. ${labels.volume}`, labels.chapters.length && `Ch. ${labels.chapters.join(', ')}`].filter(Boolean).join(' · ');
}

function filenameOrder(left: string | null, right: string | null) {
  return left === null ? Number(right !== null) : right === null ? -1 : left.localeCompare(right, undefined, { numeric: true });
}

export function SeriesChapterMapDialog({ rootId, seriesKey, published = false, version = '', onSignedOut, onChange, onClose }: Props) {
  const linksUrl = `${ROOTS_URL}/${rootId}/series/${seriesKey}/provider-links?published=${published}&allowEmpty=true`;
  const mapUrl = `${ROOTS_URL}/${rootId}/series/${seriesKey}/chapter-volume-map?published=${published}`;
  const [savedMap, setSavedMap] = useState<SavedMap>();
  const [files, setFiles] = useState<MapFile[] | null>(null);
  const [references, setReferences] = useState<MangaDexChapter[]>([]);
  const [providerId, setProviderId] = useState<string>();
  const [fileError, setFileError] = useState('');
  const [providerMessage, setProviderMessage] = useState('');
  const [drafts, setDrafts] = useState<Map<string, Fields>>(new Map());
  const [saving, setSaving] = useState(false);
  const [allowedMismatches, setAllowedMismatches] = useState<Set<Mismatch>>(new Set());
  const [loadingReferences, setLoadingReferences] = useState(true);
  const [revision, setRevision] = useState(0);
  const [identityReview, setIdentityReview] = useState(false);
  const [progress, setProgress] = useState<{ loaded: number; total: number }>();
  const [lookupFailed, setLookupFailed] = useState(false);
  const notify = useToast();
  const liveEntries = useMemo(() => mangaDexVolumeEntries(references), [references]);
  const useLiveMap = !!providerId && liveEntries.length > 0;
  const providerEntries = useLiveMap ? liveEntries : savedMap?.entries;
  const effective = useMemo(() => effectiveChapterVolumes(providerEntries ?? [], savedMap?.reviewed ?? []), [providerEntries, savedMap]);
  const chapterRanges = useMemo(() => seriesChapterRanges(effective), [effective]);
  const fallback = useMemo(() => (savedMap?.entries ?? []).map(entry => ({
    id: entry.chapter, ...entry, title: null, language: null, groups: [], pageCount: null,
  })), [savedMap]);
  const map = useMemo(() => buildChapterMap(useLiveMap ? references : [...references, ...fallback], files ?? [], effective, savedMap?.reviewed),
    [useLiveMap, references, fallback, files, effective, savedMap]);
  const savedVolumes = useMemo(() => new Map(savedMap?.entries.map(entry => [entry.chapter, entry.volume])), [savedMap]);
  const mapChanged = useLiveMap && !!savedMap && (liveEntries.length !== savedMap.entries.length ||
    liveEntries.some(entry => savedVolumes.get(entry.chapter) !== entry.volume));

  useEffect(() => {
    const request = new AbortController();
    setFiles(null);
    setDrafts(new Map());
    setFileError('');
    setProviderId(undefined);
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
  }, [linksUrl, mapUrl, onSignedOut, published, revision, rootId, seriesKey]);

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
  const saveSeriesMap = mapChanged && !restoring;
  const changes = editableFiles.flatMap(file => {
    const original = file.coverage ? fields(file.coverage) : empty;
    const draft = drafts.get(keyFor(file));
    if (restoring && !draft) return [];
    const value = draft ?? initial(file);
    const defaultVolume = file.coverage ? inheritedFileVolume(file.coverage, effective) ?? '' : '';
    if (!draft?.restore && value.chapters === original.chapters && (value.volume === original.volume || value.volume === defaultVolume) &&
        (value.chapters.length > 0 || !draft || file.coverage?.reviewed || !formatMatch(localEvidence(file))))
      return [];
    return [{ fileId: file.id, contentId: file.contentId, seriesKey: file.seriesKey, revision: file.coverage!.revision,
      volume: draft?.restore ? '' : value.volume,
      chapters: draft?.restore ? [] : value.chapters.split(/[,\n]/).map(chapter => chapter.trim()).filter(Boolean) }];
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
    setDrafts(current => {
      const result = new Map(current);
      for (const file of editableFiles) {
        const match = map.matches.get(file.id);
        const chosen = allowedMatch(match, allowedMismatches, (current.get(keyFor(file)) ?? initial(file)).volume);
        if (match && chosen) result.set(keyFor(file), matchedFields(match, chosen));
      }
      return result;
    });
  }

  async function confirm() {
    if (saving || (!changes.length && !saveSeriesMap)) return;
    setSaving(true);
    try {
      const linkedProvider = providerId ?? savedMap?.providerId;
      const seriesMap = !restoring && linkedProvider ? { seriesKey, providerId: linkedProvider,
        ...(saveSeriesMap ? { entries: liveEntries } : {}) } : undefined;
      const response = await fetch(`${ROOTS_URL}/${rootId}/file-coverage?published=${published}`, {
        method: 'PUT', headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ changes, seriesMap }),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(failure?.message ?? 'Could not save the file links. Check the volume numbers and chapter ranges.');
      }
      notify('success', saveSeriesMap ? 'Series chapter and volume map saved.' :
        `Updated coverage for ${changes.length} ${changes.length === 1 ? 'file' : 'files'}.`);
      onChange?.();
      onClose();
    } catch (failure) {
      notify('error', failure instanceof Error ? failure.message : 'Could not save the file links.');
    } finally {
      setSaving(false);
    }
  }

  const canFill = editableFiles.some(file => allowedMatch(map.matches.get(file.id), allowedMismatches,
    (drafts.get(keyFor(file)) ?? initial(file)).volume));
  const detectedMismatches = new Set([...map.matches.values()].flatMap(match => match.mismatches));

  return <Modal title="Chapter and volume map" wide onClose={() => { if (!saving) onClose(); }}>
    <div className="grid gap-4">
      <div className="action-row" aria-label="Chapter map views">
        <Button variant="secondary" aria-pressed={!identityReview} onClick={() => setIdentityReview(false)}>Files and volumes</Button>
        <Button variant="secondary" aria-pressed={identityReview} onClick={() => setIdentityReview(true)}>Chapter identities</Button>
      </div>
      {loadingReferences && <p role="status" className="m-0 text-sm text-muted">
        {progress?.total ? `Loading MangaDex chapters… ${progress.loaded.toLocaleString()} of ${progress.total.toLocaleString()} listings`
          : 'Loading MangaDex chapters…'}
      </p>}
      {providerMessage && <p className="m-0 text-sm text-muted">{providerMessage}</p>}
      {identityReview && saveSeriesMap && <p className="m-0 text-sm text-muted">
        Confirm the series map in Files and volumes to make newly listed chapters available for identity review.
      </p>}
      {identityReview ? <ChapterIdentityReview rootId={rootId} seriesKey={seriesKey} version={version}
        published={published} references={references.length ? references : fallback} onSignedOut={onSignedOut} onChange={onChange} /> : <>
      {saveSeriesMap && <p className="m-0 text-sm text-muted">Confirm to update the series map. Chapter files can use this map for their volumes.</p>}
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
      {files && files.length > 0 && <p className="m-0 text-sm text-muted">Use a hyphen for ranges, such as 8-14. Identical files share one assignment.</p>}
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
              <label className="grid gap-1 text-sm">Volume
                <input aria-label={`Volume for ${file.relativePath}`} maxLength={13} inputMode="decimal" value={value.volume} disabled={locked}
                  onChange={event => setRow(file, { ...value, volume: event.target.value, restore: false })} />
              </label>
              <label className="grid min-w-0 gap-1 text-sm">Chapters
                <input aria-label={`Chapters for ${file.relativePath}`} maxLength={7500} placeholder="8-14, 14.5" value={inheritedRange ?? value.chapters} disabled={locked}
                  onChange={event => setRow(file, { ...value, chapters: event.target.value, inheritChapters: false, restore: false })} />
                {inheritedRange && <span className="text-xs text-muted">From the series map. Edit to override for this file.</span>}
              </label>
              <div className="action-row col-span-2 justify-end">
                <Button variant="ghost" size="compact" disabled={locked} onClick={() => restoreEvidence([file])}>Restore evidence</Button>
                <Button variant="secondary" size="compact" disabled={locked || !chosen}
                  onClick={() => { if (match && chosen) setRow(file, matchedFields(match, chosen)); }}>Apply MangaDex match</Button>
              </div>
            </div>
          </li>;
        })}
      </ul>
      </>}
    </div>
    {!identityReview && <ModalFooter>
      <Button variant="secondary" disabled={saving} onClick={onClose}>Cancel</Button>
      <Button disabled={saving || (!changes.length && !saveSeriesMap) || changes.length > 10000} onClick={() => void confirm()}>
        {saving ? 'Saving…' : changes.length ? `Confirm ${changes.length} ${changes.length === 1 ? 'file' : 'files'}` : saveSeriesMap ? 'Confirm series map' : 'Confirm'}
      </Button>
    </ModalFooter>}
  </Modal>;
}
