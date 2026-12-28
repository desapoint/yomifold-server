import { CatalogShell } from './CatalogPresentation';
import { FolderCog, Pause, Play, ScanSearch, Square } from 'lucide-react';
import { lazy, useCallback, useEffect, useState } from 'react';
import type { ReactNode } from 'react';
import { csrfFetch } from './api';
import { IntakeTransfer } from './BatchOrganizer';
import { CatalogInventory, SeriesPage } from './CatalogInventory';
import { availableIntakeDestinations, hasPendingScanLookups, organizeToolsHref, ROOTS_URL, scanIsActive } from './library';
import type { FolderRole, LibraryRoot, LibraryRootScanStatus, SeriesLocation, toolsLocation } from './library';
import { Overview } from './Overview';
import { ScanFolderInfo, ScanStatus } from './ScanStatus';
import { Select } from './Select';
import { usePersistentToast, useToast } from './Toast';
import { ActionLink, Button, SectionHeader, WorkspaceLoading, WorkspacePanel } from './ui';
import { navigate } from './navigation';

const SourceSeries = lazy(() => import('./SourceSeries').then(module => ({ default: module.SourceSeries })));
const Collections = lazy(() => import('./Collections').then(module => ({ default: module.Collections })));
const LibrarySettings = lazy(() => import('./LibrarySettings').then(module => ({ default: module.LibrarySettings })));
const ToolsHub = lazy(() => import('./ToolsHub').then(module => ({ default: module.ToolsHub })));

export type CatalogView = FolderRole | 'settings' | 'overview' | 'collections' | 'tools';

