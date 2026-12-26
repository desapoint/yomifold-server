export type FolderRole = 'library' | 'import';
export type FolderKind = FolderRole | 'both';

export const ROOTS_URL = '/api/library/roots';

export const publicationStatuses = [
  { value: 'FINISHED', label: 'Completed' },
  { value: 'RELEASING', label: 'Currently releasing' },
  { value: 'NOT_YET_RELEASED', label: 'Not yet released' },
  { value: 'CANCELLED', label: 'Cancelled' },
  { value: 'HIATUS', label: 'Hiatus' },
] as const;

export const scanLabels = {
  idle: 'Ready to scan.',
  queued: 'Scan queued.',
  scanning: 'Scanning…',
  paused: 'Scan paused.',
  stopped: 'Scan stopped.',
  complete: 'Scan complete.',
  unavailable: 'Folder unavailable. Any previous inventory is still shown.',
  incomplete: 'Scan could not finish. Any previous inventory is still shown.',
  emptyReview: 'This scan found no supported files. Check the folder or mount. The previous inventory is still shown.',
  interrupted: 'Scan interrupted. Any previous inventory is still shown.',
};

export type ScanState = keyof typeof scanLabels;

export type ScanSnapshot = {
  phase: 'queued' | 'discovering' | 'hashing' | 'covers' | 'publishing' | 'complete';
  discoveredFiles: number;
  processedFiles: number;
  verifiedFiles: number;
  totalBytes: number;
  bytesRead: number;
  currentPath: string | null;
  seriesTotal: number;
  seriesChecked: number;
  coversFound: number;
  hashedFiles: number;
  reusedFiles: number;
  elapsedMilliseconds: number;
  full: boolean;
  requestedAction?: 'pause' | 'stop' | null;
};

export type LibraryRoot = {
  id: string;
  path: string;
  name: string | null;
  kind: FolderKind;
  state: ScanState;
  fileCount: number;
  lastScannedAt: string | null;
  skippedLinks: number;
  hasCovers: boolean;
  managed: boolean;
  allowDeletion: boolean;
  scanProgress: ScanSnapshot | null;
  lastScan: ScanSnapshot | null;
  metadataProgress?: { total: number; completed: number; failed?: number } | null;
  intakeTargetId: string | null;
  intakeRuleCount?: number;
  importRevision?: number;
};

export type LibraryRootScanStatus = Pick<LibraryRoot, 'id' | 'state' | 'lastScannedAt' | 'scanProgress'>;

export function intakeTargetFor(source: LibraryRoot, folders: LibraryRoot[]) {
  return folders.find(folder => folder.id === source.intakeTargetId && folder.kind !== 'import');
}

export function canTransferTo(source: LibraryRoot, target: LibraryRoot | undefined): target is LibraryRoot {
  return !!target && source.id !== target.id && source.managed && target.managed &&
    !scanIsActive(source) && !scanIsActive(target) && source.state !== 'unavailable' && target.state !== 'unavailable';
}

export function availableIntakeDestinations(source: LibraryRoot, folders: LibraryRoot[]) {
  return folders.filter(folder => folder.kind !== 'import' && canTransferTo(source, folder) &&
    (!!source.intakeRuleCount || folder.id === source.intakeTargetId));
}

export function scanIsActive(root: LibraryRoot) {
  return root.state === 'queued' || root.state === 'scanning';
}

export function hasPendingScanLookups(root: LibraryRoot) {
  return !!root.metadataProgress && root.metadataProgress.completed < root.metadataProgress.total;
}

export function isReadableArchive(format: string) {
  return ['cbz', 'zip', 'cbr', 'rar', 'cb7', '7z', 'pdf', 'epub', 'images'].includes(format);
}

export function pageCountLabel(count: number) {
  return `${count.toLocaleString()} ${count === 1 ? 'page' : 'pages'}`;
}

export function formatSize(bytes: number) {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 ** 2) return `${(bytes / 1024).toFixed(1)} KiB`;
  if (bytes < 1024 ** 3) return `${(bytes / 1024 ** 2).toFixed(1)} MiB`;
  if (bytes < 1024 ** 4) return `${(bytes / 1024 ** 3).toFixed(1)} GiB`;
  return `${(bytes / 1024 ** 4).toFixed(1)} TiB`;
}

export type SeriesLocation = { rootId: string; seriesKey: string };

export function seriesHref(rootId: string, seriesKey: string) {
  return `/series/${rootId}/${seriesKey}`;
}

export function intakeSeriesHref(rootId: string, seriesKey: string) {
  return `/intake/${rootId}/${seriesKey}`;
}

export function linkedSeriesAction(rootId: string, seriesKey: string, label = 'Open series') {
  return { href: seriesHref(rootId, seriesKey) + '/linked', label };
}

export type ReaderReleaseContext = { chapter?: string; volume?: string | null; fileId?: string;
  release?: string | null; node?: string | null; whole?: boolean; fallbackWindow?: string; returnRelease?: string;
  ignoreReleasePolicy?: boolean; startRelease?: boolean };

