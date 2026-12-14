import { useEffect, useMemo, useRef, useState } from 'react';
import { PageControls } from './CatalogInventory';
import { CoverageFieldInputs, CoverageHelp, saveCoverageChanges } from './FileCoverageEditor';
import { coverageChange, coverageLabels, coverageTarget } from './fileCoverage';
import type { CoverageFields } from './fileCoverage';
import { AssignVolumeEditor, EditionCoverage } from './EditionCoverage';
import type { ChapterVolumeSelection } from './EditionCoverage';
import { ChapterIdentityReview } from './ChapterMappingEditor';
import { ChapterNumberingDialog } from './ChapterNumberingDialog';
import { ChapterStartDialog } from './ChapterStartDialog';
import { ReleaseLayoutEditor } from './ReleaseLayoutEditor';
import { SimplePageMapping } from './SimplePageMapping';
import type { ReleaseWorkspaceView } from './ReleaseLayoutEditor';
import { ROOTS_URL } from './library';
import { providerNames } from './MetadataSearch';
import { usePageSize } from './PageSize';
import { ChapterCountOverview } from './ProvisionalChapters';
import { Select } from './Select';
import type { Details } from './SeriesInfo';
import { SeriesStructureOverview } from './SeriesStructureOverview';
import { buildSeriesStructure, localEvidence } from './seriesStructure';
import type { ChapterVolume, MapFile, StructureEdition } from './seriesStructure';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter, SegmentedControl, WorkspaceLoading } from './ui';

type ReviewView = 'files' | 'structure' | 'editions' | 'identities' | 'sources';
export type ChapterMapContext = { view: ReviewView | ReleaseWorkspaceView; file?: string; volume?: string; assignment?: ChapterVolumeSelection };
type Props = {
  rootId: string; seriesKey: string; published?: boolean; version?: string;
  onSignedOut: () => void; onChange?: () => void; onClose: () => void;
  onBrowseChapters?: (volume?: string) => void;
  initialContext?: ChapterMapContext; volumes?: string[]; details?: Details | null;
};
type Fields = CoverageFields & { restore?: boolean };
type FilePage = { items: MapFile[]; total: number };
const empty = { volume: '', chapters: '' };
const fileReviewFilters = [
  { value: 'all', label: 'All coverage' },
  { value: 'reviewed', label: 'Reviewed' },
  { value: 'unassigned', label: 'Unassigned' },
  { value: 'edited', label: 'Draft edits' },
] as const;
const mapViews = [
  { value: 'structure', label: 'Volume overview' },
  { value: 'files', label: 'File associations' },
  { value: 'editions', label: 'Verified editions' },
  { value: 'identities', label: 'Chapter identities' },
  { value: 'sources', label: 'Metadata sources' },
] as const;
const noFiles: MapFile[] = [];
const noReviewed: ChapterVolume[] = [];
const noEditions: StructureEdition[] = [];

