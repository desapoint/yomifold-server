import { InventoryHeading, CatalogMessage, CatalogRow, CatalogSearch, CoverCard, coverCardStyle, PageStep, SeriesGrid, SeriesHero, SeriesList } from './CatalogPresentation';
import {
  ArrowDown, ArrowDownAZ, ArrowDownWideNarrow, ArrowDownZA, ArrowLeft, ArrowUp, ArrowUpNarrowWide, BookOpen,
  ChevronRight, ChevronsLeft, ChevronsRight, Copy, FileCheck, FilePenLine, Folder, FolderInput, Group, ImagePlus, Info, Library, Link2, ListMinus,
  ListChecks, ListOrdered, ListPlus, ListTree, Pencil, RefreshCw, Search, Settings2, Split, Trash2, X,
} from 'lucide-react';
import { lazy, Suspense, memo, useCallback, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore } from 'react';
import type { ReactNode } from 'react';
import { csrfFetch } from './api';
import { BatchOrganizer } from './BatchOrganizer';
import { BulkCoverageRow, useBulkFileCoverage } from './BulkFileCoverage';
import type { FileCoverageState } from './BulkFileCoverage';
import { CoverageHelp, SingleFileCoverageDialog } from './FileCoverageEditor';
import { ChapterStartDialog } from './ChapterStartDialog';
import { SeriesChapterMapDialog } from './SeriesChapterMapDialog';
import type { ChapterMapContext } from './SeriesChapterMapDialog';
import { SeriesProviderLinks } from './SeriesProviderLinks';
import { CatalogFilters, catalogFilterQuery, defaultCatalogFilters, filterCounts, readingOptions } from './CatalogFilters';
import type { CatalogFilterValues, ReadingStatus } from './CatalogFilters';
import { CollectionForm, SeriesCollectionMembership, useTagNames } from './CollectionControls';
import { DeleteSelectionAction, DeleteSelectionDialog } from './DeleteSelection';
import { FileAssociationEditor } from './FileAssociationEditor';
import { librarySourceKey, type SavedSeriesMatch } from './LibraryAssociation';
import { FileMove } from './FileOperations';
import { IntakeChanges, IntakeGroupingDialog } from './IntakeGrouping';
import { createImportDraftStore } from './importDraftStore';
import { IntakeReleaseButton } from './IntakeReleaseAssignments';
import { hasIntakeSuggestion, resolveIntakeMatch, selectedLibraryMatch, IntakeCoverActions, IntakeSeriesMatch, LinkIntakeMatches } from './IntakeSeriesMatch';
import { useToast } from './Toast';
import { usePageOffset, usePageSize } from './PageSize';
import { CoverReadingBadge, defaultCoverColumns, LibraryCoverFrame, readingBadges } from './LibraryCoverSettings';
import type { CoverReading } from './LibraryCoverSettings';
import { LibrarySeriesActions } from './LibrarySeriesActions';
import { MetadataRefreshAction } from './LibraryMetadataReview';
import { ChapterCountOverview } from './ChapterCountOverview';
import { canPreviewChapters } from './provisionalChapters';
import type { IntakeCoverSource } from './IntakeSeriesMatch';
import { EditReleaseTags, ReleaseSelectionActions } from './ReleaseTagsEditor';
import { InventorySelectionControls, SelectionCheckbox, useInventorySelection } from './InventorySelection';
import type { LibraryRoot } from './library';
import type { IntakeDraftProps, IntakeMetadataDraft, Metadata, ReviewedFile } from './SeriesInfo';
import { MetadataSearchAction, RankedMetadataSearchDialog, MetadataDialogAction, MetadataDraftDialog,
  publicationType, SeriesInfo, SeriesMetadataDialog, useSeriesDetails } from './SeriesInfo';
import { EditionCoverage, SeriesChapterList, SeriesVolumeList } from './EditionCoverage';
import type { ChapterVolumeSelection } from './EditionCoverage';
import { CoverPreview, FileCoverPreview, SeriesCover, SeriesCoverDialog, SeriesCoverPreview } from './SeriesCover';
import { SeriesCoverEditor } from './SeriesCoverEditor';
import { SeriesReaderProfile } from './SeriesReaderProfile';
import { ChooseSeriesCover, coverForMetadata, seriesCoverUrl } from './SeriesCoverPicker';
import type { CoverChoice, CoverDraftProps } from './SeriesCoverPicker';
import { duplicateCoverageHref, duplicateToolsHref, formatSize, linkedSeriesAction, isReadableArchive, organizeToolsHref, pageCountLabel, ROOTS_URL,
  intakeSeriesHref, seriesHref, seriesReaderHref } from './library';
import { Select } from './Select';
import { MoreOptions } from './MoreOptions';
import { canAssignWholeVolume, WholeVolumeAssignment } from './WholeVolumeAssignment';
import { ActionLink, Button, Modal, ModalFooter, ProgressBar, SectionHeader, SegmentedControl, StickyActionBar, WorkspaceLoading } from './ui';
import { navigate, WebLink } from './navigation';

type CatalogEntry = {
  id: string;
  relativePath: string;
  extension: string;
  size: number;
  pageCount?: number;
  modifiedAt: string;
  contentId: string | null;
  sha256: string | null;
  indexedLocations: number | null;
  volume: string | null;
  chapter: string | null;
  hasCover: boolean;
  seriesCoverKey: string | null;
  seriesKey: string;
  seriesTitle: string | null;
  hasSeriesMetadata: boolean;
  associationConfirmed: boolean;
  hasSeriesSuggestion: boolean;
  filenameEvidence?: { title: string; alternateTitle: string | null; event: string | null; creator: string | null; notes: string[] } | null;
  intakePath?: string | null;
  intakeRelease?: string;
  intakeDestinationId?: string;
  lookupTitle?: string;
  coverage?: FileCoverageState;
};

const LinkedSources = lazy(() => import('./SourceSeries').then(module => ({ default: module.SourceSeries })));
const noFolder = '00000000-0000-0000-0000-000000000000';

export type Series = { sourceWork?: string; metadataSuggestions?: import("./SeriesInfo").RankedGroup[]; rootId: string; key: string; title: string; fileCount: number; suggested: boolean; hasCover: boolean; hasMetadata: boolean; hasLocalCover?: boolean;
  metadataSuggestionRevision?: string | null; automaticSuggestion?: import("./SeriesInfo").RankedGroup;
  savedMetadata?: Metadata; savedProviderLinks?: import("./MetadataSearch").ProviderIdentity[]; lookupQueued?: boolean; coverSeriesKey?: string; coverRevision?: string; localCoverCandidateId?: string;
  lookupTitle?: string; reviewFiles?: ReviewedFile[]; existingMatchId?: string; pendingMatchFiles?: ReviewedFile[]; libraryMatches?: SavedSeriesMatch[]; readingProgress?: CoverReading; sourceFolders?: string[] };
type Page<T> = { total: number; items: T[]; lookupQueued?: boolean };
type InventoryProps = { rootId: string; version: string; onSignedOut: () => void };
type FileManagement = { onDataChanged: () => void; managedFolders: LibraryRoot[]; intakeDestinations?: LibraryRoot[]; allowDeletion?: boolean;
  intakeRootPath?: string; intakeReview?: IntakeReview;
  onQuickScan?: () => void; onMoved: (intakeTransfer?: boolean) => void };
type InventoryActions = InventoryProps & FileManagement;
type Inspection = { kind: 'series'; series: Series } | { kind: 'file'; file: CatalogEntry };
type Inspect = (item: Inspection) => void;
type InventoryView = 'covers' | 'series' | 'files';
const intakeViews = [
  { value: 'pending', label: 'Pending import' },
  { value: 'all', label: 'All scanned files' },
  { value: 'ready', label: 'Ready to transfer' },
  { value: 'transfer-blocked', label: 'Transfer blocked' },
  { value: 'attention', label: 'Needs attention' },
  { value: 'close', label: 'Close metadata matches' },
  { value: 'association', label: 'Unconfirmed association' },
  { value: 'series', label: 'No series suggestion' },
  { value: 'metadata', label: 'Missing metadata' },
  { value: 'cover', label: 'Missing cover' },
] as const;
type CatalogView = typeof intakeViews[number]['value'] | 'library' | 'unassociated';

const indexedSortOptions = [
  { value: 'indexed', label: 'Date indexed', icon: ArrowDown, labelDetail: 'newest first' },
  { value: 'oldest-indexed', label: 'Date indexed', icon: ArrowUp, labelDetail: 'oldest first' },
] as const;
const modifiedSortOptions = [
  { value: 'recent', label: 'Date modified', icon: ArrowDown, labelDetail: 'newest first' },
  { value: 'oldest-modified', label: 'Date modified', icon: ArrowUp, labelDetail: 'oldest first' },
] as const;
const addedSortOptions = [
  { value: 'added', label: 'Date added', icon: ArrowDown, labelDetail: 'newest first' },
  { value: 'oldest-added', label: 'Date added', icon: ArrowUp, labelDetail: 'oldest first' },
] as const;
const titleSortOptions = [
  { value: 'title', label: 'Title (A–Z)', icon: ArrowDownAZ },
  { value: 'title-desc', label: 'Title (Z–A)', icon: ArrowDownZA },
] as const;
const fileCountSortOptions = [
  { value: 'files', label: 'Most files', icon: ArrowDownWideNarrow },
  { value: 'fewest', label: 'Fewest files', icon: ArrowUpNarrowWide },
] as const;
const librarySortOptions = [...titleSortOptions, ...addedSortOptions, ...modifiedSortOptions, ...fileCountSortOptions] as const;
const intakeSortOptions = [...indexedSortOptions, ...titleSortOptions, ...modifiedSortOptions, ...fileCountSortOptions] as const;
const filePathSortOptions = [
  { value: 'path', label: 'File path (A–Z)', icon: ArrowDownAZ },
  { value: 'path-desc', label: 'File path (Z–A)', icon: ArrowDownZA },
] as const;
const fileSortOptions = [...filePathSortOptions, ...addedSortOptions, ...modifiedSortOptions] as const;
const intakeFileSortOptions = [...indexedSortOptions, ...filePathSortOptions, ...modifiedSortOptions] as const;
type IntakeSort = typeof intakeSortOptions[number]['value'];
type SeriesSort = typeof librarySortOptions[number]['value'];
type FileSort = typeof fileSortOptions[number]['value'];
type IntakeFileSort = typeof intakeFileSortOptions[number]['value'];