export function seriesReaderHref(contentId: string, rootId: string, seriesKey: string, preview = false,
  context?: ReaderReleaseContext & { doNotTrack?: boolean; atEnding?: boolean; switchFrom?: string; switchPage?: number; switchManifest?: string }) {
  const query = new URLSearchParams();
  if (context?.chapter) query.set('chapter', context.chapter);
  if (context?.volume) query.set('volume', context.volume);
  if (context?.fileId) query.set('file', context.fileId);
  if (context?.release) query.set('release', context.release);
  if (context?.node) query.set('node', context.node);
  if (context?.returnRelease) query.set('returnRelease', context.returnRelease);
  if (context?.ignoreReleasePolicy) query.set('unmanagedOrder', 'true');
  if (context?.startRelease) query.set('startRelease', 'true');
  if (context?.whole) query.set('whole', 'true');
  if (context?.fallbackWindow) query.set('fallbackWindow', context.fallbackWindow);
  if (context?.doNotTrack) query.set('doNotTrack', 'true');
  if (context?.atEnding) query.set('atEnding', 'true');
  if (context?.switchFrom && context.switchPage !== undefined) {
    query.set('fromContent', context.switchFrom);
    query.set('fromPage', String(context.switchPage));
    if (context.switchManifest) query.set('fromManifest', context.switchManifest);
  }
  const path = `/read/${contentId}/${preview ? 'intake' : 'series'}/${rootId}/${seriesKey}`;
  return query.size ? path + '?' + query : path;
}

export function readerLocation(path: string) {
  const [, contentId, view, rootId, seriesKey] =
    /^\/read\/([a-f0-9]{32})(?:\/(series|intake)(?:\/([a-f0-9-]{36})\/([a-f0-9]{64}))?)?$/i.exec(path) ?? [];
  const intake = view?.toLowerCase() === 'intake';
  if (!contentId || view && !intake && !rootId) return null;
  return { contentId: contentId.toLowerCase(), intake, rootId: rootId?.toLowerCase(), seriesKey: seriesKey?.toLowerCase() };
}

export function seriesLocation(path: string, view: 'series' | 'intake' = 'series'): (SeriesLocation & { linked?: boolean }) | null {
  const [, location, rootId, seriesKey, linked] = /^\/(series|intake)\/([a-f0-9-]{36})\/([a-f0-9]{64})(\/linked)?$/i.exec(path) ?? [];
  return location?.toLowerCase() === view && rootId && seriesKey && (!linked || view === 'series')
    ? { rootId: rootId.toLowerCase(), seriesKey: seriesKey.toLowerCase(), linked: Boolean(linked) } : null;
}

export function duplicateToolsHref(location?: SeriesLocation, fileId?: string) {
  return '/tools/duplicates' + (location ? `/${location.rootId}/${location.seriesKey}` : '') + (fileId ? `/${fileId}` : '');
}

export function duplicateFoldersHref(location: SeriesLocation) {
  return duplicateToolsHref(location) + '/folders';
}

export function duplicateCoverageHref(location: SeriesLocation) {
  return duplicateToolsHref(location) + '/overlaps';
}

export function organizeToolsHref(rootId?: string, seriesKey?: string) {
  return '/tools/organize' + (rootId ? `/${rootId}` : '') + (seriesKey ? `/${seriesKey}` : '');
}

export function versionsToolsHref(series?: SeriesLocation) {
  return '/tools/releases' + (series ? `/${series.rootId}/${series.seriesKey}` : '');
}

export function toolsLocation(path: string) {
  if (path === '/tools') return { module: 'home' as const };
  if (path === '/tools/metadata') return { module: 'metadata' as const };
  if (path === '/tools/extensions') return { module: 'extensions' as const };
  if (path === '/tools/maintenance') return { module: 'maintenance' as const };
  const versions = /^\/tools\/(?:releases|versions)(?:\/([a-f0-9-]{36})\/([a-f0-9]{64}))?$/i.exec(path);
  if (versions) return { module: 'versions' as const, series: versions[1] && versions[2] ? { rootId: versions[1], seriesKey: versions[2] } : null };
  const organize = /^\/tools\/organize(?:\/([a-f0-9-]{36})(?:\/([a-f0-9]{64}))?)?$/i.exec(path);
  if (organize) return { module: 'organize' as const, rootId: organize[1], seriesKey: organize[2] };
  const match = /^\/tools\/duplicates(?:\/([a-f0-9-]{36})\/([a-f0-9]{64})(?:\/([a-f0-9]{32}|folders|overlaps))?)?$/i.exec(path);
  if (!match) return null;
  const [, rootId, seriesKey, detail] = match;
  const tab = detail?.toLowerCase();
  const view: 'files' | 'folders' | 'overlaps' = tab === 'folders' || tab === 'overlaps' ? tab : 'files';
  return { module: 'duplicates' as const, series: rootId && seriesKey ? { rootId, seriesKey } : null,
    fileId: view === 'files' ? detail : undefined, view };
}
