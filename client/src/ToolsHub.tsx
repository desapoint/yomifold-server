import { ArrowLeft, ChevronRight, Files } from 'lucide-react';
import { lazy, useState } from 'react';
import { PageControls, useInventoryPage } from './CatalogInventory';
import { DuplicateDecisions, duplicateReviewStates, findingNames } from './DuplicateDecisions';
import { DuplicateFolderComparison } from './DuplicateFolderComparison';
import { DuplicateGroup } from './DuplicateGroup';
import { DuplicateReview } from './DuplicateReview';
import { duplicateCoverageHref, duplicateFoldersHref, duplicateToolsHref, organizeToolsHref, ROOTS_URL, seriesHref, versionsToolsHref } from './library';
import type { LibraryRoot, SeriesLocation, toolsLocation } from './library';
import { MaintenanceTools } from './MaintenanceTools';
import { MetadataQueue } from './MetadataQueue';
import { OrganizeTools } from './OrganizeTools';
import { Select } from './Select';
import { toolsNavigation } from './toolsNavigation';
import { ActionLink, Button, PageHeader, SearchField, SectionHeader, SegmentedControl } from './ui';
import { VersionsTool } from './VersionsTool';
import { navigate, WebLink } from './navigation';

const ExtensionRepositories = lazy(() => import('./ExtensionRepositories').then(module => ({ default: module.ExtensionRepositories })));
const duplicateUrl = '/api/file-operations/duplicates';
const kindOptions = [
  { value: 'all', label: 'All candidate types' },
  { value: 'bytes', label: findingNames.bytes },
  { value: 'chapter', label: findingNames.chapter },
  { value: 'volume', label: findingNames.volume },
] as const;
const duplicateStatuses = [
  { value: 'pending', label: duplicateReviewStates.pending },
  { value: 'kept', label: duplicateReviewStates.kept },
  { value: 'deferred', label: duplicateReviewStates.deferred },
  { value: 'all', label: 'All review states' },
] as const;

const reviewViews = [{ value: 'files', label: 'File duplicates' }, { value: 'overlaps', label: 'Series coverage' },
  { value: 'folders', label: 'Compare folders' }] as const;
type DuplicateSeries = { rootId: string; seriesKey: string; title: string; candidateFiles: number };
type Route = NonNullable<ReturnType<typeof toolsLocation>>;
type Inventory = { version: string; onSignedOut: () => void };

export function ToolsHub({ route, roots, version, onSignedOut, onChanged }: Inventory & {
  route: Route; roots: LibraryRoot[] | null; onChanged: () => void;
}) {
  const [root, setRoot] = useState('');
  const [kind, setKind] = useState<typeof kindOptions[number]['value']>('all');
  const [status, setStatus] = useState<typeof duplicateStatuses[number]['value']>('pending');
  const [search, setSearch] = useState('');
  const series = route.module === 'duplicates' ? route.series : null;
  const versionSeries = route.module === 'versions' ? route.series : null;
  const name = toolsNavigation.find(item => item.module === route.module)?.label ?? 'Tools';
  const query: Record<string, string> = { search: search.trim() };
  if (kind !== 'all') query.kind = kind;
  if (status !== 'all') query.status = status;
  if (root) query.root = root;
  return <section className="workspace-page" aria-labelledby="tools-heading">
    {route.module !== 'home' && <ActionLink variant="ghost" icon={ArrowLeft}
      href={series ? duplicateToolsHref() : versionSeries ? versionsToolsHref() : '/tools'} className="justify-self-start">
      {series ? 'Back to duplicates' : versionSeries ? 'Back to releases' : 'Back to Tools'}</ActionLink>}
    <PageHeader id="tools-heading" section={route.module === 'home' ? 'Management' : 'Tools'}
      title={name} />
    {route.module === 'home' ? <div className="action-row">
      {toolsNavigation.map(item => <ActionLink key={item.module} variant="secondary" icon={item.icon} href={item.href}>{item.label}</ActionLink>)}
    </div> : route.module === 'metadata' ? <MetadataQueue roots={roots} version={version} onSignedOut={onSignedOut} onChanged={onChanged} /> :
      route.module === 'organize' ? <OrganizeTools rootId={route.rootId} seriesKey={route.seriesKey} roots={roots} version={version}
        onSignedOut={onSignedOut} onChanged={onChanged} /> :
      route.module === 'extensions' ? <ExtensionRepositories onSignedOut={onSignedOut} /> :
      route.module === 'maintenance' ? <MaintenanceTools roots={roots} onSignedOut={onSignedOut} onChanged={onChanged} /> :
      route.module === 'versions' ? <VersionsTool roots={roots} series={versionSeries} version={version}
        onSignedOut={onSignedOut} onChanged={onChanged} /> :
      series && route.module === 'duplicates' ? <DuplicateWorkbench key={series.rootId + series.seriesKey} series={series}
        fileId={route.fileId} view={route.view} roots={roots} kind={query.kind}
        status={query.status} version={version}
        onSignedOut={onSignedOut} onChanged={onChanged} /> :
        <>
          <div className="surface flex flex-wrap items-end gap-3 p-4">
            <SearchField className="min-w-0 flex-1" aria-label="Find duplicate series" placeholder="Search by series title"
              value={search} onChange={event => setSearch(event.target.value)} maxLength={300} />
            <Select label="Folder" value={root} options={[{ value: '', label: 'All folders' }, ...(roots ?? []).map(folder => ({
              value: folder.id, label: folder.name || folder.path,
            }))]} onChange={setRoot} />
            <Select label="Candidate type" value={kind} options={kindOptions} onChange={setKind} />
            <Select label="Review status" value={status} options={duplicateStatuses} onChange={setStatus} />
          </div>
          <DuplicateIndex key={JSON.stringify([root, kind, status, search])} roots={roots} version={version} onSignedOut={onSignedOut}
            query={query} />
        </>}
  </section>;
}