export function useInventoryPage<T>(url: string, version: string, onSignedOut: () => void,
  query?: Record<string, string> | URLSearchParams,
  { scope, firstPage, revalidate = false }: { scope?: string; firstPage?: Page<T>; revalidate?: boolean } = {}) {
  const { offset, setOffset, pageSize } = usePageOffset(scope);
  const [stored, setStored] = useState<{ url: string; page: Page<T> } | null>(null);
  const validator = useRef<{ url: string; tag: string } | undefined>(undefined);
  const [error, setError] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const [settled, setSettled] = useState<{ url: string; version: string; attempt: number }>();
  const params = new URLSearchParams(query);
  params.set('offset', String(offset));
  params.set('limit', String(pageSize));
  const pageUrl = url ? `${url}?${params}` : '';
  const initial = offset === 0 ? firstPage : undefined;

  useEffect(() => {
    if (!pageUrl || initial) return;
    const request = new AbortController();
    setError(false);

    async function load() {
      const cached = validator.current;
      const response = await fetch(pageUrl, revalidate ? {
        signal: request.signal, cache: 'no-store',
        headers: cached?.url === pageUrl ? { 'If-None-Match': cached.tag } : undefined,
      } : { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (revalidate && response.status === 304) return;
      if (!response.ok) throw new Error();
      const page = await response.json() as Page<T>;
      if (request.signal.aborted) return;
      if (offset > 0 && offset >= page.total) {
        validator.current = undefined;
        setOffset(Math.max(0, Math.floor((page.total - 1) / pageSize) * pageSize));
      } else {
        const tag = response.headers.get('ETag');
        validator.current = revalidate && tag ? { url: pageUrl, tag } : undefined;
        setStored({ url: pageUrl, page });
      }
    }

    void load().catch(() => {
      if (!request.signal.aborted) setError(true);
    }).finally(() => {
      if (!request.signal.aborted) setSettled({ url: pageUrl, version, attempt });
    });
    return () => request.abort();
  }, [pageUrl, version, offset, pageSize, setOffset, attempt, onSignedOut, initial, revalidate]);

  const page = initial ?? (stored?.url === pageUrl ? stored.page : null);
  const loading = !initial && !!pageUrl && (settled?.url !== pageUrl || settled.version !== version || settled.attempt !== attempt);
  return { page, error: !initial && error, loading, offset, setOffset, pageSize, retry: () => setAttempt(value => value + 1) };
}

export function PageControls({ label, offset, count, total, onChange }: {
  label: string; offset: number; count: number; total: number; onChange: (offset: number) => void;
}) {
  const pageSize = usePageSize();
  if (total <= pageSize) return null;

  const currentPage = Math.floor(offset / pageSize) + 1;
  const lastPage = Math.ceil(total / pageSize);
  const visibleCount = Math.min(5, lastPage);
  const firstVisiblePage = Math.max(1, Math.min(currentPage - 2, lastPage - visibleCount + 1));
  const pages = Array.from({ length: visibleCount }, (_, index) => firstVisiblePage + index);
  const goToPage = (page: number) => onChange((page - 1) * pageSize);

  return (
    <nav className="@container" aria-label={label}>
      <div className="grid items-center gap-2 @[52rem]:grid-cols-[minmax(0,1fr)_auto_minmax(0,1fr)]">
        <span className="text-center text-sm tabular-nums @[52rem]:col-start-2">
          {offset + 1}–{offset + count} of {total.toLocaleString()}
        </span>
        <div className="flex flex-wrap items-center justify-end gap-1">
          <Button variant="secondary" size="compact" className="min-w-9" icon={ChevronsLeft} aria-label="First page"
            title="First page" disabled={currentPage === 1} onClick={() => goToPage(1)} />
          <PageStep disabled={currentPage === 1} onClick={() => goToPage(currentPage - 1)} />
          {pages.map(page => (
            <Button key={page} variant={page === currentPage ? 'primary' : 'secondary'} size="compact"
              className="min-w-9 tabular-nums" aria-label={`Page ${page}`} aria-current={page === currentPage ? 'page' : undefined}
              onClick={() => goToPage(page)}>{page}</Button>
          ))}
          <PageStep next disabled={currentPage === lastPage} onClick={() => goToPage(currentPage + 1)} />
          <Button variant="secondary" size="compact" className="min-w-9" icon={ChevronsRight} aria-label="Last page"
            title="Last page" disabled={currentPage === lastPage} onClick={() => goToPage(lastPage)} />
        </div>
      </div>
    </nav>
  );
}

function InventoryError({ children, retry }: { children: string; retry: () => void }) {
  return (
    <div className="action-row text-danger">
      <span role="alert">{children}</span> <Button variant="secondary" onClick={retry}>Retry</Button>
    </div>
  );
}

function intakeFileTitle(file: CatalogEntry) {
  if (file.hasSeriesMetadata && file.seriesTitle) return file.seriesTitle;
  return file.filenameEvidence?.title || file.lookupTitle || file.seriesTitle || undefined;
}

function FileAssociationAction({ file, rootId, onSignedOut, onChange, intake, intakeReview }: {
  file: CatalogEntry; rootId: string; onSignedOut: () => void; onChange: () => void; intake: boolean; intakeReview?: IntakeReview;
}) {
  const [busy, setBusy] = useState(false);
  const notify = useToast();
  const intakeTitle = intake ? intakeFileTitle(file) : undefined;
  const title = intake ? intakeTitle ?? 'Unidentified file' : file.seriesTitle ?? file.relativePath.split('/').at(-1) ?? file.relativePath;
  const lookupTitle = intake ? file.lookupTitle ?? file.seriesTitle ?? intakeTitle ?? '' : file.lookupTitle;
  const reviewFiles = file.contentId ? [{ fileId: file.id, contentId: file.contentId }] : [];
  const review = useIntakeDraft(intakeReview, file.seriesKey);
  const saved = () => { intakeReview?.clear(file.seriesKey); onChange(); };

  async function confirm() {
    setBusy(true);
    try {
      const response = await csrfFetch(`${ROOTS_URL}/${rootId}/series/${file.seriesKey}/association`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ fileId: file.id, contentId: file.contentId }),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      notify('success', 'File association confirmed.', intake ? linkedSeriesAction(rootId, file.seriesKey) : undefined);
      onChange();
    } catch {
      notify('error', 'Could not confirm this file. Refresh the inventory and check its current association.');
    } finally {
      setBusy(false);
    }
  }

  return file.hasSeriesMetadata
    ? <Button variant={intake ? 'ghost' : 'secondary'} icon={intake ? Link2 : undefined} size={intake ? 'icon' : 'regular'}
      title={`Confirm association with ${title}`} aria-label={intake ? 'Confirm association' : undefined}
      disabled={busy} onClick={confirm}>{!intake && 'Confirm association'}</Button>
    : <>
    <MetadataSearchAction {...review} rootId={rootId} seriesKey={file.seriesKey} title={title} lookupTitle={lookupTitle} localFile={file} intake={intake}
      iconOnly={intake} compact={intake} reviewFiles={reviewFiles} onSignedOut={onSignedOut} onChange={saved} />
    <MetadataDialogAction {...review} intakeDraft={review?.readIntakeDraft?.(null)} rootId={rootId} seriesKey={file.seriesKey} title={title} lookupTitle={lookupTitle} localFile={file}
    metadata={null} reviewFiles={reviewFiles} intake={intake} iconOnly={intake}
    onChange={saved} onSignedOut={onSignedOut} actionLabel="Assign series metadata" />
  </>;
}

function SplitIntakeFile({ rootId, file, onSignedOut, onChange }: {
  rootId: string; file: CatalogEntry; onSignedOut: () => void; onChange: () => void;
}) {
  const [reviewed, setReviewed] = useState<CatalogEntry>();
  const [busy, setBusy] = useState(false);
  const notify = useToast();

  async function split() {
    if (!reviewed) return;
    setBusy(true);
    try {
      const response = await csrfFetch(`${ROOTS_URL}/${rootId}/series/${reviewed.seriesKey}/split-file`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ fileId: reviewed.id, contentId: reviewed.contentId }),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const problem = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(problem?.message ?? 'Could not split this file.');
      }
      setReviewed(undefined);
      if (response.status === 202) notify('info', 'Split queued · 1 file.');
      else notify('success', 'File split into a separate group.');
      onChange();
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not split this file.');
    } finally {
      setBusy(false);
    }
  }

  return <>
    <Button variant="ghost" icon={Split} size="icon" title="Split from this series" aria-label="Split from this series"
      onClick={() => setReviewed(file)} />
    {reviewed && <Modal title="Split file from series" onClose={() => { if (!busy) setReviewed(undefined); }}>
      <div className="grid gap-3">
        <p className="m-0 text-sm wrap-anywhere"><code>{reviewed.relativePath}</code></p>
        <p className="m-0 text-sm text-muted">Review this file as a separate group in Import. The file stays at its current path.</p>
        <ModalFooter>
          <Button variant="secondary" icon={Split} disabled={busy} onClick={() => void split()}>Split file</Button>
        </ModalFooter>
      </div>
    </Modal>}
  </>;
}

function formatReleaseNumber(number: string) {
  const [whole = '', fraction] = number.split('.');
  return whole.padStart(2, '0') + (fraction ? `.${fraction}` : '');
}

function fileCoverageLabel(file: CatalogEntry, compact: boolean) {
  const volume = file.coverage ? file.coverage.volume : file.volume;
  const chapters = file.coverage?.chapters ?? (file.chapter ? [file.chapter] : []);
  const number = (label: string) => compact ? formatReleaseNumber(label) : label;
  const space = compact ? '' : ' ';
  const volumeLabel = file.coverage?.multipleVolumes ? 'Multiple volumes' : volume && `Vol.${space}${number(volume)}`;
  const chapterList = chapters.slice(0, 2).map(number).join(', ');
  const remaining = chapters.length > 2 ? ` +${chapters.length - 2}` : '';
  return [volumeLabel, chapterList && `Ch.${space}${chapterList}${remaining}`].filter(Boolean).join(compact ? ' - ' : ' · ');
}

function FileRow({ file, rootId, seriesKey, version, onInspect, management, onSignedOut, selection, onAssociationChanged, importGroupSize, onCoverageChanged,
  onReleaseTagsChanged, showNumbering, publishedCoverage, previewReading, knownVolumes, onMapFile, mappedCoverage }:
  Pick<InventoryProps, 'rootId' | 'version'> & {
  file: CatalogEntry; seriesKey?: string; onInspect?: Inspect; onSignedOut: () => void; management?: FileManagement;
  selection: ReturnType<typeof useInventorySelection>; onAssociationChanged?: () => void; importGroupSize?: number; onCoverageChanged?: () => void;
  onReleaseTagsChanged?: () => void; showNumbering: boolean; publishedCoverage: boolean; previewReading: boolean; knownVolumes: string[]; onMapFile?: (file: CatalogEntry) => void; mappedCoverage?: string;
}) {
  const [showCoverage, setShowCoverage] = useState(false);
  const [showVolumeAssignment, setShowVolumeAssignment] = useState(false);
  const [showChapterStarts, setShowChapterStarts] = useState(false);
  const [move, setMove] = useState<'organize' | 'transfer' | null>(null);
  const [moving, setMoving] = useState(false);
  const intake = !!onInspect;
  const separator = file.relativePath.lastIndexOf('/');
  const name = file.relativePath.slice(separator + 1);
  const coverage = fileCoverageLabel(file, false);
  const compactCoverage = fileCoverageLabel(file, true);
  const readerHref = file.contentId && isReadableArchive(file.extension) ?
    (intake ? `/read/${file.contentId}/intake` :
      seriesKey ? seriesReaderHref(file.contentId, rootId, seriesKey, previewReading) : `/read/${file.contentId}`) + `?file=${file.id}` : null;
  const saveCoverage = onCoverageChanged ?? management?.onDataChanged;
  const canEditFileCoverage = !!saveCoverage;
  const showFileMenu = !intake && publishedCoverage && !!seriesKey && canEditFileCoverage;
  const coverageLabel = onCoverageChanged ? 'Assign volume or chapters' : 'Set chapter coverage';
  const destination = management?.intakeDestinations?.find(folder => folder.id === file.intakeDestinationId);
  const transferTarget = file.intakePath ? destination : undefined;
  const staysInPlace = file.intakeDestinationId === rootId;
  const updateAssociation = onAssociationChanged ?? management?.onDataChanged;
  const fileArtwork = { rootId, fileId: file.id, available: file.hasCover, seriesCoverKey: file.seriesCoverKey, revision: version };
  function finish(change?: () => void) {
    selection.remove(file.id);
    change?.();
  }
  const destinationLabel = file.intakeDestinationId ? 'Check transfer folder settings' : 'Choose a target library';
  const actions = file.contentId && <>
    {readerHref && <ActionLink variant="ghost" icon={BookOpen} size={intake ? 'icon' : 'regular'} href={readerHref}
      aria-label={intake ? 'Read file' : undefined} title={intake ? 'Read file' : undefined}>{!intake && 'Read file'}</ActionLink>}
    {intake && canEditFileCoverage && <Button variant="ghost" size="icon" icon={ListOrdered} aria-label={coverageLabel}
      title={coverageLabel} onClick={() => setShowCoverage(true)} />}
    {!showFileMenu && !intake && !previewReading && seriesKey && (file.coverage?.chapters.length ?? 0) > 1 && <Button variant="ghost"
      onClick={() => setShowChapterStarts(true)}>Set chapter starts</Button>}
    {intake && management && <EditReleaseTags rootId={rootId} fileId={file.id} iconOnly
      onSignedOut={onSignedOut} onSaved={() => finish(management.onDataChanged)} />}
    {!onAssociationChanged && !intake && <ActionLink variant="ghost"
      href={duplicateToolsHref({ rootId, seriesKey: file.seriesKey }, file.id)}>Compare in Tools</ActionLink>}
    {updateAssociation && !file.associationConfirmed && (importGroupSize === undefined || intake && file.hasSeriesMetadata) &&
      <FileAssociationAction file={file} rootId={rootId} intakeReview={management?.intakeReview}
        intake={intake} onChange={() => finish(updateAssociation)} onSignedOut={onSignedOut} />}
    {updateAssociation && importGroupSize === undefined && <FileAssociationEditor key={file.contentId + file.seriesKey} rootId={rootId} fileId={file.id}
      contentId={file.contentId} seriesKey={file.seriesKey} relativePath={file.relativePath} confirmed={file.associationConfirmed}
      intake={intake} iconOnly={intake} onSignedOut={onSignedOut} onSaved={() => finish(updateAssociation)} />}
    {updateAssociation && (importGroupSize ?? 0) > 1 &&
      <SplitIntakeFile rootId={rootId} file={file} onSignedOut={onSignedOut} onChange={() => finish(updateAssociation)} />}
    {onReleaseTagsChanged && !intake && <EditReleaseTags rootId={rootId} fileId={file.id} onSignedOut={onSignedOut}
      onSaved={() => finish(onReleaseTagsChanged)} />}
    {showFileMenu ? <MoreOptions label={`File actions for ${name}`} options={[
      ...(canAssignWholeVolume(file) ? [{ label: 'Assign to volume', icon: ListOrdered, onSelect: () => setShowVolumeAssignment(true) }] : []),
      { label: 'Edit file coverage', icon: Pencil, onSelect: () => setShowCoverage(true) },
      ...(onMapFile && readerHref ? [{ label: 'Refine mapping', icon: ListOrdered, onSelect: () => onMapFile(file) }] : []),
    ]} /> : !intake && canEditFileCoverage && <Button variant="ghost" onClick={() => setShowCoverage(true)}>{coverageLabel}</Button>}
    {intake && file.associationConfirmed && !staysInPlace && !destination &&
      <ActionLink variant="ghost" size="icon" icon={Settings2} href="/settings" aria-label={destinationLabel} title={destinationLabel} />}
    {transferTarget && <Button variant={intake ? 'ghost' : 'secondary'} size={intake ? 'icon' : 'regular'}
      icon={intake ? FolderInput : undefined} title={intake ? 'Transfer to library' : undefined} aria-label={intake ? 'Transfer to library' : undefined}
      onClick={() => setMove('transfer')}>{!intake && 'Transfer to library'}</Button>}
    {!!management?.managedFolders.length && <Button variant="ghost" size={intake ? 'icon' : 'regular'} icon={intake ? FilePenLine : undefined}
      title={intake ? 'Move or rename' : undefined} aria-label={intake ? 'Move or rename' : undefined}
      onClick={() => setMove('organize')}>{!intake && 'Move or rename'}</Button>}
    {intake && management?.allowDeletion && <DeleteSelectionAction rootId={rootId} iconOnly
      title="Delete file" selection={{ scope: 'import-files', ids: [file.id] }} onSignedOut={onSignedOut}
      onChanged={() => finish(management.onDataChanged)} />}
  </>;
  return (
    <li>
      <span className="file-name flex min-w-0 items-center gap-3 max-[36rem]:col-span-full">
        {selection.enabled && <SelectionCheckbox label={`Select ${onInspect ? [name, coverage].filter(Boolean).join(', ') : file.relativePath}`} disabled={!file.contentId}
          checked={selection.selected.has(file.id)} onChange={() => selection.toggle([file.id])} />}
        <FileCoverPreview title={name} {...fileArtwork} className={`shrink-0 rounded-sm ${intake ? 'h-15 w-10' : 'h-12 w-8'}`} />
        <span className="file-path" title={onInspect ? undefined : file.relativePath}>
          {onInspect ? <button type="button" className="min-h-11 cursor-pointer rounded-sm border-0 bg-transparent p-0 text-start
            text-inherit wrap-anywhere hover:text-accent-readable hover:underline desktop:min-h-0"
            onClick={() => onInspect({ kind: 'file', file })}>{name}</button> : name}
          {separator >= 0 && !onInspect && <small>{file.relativePath.slice(0, separator)}</small>}
          {management && !onInspect && file.filenameEvidence && <small>{[file.filenameEvidence.alternateTitle, file.filenameEvidence.event,
            file.filenameEvidence.creator, ...file.filenameEvidence.notes].filter(Boolean).join(' · ')}</small>}
          {!showNumbering && coverage && <small>{coverage}</small>}
          {mappedCoverage && <small>Mapped coverage · {mappedCoverage}</small>}
          {file.indexedLocations === null && <small>Content identity unavailable</small>}
          {intake && file.associationConfirmed && file.intakePath &&
            <small>{transferTarget ? 'Ready to transfer' : staysInPlace ? 'Available in Library in place' : 'Transfer destination needs attention'}</small>}
          {file.indexedLocations !== null && file.indexedLocations > 1 && (
            <small>Same bytes at {file.indexedLocations.toLocaleString()} indexed locations</small>
          )}
        </span>
      </span>
      {showNumbering && <span className="file-pages min-w-0 tabular-nums">
        {file.pageCount == null ? <span aria-label="Page count unknown">—</span> : <>
          <span className="hidden @min-[44rem]/numbered-files:inline">{file.pageCount.toLocaleString()}</span>
          <span className="@min-[44rem]/numbered-files:hidden">{pageCountLabel(file.pageCount)}</span>
        </>}
      </span>}
      {showNumbering && <span className="file-numbering grid min-w-0 justify-items-start gap-0.5 wrap-anywhere tabular-nums"
        title={file.coverage?.chapters.join(', ') || undefined}>
        {compactCoverage && <span>{compactCoverage}</span>}
        {intake && file.contentId && (file.associationConfirmed
          ? file.intakeRelease && <small>{file.intakeRelease}</small>
          : <IntakeReleaseButton rootId={rootId} seriesKey={file.seriesKey} sources={[{ fileId: file.id, contentId: file.contentId }]}
            onSignedOut={onSignedOut} onSaved={saveCoverage} label={file.intakeRelease ?? 'Release · Default'} compact />)}
      </span>}
      <span className="file-format">{file.extension.toUpperCase()}</span>
      <span className="file-size">{formatSize(file.size)}</span>
      <time dateTime={file.modifiedAt}>{new Date(file.modifiedAt).toLocaleDateString()}</time>
      {intake ? <div className="file-icon-actions flex min-w-0 flex-wrap items-center justify-end gap-0.5"
        role="group" aria-label="File actions">
        {actions}
        {!file.contentId && management?.onQuickScan && <Button variant="ghost" size="icon" icon={FileCheck}
          aria-label="Verify file in a scan" title="Verify file in a scan" onClick={management.onQuickScan} />}
      </div> : file.contentId && <div className={`action-row col-span-full empty:hidden${onAssociationChanged ? ' justify-end' : ''}`}>{actions}</div>}
      {file.contentId && <>
        {showVolumeAssignment && saveCoverage && seriesKey && <WholeVolumeAssignment rootId={rootId} seriesKey={seriesKey}
          initialFile={file} version={version} volumes={knownVolumes} onSignedOut={onSignedOut}
          onSaved={() => finish(saveCoverage)} onClose={() => setShowVolumeAssignment(false)} />}
        {showCoverage && canEditFileCoverage && saveCoverage && <SingleFileCoverageDialog
          rootId={rootId} file={file} published={publishedCoverage} title={coverageLabel}
          onSaved={() => finish(saveCoverage)} onSignedOut={onSignedOut} onClose={() => setShowCoverage(false)} />}
        {showChapterStarts && seriesKey && <ChapterStartDialog rootId={rootId} seriesKey={file.seriesKey}
          fileId={file.id} contentId={file.contentId} path={file.relativePath}
          onSignedOut={onSignedOut} onClose={() => setShowChapterStarts(false)} />}
        {move && management && (move === 'organize' || transferTarget) && <Modal
          title={move === 'transfer' ? 'Review intake transfer' : 'Move or rename file'} wide onClose={() => { if (!moving) setMove(null); }}>
          <FileMove rootId={rootId} fileId={file.id} relativePath={file.relativePath} folders={management.managedFolders}
            intakeTarget={move === 'transfer' ? transferTarget : undefined} intakePath={file.intakePath}
            onSignedOut={onSignedOut} onApplying={setMoving}
            onApplied={() => { setMove(null); finish(() => management.onMoved(move === 'transfer')); }} />
        </Modal>}
      </>}
    </li>
  );
}

