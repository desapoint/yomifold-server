import { useEffect, useMemo, useState } from 'react';
import { CoverageFieldInputs, CoverageHelp, saveCoverageChanges } from './FileCoverageEditor';
import { coverageChange, coverageLabels, coverageTarget } from './fileCoverage';
import type { CoverageFields } from './fileCoverage';
import { AssignVolumeEditor, EditionCoverage, SeriesChapterList } from './EditionCoverage';
import type { ChapterVolumeSelection } from './EditionCoverage';
import { ChapterIdentityReview } from './ChapterMappingEditor';
import { ChapterNumberingDialog } from './ChapterNumberingDialog';
import { ChapterStartDialog } from './ChapterStartDialog';
import { ReleaseLayoutEditor } from './ReleaseLayoutEditor';
import { ROOTS_URL } from './library';
import { providerNames } from './MetadataSearch';
import type { Details } from './SeriesInfo';
import { SeriesStructureOverview } from './SeriesStructureOverview';
import { buildSeriesStructure, localEvidence } from './seriesStructure';
import type { ChapterVolume, MapFile, StructureEdition } from './seriesStructure';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter, SegmentedControl } from './ui';

export type ChapterMapContext = { view: 'files' | 'structure' | 'editions' | 'sources'; volume?: string; assignment?: ChapterVolumeSelection };
type Props = {
  rootId: string; seriesKey: string; published?: boolean; version?: string;
  onSignedOut: () => void; onChange?: () => void; onClose: () => void;
  initialContext?: ChapterMapContext; volumes?: string[]; details?: Details | null;
};
type Fields = CoverageFields & { restore?: boolean };
type FilePage = { items: MapFile[]; total: number };
const empty = { volume: '', chapters: '' };
const mapViews = [
  { value: 'structure', label: 'Series structure' },
  { value: 'files', label: 'File associations' },
  { value: 'editions', label: 'Editions' },
  { value: 'sources', label: 'Metadata sources' },
] as const;
const structureViews = [
  { value: 'overview', label: 'Volume overview' },
  { value: 'assignments', label: 'Chapter assignments' },
  { value: 'identities', label: 'Advanced: chapter identities' },
] as const;

