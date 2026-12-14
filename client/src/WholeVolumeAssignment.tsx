import { BookOpen } from 'lucide-react';
import { useEffect, useState } from 'react';
import { PageControls, useInventoryPage } from './CatalogInventory';
import { coverageChange, coverageTarget } from './fileCoverage';
import type { CoverageFile } from './fileCoverage';
import { saveCoverageChanges } from './FileCoverageEditor';
import { SelectionCheckbox } from './InventorySelection';
import { isReadableArchive, pageCountLabel, ROOTS_URL, seriesReaderHref } from './library';
import { navigate } from './navigation';
import { canonicalNumericLabel, comparePublicationLabels } from './publicationLabelOrder';
import { Select } from './Select';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter } from './ui';

type VolumeFile = CoverageFile & { extension: string; pageCount?: number | null; volume?: string | null };
type VolumeRelease = { contentId: string; relativePath: string };

export function canAssignWholeVolume(file: VolumeFile) {
  return isReadableArchive(file.extension) && file.pageCount !== 0 && !!coverageTarget(file) && !file.coverage?.multipleVolumes;
}

export function WholeVolumeAssignment({ rootId, seriesKey, volumes, version, initialFile, targetVolume, onSignedOut, onClose, onSaved }: {
  rootId: string; seriesKey: string; volumes: string[]; version: string; initialFile?: VolumeFile; targetVolume?: string;
  onSignedOut: () => void; onClose: () => void; onSaved: () => void;
}) {
  const initialVolume = targetVolume ?? initialFile?.coverage?.volume ?? initialFile?.volume ?? '';
  const [choice, setChoice] = useState(initialVolume || (volumes.length ? 'choose' : 'new'));
  const [newVolume, setNewVolume] = useState('');
  const [search, setSearch] = useState('');
  const [file, setFile] = useState(initialFile);
  const [releases, setReleases] = useState<{ key: string; items?: VolumeRelease[] }>();
  const [retry, setRetry] = useState(0);
  const [prefer, setPrefer] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const notify = useToast();
  const volume = canonicalNumericLabel(choice === 'new' ? newVolume : choice);
  const releaseUrl = volume && file ? `${ROOTS_URL}/${rootId}/series/${seriesKey}/volume-releases?${new URLSearchParams({ volume, published: 'true' })}` : '';
  const currentReleases = releases?.key === releaseUrl ? releases : undefined;
  const current = currentReleases?.items?.[0];
  const alternate = !!current && current.contentId !== file?.contentId;
  const target = file && coverageTarget(file);
  const files = useInventoryPage<VolumeFile>(initialFile || file ? '' : `${ROOTS_URL}/${rootId}/files`, version, onSignedOut,
    { view: 'library', seriesKey, includeCoverage: 'true', search: search.trim(), sort: 'path' });
  const options = [...new Set([...volumes, ...(initialVolume ? [initialVolume] : [])])].sort(comparePublicationLabels);

  useEffect(() => {
    if (!releaseUrl) return;
    const request = new AbortController();
    void fetch(releaseUrl, { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const items = await response.json() as VolumeRelease[];
      if (!request.signal.aborted) setReleases({ key: releaseUrl, items });
    }).catch(() => { if (!request.signal.aborted) setReleases({ key: releaseUrl }); });
    return () => request.abort();
  }, [onSignedOut, releaseUrl, retry]);

  function resetChoice() {
    setPrefer(false);
    setError('');
  }

  async function assign(read: boolean) {
    if (!target || !volume || busy || !currentReleases?.items) return;
    setBusy(true);
    setError('');
    try {
      const change = { ...coverageChange(target, { volume, chapters: '' }), assignWholeVolume: true, makePreferred: alternate && prefer };
      if (!await saveCoverageChanges(rootId, true, [change], onSignedOut)) return;
      if (!read) notify('success', `File assigned to Volume ${volume}.`);
      onSaved();
      onClose();
      if (read) navigate(seriesReaderHref(target.contentId, rootId, seriesKey, false, { fileId: target.fileId, whole: true }));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not assign the file to this volume.');
    } finally {
      setBusy(false);
    }
  }

  return <Modal title={targetVolume ? `Attach file to Volume ${targetVolume}` : 'Assign to volume'} onClose={() => { if (!busy) onClose(); }}>
    <div className="grid min-w-0 gap-3">
      {file ? <div className="action-row justify-between">
        <div className="min-w-0 text-sm wrap-anywhere">
          <strong>{file.relativePath.split('/').at(-1)}</strong>
          {file.pageCount != null && <p className="m-0 text-muted">{pageCountLabel(file.pageCount)}</p>}
        </div>
        {!initialFile && <Button variant="ghost" disabled={busy} onClick={() => { setFile(undefined); resetChoice(); }}>Change file</Button>}
      </div> : <>
        <label className="grid gap-1 text-sm">Find a file
          <input type="search" value={search} onChange={event => { setSearch(event.target.value); files.setOffset(0); }} />
        </label>
        {files.error ? <div className="action-row"><p role="alert" className="m-0 text-sm text-danger">Could not load the series files.</p>
          <Button variant="ghost" onClick={files.retry}>Retry</Button></div> : !files.page ? <p role="status" className="m-0 text-sm text-muted">Loading files…</p> : <>
          {!files.page.items.length && <p className="m-0 text-sm text-muted">No files match this search.</p>}
          <ul className="m-0 grid list-none gap-1 p-0" aria-label="Files to attach">
            {files.page.items.map(candidate => <li key={candidate.id}>
              <Button variant="secondary" disabled={!canAssignWholeVolume(candidate)}
                className="w-full justify-start wrap-anywhere" onClick={() => { setFile(candidate); resetChoice(); }}>
                {candidate.relativePath}
              </Button>
            </li>)}
          </ul>
          <PageControls label="Files to attach pages" offset={files.offset} count={files.page.items.length}
            total={files.page.total} onChange={files.setOffset} />
        </>}
      </>}
      {!targetVolume && <Select label="Volume" value={choice} disabled={busy} onChange={next => { setChoice(next); resetChoice(); }}
        options={[{ value: 'choose', label: 'Choose a volume' }, ...options.map(value => ({ value, label: `Volume ${value}` })),
          { value: 'new', label: 'Enter a volume number' }]} />}
      {choice === 'new' && <label className="grid gap-1 text-sm">Volume number
        <input inputMode="decimal" maxLength={13} disabled={busy} value={newVolume}
          onChange={event => { setNewVolume(event.target.value); resetChoice(); }} />
      </label>}
      {releaseUrl && (!currentReleases ? <p role="status" className="m-0 text-sm text-muted">Checking volume files…</p> :
        !currentReleases.items ? <div className="action-row"><p role="alert" className="m-0 text-sm text-danger">Could not check existing volume files.</p>
          <Button variant="ghost" onClick={() => { setReleases(undefined); setRetry(value => value + 1); }}>Retry</Button></div> : alternate && <>
          <p className="m-0 text-sm text-muted wrap-anywhere">This adds an alternate to Volume {volume}. The current file is {current.relativePath.split('/').at(-1)}.</p>
          <SelectionCheckbox label="Use this file by default" showLabel checked={prefer} disabled={busy} onChange={() => setPrefer(value => !value)} />
        </>)}
      {error && <p role="alert" className="m-0 text-sm text-danger">{error}</p>}
    </div>
    <ModalFooter>
      <Button variant="secondary" disabled={busy} onClick={onClose}>Cancel</Button>
      <Button variant="secondary" disabled={busy || !target || !currentReleases?.items} onClick={() => void assign(false)}>Assign</Button>
      <Button icon={BookOpen} disabled={busy || !target || !currentReleases?.items} onClick={() => void assign(true)}>Assign and read</Button>
    </ModalFooter>
  </Modal>;
}