type ReleaseFolder = { directory: string; fileIds: string[] };
type ReleaseLayoutOption = { id: string; name: string };
export type SeriesFilesSnapshot = {
  page: Page<CatalogEntry>;
  folders: ReleaseFolder[];
  releaseLayouts: ReleaseLayoutOption[] | null;
};

function useReleaseFolders(url: string, version: string, onSignedOut: () => void) {
  const [result, setResult] = useState<{ url: string; folders?: ReleaseFolder[] }>();
  useEffect(() => {
    if (!url) return;
    const request = new AbortController();
    void fetch(url, { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const folders = await response.json() as ReleaseFolder[];
      if (!request.signal.aborted) setResult({ url, folders });
    }).catch(() => { if (!request.signal.aborted) setResult({ url }); });
    return () => request.abort();
  }, [url, version, onSignedOut]);
  return result?.url === url ? result : undefined;
}

const selectionIconClass = 'size-11 px-0 py-0';

export function FileInventory({ rootId, seriesKey, volume, version, onSignedOut, management, onInspect, search = '', catalogView = 'all',
  onReady, initialFiles,
  onAssociationChanged, importGroupSize, onCoverageChanged, seriesToolbar, sort, filters, reading, rootPath, previewReading = false, knownVolumes = [], onMapFile }: InventoryProps & {
  seriesKey?: string; volume?: string; management?: FileManagement; onInspect?: Inspect; search?: string; catalogView?: CatalogView;
  onAssociationChanged?: () => void; importGroupSize?: number; onCoverageChanged?: () => void;
  seriesToolbar?: (actions: ReactNode) => ReactNode;
  sort?: FileSort | IntakeFileSort;
  filters?: CatalogFilterValues;
  reading?: ReadingStatus; rootPath?: string; previewReading?: boolean; knownVolumes?: string[]; onMapFile?: (file: CatalogEntry, release?: string) => void;
  onReady?: () => void; initialFiles?: SeriesFilesSnapshot;
}) {
  const bulkCoverage = useBulkFileCoverage(rootId, catalogView === 'library', onSignedOut, () => {
    selection.stop();
    (onCoverageChanged ?? management?.onDataChanged)?.();
  });
  const releaseEndpoint = seriesKey && catalogView === 'library' && onMapFile
    ? `${ROOTS_URL}/${rootId}/series/${seriesKey}/release-layouts` : '';
  const [releases, setReleases] = useState<{ endpoint: string; options: { value: string; label: string }[] }>();
  const [releaseChoice, setReleaseChoice] = useState<{ endpoint: string; id: string }>();
  const initialLayouts = initialFiles?.releaseLayouts;
  const releaseOptions = initialLayouts?.map(item => ({ value: item.id, label: item.name }))
    ?? (releases?.endpoint === releaseEndpoint ? releases.options : []);
  const releaseId = releaseOptions.find(option => releaseChoice?.endpoint === releaseEndpoint && option.value === releaseChoice.id)?.value
    ?? releaseOptions[0]?.value;
  const coverageEndpoint = releaseId && releaseEndpoint ? `${releaseEndpoint}/${releaseId}/file-coverage` : '';
  const [mappedFiles, setMappedFiles] = useState<{ endpoint: string; version: string; labels: Record<string, string> }>();
  const [mappingError, setMappingError] = useState('');
  useEffect(() => {
    if (!releaseEndpoint || initialLayouts) return;
    const controller = new AbortController();
    setMappingError('');
    void (async () => {
      const response = await fetch(releaseEndpoint, { signal: controller.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const list = await response.json() as ReleaseLayoutOption[];
      setReleases({ endpoint: releaseEndpoint, options: list.map(item => ({ value: item.id, label: item.name })) });
    })().catch(() => { if (!controller.signal.aborted) setMappingError('Could not load release choices.'); });
    return () => controller.abort();
  }, [releaseEndpoint, version, onSignedOut, initialLayouts]);
  useEffect(() => {
    if (!coverageEndpoint) return;
    const controller = new AbortController();
    setMappingError('');
    void (async () => {
      const response = await fetch(coverageEndpoint, { signal: controller.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const mapped = await response.json() as Record<string, { volume: string | null; chapter: string | null; startOnly: boolean; verifiedVolume?: boolean }[]>;
      const labels = Object.fromEntries(Object.entries(mapped).map(([content, entries]) => {
        const volumes = new Map<string | null, string[]>();
        for (const entry of entries) {
          const chapters = volumes.get(entry.volume) ?? [];
          if (entry.chapter) chapters.push(`${entry.chapter}${entry.startOnly ? ' (start only)' : entry.verifiedVolume ? ' (verified volume)' : ''}`);
          volumes.set(entry.volume, chapters);
        }
        return [content, [...volumes].map(([volume, chapters]) => [
          volume && `Vol. ${volume}`,
          chapters.length > 0 && `Ch. ${chapters.join(', ')}`,
        ].filter(Boolean).join(' · ')).filter(Boolean).join(' / ')];
      }));
      setMappedFiles({ endpoint: coverageEndpoint, version, labels });
    })().catch(() => { if (!controller.signal.aborted) setMappingError('Could not load mapped chapter coverage.'); });
    return () => controller.abort();
  }, [coverageEndpoint, version, onSignedOut]);
  const mappedLabel = (file: CatalogEntry) => file.contentId && mappedFiles?.endpoint === coverageEndpoint && mappedFiles.version === version
    ? mappedFiles.labels[file.contentId] : undefined;
  const editingCoverage = bulkCoverage.drafts !== null;
  const canEditCoverage = !!onCoverageChanged || !!onInspect && !!management;
  const params = filters && catalogView === 'library' ? catalogFilterQuery(filters, true, reading) : new URLSearchParams();
  params.set('search', search);
  params.set('view', catalogView);
  if (sort) params.set('sort', sort);
  if (seriesKey) params.set('seriesKey', seriesKey);
  if (volume) params.set('volume', volume);
  if (canEditCoverage || management) params.set('includeCoverage', 'true');
  const { page, offset, setOffset, pageSize, error, retry } = useInventoryPage<CatalogEntry>(
    `${ROOTS_URL}/${rootId}/files`, version, onSignedOut, params, { firstPage: initialFiles?.page });
  const persistent = !!onInspect && !!management;
  const fileList = useRef<HTMLUListElement>(null);
  const scrollAfterPageChange = useRef(false);
  useLayoutEffect(() => {
    if (!page || !scrollAfterPageChange.current) return;
    scrollAfterPageChange.current = false;
    const firstFile = fileList.current?.querySelector<HTMLLIElement>(':scope > li:not(.catalog-folder-heading)');
    if (!firstFile) return;
    firstFile.tabIndex = -1;
    firstFile.focus({ preventScroll: true });
    firstFile.scrollIntoView({ block: 'center', inline: 'nearest' });
  }, [page]);

  function changePage(next: number) {
    if (next === offset) return;
    scrollAfterPageChange.current = persistent && !!seriesKey;
    setOffset(next);
  }

  const stickyFileActions = persistent && !seriesKey;
  const onReleaseTagsChanged = management?.onDataChanged ?? (catalogView === 'library' ? onCoverageChanged : undefined);
  const foldersUrl = (persistent || catalogView === 'library') && seriesKey ? `${ROOTS_URL}/${rootId}/series/${seriesKey}/release-folders?${new URLSearchParams({
    view: catalogView, ...(volume ? { volume } : {}),
  })}` : '';
  const folderResult = useReleaseFolders(initialFiles ? '' : foldersUrl, version, onSignedOut);
  useEffect(() => {
    if (error || page && (!foldersUrl || initialFiles || folderResult)) onReady?.();
  }, [page, error, foldersUrl, initialFiles, folderResult, onReady]);
  const folders = initialFiles?.folders ?? folderResult?.folders;
  const showFolders = !!folders?.length;
  const pageIds = page?.items.flatMap(file => file.contentId ? [file.id] : []) ?? [];
  const seriesFileIds = folders?.flatMap(folder => folder.fileIds);
  const selection = useInventorySelection(foldersUrl || `${rootId}:${params}:${offset}`,
    seriesFileIds ?? pageIds, persistent || !!foldersUrl);
  const label = seriesKey ? 'Series files' : 'Catalog files';
  const showNumbering = !!onInspect || !!onCoverageChanged || catalogView === 'library';
  const rowLayout = [showNumbering && 'with-file-numbering', onInspect && 'with-file-actions'].filter(Boolean).join(' ');
  const tagActions = onReleaseTagsChanged && (persistent || pageIds.length > 0) ? <ReleaseSelectionActions selection={selection}
    pageIds={pageIds} rootId={rootId} onSignedOut={onSignedOut} onSaved={onReleaseTagsChanged} persistent={persistent || !!foldersUrl}
    showSelectionControls={!stickyFileActions} /> : null;
  const editedStatus = <span role="status" className="text-sm text-muted">{bulkCoverage.drafts?.size ?? 0} edited</span>;
  const selectedReleaseSources = seriesKey && onInspect && selection.selected.size > 0
    ? [...selection.selected].flatMap(fileId => {
      const file = page?.items.find(item => item.id === fileId);
      return file?.associationConfirmed ? [] : [{ fileId, contentId: file?.contentId ?? undefined }];
    }) : [];
  const actions = editingCoverage ? <>
    <Button disabled={bulkCoverage.busy || bulkCoverage.suggesting || !bulkCoverage.drafts?.size} onClick={() => void bulkCoverage.apply()}>
      {bulkCoverage.busy ? 'Applying…' : 'Apply changes'}
    </Button>
    <Button variant="secondary" disabled={bulkCoverage.busy || bulkCoverage.suggesting}
      onClick={() => void bulkCoverage.suggest(params)}>
      {bulkCoverage.suggesting ? 'Finding assignments…' : 'Suggest assignments'}
    </Button>
    <Button variant="secondary" disabled={bulkCoverage.busy} onClick={bulkCoverage.cancel}>Cancel</Button>
    {!stickyFileActions && editedStatus}
  </> : <>
    {tagActions}
    {persistent && management?.allowDeletion && <DeleteSelectionAction rootId={rootId}
      title="Delete selected files" selection={{ scope: 'import-files', ids: [...selection.selected] }}
      onSignedOut={onSignedOut} onChanged={() => { selection.stop(); management.onDataChanged(); }} />}
    {onInspect && !!management?.intakeDestinations?.length && <BatchOrganizer source={{ id: rootId }} targets={management.intakeDestinations}
      selectedIds={[...selection.selected]} intakeTransfer version={version} onSignedOut={onSignedOut}
      onChanged={() => { selection.stop(); management.onDataChanged(); }} />}
    {canEditCoverage && <Button variant="secondary" icon={ListOrdered}
      disabled={pageIds.length === 0} onClick={bulkCoverage.start}>Edit volumes and chapters</Button>}
    {!!selectedReleaseSources.length && seriesKey && <IntakeReleaseButton rootId={rootId} seriesKey={seriesKey}
      sources={selectedReleaseSources} onSignedOut={onSignedOut} onSaved={onCoverageChanged ?? management?.onDataChanged}
      label="Assign releases to selected files" />}
  </>;
  const visibleFolders = new Map<string, CatalogEntry[]>();
  for (const file of page?.items ?? []) {
    const directory = showFolders ? file.relativePath.slice(0, Math.max(0, file.relativePath.lastIndexOf('/'))) : '';
    const entries = visibleFolders.get(directory);
    if (entries) entries.push(file);
    else visibleFolders.set(directory, [file]);
  }
  const idsByFolder = new Map(folders?.map(folder => [folder.directory, folder.fileIds]));
  const folderName = (directory: string) => directory || rootPath || management?.intakeRootPath || 'Root folder';

  function selectionState(ids: string[]) {
    if (!ids.some(id => selection.selected.has(id))) return false;
    return ids.every(id => selection.selected.has(id)) ? true : 'mixed' as const;
  }

  return (
    <>
      {seriesToolbar?.(actions)}
      {stickyFileActions ? <StickyActionBar label="Import file actions"
        trailing={editingCoverage ? editedStatus : <InventorySelectionControls selection={selection} pageIds={pageIds} />}>
        {actions}
      </StickyActionBar> : !seriesToolbar && (canEditCoverage || tagActions) && <div className="action-row border-b border-line px-4 py-2">{actions}</div>}
      {releaseId && <div className="action-row px-4 py-2">
        <Select label="Mapped coverage release" value={releaseId} options={releaseOptions}
          onChange={id => setReleaseChoice({ endpoint: releaseEndpoint, id })} />
        {!mappingError && (mappedFiles?.endpoint !== coverageEndpoint || mappedFiles.version !== version) &&
          <span role="status" className="text-sm text-muted">Loading mapped coverage…</span>}
      </div>}
      {releaseEndpoint && mappingError && <p role="alert" className="px-4 text-sm text-danger">{mappingError}</p>}
      {editingCoverage && <div className="px-4 py-2"><CoverageHelp /></div>}
      {error && <div className="px-4 pb-3"><InventoryError retry={retry}>Could not load files.</InventoryError></div>}
      {!page && !error && <p className="px-4" role="status">Loading files…</p>}
      {folderResult && !folders && <p role="alert" className="m-0 px-4 py-2 text-sm text-danger">Could not load folder selection. Individual files remain selectable.</p>}
      {page?.total === 0 && <p className="px-4">{search ? 'No files match this search.' : catalogView === 'all' ?
        'No files in the current inventory.' : catalogView === 'pending' ? 'No files awaiting import.' : 'No files match this view.'}</p>}
      {page && page.total > 0 && (
        <div className={`${seriesKey ? 'min-w-0 rounded-b-xl border-t border-line bg-inset' : 'surface'}${showNumbering ? ' @container/numbered-files' : ''}`}>
          {editingCoverage ? <ul ref={fileList} className="@container m-0 list-none p-0" role="list" aria-label={`${label} coverage editor`}>
            {page.items.map(file => <BulkCoverageRow key={file.id} file={file} editor={bulkCoverage} mappedCoverage={mappedLabel(file)} />)}
          </ul> : <>
          <div className={`catalog-columns ${rowLayout}${foldersUrl ? ' with-series-selection' : ''}`}>
            {foldersUrl ? <span className="flex min-w-0 items-center gap-3">
              <SelectionCheckbox label="Select all files in this series" checked={selectionState(seriesFileIds ?? [])}
                disabled={!seriesFileIds?.length} onChange={() => selection.toggle(seriesFileIds ?? [])} />
              <span aria-hidden="true">Select all files</span>
            </span> : <span aria-hidden="true">File</span>}
            {showNumbering && <><span aria-hidden="true">Pages</span><span aria-hidden="true">Vol. / Ch.</span></>}
            <span aria-hidden="true">Type</span><span aria-hidden="true">Size</span><span aria-hidden="true">Modified</span>
            {onInspect && <span aria-hidden="true" className="text-end">Actions</span>}
          </div>
          <ul ref={fileList} className={`catalog-files ${rowLayout} [&>li:focus]:outline-2 [&>li:focus]:-outline-offset-2 [&>li:focus]:outline-accent`}
            role="list" aria-label={label}>
            {[...visibleFolders].flatMap(([directory, entries]) => {
              const folderIds = idsByFolder.get(directory) ?? [];
              const folderLabel = folderName(directory);
              return [
                showFolders && <li key={`folder:${directory}`} className="catalog-folder-heading">
                  <SelectionCheckbox label={`Select all eligible files in ${folderLabel}`} checked={selectionState(folderIds)}
                    disabled={!folderIds.length} onChange={() => selection.toggle(folderIds)} />
                  <span className="min-w-0 wrap-anywhere">{folderLabel}{' '}
                    <span className="text-muted tabular-nums">({folderIds.length.toLocaleString()})</span>
                  </span>
                </li>,
                ...entries.map(file => <FileRow key={file.id} file={file} rootId={rootId} seriesKey={seriesKey} version={version}
                  onInspect={onInspect} onSignedOut={onSignedOut} management={management} selection={selection} showNumbering={showNumbering}
                  onReleaseTagsChanged={onReleaseTagsChanged}
                  publishedCoverage={catalogView === 'library'} previewReading={previewReading} knownVolumes={knownVolumes} mappedCoverage={mappedLabel(file)}
                  onMapFile={onMapFile && (file => onMapFile(file, releaseId))}
                  onAssociationChanged={onAssociationChanged} importGroupSize={importGroupSize} onCoverageChanged={onCoverageChanged} />),
              ];
            })}
          </ul>
          </>}
          {page.total > pageSize && (
            <div className="border-t border-line p-3">
              <PageControls label={`${label} pages`} offset={offset} count={page.items.length} total={page.total} onChange={changePage} />
            </div>
          )}
        </div>
      )}
    </>
  );
}

type SeriesSelection = { checked: boolean; disabled?: boolean; toggle: () => void };

const IntakeSeriesFiles = memo(function IntakeSeriesFiles({ inventory, series, onInspect, catalogView, draft,
  attaching, suggestion, reviewed }: {
  inventory: InventoryActions; series: Series; onInspect: Inspect; catalogView: CatalogView; draft: IntakeDraftProps & CoverDraftProps;
  attaching: boolean; suggestion?: Metadata; reviewed: () => void;
}) {
  return <FileInventory {...inventory} seriesKey={series.key} onInspect={onInspect} management={inventory} catalogView={catalogView}
    importGroupSize={series.fileCount} seriesToolbar={actions => <SeriesInfo {...draft} rootId={inventory.rootId} seriesKey={series.key}
      title={series.title} lookupTitle={series.lookupTitle} version={inventory.version} onChange={reviewed} onSignedOut={inventory.onSignedOut}
      suggestion={suggestion} attachingExisting={attaching} reviewFiles={series.reviewFiles} actions={<>
        {actions}
        {inventory.allowDeletion && <DeleteSelectionAction rootId={inventory.rootId}
          title="Delete this series" selection={{ scope: 'import-series', ids: [series.key] }}
          onSignedOut={inventory.onSignedOut} onChanged={inventory.onDataChanged} />}
      </>} />} />;
});

const SeriesRow = memo(function SeriesRow({ series, onInspect, coverVersion, catalogView, selection, importChecked,
  toggleImportSeries, actionsDisabled, initiallyOpen, inventory }: {
  series: Series; onInspect?: Inspect; coverVersion: string; catalogView: CatalogView; inventory: InventoryActions;
  selection?: SeriesSelection; importChecked?: boolean; toggleImportSeries?: (key: string) => void;
  actionsDisabled?: boolean;
  initiallyOpen?: boolean;
}) {
  const [open, setOpen] = useState(!!initiallyOpen);
  const filesId = useId();
  const sourceFolders = series.sourceFolders?.map(folder => folder || 'Import root');

  const draft = useIntakeDraft(inventory.intakeReview, series.key) ?? emptyDraftProps;
  const selectedMatch = useMemo(() => resolveIntakeMatch(series, draft), [series, draft]);
  const libraryMatch = selectedLibraryMatch(series, draft);
  const attaching = !!libraryMatch || !!series.existingMatchId && !draft.intakeDraft && !draft.selectionCleared;
  const coverDraft = attaching ? undefined : coverForMetadata(draft.coverDraft, selectedMatch);
  const reviewed = useCallback(() => { inventory.intakeReview?.clear(series.key); inventory.onDataChanged(); }, [inventory, series.key]);
  const remoteArtwork = coverDraft?.kind === 'provider' && coverDraft.sourceKey === selectedMatch?.sourceKey
    ? selectedMatch?.remoteCovers?.find(cover => cover.provider === coverDraft.source && (!coverDraft.id || cover.id === coverDraft.id)) ??
      coverDraft.preview : undefined;
  if (onInspect) return <li className="surface">
    <div className="intake-series-header" data-selecting={!!toggleImportSeries}>
      {toggleImportSeries && <div className="intake-series-selection">
        <SelectionCheckbox label={`Select ${series.title}`} checked={!!importChecked}
          disabled={actionsDisabled} onChange={() => toggleImportSeries(series.key)} />
      </div>}
      <div className="intake-series-primary flex min-w-0 items-center gap-2">
        {remoteArtwork ? <CoverPreview title={series.title} src={remoteArtwork.thumbnail}
          largeSrc={remoteArtwork.large ?? undefined} className="intake-series-thumbnail" /> :
          <SeriesCoverPreview title={series.title} rootId={series.rootId} seriesKey={series.key}
            available={coverDraft?.kind === 'automatic' ? !!series.hasLocalCover : series.hasCover || coverDraft?.kind === 'local'}
            localOnly={coverDraft?.kind === 'automatic' || !series.hasMetadata} candidateId={coverDraft?.kind === 'local' ? coverDraft.candidateId : undefined}
            revision={coverVersion} className="intake-series-thumbnail" />}
        {!attaching && <ChooseSeriesCover {...draft} coverDraft={coverDraft} iconOnly url={seriesCoverUrl(inventory.rootId, series.key)} title={series.title}
          candidate={selectedMatch} stage={!series.hasMetadata} published={series.hasMetadata} onSignedOut={inventory.onSignedOut} onSaved={inventory.onDataChanged} />}
        <button type="button" className="intake-series-title flex min-w-0 flex-1 cursor-pointer items-center justify-between gap-2 rounded-lg
          border-0 bg-transparent p-1 text-start text-ink hover:bg-nav-hover"
          title={series.title} aria-expanded={open} aria-controls={filesId} onClick={() => setOpen(value => !value)}>
          <span className="min-w-0">
            <strong className="block truncate">{series.title}</strong>
            <span className="block text-sm text-muted">{series.fileCount.toLocaleString()} {series.fileCount === 1 ? 'file' : 'files'}</span>
            {!!sourceFolders?.length && <span className="mt-0.5 flex min-w-0 items-start gap-1.5 text-xs text-muted"
              title={sourceFolders.join('\n')}>
              <Folder aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
              <span className="line-clamp-2 wrap-anywhere">{sourceFolders[0]}</span>
              {sourceFolders.length > 1 && <span className="shrink-0">+{sourceFolders.length - 1} {sourceFolders.length === 2 ? 'folder' : 'folders'}</span>}
            </span>}
          </span>
          <ChevronRight aria-hidden="true" className={`size-4 shrink-0 text-muted ${open ? 'rotate-90' : ''}`} />
        </button>
      </div>
      <IntakeSeriesMatch {...draft} series={series} metadata={selectedMatch} coverVersion={coverVersion}
        disabled={actionsDisabled} onSignedOut={inventory.onSignedOut} onSaved={reviewed} />
      <Button variant="ghost" icon={Info} className="intake-series-info size-11 px-0 py-0" aria-label={`Intake details for ${series.title}`}
        title="Intake details" onClick={() => onInspect({ kind: 'series', series })} />
    </div>
    <div id={filesId} hidden={!open}>
      {open && <IntakeSeriesFiles inventory={inventory} series={series} onInspect={onInspect} catalogView={catalogView}
        draft={draft} attaching={attaching} suggestion={!series.hasMetadata && !attaching ? selectedMatch : undefined} reviewed={reviewed} />}
    </div>
  </li>;

  if (selection) return <li>
    <SelectionCheckbox label={`Select ${series.title}`} checked={selection.checked} onChange={selection.toggle}
      className="surface grid min-w-0 grid-cols-[auto_auto_minmax(0,1fr)] items-center gap-3 p-3
        hover:bg-nav-hover sm:px-4 [&:has(:checked)]:border-accent [&:has(:checked)]:bg-nav-active">
      {series.hasCover ? <SeriesCover rootId={inventory.rootId} seriesKey={series.coverSeriesKey ?? series.key}
        available revision={series.coverRevision ?? coverVersion} className="h-14 w-10 rounded-md" />
        : <span className="grid size-8 place-items-center rounded-lg bg-nav-active text-nav-icon"><Library className="size-4" aria-hidden="true" /></span>}
      <span className="min-w-0 wrap-anywhere">
        <span className="block font-semibold">{series.title}</span>
        <span className="block text-sm text-muted">{series.fileCount.toLocaleString()} {series.fileCount === 1 ? 'file' : 'files'}</span>
      </span>
    </SelectionCheckbox>
  </li>;

  return (
    <CatalogRow href={seriesHref(series.rootId, series.key)} title={series.title}
      summary={series.sourceWork ? 'Linked source' : <>{series.fileCount.toLocaleString()} {series.fileCount === 1 ? 'file' : 'files'}</>}
      cover={series.hasCover ? <div className="relative z-10">
        <SeriesCoverPreview title={series.title} rootId={series.rootId} seriesKey={series.coverSeriesKey ?? series.key}
          available revision={series.coverRevision ?? coverVersion} className="h-14 w-10 rounded-md" />
      </div> : <span className="grid size-8 place-items-center rounded-lg bg-nav-active text-nav-icon">
        <Library className="size-4" aria-hidden="true" />
      </span>} />
  );
});

export function CoverGrid({ series, coverVersion, coverColumns = defaultCoverColumns, selection }: {
  series: Series[]; coverVersion: string; coverColumns?: number;
  selection?: (item: Series) => SeriesSelection;
}) {
  return (
    <SeriesGrid coverColumns={coverColumns}>
      {series.map(item => {
        const selected = item.sourceWork ? undefined : selection?.(item);
        const style = coverCardStyle;
        const contents = <CoverCard cover={
          <LibraryCoverFrame reading={item.readingProgress}>
            <SeriesCover rootId={item.rootId} seriesKey={item.coverSeriesKey ?? item.key} available={item.hasCover}
              revision={item.coverRevision ?? coverVersion} gridThumbnail className="aspect-[2/3]" />
          </LibraryCoverFrame>
        } title={item.title} summary={item.sourceWork ? 'Linked source' : <>{item.fileCount.toLocaleString()} {item.fileCount === 1 ? 'file' : 'files'}</>} />;
        return <li key={item.rootId + item.key} className="min-w-0">
          {selected ? <SelectionCheckbox label={`Select ${item.title}`} checked={selected.checked} onChange={selected.toggle}
            className={style + ' isolate [&:has(:checked)]:border-accent [&:has(:checked)]:bg-nav-active'}
            indicatorClassName="absolute start-3 top-3 z-10 ring-4 ring-panel">{contents}</SelectionCheckbox>
            : <WebLink href={seriesHref(item.rootId, item.key)} className={style}>{contents}</WebLink>}
        </li>;
      })}
    </SeriesGrid>
  );
}

const seriesViews = [{ value: 'chapters', label: 'Chapters' }, { value: 'volumes', label: 'Volumes' }, { value: 'files', label: 'Files' }] as const;
type SeriesView = typeof seriesViews[number]['value'];

function CollectionTotal({ label, value, total }: { label: string; value: number; total: number | null }) {
  return <div className="grid min-w-0 gap-1.5">
    <strong className="text-sm">{label}</strong>
    <span className="text-sm text-muted">{value.toLocaleString()}{total === null ? ' · released total unknown' : ` of ${total.toLocaleString()}`}</span>
    {!!total && <ProgressBar aria-label={label} value={Math.min(value, total)} max={total} />}
  </div>;
}

export function SeriesPage({ seriesKey, coverVersion, rootPath, onInventoryChanged, intakePreview, openFiles, allowDeletion, ...inventory }: InventoryProps & {
  seriesKey: string; coverVersion: string; rootPath?: string; onInventoryChanged: () => void; intakePreview?: boolean; openFiles?: boolean; allowDeletion?: boolean;
}) {
  const [revision, setRevision] = useState(0);
  const [metadataRevision, refreshMetadata] = useState(0);
  const [refreshingProgress, setRefreshingProgress] = useState(false);
  const [progressReview, setProgressReview] = useState<string>();
  const [dialog, setDialog] = useState<'info' | 'cover' | 'cover-editor' | 'metadata' | 'metadata-refresh' | 'metadata-search' | 'chapter-volume-map' | 'provider-links' | 'reader-profile' | 'delete' | null>(null);
  const [mapContext, setMapContext] = useState<ChapterMapContext>({ view: 'structure' });
  const openChapterMap = useCallback((context: ChapterMapContext = { view: 'structure' }) => {
    setMapContext(context);
    setDialog('chapter-volume-map');
  }, []);
  const [selectedView, setView] = useState<SeriesView | null>(openFiles ? 'files' : null);
  const [volume, setVolume] = useState<string | null>(null);
  const [inventoryReady, setInventoryReady] = useState(false);
  const [editionsReady, setEditionsReady] = useState(false);
  const [presented, setPresented] = useState(false);
  const readyInventory = useCallback(() => setInventoryReady(true), []);
  const readyEditions = useCallback(() => setEditionsReady(true), []);
  const catalog = { ...inventory, version: `${inventory.version}:${revision}` };
  const onDataChanged = useCallback(() => {
    setRevision(value => value + 1);
    onInventoryChanged();
  }, [onInventoryChanged]);
  const { rootId, version, onSignedOut } = catalog;
  const published = !intakePreview;
  const catalogView = published ? 'library' : 'all';
  const { page, error, retry } = useInventoryPage<Series>(`${ROOTS_URL}/${rootId}/series`, version, onSignedOut,
    { seriesKey, view: catalogView, includeReading: String(published) });
  const series = page?.items[0];
  const readingStatus = series?.readingProgress?.status;
  const coverDescription = readingStatus && readingStatus !== 'unstarted' ? readingBadges[readingStatus].label : undefined;
  const pageSize = usePageSize();
  const { details, initialFiles, error: detailsError, loading: detailsLoading, applyMetadata, retry: retryDetails } =
    useSeriesDetails({ rootId, seriesKey, version: `${version}:${metadataRevision}`, onSignedOut, published, filesPageSize: pageSize, openFiles });
  const metadata = details?.metadata ?? null;
  const reading = details?.reading;
  const title = metadata?.title ?? series?.title ?? 'Series';
  const seriesUrl = `${ROOTS_URL}/${rootId}/series/${seriesKey}`;
  const notify = useToast();
  const selectedVolumePages = details?.volumeReading.find(item => item.volume === volume)?.pageCount;
  const seriesTools = { url: seriesUrl, version, onSignedOut, onChange: onDataChanged, published, allowDeletion };
  const onMetadataSaved = useCallback((saved: Metadata, staffOnly?: boolean) => {
    applyMetadata(saved);
    if (!published || !staffOnly) return false;
    // The saved response changed only staff credits, not inventory, edition,
    // cover, or chapter state. Refresh the authoritative details separately;
    // navigating back to the catalog always loads its current server results.
    refreshMetadata(value => value + 1);
    return true;
  }, [applyMetadata, published]);
  const editor = { rootId, seriesKey, title, published, reviewFiles: series?.reviewFiles, onSignedOut, onChange: onDataChanged, onMetadataSaved };
  const reportedChapters = details?.chapterSummary?.reportedChapterCount ?? metadata?.totalChapters;
  const browseVolume = useCallback((kind: 'chapters' | 'files', number: string) => {
    setVolume(number);
    setView(kind);
  }, []);
  const browseFiles = useCallback(() => setView('files'), []);
  const assignChapters = useCallback((assignment: ChapterVolumeSelection) => {
    setView('chapters');
    openChapterMap({ view: 'structure', assignment });
  }, [openChapterMap]);
  const assignVolumeRange = useCallback((number: string) => openChapterMap({ view: 'structure',
    assignment: { chapters: [], batch: true, reportedTotal: reportedChapters ?? undefined, targetVolume: number } }),
    [openChapterMap, reportedChapters]);
  const manageVolume = useCallback((number: string) => openChapterMap({ view: 'editions', volume: number }), [openChapterMap]);
  const mapVolume = useCallback((number: string) => openChapterMap({ view: 'mapping', volume: number }), [openChapterMap]);
  const view = selectedView ?? details?.defaultInventoryView ?? (detailsLoading && !details ? null : 'files');
  const linkedOnly = !!series?.sourceWork;
  const [showSources, setShowSources] = useState(false);
  const layoutReady = !!page && (!series || !detailsLoading && (linkedOnly || editionsReady && (view === 'volumes' || inventoryReady)));
  useEffect(() => { if (layoutReady) setPresented(true); }, [layoutReady]);
  const layoutVisible = presented || layoutReady || !!error;

  async function refreshProgress() {
    setRefreshingProgress(true);
    try {
      const response = await csrfFetch(seriesUrl + '/metadata/refresh-progress?published=' + published, { method: 'POST' });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(failure?.message ?? 'Could not refresh release progress from linked providers.');
      }
      if (response.status === 202) {
        const result = await response.json() as { reviewId: string };
        setProgressReview(result.reviewId);
        setDialog('metadata-refresh');
        return;
      }
      onDataChanged();
      notify('success', 'Release totals and status refreshed from linked providers.');
    } catch (error) {
      notify('error', error instanceof Error ? error.message : 'Could not refresh release progress from linked providers.');
    } finally {
      setRefreshingProgress(false);
    }
  }

  return (
    <section className="workspace-page" aria-label="Series details">
      <ActionLink href="/library" variant="ghost" icon={ArrowLeft} className="justify-self-start">Back to library</ActionLink>
      {!layoutVisible && <WorkspaceLoading>Loading series details…</WorkspaceLoading>}
      <div className={layoutVisible ? 'contents' : 'hidden'}>
      {intakePreview && <div className="action-row surface p-3"><p className="m-0 text-sm">These files are still in Import.</p>
        <ActionLink href={intakeSeriesHref(rootId, seriesKey)} variant="secondary">Review in Import</ActionLink></div>}
      <SeriesHero title={title} section="Library" cover={series?.hasCover && <Button variant="ghost" className="w-24 justify-self-start p-0 sm:w-37" aria-label="Enlarge cover"
          aria-description={coverDescription} onClick={() => setDialog('cover')}>
          <span className="relative block w-full">
            <SeriesCover rootId={rootId} seriesKey={series.coverSeriesKey ?? seriesKey} available priority revision={series.coverRevision ?? coverVersion} className="aspect-[2/3] w-full rounded-lg" />
            <CoverReadingBadge status={readingStatus} />
          </span>
        </Button>}>
          {series && <p className="m-0 text-sm text-muted">{series.fileCount.toLocaleString()} {series.fileCount === 1 ? 'file' : 'files'}
            {metadata && ` · ${publicationType(metadata)}`}</p>}
          {metadata?.summary && <p className="m-0 line-clamp-3 max-w-prose text-sm text-detail">{metadata.summary}</p>}
          {series && <div className="action-row">
            {reading && <ActionLink icon={BookOpen} href={seriesReaderHref(reading.contentId, rootId, reading.seriesKey ?? seriesKey, !published,
              { fileId: reading.fileId, atEnding: reading.atEnding })}>
              {!published ? 'Preview file' : reading.pageIndex !== null ? 'Continue reading' : reading.hasFinishedFile ? 'Read next file' : 'Start reading'}
            </ActionLink>}
            <Button variant="secondary" icon={Info} onClick={() => setDialog('info')}>More info</Button>
            {linkedOnly ? <>
              <Button variant="secondary" icon={Pencil} onClick={() => setDialog('metadata')}>Edit metadata</Button>
              {details?.workId && <Button variant="secondary" onClick={() => setDialog('metadata-search')}>Find metadata</Button>}
            </>
              : <MoreOptions variant="secondary" options={[
              ...(metadata ? [{ label: 'Change cover', icon: ImagePlus, onSelect: () => setDialog('cover-editor') }] : []),
              { label: 'Edit metadata', icon: Pencil, onSelect: () => setDialog('metadata') },
              ...(published ? [{ label: 'Update metadata', icon: RefreshCw, onSelect: () => setDialog('metadata-refresh') }] : []),
              { label: 'Find metadata', icon: Search, onSelect: () => setDialog('metadata-search') },
              ...(published && metadata ? [{ label: 'Provider links', icon: Link2, onSelect: () => setDialog('provider-links') }] : []),
              ...(published ? [{ label: 'Reader profile', icon: Settings2, onSelect: () => setDialog('reader-profile') }] : []),
              { label: 'Chapter and volume map', icon: ListTree, onSelect: () => openChapterMap() },
              ...(published ? [{ label: 'Map pages', icon: ListOrdered,
                onSelect: () => openChapterMap({ view: 'mapping', volume: volume ?? undefined }) }] : []),
              { label: 'Review duplicates in Tools', icon: Copy, href: duplicateCoverageHref({ rootId, seriesKey }) },
              ...(allowDeletion ? [{ label: 'Delete series', icon: Trash2, onSelect: () => setDialog('delete') }] : []),
            ]} />}
          </div>}
          {reading?.pageIndex != null && <p className="m-0 text-sm text-muted wrap-anywhere">
            Page {reading.pageIndex + 1} of {reading.pageCount} · {reading.relativePath.split('/').at(-1)}</p>}
      </SeriesHero>
      {error && <InventoryError retry={retry}>Could not load this series.</InventoryError>}
      {page && !series && <div className="action-row"><p className="m-0">No confirmed files are published for this series in this folder.</p>
        <ActionLink variant="secondary" href={organizeToolsHref(rootId, seriesKey)}>Review files in Tools</ActionLink></div>}
      {series && detailsError && <InventoryError retry={retryDetails}>{detailsError}</InventoryError>}
      {series && details && <section aria-label="Reading and collection progress" className="surface grid min-w-0 gap-4 p-4">
        {details.chapterSummary && <ChapterCountOverview key={rootId + ':' + seriesKey} summary={details.chapterSummary}
          allowPreview={published} onViewChapters={() => { setVolume(null); setView('chapters'); }} />}
        <div className="grid min-w-0 gap-4 sm:grid-cols-3">
          <CollectionTotal label="Chapters read" value={details.readCatalogChapters}
            total={reportedChapters ?? details.chapterSummary?.identifiedChapterCount ?? null} />
          <CollectionTotal label="Chapters owned" value={details.availableChapters}
            total={reportedChapters ?? details.chapterSummary?.identifiedChapterCount ?? null} />
          <CollectionTotal label="Indexed volumes · released" value={details.indexedVolumes} total={metadata?.totalVolumes ?? null} />
        </div>
        {(details.chapterSummary || details.canRefreshPublicationProgress) && <div className="action-row justify-between">
          {details.chapterSummary && <p className="m-0 grow text-sm text-muted">
            {!!details.chapterSummary.approximateReadChapterCount &&
              `${details.chapterSummary.approximateReadChapterCount.toLocaleString()} read from provisional entries · `}
            {details.chapterSummary.knownMissingChapterCount.toLocaleString()} known missing · {details.chapterSummary.unavailableChapterCount.toLocaleString()} unavailable · {details.chapterSummary.unresolvedChapterCount.toLocaleString()} unresolved
            {details.chapterSummary.catalogCompleteness === 'unknown' && ' · Publication completeness unknown'}
          </p>}
          {details.canRefreshPublicationProgress && <Button variant="secondary" icon={RefreshCw} disabled={refreshingProgress}
            className={`ms-auto size-11 shrink-0 px-0 py-0 ${refreshingProgress ? '[&>svg]:motion-safe:animate-spin' : ''}`}
            aria-label="Refresh release totals and status from linked providers" title="Refresh release totals and status from linked providers"
            aria-busy={refreshingProgress} onClick={() => void refreshProgress()} />}
        </div>}
      </section>}
      {series && !linkedOnly && <EditionCoverage {...seriesTools} editable={false} onReady={readyEditions}
        onBrowse={number => { setVolume(number); setView('chapters'); }} />}
      {series && view === null && <p role="status">Loading series inventory…</p>}
      {series && !linkedOnly && view !== null && <section className="grid min-w-0 gap-3" aria-label="Series inventory">
        <SegmentedControl label="Series views" options={seriesViews} value={view} onChange={value => { setVolume(null); setView(value); }} />
        <div className="surface min-w-0">
          {view === 'files' && <>
            <div className="action-row p-3"><ActionLink variant="ghost" href={organizeToolsHref(rootId, seriesKey)}>Organize series in Tools</ActionLink></div>
            {volume && <div className="action-row p-3"><span>Volume {volume}</span><Button variant="ghost" onClick={() => setVolume(null)}>Show all files</Button></div>}
            {(!published || details || !detailsLoading) && <FileInventory key={volume ?? 'all-files'} {...catalog}
              seriesKey={seriesKey} volume={volume ?? undefined} catalogView={catalogView}
              rootPath={rootPath} onCoverageChanged={onDataChanged} previewReading={!published} onReady={readyInventory}
              initialFiles={volume === null ? initialFiles : undefined}
              onMapFile={published ? (file, release) => openChapterMap({ view: 'mapping', file: file.id, release }) : undefined}
              knownVolumes={[...(details?.volumes ?? []), ...Array.from({ length: metadata?.totalVolumes ?? 0 }, (_, index) => String(index + 1))]} />}
          </>}
          {view === 'chapters' && <>
            {volume && <div className="action-row p-3"><span>Volume {volume}{selectedVolumePages != null && ` (${pageCountLabel(selectedVolumePages)})`}</span><Button variant="ghost" onClick={() => setVolume(null)}>Show all chapters</Button></div>}
            <SeriesChapterList key={volume ?? 'all-chapters'} {...seriesTools} rootId={rootId} seriesKey={seriesKey} volume={volume}
              canEditDetails={!!details?.metadata} reportedTotal={reportedChapters} onReady={readyInventory}
              onBrowseFiles={browseFiles} onAssignChapters={assignChapters} />
          </>}
          {view === 'volumes' && details && <SeriesVolumeList {...seriesTools} details={details} rootId={rootId} seriesKey={seriesKey}
            onMapPages={published ? mapVolume : undefined}
            onAssignRange={published && canPreviewChapters(reportedChapters) ? assignVolumeRange : undefined}
            onManageVolume={manageVolume} onBrowse={browseVolume} />}
        </div>
      </section>}
      {published && details?.workId && (linkedOnly || details.hasLinkedSources) && (linkedOnly
        ? <Suspense fallback={<p>Loading saved links.</p>}><LinkedSources work={details.workId} /></Suspense>
        : <details className="surface p-3" onToggle={event => setShowSources(event.currentTarget.open)}><summary className="cursor-pointer">Linked sources</summary>
          {showSources && <Suspense fallback={null}><LinkedSources work={details.workId} /></Suspense>}</details>)}
      {series && !linkedOnly && published && <SeriesCollectionMembership rootId={rootId} seriesKey={seriesKey} onSignedOut={onSignedOut} />}
      {dialog === 'info' && <SeriesMetadataDialog metadata={metadata} fallbackTitle={title}
        cover={series?.hasCover ? {
          src: seriesCoverUrl(rootId, series.coverSeriesKey ?? seriesKey) + '/cover?revision=' + encodeURIComponent(series.coverRevision ?? coverVersion),
          source: published ? 'Library' : 'Import',
        } : undefined}
        providerLinkScope={published ? { rootId, seriesKey, onSignedOut } : undefined}
        reviewActions={rootPath && <p className="me-auto text-sm text-muted wrap-anywhere">Library folder <code>{rootPath}</code></p>}
        onClose={() => setDialog(null)} />}
      {dialog === 'cover' && <SeriesCoverDialog title={title} onClose={() => setDialog(null)}
        rootId={rootId} seriesKey={series?.coverSeriesKey ?? seriesKey} available revision={series?.coverRevision ?? coverVersion} />}
      {dialog === 'cover-editor' && <Modal title="Change series cover" wide onClose={() => setDialog(null)}>
        <SeriesCoverEditor pinActions url={seriesUrl} title={title} published={published} onSaved={onDataChanged} onSignedOut={onSignedOut} />
      </Modal>}
      {dialog === 'metadata' && <MetadataDraftDialog {...editor} metadata={metadata} onClose={() => setDialog(null)} />}
      {dialog === 'metadata-refresh' && <MetadataRefreshAction rootId={rootId} keys={[seriesKey]} visible initialReviewId={progressReview}
        onSignedOut={onSignedOut} onChanged={onDataChanged} onClose={() => { setProgressReview(undefined); setDialog(null); }} />}
      {dialog === 'metadata-search' && <RankedMetadataSearchDialog {...editor} key={details?.workId} workId={details?.workId} extensionsOnly={linkedOnly} onClose={() => setDialog(null)} />}
      {dialog === 'provider-links' && <SeriesProviderLinks rootId={rootId} seriesKey={seriesKey} title={title}
        onSignedOut={onSignedOut} onClose={() => setDialog(null)} onChange={() => { setRevision(value => value + 1); onDataChanged?.(); }} />}
      {dialog === 'chapter-volume-map' && <SeriesChapterMapDialog {...editor} version={version} initialContext={mapContext} details={details}
        volumes={details?.volumes ?? []}
        onBrowseChapters={published ? number => { setVolume(number ?? null); setView('chapters'); setDialog(null); } : undefined}
        onClose={() => setDialog(null)} />}
      {dialog === 'reader-profile' && <SeriesReaderProfile seriesUrl={seriesUrl} onClose={() => setDialog(null)} onSignedOut={onSignedOut} />}
      {dialog === 'delete' && <DeleteSelectionDialog rootId={rootId} title="Delete series" onSignedOut={onSignedOut}
        selection={{ scope: published ? 'library-series' : 'import-series', ids: [seriesKey] }}
        onClose={() => setDialog(null)} onChanged={allRemoved => {
          onDataChanged();
          if (allRemoved) navigate(published ? '/library' : '/intake');
        }} />}
      </div>
    </section>
  );
}

type IntakeReviewDraft = { selected?: string; selectionCleared?: boolean; drafts?: Record<string, IntakeMetadataDraft>; cover?: CoverChoice };
type IntakeReviewState = Record<string, { revision: string; draft: IntakeReviewDraft }>;
type IntakeReview = ReturnType<typeof useIntakeReview>;
const emptyReviewState: IntakeReviewState = {};
const emptyDraftProps: IntakeDraftProps & CoverDraftProps = {};
const readEmptyReviews = () => emptyReviewState;
const noReviewSubscription = () => () => {};

function useIntakeDraft(review: IntakeReview | undefined, key: string) {
  const snapshot = useSyncExternalStore(review?.subscribe ?? noReviewSubscription, () => review?.getSnapshot()[key]);
  return useMemo(() => review?.props(key, snapshot), [review, key, snapshot]);
}

function useIntakeReview(rootId: string, onSignedOut: () => void, importRevision?: number) {
  const [store] = useState(() => createImportDraftStore<IntakeReviewState[string]>());
  const [refresh, setRefresh] = useState(0);
  const version = useRef(0);
  const draftTag = useRef<{ url: string; value: string } | undefined>(undefined);
  const notify = useToast();
  const url = `${ROOTS_URL}/${rootId}/import-drafts`;

  useEffect(() => {
    if (importRevision === undefined) return;
    const controller = new AbortController();
    let polling = false;
    async function reload() {
      if (polling) return;
      polling = true;
      const current = version.current;
      try {
        const tag = draftTag.current;
        const response = await fetch(url, { signal: controller.signal, cache: 'no-store',
          headers: tag?.url === url ? { 'If-None-Match': tag.value } : undefined });
        if (response.status === 401) return onSignedOut();
        if (response.status === 304 || !response.ok) return;
        const next = await response.json() as IntakeReviewState;
        if (controller.signal.aborted || current !== version.current) return;
        const value = response.headers.get('ETag');
        draftTag.current = value ? { url, value } : undefined;
        store.replace(next);
      } catch {
        // Keep the last server response until the next refresh.
      } finally {
        polling = false;
      }
    }
    void reload();
    const timer = window.setInterval(reload, 5000);
    return () => { controller.abort(); window.clearInterval(timer); };
  }, [url, importRevision, onSignedOut, refresh, store]);

  const persist = useCallback(async (key: string, draft: IntakeReviewDraft, revision: string | undefined) => {
    if (importRevision === undefined) return false;
    version.current++;
    try {
      const response = await csrfFetch(`${url}/${key}`, {
        method: 'PUT', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ importRevision, revision, draft }),
      });
      if (response.status === 401) { onSignedOut(); return false; }
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.message ?? 'Could not save the Import draft.');
      }
      const saved = await response.json() as IntakeReviewState[string];
      version.current++;
      draftTag.current = undefined;
      store.save(key, saved);
      return saved;
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not save the Import draft.');
      return false;
    }
  }, [importRevision, onSignedOut, notify, store, url]);

  return useMemo(() => ({
    subscribe: store.subscribe,
    getSnapshot: store.getSnapshot,
    props: (key: string, snapshot: IntakeReviewState[string] | undefined = store.getSnapshot()[key]) =>
      intakeDraftProps(key, snapshot, importRevision, persist),
    async setCover(key: string, cover: CoverChoice | undefined) {
      const review = store.getSnapshot()[key];
      return !!await persist(key, coverChoice(review?.draft, cover), review?.revision);
    },
    clear(key: string) {
      version.current++;
      draftTag.current = undefined;
      store.clear(key);
    },
    refresh: () => setRefresh(value => value + 1),
  }), [store, importRevision, persist]);
}