export function SeriesChapterMapDialog({ rootId, seriesKey, published = false, version = '', onSignedOut, onChange, onClose,
  initialContext, volumes = [], details }: Props) {
  const seriesUrl = `${ROOTS_URL}/${rootId}/series/${seriesKey}`;
  const [files, setFiles] = useState<MapFile[] | null>(null);
  const [reviewed, setReviewed] = useState<ChapterVolume[]>([]);
  const [editions, setEditions] = useState<StructureEdition[]>([]);
  const [error, setError] = useState('');
  const [drafts, setDrafts] = useState<Map<string, Fields>>(new Map());
  const [saving, setSaving] = useState(false);
  const [revision, setRevision] = useState(0);
  const [view, setView] = useState<ChapterMapContext['view']>(initialContext?.view ?? 'structure');
  const [structureView, setStructureView] = useState<'overview' | 'assignments' | 'identities'>(initialContext?.assignment ? 'assignments' : 'overview');
  const [assignment, setAssignment] = useState(initialContext?.assignment);
  const [editionVolume, setEditionVolume] = useState(initialContext?.volume);
  const [editingEdition, setEditingEdition] = useState(false);
  const [releaseLayouts, setReleaseLayouts] = useState<{ file?: string } | null>(null);
  const [numberingFile, setNumberingFile] = useState<string | null>(null);
  const [chapterStartFile, setChapterStartFile] = useState<MapFile | null>(null);
  const notify = useToast();
  const currentVersion = `${version}:${revision}`;
  const changed = () => { setRevision(value => value + 1); onChange?.(); };

  useEffect(() => {
    const request = new AbortController();
    setFiles(null);
    setReviewed([]);
    setEditions([]);
    setError('');
    async function read<T>(url: string): Promise<T> {
      const response = await fetch(url, { signal: request.signal });
      if (response.status === 401) onSignedOut();
      if (!response.ok) throw Error('Could not load series structure.');
      return response.json() as Promise<T>;
    }
    function failed() {
      if (!request.signal.aborted) setError('Some series structure or file information could not be loaded. Reload before making changes.');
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
    void loadFiles().catch(failed);
    void read<ChapterVolume[]>(seriesUrl + '/reviewed-chapter-volumes?published=' + published).then(result => {
      if (!request.signal.aborted) setReviewed(result);
    }).catch(failed);
    void read<StructureEdition[]>(seriesUrl + '/edition-volumes?published=' + published).then(result => {
      if (!request.signal.aborted) setEditions(result);
    }).catch(failed);
    return () => request.abort();
  }, [seriesUrl, published, rootId, seriesKey, onSignedOut, currentVersion]);

  const structure = useMemo(() => buildSeriesStructure({ reviewed, editions, files: files ?? [],
    indexedVolumes: details?.volumes ?? volumes, totalVolumes: details?.metadata?.totalVolumes ?? null }),
    [reviewed, editions, files, details, volumes]);
  const availableVolumes = structure.volumes.map(item => item.volume);
  const keyFor = (file: MapFile) => file.contentId ?? file.id;
  const editable = (file: MapFile) => !!file.contentId && !!file.coverage;
  const initial = (file: MapFile) => file.coverage ? coverageLabels(file.coverage) : empty;
  const editableFiles = [...new Map((files ?? []).filter(editable).map(file => [keyFor(file), file])).values()];
  const changes = editableFiles.flatMap(file => {
    const draft = drafts.get(keyFor(file));
    const target = coverageTarget(file);
    if (!draft || !target) return [];
    const original = initial(file);
    if (!draft.restore && draft.volume === original.volume && draft.chapters === original.chapters) return [];
    return [coverageChange(target, draft.restore ? empty : draft)];
  });
  const editing = saving || editingEdition || (!!assignment && published);

  function setRow(file: MapFile, value: Fields) {
    setDrafts(current => new Map(current).set(keyFor(file), value));
  }
  function restoreEvidence(targets: MapFile[]) {
    setDrafts(current => {
      const updated = new Map(current);
      for (const file of targets) {
        if (file.coverage?.reviewed) updated.set(keyFor(file), { ...coverageLabels(localEvidence(file)), restore: true });
        else updated.delete(keyFor(file));
      }
      return updated;
    });
  }
  async function confirm() {
    if (saving || error || !changes.length) return;
    setSaving(true);
    try {
      if (!await saveCoverageChanges(rootId, published, changes, onSignedOut)) return;
      notify('success', `Updated coverage for ${changes.length} ${changes.length === 1 ? 'file' : 'files'}.`);
      onChange?.();
      onClose();
    } catch (failure) {
      notify('error', failure instanceof Error ? failure.message : 'Could not save file coverage.');
    } finally { setSaving(false); }
  }

  return <><Modal title="Chapter and volume management" wide onClose={() => { if (!editing && !numberingFile && !chapterStartFile) onClose(); }}>
    <div className="grid gap-4">
      <SegmentedControl label="Chapter map views" value={view} disabled={editing} compactOnNarrowScreens
        options={mapViews.map(option => ({ ...option, disabled: drafts.size > 0 && option.value !== 'files' }))}
        onChange={next => { if (next === 'structure') setStructureView('overview'); setView(next); }} />
      {error && <div role="alert" className="grid gap-2 rounded-lg border border-danger p-3 text-sm text-danger">
        {error}<div className="action-row"><Button variant="secondary" disabled={editing || drafts.size > 0} onClick={() => setRevision(value => value + 1)}>Reload</Button></div>
      </div>}
      {view === 'structure' && <>
        {assignment && published ? <AssignVolumeEditor {...assignment} volumes={availableVolumes} url={seriesUrl}
          onSignedOut={onSignedOut} onChange={changed} onClose={() => setAssignment(undefined)} /> : <>
          <SegmentedControl label="Series structure views" value={structureView} options={structureViews}
            onChange={setStructureView} compactOnNarrowScreens />
          {structureView === 'overview' ? <SeriesStructureOverview structure={structure} details={details} files={files}
            onFiles={() => setView('files')} onAssignments={() => setStructureView('assignments')}
            onEditions={volume => { setEditionVolume(volume); setView('editions'); }} /> :
          structureView === 'identities' ? <ChapterIdentityReview rootId={rootId} seriesKey={seriesKey} version={currentVersion}
            published={published} onSignedOut={onSignedOut} onChange={changed} /> :
            <>
              {!published && <p className="m-0 text-sm text-muted">Series chapter assignments are available after publication. Review Import coverage under File associations.</p>}
              <SeriesChapterList rootId={rootId} seriesKey={seriesKey} url={seriesUrl} version={currentVersion}
                onSignedOut={onSignedOut} onChange={changed} published={published} volume={null} canEditDetails={false}
                managementOnly onAssignChapters={setAssignment} />
            </>}
        </>}
      </>}
      {view === 'editions' && <>
        {published && files && <Button variant="secondary" className="justify-self-start" onClick={() => setReleaseLayouts({})}>Manage release layouts</Button>}
        <p className="m-0 text-sm text-muted">Define an edition's volume membership and link verified local releases. This does not set physical chapter page boundaries.</p>
        {editionVolume && <div className="action-row"><strong>Volume {editionVolume}</strong>
          <Button variant="ghost" disabled={editingEdition} onClick={() => setEditionVolume(undefined)}>Show all editions</Button></div>}
        <EditionCoverage key={editionVolume ?? 'all-editions'} url={seriesUrl} version={currentVersion} published={published}
          volume={editionVolume} onSignedOut={onSignedOut} onChange={changed} onEditStateChange={setEditingEdition} />
      </>}
      {view === 'sources' && <section className="grid gap-3" aria-label="Series metadata sources">
        <p className="m-0 text-sm text-muted">All metadata providers currently supply series-level information only. Chapter composition comes from local coverage and reviewed assignments or editions.</p>
        <div className="grid gap-2 rounded-lg border border-line p-3">
          <strong>Saved series metadata</strong>
          <span className="text-sm text-muted">Reported volumes: {details?.metadata?.totalVolumes ?? 'Unknown'} · Reported chapter count: {details?.metadata?.totalChapters ?? 'Unknown'}</span>
          <span className="text-sm text-muted">{details?.metadata?.sourceLabel ?? 'Source not recorded'}</span>
        </div>
        {(details?.providerLinks ?? details?.metadata?.providerLinks ?? []).map(link => <div key={link.provider + ':' + link.id} className="grid gap-1 rounded-lg border border-line p-3">
          <strong className="text-sm">{providerNames[link.provider] ?? link.provider}</strong>
          <span className="text-xs text-muted wrap-anywhere">{link.id}</span>
        </div>)}
      </section>}
      {view === 'files' && <>
        <CoverageHelp />
        <p className="m-0 text-sm text-muted">Edit file associations or compare the numbering evidence from local releases.</p>
        <div className="action-row">
          <Button variant="secondary" disabled={saving || !editableFiles.some(file => file.coverage?.reviewed)} onClick={() => restoreEvidence(editableFiles)}>Restore reviewed files to detected evidence</Button>
          <Button variant="ghost" disabled={saving || !drafts.size} onClick={() => setDrafts(new Map())}>Discard drafts</Button>
          <span className="text-sm text-muted">{changes.length} file assignments to update</span>
        </div>
        {!files && !error && <p role="status" className="m-0 text-sm text-muted">Loading local files…</p>}
        {files?.length === 0 && <p className="m-0 text-sm text-muted">No indexed files for this series.</p>}
        <ul className="m-0 grid list-none gap-2 p-0" aria-label="File associations">
          {(files ?? []).map(file => {
            const value = drafts.get(keyFor(file)) ?? initial(file);
            const detected = coverageLabels(localEvidence(file));
            const locked = saving || !editable(file) || !!error;
            const hasChapterStarts = published && file.contentId && ((file.coverage?.chapters.length ?? 0) > 1 ||
              editions.some(edition => edition.chapters.length > 1 && edition.contentIds.includes(file.contentId!)));
            return <li key={file.id} className="grid gap-3 rounded-lg border border-line p-3 md:grid-cols-[minmax(0,1fr)_minmax(0,1fr)]">
              <div className="min-w-0">
                <strong className="text-sm wrap-anywhere">{file.relativePath}</strong>
                <p className="m-0 text-xs text-muted">{file.pageCount ?? 'Unknown'} local pages · {file.coverage?.reviewed ? 'Reviewed coverage' : 'Indexed coverage'}</p>
                <p className="m-0 text-sm text-muted">Detected: {detected.volume ? 'Vol. ' + detected.volume : 'Volume unknown'} · {detected.chapters ? 'Ch. ' + detected.chapters : 'Chapters unknown'}</p>
                {file.coverage?.reviewed && <p className="m-0 text-sm text-muted">Saved: {initial(file).volume || 'Unknown volume'} · {initial(file).chapters || 'No explicit chapters'}</p>}
                {!editable(file) && <p className="m-0 text-sm text-muted">File identity unavailable. Scan the folder to enable editing.</p>}
              </div>
              <div className="grid min-w-0 grid-cols-[5rem_minmax(0,1fr)] gap-2">
                <CoverageFieldInputs relativePath={file.relativePath} value={value} disabled={locked}
                  onChange={(field, next) => setRow(file, { ...value, [field]: next, restore: false })} />
                <div className="action-row col-span-2 justify-end">
                  {published && <Button variant="ghost" size="compact" disabled={saving || !file.contentId}
                    aria-label={`Map pages for ${file.relativePath}`} onClick={() => setReleaseLayouts({ file: file.id })}>Map pages</Button>}
                  <Button variant="ghost" size="compact" disabled={saving || !file.contentId}
                    aria-label={`Review numbering for ${file.relativePath}`} onClick={() => setNumberingFile(file.id)}>Review numbering</Button>
                  {hasChapterStarts && <Button variant="ghost" size="compact" disabled={locked || drafts.has(keyFor(file))}
                    aria-label={`Set chapter starts for ${file.relativePath}`} onClick={() => setChapterStartFile(file)}>Set chapter starts</Button>}
                  <Button variant="ghost" size="compact" disabled={locked} onClick={() => restoreEvidence([file])}>Restore evidence</Button>
                </div>
              </div>
            </li>;
          })}
        </ul>
      </>}
    </div>
    {view === 'files' ? <ModalFooter>
      <Button variant="secondary" disabled={saving} onClick={onClose}>Cancel</Button>
      <Button disabled={saving || !!error || !changes.length || changes.length > 10000} onClick={() => void confirm()}>
        {saving ? 'Saving…' : changes.length ? `Confirm ${changes.length} ${changes.length === 1 ? 'file' : 'files'}` : 'Confirm'}
      </Button>
    </ModalFooter> : <ModalFooter><Button variant="secondary" disabled={editing} onClick={onClose}>Close</Button></ModalFooter>}
  </Modal>
    {releaseLayouts && files && <ReleaseLayoutEditor url={seriesUrl + '/release-layouts'} rootId={rootId} seriesKey={seriesKey} files={files}
      initialFile={releaseLayouts.file} onClose={() => setReleaseLayouts(null)} onSignedOut={onSignedOut} />}
    {numberingFile && <ChapterNumberingDialog endpoint={`${seriesUrl}/chapter-numbering/${encodeURIComponent(numberingFile)}?published=${published}`}
      onClose={() => setNumberingFile(null)} onSignedOut={onSignedOut} />}
    {chapterStartFile?.contentId && <ChapterStartDialog rootId={rootId} seriesKey={chapterStartFile.seriesKey}
      fileId={chapterStartFile.id} contentId={chapterStartFile.contentId} path={chapterStartFile.relativePath}
      onClose={() => setChapterStartFile(null)} onSignedOut={onSignedOut} />}
  </>;
}