export function SeriesChapterMapDialog({ rootId, seriesKey, published = false, version = '', onSignedOut, onChange, onClose,
  initialContext, volumes = [], details, onBrowseChapters }: Props) {
  const seriesUrl = `${ROOTS_URL}/${rootId}/series/${seriesKey}`;
  const [loaded, setLoaded] = useState<{ key: string; files: MapFile[]; reviewed: ChapterVolume[]; editions: StructureEdition[] }>();
  const [failure, setFailure] = useState<{ key: string; message: string }>();
  const [drafts, setDrafts] = useState<Map<string, Fields>>(new Map());
  const [search, setSearch] = useState('');
  const [fileFilter, setFileFilter] = useState<typeof fileReviewFilters[number]['value']>('all');
  const [requestedFileOffset, setFileOffset] = useState(0);
  const fileReviewPageSize = usePageSize();
  const [saving, setSaving] = useState(false);
  const [revision, setRevision] = useState(0);
  const initialView = initialContext?.view ?? 'structure';
  const releaseView = initialView === 'mapping' || initialView === 'correspondence' || initialView === 'management' ? initialView : undefined;
  const [view, setView] = useState<ReviewView>(releaseView ? 'structure' : initialView as ReviewView);
  const assignment = published ? initialContext?.assignment : undefined;
  const [editionVolume, setEditionVolume] = useState(initialContext?.volume);
  const [editingEdition, setEditingEdition] = useState(false);
  const directMapping = published && !!releaseView;
  const [advancedMapping, setAdvancedMapping] = useState(releaseView !== undefined && releaseView !== 'mapping');
  const mappingChanged = useRef(false);
  function closeMapping() {
    if (mappingChanged.current) { mappingChanged.current = false; changed(); }
    onClose();
  }
  const [numberingFile, setNumberingFile] = useState<string | null>(null);
  const [chapterStartFile, setChapterStartFile] = useState<MapFile | null>(null);
  const notify = useToast();
  const currentVersion = `${version}:${revision}`;
  const changed = () => { setRevision(value => value + 1); onChange?.(); };

  const needsStructure = !assignment && !directMapping && (view === 'structure' || view === 'files');
  const needsSuggestions = needsStructure && view === 'files';
  const inventoryKey = directMapping || needsStructure ? `${currentVersion}:${directMapping}:${needsSuggestions}` : '';
  const inventory = loaded?.key === inventoryKey ? loaded : undefined;
  const files = inventory?.files;
  const reviewed = inventory?.reviewed ?? noReviewed;
  const editions = inventory?.editions ?? noEditions;
  const error = failure?.key === inventoryKey ? failure.message : '';

  useEffect(() => {
    if (!inventoryKey || inventory) return;
    const request = new AbortController();
    async function read<T>(url: string): Promise<T> {
      const response = await fetch(url, { signal: request.signal });
      if (response.status === 401) onSignedOut();
      if (!response.ok) throw Error('Could not load series structure.');
      return response.json() as Promise<T>;
    }
    async function loadFiles() {
      const limit = 500;
      const result: MapFile[] = [];
      const params = new URLSearchParams({ seriesKey, view: published ? 'library' : 'all',
        includeCoverage: 'true', suggestCoverage: String(needsSuggestions), limit: String(limit), sort: 'path' });
      for (let offset = 0; ; offset += limit) {
        params.set('offset', String(offset));
        const page = await read<FilePage>(`${ROOTS_URL}/${rootId}/files?${params}`);
        result.push(...page.items);
        if (offset + page.items.length >= page.total || !page.items.length) break;
      }
      return [...new Map(result.map(file => [file.id, file])).values()];
    }
    void Promise.all([
      loadFiles(),
      needsStructure ? read<ChapterVolume[]>(seriesUrl + '/reviewed-chapter-volumes?published=' + published) : noReviewed,
      needsStructure ? read<StructureEdition[]>(seriesUrl + '/edition-volumes?published=' + published) : noEditions,
    ]).then(([files, reviewed, editions]) => {
      if (!request.signal.aborted) setLoaded({ key: inventoryKey, files, reviewed, editions });
    }).catch(() => {
      if (!request.signal.aborted) {
        setFailure({ key: inventoryKey, message: 'Could not load the mapping information.' });
        request.abort();
      }
    });
    return () => request.abort();
  }, [inventoryKey, inventory, needsSuggestions, needsStructure, seriesUrl, published, rootId, seriesKey, onSignedOut]);

  const structure = useMemo(() => !needsStructure && !assignment ? null : buildSeriesStructure({ reviewed, editions, files: files ?? noFiles,
    indexedVolumes: details?.volumes ?? volumes, totalVolumes: details?.metadata?.totalVolumes ?? null,
    catalogChapters: published ? details?.chapters : undefined }),
    [needsStructure, assignment, reviewed, editions, files, details, volumes, published]);
  const availableVolumes = structure?.volumes.map(item => item.volume) ?? [];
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
  const searchText = search.trim().toLowerCase();
  const editedContent = new Set(changes.map(change => change.contentId));
  const editionContent = new Set(editions.flatMap(edition => edition.contentIds));
  const filteredFiles = (files ?? []).filter(file => {
    const draft = drafts.get(keyFor(file));
    const value = draft ?? initial(file);
    const unassigned = draft ? !value.volume.trim() && !value.chapters.trim() && !editionContent.has(file.contentId ?? '')
      : structure?.unassignedFiles.has(file.id);
    return (!searchText || [file.relativePath, value.volume, value.chapters].some(item => item.toLowerCase().includes(searchText))) &&
      (fileFilter === 'all' || fileFilter === 'reviewed' && file.coverage?.reviewed ||
        fileFilter === 'unassigned' && unassigned || fileFilter === 'edited' && file.contentId && editedContent.has(file.contentId));
  });
  const fileOffset = Math.min(Math.floor(requestedFileOffset / fileReviewPageSize),
    Math.max(0, Math.ceil(filteredFiles.length / fileReviewPageSize) - 1)) * fileReviewPageSize;
  const visibleFiles = filteredFiles.slice(fileOffset, fileOffset + fileReviewPageSize);
  const editing = saving || editingEdition;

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

  if (assignment) return <AssignVolumeEditor {...assignment} volumes={availableVolumes} url={seriesUrl}
    onSignedOut={onSignedOut} onChange={changed} onClose={onClose} />;

  const loadingInventory = <>{error ? <div className="action-row">
    <p role="alert" className="m-0 text-sm text-danger">{error}</p>
    <Button variant="secondary" onClick={() => setRevision(value => value + 1)}>Retry</Button>
  </div> : <WorkspaceLoading>{directMapping ? 'Loading source files…' : 'Loading series structure…'}</WorkspaceLoading>}</>;

  if (directMapping) {
    if (!files) return <Modal title="Map pages" onClose={onClose}>{loadingInventory}</Modal>;
    return advancedMapping ?
      <ReleaseLayoutEditor url={seriesUrl + '/release-layouts'} rootId={rootId} seriesKey={seriesKey} files={files}
        initialFile={initialContext?.file} initialVolume={initialContext?.volume} initialView={releaseView}
        reportedTotal={details?.metadata?.totalChapters} onClose={closeMapping}
        onSimpleMode={() => setAdvancedMapping(false)} onInventoryChanged={changed} onSignedOut={onSignedOut} />
      : <SimplePageMapping url={seriesUrl + '/release-layouts'} files={files} initialFile={initialContext?.file}
        initialVolume={initialContext?.volume}
        preferredContent={details?.volumeReading.find(reading => reading.volume === initialContext?.volume)?.contentId}
        onClose={closeMapping} onAdvanced={() => setAdvancedMapping(true)}
        onSaved={() => { mappingChanged.current = true; }} onSignedOut={onSignedOut} />;
  }

  return <><Modal title="Chapter and volume management" wide onClose={() => { if (!editing && !numberingFile && !chapterStartFile) onClose(); }}>
    <div className="grid min-w-0 gap-3">
      <SegmentedControl label="Chapter map views" value={view} disabled={editing} compactOnNarrowScreens
        options={mapViews.filter(option => option.value !== 'sources' || !published)
          .map(option => ({ ...option, disabled: drafts.size > 0 && option.value !== 'files' }))}
        onChange={setView} />
      {needsStructure && !inventory && loadingInventory}
      {view === 'structure' && inventory && structure && <SeriesStructureOverview structure={structure} details={details} files={files ?? null}
        onFiles={() => setView('files')} onBrowseChapters={onBrowseChapters}
        onEditions={volume => { setEditionVolume(volume); setView('editions'); }} />}
      {view === 'identities' && <ChapterIdentityReview rootId={rootId} seriesKey={seriesKey} version={currentVersion}
        published={published} onSignedOut={onSignedOut} onChange={changed} />}
      {view === 'editions' && <>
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
          <span className="text-sm text-muted">Reported volumes: {details?.metadata?.totalVolumes ?? 'Unknown'}</span>
          {details?.chapterSummary && <ChapterCountOverview summary={details.chapterSummary} allowPreview={false} onViewChapters={onClose} />}
        </div>
        {(details?.providerLinks ?? details?.metadata?.providerLinks ?? []).map(link => <div key={link.provider + ':' + link.id} className="grid gap-1 rounded-lg border border-line p-3">
          <strong className="text-sm">{providerNames[link.provider] ?? link.provider}</strong>
          <span className="text-xs text-muted wrap-anywhere">{link.id}</span>
        </div>)}
      </section>}
      {view === 'files' && inventory && <>
        <CoverageHelp />
        <p className="m-0 text-sm text-muted">Files can be published and read as full archives with these fields blank. Use a volume alone to group a whole file, or add chapter numbers when you know them.</p>
        <div className="action-row">
          <Button variant="secondary" disabled={saving || !editableFiles.some(file => file.coverage?.reviewed)} onClick={() => restoreEvidence(editableFiles)}>Restore all reviewed files to detected evidence</Button>
          <Button variant="ghost" disabled={saving || !drafts.size} onClick={() => setDrafts(new Map())}>Discard drafts</Button>
          <span className="text-sm text-muted">{changes.length} file assignments to update</span>
        </div>
        {!!files?.length && <div className="action-row items-end">
          <label className="grid w-full max-w-sm gap-1 text-sm">Find file associations
            <input type="search" value={search} onChange={event => { setSearch(event.target.value); setFileOffset(0); }}
              placeholder="File path, volume or chapter" />
          </label>
          <Select label="Coverage review" value={fileFilter} options={fileReviewFilters}
            onChange={value => { setFileFilter(value); setFileOffset(0); }} />
        </div>}
        {files?.length === 0 && <p className="m-0 text-sm text-muted">No indexed files for this series.</p>}
        {!!files?.length && !visibleFiles.length && <p role="status" className="m-0 text-sm text-muted">No matching file associations.</p>}
        <ul className="m-0 grid list-none gap-2 p-0" aria-label="File associations">
          {visibleFiles.map(file => {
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
                  <Button variant="ghost" size="compact" disabled={saving || !file.contentId}
                    aria-label={`Review numbering for ${file.relativePath}`} onClick={() => setNumberingFile(file.id)}>Review numbering</Button>
                  {hasChapterStarts && <Button variant="ghost" size="compact" disabled={locked || drafts.has(keyFor(file))}
                    aria-label={`Edit saved chapter offsets for ${file.relativePath}`} onClick={() => setChapterStartFile(file)}>Saved chapter offsets</Button>}
                  <Button variant="ghost" size="compact" disabled={locked} onClick={() => restoreEvidence([file])}>Restore evidence</Button>
                </div>
              </div>
            </li>;
          })}
        </ul>
        <PageControls label="File association pages" offset={fileOffset} count={visibleFiles.length} total={filteredFiles.length}
          onChange={setFileOffset} />
      </>}
    </div>
    {view === 'files' ? <ModalFooter>
      <Button variant="secondary" disabled={saving} onClick={onClose}>Cancel</Button>
      <Button disabled={saving || !!error || !changes.length || changes.length > 10000} onClick={() => void confirm()}>
        {saving ? 'Saving…' : changes.length ? `Confirm ${changes.length} ${changes.length === 1 ? 'file' : 'files'}` : 'Confirm'}
      </Button>
    </ModalFooter> : <ModalFooter><Button variant="secondary" disabled={editing} onClick={onClose}>Close</Button></ModalFooter>}
  </Modal>
    {numberingFile && <ChapterNumberingDialog endpoint={`${seriesUrl}/chapter-numbering/${encodeURIComponent(numberingFile)}?published=${published}`}
      onClose={() => setNumberingFile(null)} onSignedOut={onSignedOut} />}
    {chapterStartFile?.contentId && <ChapterStartDialog rootId={rootId} seriesKey={chapterStartFile.seriesKey}
      fileId={chapterStartFile.id} contentId={chapterStartFile.contentId} path={chapterStartFile.relativePath}
      onClose={() => setChapterStartFile(null)} onSignedOut={onSignedOut} />}
  </>;
}