function coverChoice(state: IntakeReviewDraft | undefined, cover: CoverChoice | undefined): IntakeReviewDraft {
  const selected = state?.selected;
  const draft = selected ? state.drafts?.[selected] : undefined;
  return { ...state, cover, drafts: selected && draft ? { ...state.drafts, [selected]: { ...draft, cover } } : state?.drafts };
}

function intakeDraftProps(key: string, snapshot: IntakeReviewState[string] | undefined, importRevision: number | undefined,
  persist: (key: string, draft: IntakeReviewDraft, revision: string | undefined) => Promise<IntakeReviewState[string] | false>):
  IntakeDraftProps & CoverDraftProps {
  // Callbacks held by an open editor advance only on an acknowledged save from that editor.
  let review = snapshot;
  const state = review?.draft;
  const intakeDraft = state?.selected ? state.drafts?.[state.selected] : undefined;
  async function save(draft: IntakeReviewDraft) {
    const saved = await persist(key, draft, review?.revision);
    if (!saved) return false;
    review = saved;
    return true;
  }
  return {
    importRevision, intakeDraft, draftRevision: review?.revision,
    readDraftRevision: () => review?.revision,
    coverDraft: state?.cover,
    onCoverDraftChange: cover => save(coverChoice(review?.draft, cover)),
    selectionCleared: state?.selectionCleared,
    onClearIntakeSelection: () => save({ ...review?.draft, selected: undefined, selectionCleared: true }),
    readIntakeDraft: id => state?.drafts?.[id?.toString() ?? 'local'],
    onIntakeDraft: draft => {
      const state = review?.draft;
      const id = draft.libraryMatch ? librarySourceKey(draft.libraryMatch) : draft.pendingProvider ? `pending/${draft.pendingProvider.provider}/${draft.pendingProvider.id}` : draft.candidate?.sourceKey ?? 'local';
      const drafts = { ...state?.drafts, [id]: draft };
      if (state?.selected && state.selected !== id && state.drafts?.[state.selected]?.pendingProvider) delete drafts[state.selected];
      return save({ selected: id, cover: draft.cover, drafts });
    },
  };
}

