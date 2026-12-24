import { Image, RotateCcw, ScanSearch } from 'lucide-react';
import { useToast } from './Toast';
import { useState } from 'react';
import { csrfFetch } from './api';
import { formatSize, scanIsActive } from './library';
import type { LibraryRoot } from './library';
import { MaintenanceResets } from './MaintenanceResets';
import { MaintenanceStorage } from './MaintenanceStorage';
import { ScanStatus } from './ScanStatus';
import { Select } from './Select';
import { SoftwareUpdates } from './SoftwareUpdates';
import { Button, Modal, ModalFooter, SectionHeader } from './ui';

type ScanResult = { rootId: string; state: 'queued' | 'busy' | 'missing' };
type EligibleArtwork = { images: number; imageBytes: number; thumbnailBytes: number };
type CachePreview = { cacheBytes: number; eligible: EligibleArtwork; canMaintain: boolean };
const requestLabels = { queued: 'Scan requested', busy: 'Already scanning or in use', missing: 'Library unavailable' };

export function MaintenanceTools({ roots, onSignedOut, onChanged }: {
  roots: LibraryRoot[] | null; onSignedOut: () => void; onChanged: () => void;
}) {
  const [mode, setMode] = useState<'quick' | 'full'>('quick');
  const [selection, setSelection] = useState<string[]>([]);
  const [results, setResults] = useState<ScanResult[]>([]);
  const [pending, setPending] = useState<'scan' | 'artwork' | 'import' | 'cache-preview' | 'cache' | null>(null);
  const [cachePreview, setCachePreview] = useState<CachePreview | null>(null);
  const [importSelection, setImportSelection] = useState<string[]>([]);
  const [confirmImportReset, setConfirmImportReset] = useState(false);
  const notify = useToast();
  const libraries = roots?.filter(root => root.kind !== 'import') ?? [];
  const importFolders = roots?.filter(root => root.kind === 'import' || root.kind === 'both') ?? [];
  const importRoots = importSelection.filter(id => importFolders.some(root =>
    root.id === id && !scanIsActive(root) && root.state !== 'paused' && root.state !== 'unavailable'));
  const selected = selection.filter(id => libraries.some(root => root.id === id));
  const scanReady = libraries.some(root => !scanIsActive(root) && root.state !== 'paused');
  const scanActive = roots?.some(scanIsActive);

  async function request<T>(suffix: string, body: object) {
    const response = await csrfFetch('/api/maintenance/' + suffix, { method: 'POST', headers: {
      'Content-Type': 'application/json',
    }, body: JSON.stringify(body) });
    if (response.status === 401) {
      onSignedOut();
      return null;
    }
    if (!response.ok) {
      const outcome = await response.json().catch(() => null) as { message?: string } | null;
      throw new Error(outcome?.message ?? 'The maintenance action could not finish.');
    }
    return await response.json() as T;
  }

  async function scan(allLibraries: boolean) {
    setPending('scan');
    try {
      const outcome = await request<ScanResult[]>('scans', { allLibraries, rootIds: allLibraries ? [] : selected, full: mode === 'full' });
      if (outcome) {
        setResults(outcome);
        const count = outcome.filter(result => result.state === 'queued').length;
        notify('info', count ? `Requested ${count} ${count === 1 ? 'scan' : 'scans'}.` : 'No additional scans were queued.');
        onChanged();
      }
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not queue scans.');
    } finally {
      setPending(null);
    }
  }

  async function previewCacheMaintenance() {
    if (pending !== null) return;
    setPending('cache-preview');
    try {
      const response = await fetch('/api/maintenance/cache/preview');
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error('Could not preview cache cleanup.');
      setCachePreview(await response.json() as CachePreview);
    } catch {
      notify('error', 'Could not preview cache cleanup.');
    } finally {
      setPending(null);
    }
  }

  async function maintainCaches() {
    setPending('cache');
    try {
      const outcome = await request<EligibleArtwork>('cache/maintain', {});
      if (outcome) {
        notify('success', outcome.images
          ? `Removed ${outcome.images.toLocaleString()} unused artwork ${outcome.images === 1 ? 'image' : 'images'} (${formatSize(outcome.imageBytes + outcome.thumbnailBytes)} of image data).`
          : 'Cache maintenance finished. No unused images were found.');
        setCachePreview(null);
        onChanged();
      }
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Cache maintenance failed.');
    } finally {
      setPending(null);
    }
  }

  async function clearArtwork() {
    setPending('artwork');
    try {
      const outcome = await request<{ images: number; imageBytes: number }>('artwork-cache/clear', {});
      if (outcome) {
        notify('success', `Cleared ${outcome.images.toLocaleString()} cached ${outcome.images === 1 ? 'image' : 'images'} (${formatSize(outcome.imageBytes)} of stored images).`);
        onChanged();
      }
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not clear cached artwork.');
    } finally {
      setPending(null);
    }
  }

  async function resetImport() {
    setPending('import');
    try {
      const outcome = await request<ScanResult[]>('import-evidence/reset', { rootIds: importRoots });
      if (outcome) {
        const queued = outcome.filter(result => result.state === 'queued').length;
        notify('success', `Reset Import evidence for ${outcome.length} ${outcome.length === 1 ? 'folder' : 'folders'}. ${queued} scans queued.`);
        setConfirmImportReset(false);
        setImportSelection([]);
        onChanged();
      }
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not reset Import evidence.');
    } finally {
      setPending(null);
    }
  }

  return <>
    <SoftwareUpdates onSignedOut={onSignedOut} />
    <MaintenanceStorage onSignedOut={onSignedOut} />
    <section className="surface grid gap-3 p-4" aria-labelledby="maintenance-scans">
      <SectionHeader id="maintenance-scans" title="Library scans" />
      {!roots && <p role="status" className="m-0">Loading library folders…</p>}
      {roots && libraries.length === 0 && <p className="m-0">No library folders configured.</p>}
      {libraries.length > 0 && <>
        <ul aria-label="Libraries to rescan" role="list" className="m-0 list-none divide-y divide-line p-0">
          {libraries.map(root => {
            const requestState = results.find(result => result.rootId === root.id)?.state;
            return <li key={root.id} className="grid min-w-0 gap-1 py-2">
              <label className="flex min-h-11 items-center gap-3">
                <input type="checkbox" checked={selected.includes(root.id)} onChange={event =>
                  setSelection(values => event.target.checked ? [...values, root.id] : values.filter(id => id !== root.id))} />
                <span className="min-w-0">
                  <strong className="block">{root.name || root.path}</strong>
                  {root.name && <code className="text-xs text-muted">{root.path}</code>}
                </span>
              </label>
              {requestState && <p className="m-0 text-sm text-muted">{requestLabels[requestState]}</p>}
              <ScanStatus root={root} />
            </li>;
          })}
        </ul>
        <div className="action-row items-end">
          <Select label="Scan mode" value={mode} options={[{ value: 'quick', label: 'Quick scan' },
            { value: 'full', label: 'Full verification' }]} onChange={setMode} />
          <Button icon={ScanSearch} disabled={!selected.length || pending !== null} onClick={() => void scan(false)}>Rescan selected</Button>
          <Button variant="secondary" disabled={!scanReady || pending !== null} onClick={() => void scan(true)}>Rescan all libraries</Button>
        </div>
      </>}
    </section>
    <section className="surface grid gap-3 p-4" aria-labelledby="maintenance-artwork">
      <SectionHeader id="maintenance-artwork" title="Cache maintenance" />
      <p className="m-0 text-sm text-muted">Review unused images and thumbnails before removing them.</p>
      <Button icon={Image} variant="secondary" className="justify-self-start"
        disabled={pending !== null && pending !== 'cache-preview'} aria-disabled={pending === 'cache-preview'}
        onClick={() => void previewCacheMaintenance()}>{pending === 'cache-preview' ? 'Loading preview…' : 'Preview cache cleanup'}</Button>
      <p className="m-0 text-sm text-muted">Clear stored cover images. Scanning the source folders rebuilds the cache.</p>
      <Button icon={Image} variant="secondary" className="justify-self-start" disabled={!roots || pending !== null || scanActive}
        onClick={() => void clearArtwork()}>Clear artwork cache</Button>
    </section>
    {cachePreview && <Modal title="Artwork cache cleanup" onClose={() => { if (pending !== 'cache') setCachePreview(null); }}>
      <dl className="m-0 grid gap-2">
        <div className="flex flex-wrap justify-between gap-x-4">
          <dt>Artwork cache database</dt>
          <dd className="m-0 font-semibold">{formatSize(cachePreview.cacheBytes)}</dd>
        </div>
        <div className="flex flex-wrap justify-between gap-x-4">
          <dt>Images eligible for removal</dt>
          <dd className="m-0 font-semibold">{cachePreview.eligible.images.toLocaleString()}</dd>
        </div>
        <div className="flex flex-wrap justify-between gap-x-4">
          <dt>Eligible image and thumbnail data</dt>
          <dd className="m-0 font-semibold">{formatSize(cachePreview.eligible.imageBytes + cachePreview.eligible.thumbnailBytes)}</dd>
        </div>
      </dl>
      <p className="text-sm text-muted">Disk space reclaimed depends on how SQLite stores the cached images.</p>
      {(!cachePreview.canMaintain || scanActive) &&
        <p role="status" className="text-sm text-muted">Finish scans and file operations, then reopen this preview to clean up the cache.</p>}
      <ModalFooter>
        <Button variant="secondary" disabled={pending === 'cache'} onClick={() => setCachePreview(null)}>Close</Button>
        <Button icon={Image} disabled={!cachePreview.canMaintain || scanActive || pending !== null}
          onClick={() => void maintainCaches()}>{pending === 'cache' ? 'Cleaning up…' : 'Run cache cleanup'}</Button>
      </ModalFooter>
    </Modal>}
    <section className="surface grid gap-3 p-4" aria-labelledby="maintenance-import">
      <SectionHeader id="maintenance-import" title="Import evidence" />
      <p className="m-0 text-sm text-muted">Clear pending metadata suggestions, cover choices and metadata drafts. A quick scan reuses verified hashes and rebuilds Import evidence. Confirmed Library entries and reading progress are kept.</p>
      {roots && !importFolders.length && <p className="m-0">No Import folders configured.</p>}
      {importFolders.length > 0 && <>
        <ul aria-label="Import folders" role="list" className="m-0 list-none divide-y divide-line p-0">
          {importFolders.map(root => <li key={root.id}>
            <label className="flex min-h-11 items-center gap-3">
              <input type="checkbox" checked={importSelection.includes(root.id)}
                disabled={scanIsActive(root) || root.state === 'paused' || root.state === 'unavailable'}
                onChange={event => setImportSelection(current => event.target.checked ? [...current, root.id] : current.filter(id => id !== root.id))} />
              <span>{root.name || root.path}</span>
            </label>
          </li>)}
        </ul>
        <Button variant="secondary" icon={RotateCcw} className="justify-self-start" disabled={!importRoots.length || pending !== null}
          onClick={() => setConfirmImportReset(true)}>Reset Import evidence</Button>
      </>}
    </section>
    {confirmImportReset && <Modal title="Reset Import evidence" onClose={() => { if (pending !== 'import') setConfirmImportReset(false); }}>
      <p>Clear drafts and pending review work in {importRoots.length} selected {importRoots.length === 1 ? 'folder' : 'folders'} and request a fresh scan?</p>
      <ModalFooter>
        <Button variant="secondary" disabled={pending === 'import'} onClick={() => setConfirmImportReset(false)}>Cancel</Button>
        <Button icon={RotateCcw} disabled={!importRoots.length || pending !== null} onClick={() => void resetImport()}>
          {pending === 'import' ? 'Resetting…' : 'Reset Import evidence'}
        </Button>
      </ModalFooter>
    </Modal>}
    <MaintenanceResets roots={roots} onSignedOut={onSignedOut} onChanged={onChanged} />
  </>;
}