export function Catalog({ view, title, section, onSignedOut, series, intakeSeries, tools, serverUnavailable, children }: {
  view: CatalogView; title: string; section: string; onSignedOut: () => void; series?: (SeriesLocation & { linked?: boolean }) | null;
  intakeSeries?: SeriesLocation | null; tools: ReturnType<typeof toolsLocation>; serverUnavailable: boolean; children?: ReactNode;
}) {
  const [roots, setRoots] = useState<LibraryRoot[] | null>(null);
  const [liveScans, setLiveScans] = useState<LibraryRootScanStatus[] | null>(null);
  const [selectedId, setSelectedId] = useState('');
  const [refresh, setRefresh] = useState(0);
  const refreshInventory = useCallback(() => setRefresh(value => value + 1), []);
  const [scanPending, setScanPending] = useState(false);
  const [rootsStatus, setRootsStatus] = useState<'ready' | 'failed' | 'paused-failure'>();
  const [linkedResult, setLinkedResult] = useState<{ key: string; series: SeriesLocation | null; error?: boolean } | null>(null);
  const notify = useToast();
  usePersistentToast('library-folders', 'error', rootsStatus === 'ready' ? null : rootsStatus && 'Could not load library folders. Retrying…',
    rootsStatus === 'failed' && !serverUnavailable);

  const [sourceLibrary, setSourceLibrary] = useState(false);
  const catalogView = view === 'library' || view === 'import';
  const visibleRoots = catalogView ? roots?.filter(root => root.kind === view || root.kind === 'both') : [];
  const selected = intakeSeries ? visibleRoots?.find(root => root.id === intakeSeries.rootId)
    : visibleRoots?.find(root => root.id === selectedId) ?? visibleRoots?.[0];
  const folderOptions = visibleRoots?.map(root => ({ value: root.id, label: root.name || root.path, description: root.name ? root.path : undefined })) ?? [];
  const rootId = selected?.id;
  const inventoryVersion = roots?.map(root => `${root.id}:${root.lastScannedAt}`).join('|');
  const linkedKey = series?.linked ? `${series.rootId}/series/${series.seriesKey}` : '';

  useEffect(() => {
    if (!linkedKey) return;
    const request = new AbortController();
    async function load() {
      const response = await fetch(`${ROOTS_URL}/${linkedKey}/published-location`, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const location = response.status === 204 ? null : await response.json() as SeriesLocation;
      if (!request.signal.aborted) setLinkedResult({ key: linkedKey, series: location });
    }
    void load().catch(() => { if (!request.signal.aborted) setLinkedResult({ key: linkedKey, series: null, error: true }); });
    return () => request.abort();
  }, [linkedKey, refresh, onSignedOut]);

  useEffect(() => {
    if (serverUnavailable) {
      setRootsStatus(current => current === 'failed' ? 'paused-failure' : current);
      return;
    }
    const request = new AbortController();
    let timer: number | undefined;
    let available: LibraryRoot[] | undefined;
    let refreshDetailsAt = 0;

    async function read<T>(url: string): Promise<T | undefined> {
      const response = await fetch(url, { cache: 'no-store', signal: request.signal });
      if (request.signal.aborted) return;
      if (response.status === 401) {
        onSignedOut();
        return;
      }
      if (!response.ok) throw new Error();
      const result = await response.json() as T;
      if (!request.signal.aborted) return result;
    }

    async function pollRoots() {
      try {
        const lastFolders = available;
        if (lastFolders?.some(scanIsActive) && performance.now() < refreshDetailsAt) {
          const statuses = await read<LibraryRootScanStatus[]>(`${ROOTS_URL}/scan-status`);
          if (!statuses || request.signal.aborted) return;
          if (statuses.length === lastFolders.length && lastFolders.every(({ id, state, lastScannedAt }, index) => {
            const status = statuses[index];
            return status?.id === id && status.state === state && status.lastScannedAt === lastScannedAt;
          })) {
            setLiveScans(statuses);
            timer = window.setTimeout(pollRoots, 500);
            return;
          }
        }

        const folders = await read<LibraryRoot[]>(ROOTS_URL);
        if (!folders || request.signal.aborted) return;
        available = folders;
        setRoots(previous => previous && JSON.stringify(previous) === JSON.stringify(folders) ? previous : folders);
        setLiveScans(null);
        setRootsStatus('ready');
        const detailInterval = folders.some(hasPendingScanLookups) ? 1500 : 4500;
        refreshDetailsAt = performance.now() + detailInterval;
        timer = window.setTimeout(pollRoots, folders.some(scanIsActive) ? 500 : detailInterval);
      } catch {
        if (request.signal.aborted) return;
        available = undefined;
        setRootsStatus('failed');
        timer = window.setTimeout(pollRoots, 4500);
      }
    }

    void pollRoots();
    return () => {
      request.abort();
      window.clearTimeout(timer);
    };
  }, [refresh, onSignedOut, serverUnavailable]);

  async function scanRequest(action: 'quick' | 'full' | 'pause' | 'resume' | 'stop') {
    if (!rootId) return;
    setScanPending(true);
    try {
      const suffix = action === 'quick' || action === 'full' ? `?full=${action === 'full'}` : '/' + action;
      const response = await csrfFetch(`${ROOTS_URL}/${rootId}/scan${suffix}`, {
        method: 'POST',
      });
      if (response.status === 401) return onSignedOut();
      setRefresh(value => value + 1);
      if (!response.ok) {
        const problem = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(problem?.message ?? 'Could not update the scan. Check its status and try again.');
      }
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not update the scan.');
    } finally {
      setScanPending(false);
    }
  }

  if (series) {
    if (linkedKey && linkedResult?.key !== linkedKey) return <p role="status">Opening series in Library…</p>;
    if (linkedKey && linkedResult?.error) return <div className="action-row"><p role="alert">Could not find this series in Library.</p>
      <Button onClick={() => { setLinkedResult(null); setRefresh(value => value + 1); }}>Retry</Button></div>;
    if (!roots && !rootsStatus && !serverUnavailable) return <WorkspaceLoading>Loading series details…</WorkspaceLoading>;
    const location = (linkedKey && linkedResult?.series) || series;
    const seriesRoot = roots?.find(root => root.id === location.rootId);
    const intakePreview = linkedKey ? !linkedResult?.series : seriesRoot?.kind === 'import';
    const seriesVersion = `${seriesRoot?.lastScannedAt ?? ''}:${refresh}`;
    return <SeriesPage key={`${location.rootId}/${location.seriesKey}:${intakePreview}:${!!linkedKey}`} {...location} onSignedOut={onSignedOut}
      intakePreview={intakePreview} openFiles={!!linkedKey} version={seriesVersion} coverVersion={seriesVersion}
      rootPath={seriesRoot?.path} allowDeletion={seriesRoot?.allowDeletion}
      onInventoryChanged={refreshInventory} />;
  }

  if (tools) return <WorkspacePanel loading="Loading Tools…"><ToolsHub route={tools} roots={roots}
    version={`${inventoryVersion}:${refresh}`} onSignedOut={onSignedOut} onChanged={() => setRefresh(value => value + 1)} /></WorkspacePanel>;

  const folderTitle = view === 'import' ? 'Import folder' : 'Library folder';
  const paused = selected?.state === 'paused';
  const scanActive = selected && scanIsActive(selected);
  const liveScan = liveScans?.find(root => root.id === selected?.id);
  const selectedProgress = liveScan ? liveScan.scanProgress : selected?.scanProgress;
  const controlPending = scanPending || !!selectedProgress?.requestedAction || selectedProgress?.phase === 'publishing';
  return (
    <CatalogShell section={section} title={title}>
      {view === 'library' && <div className="grid gap-3">
        <Button variant="secondary" className="justify-self-start" aria-expanded={sourceLibrary}
          onClick={() => setSourceLibrary(open => !open)}>{sourceLibrary ? 'Hide source series' : 'Source series'}</Button>
        {sourceLibrary && <WorkspacePanel loading="Loading source series."><SourceSeries /></WorkspacePanel>}
      </div>}
      {!roots && !rootsStatus && !serverUnavailable && <p role="status">Loading library folders…</p>}
      {roots && intakeSeries && !selected && <div className="action-row">
        <p className="m-0">This Import folder is unavailable.</p><ActionLink variant="secondary" href="/intake">Back to Import</ActionLink>
      </div>}
      {view === 'overview' && roots && <Overview roots={roots} onSignedOut={onSignedOut} />}
      {view === 'collections' && <WorkspacePanel key="collections" loading="Loading collections…">
        <Collections version={inventoryVersion ?? ''} onSignedOut={onSignedOut} />
      </WorkspacePanel>}
      {view === 'settings' && roots && (
        <WorkspacePanel key="settings" loading="Loading settings…">
          <LibrarySettings folders={roots} onSignedOut={onSignedOut} onChange={() => setRefresh(value => value + 1)} />
          {children}
        </WorkspacePanel>
      )}
      {visibleRoots?.length === 0 && view === 'library' && (
        <CatalogInventory rootId="00000000-0000-0000-0000-000000000000" rootPath="" scanComplete={false}
          version={String(refresh)} coverVersion={String(refresh)} intake={false} hasCovers managedFolders={[]}
          onSignedOut={onSignedOut} onInventoryChanged={refreshInventory} />
      )}
      {visibleRoots?.length === 0 && catalogView && (
        <div className="surface catalog-surface">
          <p>{view === 'import' ? 'Add an intake folder to see files awaiting association.' : 'Add a folder on the server to start building your catalog.'}</p>
          <ActionLink icon={FolderCog} href="/settings">Manage folders</ActionLink>
        </div>
      )}
      {selected && (
        <>
          <div className="surface catalog-surface">
            <div className="mb-1 flex items-center justify-between gap-2">
              <SectionHeader title={folderTitle} />
              <ScanFolderInfo root={selected} title={folderTitle} />
            </div>
            <div className="catalog-controls">
              <Select className="flex-[1_1_13rem]" label={folderTitle} hideLabel
                value={selected.id} options={folderOptions} onChange={id => {
                  setSelectedId(id);
                  if (intakeSeries) navigate('/intake');
                }} />
              <div className="action-row">
                {paused || scanActive ? <>
                  {paused ? <Button icon={Play} aria-label="Resume scan" title="Resume scan" disabled={controlPending}
                    onClick={() => void scanRequest('resume')} /> : selected.state === 'scanning' && <Button icon={Pause}
                    aria-label="Pause scan" title="Pause scan" disabled={controlPending} onClick={() => void scanRequest('pause')} />}
                  <Button icon={Square} variant="secondary" aria-label="Stop scan" title="Stop scan"
                    disabled={controlPending} onClick={() => void scanRequest('stop')} />
                </> : <>
                  <Button icon={ScanSearch} disabled={scanPending} onClick={() => void scanRequest('quick')}>Quick scan</Button>
                  <Button variant="secondary" disabled={scanPending} onClick={() => void scanRequest('full')}>Full verification</Button>
                </>}
              </div>
            </div>
            <ScanStatus root={{ ...selected, scanProgress: selectedProgress ?? null }} />
          </div>
          {view === 'import' && roots && <>
            <IntakeTransfer source={selected} folders={roots} version={`${inventoryVersion}:${refresh}`}
              onSignedOut={onSignedOut} onChanged={() => setRefresh(value => value + 1)} />
            <ActionLink variant="secondary" href={organizeToolsHref(selected.id)} className="justify-self-start">Organize intake in Tools</ActionLink>
          </>}
          <CatalogInventory key={`${view}:${selected.id}:${intakeSeries?.seriesKey ?? ''}:${selected.importRevision ?? 0}`} rootId={selected.id} importRevision={selected.importRevision}
            focusSeriesKey={intakeSeries?.seriesKey} version={`${selected.lastScannedAt ?? ''}:${refresh}`}
            onSignedOut={onSignedOut} scanComplete={selected.lastScannedAt !== null} intake={view === 'import'} rootPath={selected.path}
            hasCovers={selected.hasCovers} coverVersion={`${selected.lastScannedAt ?? ''}:${refresh}`} allowDeletion={selected.allowDeletion}
            managedFolders={selected.managed && view === 'import' ? [selected] : []}
            intakeDestinations={view === 'import' && roots ? availableIntakeDestinations(selected, roots) : undefined}
            onQuickScan={view === 'import' && !scanPending && !scanActive && !paused ? () => void scanRequest('quick') : undefined}
            onInventoryChanged={refreshInventory} />
        </>
      )}
    </CatalogShell>
  );
}