function GroupedInventory({ scanComplete, onInspect, coverVersion, coverGrid, coverColumns, search, sort, filters, catalogView, focusSeriesKey, reading = 'all',
  librarySelection, inventory }: {
  inventory: InventoryActions;
  scanComplete: boolean; onInspect?: Inspect; coverVersion: string; coverGrid: boolean; coverColumns?: number; search: string; sort: SeriesSort | IntakeSort;
  filters: CatalogFilterValues; catalogView: CatalogView; focusSeriesKey?: string; reading?: ReadingStatus;
  librarySelection?: ReturnType<typeof useInventorySelection>;
}) {
  const { rootId, version, onSignedOut } = inventory;
  const { intakeReview } = inventory;
  const reviews = useSyncExternalStore(intakeReview?.subscribe ?? noReviewSubscription, intakeReview?.getSnapshot ?? readEmptyReviews);
  const [lookupRevision, setLookupRevision] = useState(0);
  const [batchAction, setBatchAction] = useState<'link' | IntakeCoverSource | null>(null);
  const [grouping, setGrouping] = useState<Series[] | null>(null);
  const params = catalogFilterQuery(filters, catalogView === 'library', reading);
  params.set('search', search);
  params.set('sort', sort);
  params.set('view', catalogView);
  if (catalogView === 'library' && !focusSeriesKey) params.set('linkedWorks', 'true');
  const pageScope = params.toString();
  if (coverGrid && catalogView === 'library') params.set('includeReading', 'true');
  if (focusSeriesKey) params.set('seriesKey', focusSeriesKey);
  const { page, offset, setOffset, error, loading, retry } = useInventoryPage<Series>(`${ROOTS_URL}/${rootId}/series`,
    `${version}:${lookupRevision}`, onSignedOut, params, { scope: pageScope });
  const queued = Boolean(onInspect && (page?.lookupQueued || page?.items.some(item => item.lookupQueued)));
  useEffect(() => {
    if (!queued || loading) return;
    const timer = window.setTimeout(() => setLookupRevision(value => value + 1), 3000);
    return () => window.clearTimeout(timer);
  }, [queued, loading]);
  const canSelect = !!onInspect && !focusSeriesKey;
  const pageKeys = canSelect || librarySelection ? page?.items.filter(item => !item.sourceWork).map(item => item.key) ?? [] : [];
  const selection = useInventorySelection(String(offset), pageKeys, canSelect);
  const toggleSelection = selection.toggle;
  const toggleSeries = useCallback((key: string) => toggleSelection([key]), [toggleSelection]);
  const selected = (page?.items ?? []).filter(item => selection.selected.has(item.key));
  const coverSelections = selected;
  const suggestionKeys = canSelect ? page?.items.filter(item => {
    const review = reviews[item.key]?.draft;
    const draft = review?.selected ? review.drafts?.[review.selected] : undefined;
    return !review?.selectionCleared && !!(draft?.candidate || draft?.values || draft?.libraryMatch || (!draft && item.existingMatchId));
  }).map(item => item.key) ?? [] : [];
  const allSuggestionsSelected = suggestionKeys.length > 0 && suggestionKeys.every(key => selection.selected.has(key));
  const suggestionLabel = allSuggestionsSelected ? 'Deselect suggestions' : 'Select suggestions';
  const batchBusy = batchAction !== null;
  const libraryItemSelection = librarySelection?.enabled ? (item: Series): SeriesSelection => ({
    checked: librarySelection.selected.has(item.key), toggle: () => librarySelection.toggle([item.key]),
  }) : undefined;
  const pageSelected = pageKeys.filter(key => librarySelection?.selected.has(key)).length;

  const setCoverDraft = (key: string, choice: CoverChoice | undefined) => intakeReview?.setCover(key, choice);

  return (
    <>
      {error && <InventoryError retry={retry}>Could not load the inventory.</InventoryError>}
      {!page && !error && <CatalogMessage loading>Loading inventory.</CatalogMessage>}
      {librarySelection && <LibrarySeriesActions rootId={rootId} selection={librarySelection} pageKeys={pageKeys}
        allowDeletion={inventory.allowDeletion} onSignedOut={onSignedOut} onChanged={inventory.onDataChanged} />}
      {canSelect && pageKeys.length > 0 && <StickyActionBar label="Import series actions"
        trailing={<InventorySelectionControls selection={selection} pageIds={pageKeys} disabled={batchBusy}>
          <Button icon={allSuggestionsSelected ? ListMinus : ListPlus} variant="ghost" className={selectionIconClass}
            aria-label={suggestionLabel} title={`${suggestionLabel} on this page`}
            disabled={batchBusy || !suggestionKeys.length} onClick={() => selection.toggle(suggestionKeys)} />
        </InventorySelectionControls>}>
        <LinkIntakeMatches series={selected} reviewFor={intakeReview?.props} onConfirmed={key => intakeReview?.clear(key)}
          busy={batchAction === 'link'} disabled={batchBusy} onBusyChange={busy => setBatchAction(busy ? 'link' : null)}
          onSignedOut={onSignedOut} onSaved={inventory.onDataChanged} onFinished={selection.stop} />
        <Button icon={Group} variant="secondary" disabled={batchBusy || selected.length < 2} onClick={() => setGrouping(selected)}>
          Group selected
        </Button>
        <IntakeCoverActions series={coverSelections} reviewFor={intakeReview?.props} active={batchAction === 'link' ? null : batchAction}
          disabled={batchBusy} onChangeActive={setBatchAction} onCoverDraftChange={setCoverDraft}
          onSignedOut={onSignedOut} onSaved={inventory.onDataChanged} />
        {inventory.allowDeletion && <DeleteSelectionAction rootId={rootId}
          title="Delete selected series" selection={{ scope: 'import-series', ids: selected.map(item => item.key) }}
          disabled={batchBusy} onSignedOut={onSignedOut} onChanged={() => { selection.stop(); inventory.onDataChanged(); }} />}
      </StickyActionBar>}
      {grouping && <IntakeGroupingDialog rootId={rootId} series={grouping}
        pendingTargets={grouping.filter(item => !intakeReview?.props(item.key).intakeDraft && !item.libraryMatches?.length && hasIntakeSuggestion(item))}
        draftSources={grouping.flatMap(item => {
          const review = intakeReview?.props(item.key);
          return review?.draftRevision ? [{ seriesKey: item.key, revision: review.draftRevision, label: item.title }] : [];
        })}
        libraryTargets={[...new Map(grouping.flatMap(item => {
          const selected = selectedLibraryMatch(item, intakeReview?.props(item.key));
          return [...(item.libraryMatches ?? []), ...(selected ? [selected] : [])].map(match => [match.id, match] as const);
        })).values()]} onSignedOut={onSignedOut}
        onClose={() => setGrouping(null)} onSaved={() => {
          setGrouping(null); selection.stop(); inventory.onDataChanged(); intakeReview?.refresh();
        }} />}
      {page?.total === 0 && (focusSeriesKey ? <p>This series is no longer in this Import folder.</p> :
        search || reading !== 'all' || filterCounts(filters).total ?
        <CatalogMessage>No series match these filters.</CatalogMessage> : scanComplete && (catalogView === 'library' ?
          <div className="action-row"><p className="m-0">No confirmed series are published in this folder.</p>
            <ActionLink variant="secondary" href="/tools/metadata">Review associations and metadata</ActionLink></div> :
          <p>{queued ? 'Waiting for metadata suggestions…' : catalogView === 'all' ? 'No supported files found.' :
            catalogView === 'pending' ? 'No files awaiting import.' : 'No series match this view.'}</p>))}
      {page && page.total > 0 && (
        <>
          {coverGrid ? <CoverGrid series={page.items} coverVersion={coverVersion} coverColumns={coverColumns} selection={libraryItemSelection} /> : <>
            {librarySelection?.enabled && pageKeys.length > 0 && <SelectionCheckbox label="Select all visible series" showLabel
              checked={pageSelected === pageKeys.length ? true : pageSelected > 0 ? 'mixed' : false}
              onChange={() => librarySelection.toggle(pageKeys)} className="flex min-h-11 w-fit items-center gap-3 ps-3 text-sm text-muted sm:ps-4" />}
            <SeriesList intake={!!onInspect}>
              {page.items.map(series => <SeriesRow key={series.key} series={series} catalogView={catalogView} initiallyOpen={!!focusSeriesKey}
                onInspect={onInspect} coverVersion={coverVersion} inventory={inventory} actionsDisabled={batchBusy}
                importChecked={canSelect ? selection.selected.has(series.key) : undefined}
                toggleImportSeries={canSelect ? toggleSeries : undefined} selection={series.sourceWork ? undefined : libraryItemSelection?.(series)} />)}
            </SeriesList>
          </>}
          <PageControls label="Series pages" offset={offset} count={page.items.length} total={page.total} onChange={setOffset} />
        </>
      )}
    </>
  );
}