function DuplicateIndex({ roots, version, onSignedOut, query }: Inventory & { roots: LibraryRoot[] | null; query: Record<string, string> }) {
  const { page, error, retry, offset, setOffset } = useInventoryPage<DuplicateSeries>(duplicateUrl + '/series', version, onSignedOut, query);
  return <>
    {error && <QueueError onRetry={retry}>Could not load the duplicate queue.</QueueError>}
    {!page && !error && <p role="status">Loading duplicate candidates…</p>}
    {page?.total === 0 && <p>No indexed duplicate candidates match these filters.</p>}
    {page && page.total > 0 && <>
      <ul aria-label="Series with duplicate candidates" className="m-0 grid list-none gap-2 p-0" role="list">
        {page.items.map(item => {
          const folder = roots?.find(root => root.id === item.rootId);
          return <li key={item.rootId + item.seriesKey} className="surface">
            <WebLink href={duplicateToolsHref(item)} className="flex min-h-11 items-center gap-3 rounded-xl p-3 text-ink no-underline hover:bg-nav-hover">
              <Files aria-hidden="true" className="size-5 shrink-0 text-nav-icon" />
              <span className="min-w-0 flex-1">
                <strong className="block">{item.title}</strong>
                <span className="text-sm text-muted">{item.candidateFiles.toLocaleString()} candidate {item.candidateFiles === 1 ? 'file' : 'files'}
                  {folder && ` · ${folder.name || folder.path}`}</span>
              </span>
              <ChevronRight aria-hidden="true" className="size-4 shrink-0 text-muted" />
            </WebLink>
          </li>;
        })}
      </ul>
      <PageControls label="Duplicate series pages" offset={offset} count={page.items.length} total={page.total} onChange={setOffset} />
    </>}
  </>;
}

function QueueError({ children, onRetry }: { children: string; onRetry: () => void }) {
  return <div className="action-row"><span role="alert" className="text-danger">{children}</span>
    <Button variant="secondary" onClick={onRetry}>Retry</Button></div>;
}

function DuplicateWorkbench({ series, fileId, view, roots, kind, status, version, onSignedOut, onChanged }: Inventory & {
  series: SeriesLocation; fileId?: string; view: typeof reviewViews[number]['value']; roots: LibraryRoot[] | null;
  kind?: string; status?: string; onChanged: () => void;
}) {
  const { rootId, seriesKey } = series;
  const { page } = useInventoryPage<{ title: string }>(`${ROOTS_URL}/${rootId}/series`, version, onSignedOut, { seriesKey });
  return <div className="grid min-w-0 gap-4">
    {page?.items[0] && <SectionHeader title={page.items[0].title} />}
    <div className="action-row">
      <SegmentedControl label="Duplicate views" options={reviewViews} value={view} onChange={value => {
        if (value === view) return;
        navigate(value === 'folders' ? duplicateFoldersHref(series) : value === 'overlaps' ? duplicateCoverageHref(series) : duplicateToolsHref(series));
      }} />
      <DuplicateDecisions {...series} version={version} onSignedOut={onSignedOut} onChanged={onChanged} />
      <ActionLink variant="ghost" href={seriesHref(rootId, seriesKey)}>Open series in Library</ActionLink>
    </div>
    {view === 'folders' ? <DuplicateFolderComparison {...series} roots={roots} version={version}
      onSignedOut={onSignedOut} onChanged={onChanged} /> : view === 'overlaps' ? <div className="surface overflow-hidden">
      <DuplicateReview {...series} version={version} onSignedOut={onSignedOut} onChanged={onChanged} />
    </div> : <DuplicateGroup key={fileId ?? `${kind}:${status}`} {...series} fileId={fileId} kind={kind} status={status}
      version={version} onSignedOut={onSignedOut} onChanged={onChanged} />}
  </div>;
}