function IntakeDetails({ item, rootId, rootPath, version, onSignedOut, onClose }: InventoryProps & {
  item: Inspection; rootPath: string; onClose: () => void;
}) {
  const fileList = item.kind === 'series' ? `${ROOTS_URL}/${rootId}/files` : '';
  const originals = useInventoryPage<CatalogEntry>(fileList, version, onSignedOut,
    item.kind === 'series' ? { seriesKey: item.series.key, view: 'all' } : undefined);
  const separator = item.kind === 'file' ? item.file.relativePath.lastIndexOf('/') : -1;
  const evidence = item.kind === 'file' ? item.file.filenameEvidence : null;
  const title = item.kind === 'series' ? 'Series intake details' : 'File intake details';
  return (
    <Modal title={title} onClose={onClose}>
      <dl className="m-0 grid gap-3 text-sm wrap-anywhere">
        <div>
          <dt className="text-muted">Intake root</dt>
          <dd><code>{rootPath}</code></dd>
        </div>
        {item.kind === 'series' && <>
          <div><dt className="text-muted">Series</dt><dd className="font-semibold">{item.series.title}</dd></div>
          <div><dt className="text-muted">Indexed files</dt><dd>{item.series.fileCount.toLocaleString()}</dd></div>
          <div><dt className="text-muted">Original locations</dt><dd>
            {originals.error && <InventoryError retry={originals.retry}>Could not load original locations.</InventoryError>}
            {!originals.page && !originals.error && <span role="status">Loading original locations…</span>}
            {originals.page && <>
              <ul className="m-0 grid list-none gap-1 p-0" aria-label="Original file paths" role="list">
                {originals.page.items.map(file => <li key={file.id}><code>{file.relativePath}</code></li>)}
              </ul>
              <PageControls label="Original locations pages" offset={originals.offset} count={originals.page.items.length}
                total={originals.page.total} onChange={originals.setOffset} />
            </>}
          </dd></div>
          <div><dt className="text-muted">Metadata</dt><dd>{item.series.hasMetadata ? 'Saved' : 'Awaiting review'}</dd></div>
          <div><dt className="text-muted">Artwork</dt><dd>{item.series.hasCover ? 'Available' : 'Missing cover'}</dd></div>
        </>}
        {item.kind === 'file' && <>
          <div><dt className="text-muted">Detected title</dt><dd className="font-semibold">{intakeFileTitle(item.file) ?? 'Unidentified file'}</dd></div>
          <div><dt className="text-muted">Original filename</dt><dd><code>{item.file.relativePath.slice(separator + 1)}</code></dd></div>
          <div><dt className="text-muted">Original folder</dt>
            <dd><code>{separator < 0 ? rootPath : item.file.relativePath.slice(0, separator)}</code></dd></div>
          {evidence?.alternateTitle && <div><dt className="text-muted">Alternate title</dt><dd>{evidence.alternateTitle}</dd></div>}
          {evidence && (evidence.event || evidence.creator || evidence.notes.length > 0) && <div>
            <dt className="text-muted">Filename notes</dt><dd>{[evidence.event, evidence.creator, ...evidence.notes].filter(Boolean).join(' · ')}</dd>
          </div>}
          <div><dt className="text-muted">Format and size</dt><dd>{item.file.extension.toUpperCase()} · {formatSize(item.file.size)}</dd></div>
          <div><dt className="text-muted">SHA-256</dt><dd>{item.file.sha256 ? <code>{item.file.sha256}</code> : 'Unavailable'}</dd></div>
          <div><dt className="text-muted">Series association</dt>
            <dd>{item.file.associationConfirmed ? 'Confirmed' : item.file.hasSeriesSuggestion ? 'Unconfirmed' : 'No series suggestion'}</dd></div>
          {!item.file.hasSeriesMetadata && <div><dt className="text-muted">Metadata</dt><dd>Missing series metadata</dd></div>}
          {!item.file.hasCover && !item.file.seriesCoverKey && <div><dt className="text-muted">Artwork</dt><dd>Missing cover</dd></div>}
        </>}
      </dl>
      {item.kind === 'file' && (item.file.indexedLocations ?? 0) > 1 && <ModalFooter>
        <ActionLink variant="secondary" href={duplicateToolsHref({ rootId, seriesKey: item.file.seriesKey }, item.file.id)} onClick={onClose}>
          Compare indexed copies in Tools
        </ActionLink>
      </ModalFooter>}
    </Modal>
  );
}

type LibraryPosition = {
  rootId: string; selectedView: InventoryView | null; search: string; coverColumns: number;
  seriesSort: SeriesSort; fileSort: FileSort; reading: ReadingStatus; filters: CatalogFilterValues;
};

export function CatalogInventory({ scanComplete, intake, rootPath, hasCovers, coverVersion, managedFolders, intakeDestinations, onInventoryChanged, allowDeletion,
  focusSeriesKey, onQuickScan, importRevision, rootId, version, onSignedOut }:
  InventoryProps & { scanComplete: boolean; intake: boolean; rootPath: string; hasCovers: boolean; coverVersion: string;
    managedFolders: LibraryRoot[]; intakeDestinations?: LibraryRoot[]; onInventoryChanged: () => void; focusSeriesKey?: string;
    onQuickScan?: () => void; allowDeletion?: boolean; importRevision?: number }) {
  const [origin] = useState<LibraryPosition | undefined>(() => !intake && history.state?.library?.rootId === rootId
    ? history.state.library : undefined);
  const [selectedView, setView] = useState<InventoryView | null>(origin?.selectedView ?? null);
  const [intakeView, setIntakeView] = useState<typeof intakeViews[number]['value']>('pending');
  const [item, setItem] = useState<Inspection | null>(null);
  const [search, setSearch] = useState(origin?.search ?? '');
  const [query, setQuery] = useState(origin?.search ?? '');
  const [coverColumns, setCoverColumns] = useState(origin?.coverColumns ?? defaultCoverColumns);
  const [seriesSort, setSeriesSort] = useState<SeriesSort>(origin?.seriesSort ?? 'title');
  const [intakeSort, setIntakeSort] = useState<IntakeSort>('indexed');
  const [fileSort, setFileSort] = useState<FileSort>(origin?.fileSort ?? 'path');
  const [intakeFileSort, setIntakeFileSort] = useState<IntakeFileSort>('indexed');
  const [reading, setReading] = useState<ReadingStatus>(origin?.reading ?? 'all');
  const [filters, setFilters] = useState(origin?.filters ?? defaultCatalogFilters);
  useEffect(() => {
    if (intake || location.pathname !== '/library') return;
    const library: LibraryPosition = { rootId, selectedView, search, coverColumns, seriesSort, fileSort, reading, filters };
    history.replaceState({ ...history.state, library }, '');
  }, [intake, rootId, selectedView, search, coverColumns, seriesSort, fileSort, reading, filters]);
  const [saveFilters, setSaveFilters] = useState(false);
  const { tags } = useTagNames(saveFilters ? `${ROOTS_URL}/${rootId}/tags` : '', version, onSignedOut);
  const activeFilters = filterCounts(filters);
  const [catalogRevision, setCatalogRevision] = useState(0);
  const librarySelection = useInventorySelection(rootId, [], false, true);
  const notify = useToast();
  const intakeReview = useIntakeReview(rootId, onSignedOut, intake ? importRevision ?? 0 : undefined);
  const onDataChanged = useCallback(() => {
    setCatalogRevision(value => value + 1);
    setItem(null);
    onInventoryChanged();
  }, [onInventoryChanged]);
  const onMoved = useCallback((intakeTransfer?: boolean) => {
    if (!intakeTransfer) notify('success', 'File change completed. The recovery copy is in Organize under File operation history.');
    onInventoryChanged();
  }, [notify, onInventoryChanged]);
  const catalog = useMemo(() => ({
    rootId, onSignedOut, version: `${version}:${catalogRevision}`,
    intakeReview: intake ? intakeReview : undefined, managedFolders, intakeDestinations, allowDeletion,
    intakeRootPath: intake ? rootPath : undefined, onQuickScan, onDataChanged, onMoved,
  }), [rootId, onSignedOut, version, catalogRevision, intake, intakeReview, managedFolders, intakeDestinations, allowDeletion, rootPath,
    onQuickScan, onDataChanged, onMoved]);
  const onInspect = intake ? setItem : undefined;
  const catalogView = intake ? intakeView : 'library';
  const coverView = !intake;
  const view = selectedView && (selectedView !== 'covers' || coverView) ? selectedView : coverView && hasCovers ? 'covers' : 'series';
  const groupSort = intake ? intakeSort : seriesSort;
  const fileOrder = intake ? intakeFileSort : fileSort;
  const options: { value: InventoryView; label: string }[] = [];
  if (coverView) options.push({ value: 'covers', label: 'Covers' });
  options.push({ value: 'series', label: 'Series' });
  if (rootId !== noFolder) options.push({ value: 'files', label: 'Files' });

  useEffect(() => setItem(null), [version, intake]);
  useEffect(() => {
    const pending = window.setTimeout(() => setQuery(search.trim()), 180);
    return () => window.clearTimeout(pending);
  }, [search]);

  const intakeDetails = intake && item && <IntakeDetails item={item} rootId={rootId} version={version} onSignedOut={onSignedOut} rootPath={rootPath} onClose={() => setItem(null)} />;
  if (focusSeriesKey && onInspect) return (
    <section className="grid min-w-0 gap-3" aria-labelledby="inventory-heading">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <SectionHeader id="inventory-heading" title="Import series" />
        <ActionLink variant="secondary" icon={ArrowLeft} href="/intake">All Import series</ActionLink>
      </div>
      <IntakeChanges key={rootId} {...catalog} />
      <GroupedInventory key={rootId} inventory={catalog} scanComplete={scanComplete} onInspect={onInspect} catalogView="all" focusSeriesKey={focusSeriesKey}
        coverVersion={coverVersion} coverGrid={false} search="" sort="title" filters={defaultCatalogFilters} />
      {intakeDetails}
    </section>
  );

  return (
    <section className="grid min-w-0 gap-3" aria-labelledby="inventory-heading">
      <InventoryHeading title={intake ? 'Incoming inventory' : 'Inventory'} view={view} options={options}
        coverView={coverView} columns={coverColumns} onColumns={setCoverColumns} onSignedOut={onSignedOut}
        onChange={value => { setView(value); setItem(null); }}>
        {!intake && rootId !== noFolder && view !== 'files' && !librarySelection.enabled && <Button variant="secondary" icon={ListChecks}
          onClick={librarySelection.start}>Select series</Button>}
      </InventoryHeading>
      <div className="flex flex-wrap items-end gap-3">
        {intake && <Select label="Intake filter" className="w-62 max-w-full" value={intakeView} options={intakeViews} onChange={value => {
          setIntakeView(value);
          if (value === 'ready' || value === 'transfer-blocked') setView('files');
          setItem(null);
        }} />}
        <CatalogSearch files={view === 'files'} value={search} onChange={setSearch} />
        {view === 'files' ? (intake ?
          <Select label="Sort files" value={intakeFileSort} options={intakeFileSortOptions} onChange={setIntakeFileSort} className="w-58 max-w-full" /> :
          <Select label="Sort files" value={fileSort} options={fileSortOptions} onChange={setFileSort} className="w-58 max-w-full" />) :
          (intake ? <Select label="Sort series" value={intakeSort} options={intakeSortOptions} onChange={setIntakeSort} className="w-58 max-w-full" /> :
            <Select label="Sort series" value={seriesSort} options={librarySortOptions} onChange={setSeriesSort} className="w-58 max-w-full" />)}
        {!intake && <Select label="Reading status" value={reading} options={readingOptions} iconPlacement="end"
          onChange={setReading} className="w-40 max-w-full" />}
        {(!intake || view !== 'files') && <CatalogFilters rootId={rootId} version={version} library={!intake}
          onSignedOut={onSignedOut} filters={filters} onChange={setFilters} />}
      </div>
      {!intake && rootId !== noFolder && view !== 'files' && reading === 'all' && activeFilters.advanced === 0 && (activeFilters.total > 0 || query) &&
        <Button variant="secondary" className="justify-self-start" onClick={() => setSaveFilters(true)}>Save filters as collection</Button>}
      {saveFilters && <Modal title="Save filters as collection" onClose={() => setSaveFilters(false)}>
        <CollectionForm preset={{ search: query, coverOnly: filters.coverOnly, includeTags: filters.includeTags, excludeTags: filters.excludeTags }} tags={tags} onSignedOut={onSignedOut}
          onCancel={() => setSaveFilters(false)} onSaved={collection => { setSaveFilters(false); notify('success', `Created collection “${collection.name}”.`); }} />
      </Modal>}
      {intake && <IntakeChanges key={rootId} {...catalog} />}
      {view === 'files' ? <FileInventory key={JSON.stringify([catalogView, query, fileOrder, reading, intake ? null : filters])} {...catalog} onInspect={onInspect}
        management={intake ? catalog : undefined} search={query} catalogView={catalogView} sort={fileOrder} filters={intake ? undefined : filters}
        reading={reading} onCoverageChanged={intake ? undefined : catalog.onDataChanged} /> :
        <GroupedInventory key={intake ? JSON.stringify([rootId, view, catalogView, query, groupSort, filters]) : rootId}
          inventory={catalog} scanComplete={scanComplete} onInspect={onInspect} catalogView={catalogView}
          coverVersion={coverVersion} coverGrid={view === 'covers'} coverColumns={coverColumns} search={query} sort={groupSort} filters={filters}
          librarySelection={intake ? undefined : librarySelection} reading={intake ? undefined : reading} />}
      {intakeDetails}
    </section>
  );
}
