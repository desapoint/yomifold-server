import { Trash2 } from 'lucide-react';
import { useEffect, useState } from 'react';
import { getCsrfToken } from './api';
import { formatSize } from './library';
import { Button, Modal, ModalFooter, SegmentedControl } from './ui';

type Source = { path: string; size: number; protection: string | null; unassigned: boolean };
type Preview = { token: string; name: string; revision: number; mihonExport: boolean; revisions: number;
  virtualEntries: number; readingPositions: number; preferences: number; unavailable: number; files: Source[] };
type Result = { files: { path: string; removed: boolean; error: string | null; operationId: string }[];
  skipped: Source[]; unavailable: number };

const choices = [{ value: 'release', label: 'Delete release only' },
  { value: 'files', label: 'Delete release and associated files' }] as const;

export function ReleaseDeletionDialog({ endpoint, revision, onClose, onSignedOut, onRemoved }: {
  endpoint: string; revision: number; onClose: () => void; onSignedOut: () => void; onRemoved: (paths: string[]) => void;
}) {
  const [preview, setPreview] = useState<Preview>();
  const [result, setResult] = useState<Result>();
  const [mode, setMode] = useState<'release' | 'files'>('release');
  const [error, setError] = useState('');
  const [load, setLoad] = useState(0);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    const abort = new AbortController();
    void fetch(endpoint, { signal: abort.signal, cache: 'no-store' }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error('Could not load the release deletion preview.');
      const value = await response.json() as Preview;
      if (!abort.signal.aborted) setPreview(value);
    }).catch(reason => { if (!abort.signal.aborted) setError(reason.message); });
    return () => abort.abort();
  }, [endpoint, load, onSignedOut]);

  const eligible = preview?.files.filter(file => file.protection === null).length ?? 0;
  const stale = preview && preview.revision !== revision;
  const canDelete = !!preview && !preview.mihonExport && !stale && !error && (mode === 'release' || eligible > 0);

  async function apply() {
    if (!preview || !canDelete || busy) return;
    setBusy(true);
    try {
      const response = await fetch(endpoint, { method: 'POST', headers: {
        'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken(),
      }, body: JSON.stringify({ token: preview.token, removeFiles: mode === 'files' }) });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(failure?.message ?? 'Could not delete the release.');
      }
      const applied = await response.json() as Result;
      setResult(applied);
      onRemoved(applied.files.filter(file => file.removed).map(file => file.path));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not delete the release.');
    } finally { setBusy(false); }
  }

  const close = () => { if (!busy) onClose(); };
  const moved = result?.files.filter(file => file.removed).length ?? 0;
  return <Modal title={result ? 'Release deleted' : 'Review release deletion'} wide onClose={close}>
    {result ? <div className="grid gap-3 text-sm">
      <strong>{preview?.name}</strong>
      {mode === 'release' ? <p className="m-0">All source files were kept.</p> : <>
        <p className="m-0" role="status">{moved} moved to trash · {result.skipped.length} protected · {result.files.length - moved} failed
          {result.unavailable > 0 && ` · ${result.unavailable} unavailable`}</p>
        <p className="m-0 text-muted">Restore trashed files from File operation history in Organize.</p>
        <ul className="m-0 grid list-none gap-2 p-0">
          {result.files.map(file => <li key={file.path} className="rounded-lg border border-line p-3 wrap-anywhere">
            <strong>{file.path}</strong>
            <div className={file.removed ? 'text-positive' : 'text-danger'}>{file.removed ? 'Moved to trash' : file.error}</div>
          </li>)}
          {result.skipped.map(file => <li key={file.path} className="rounded-lg border border-line p-3 wrap-anywhere">
            <strong>{file.path}</strong><div className="text-muted">Kept · {file.protection}</div>
          </li>)}
        </ul>
      </>}
    </div> : <div className="grid gap-3 text-sm">
      {error && <p role="alert" className="m-0 text-danger">{error}</p>}
      {!preview && !error && <p role="status" className="m-0 text-muted">Checking the release and its source files…</p>}
      {preview && <>
        <strong className="wrap-anywhere">{preview.name}</strong>
        {stale && <p className="m-0 text-warning">This release changed. Reopen the release editor before deleting it.</p>}
        {preview.mihonExport && <p className="m-0 text-warning">Choose a different Mihon export before deleting this release.</p>}
        <SegmentedControl label="Deletion action" value={mode} options={choices} onChange={setMode} disabled={busy} />
        <p className="m-0 text-muted">{mode === 'release' ? 'Keep all source files in the library.' :
          'Only eligible files move to recoverable trash. Shared and protected files stay in place.'}</p>
        <p className="m-0 text-muted">{preview.revisions} saved revision records and {preview.readingPositions} reading positions are retained.
          {preview.virtualEntries > 0 && ` ${preview.virtualEntries} generated Mihon entries will be retired.`}
          {preview.preferences > 0 && ` ${preview.preferences} series release preferences will be cleared.`}</p>
        <p className="m-0 font-semibold">{preview.files.length} associated files · {eligible} eligible for trash
          {preview.unavailable > 0 && ` · ${preview.unavailable} unavailable in this folder`}</p>
        <ul className="m-0 grid list-none gap-2 p-0" aria-label="Associated files">
          {preview.files.map(file => <li key={file.path} className="rounded-lg border border-line p-3">
            <div className="flex flex-wrap items-baseline justify-between gap-2"><strong className="wrap-anywhere">{file.path}</strong>
              <span className="text-muted">{formatSize(file.size)}</span></div>
            <span className="text-muted">{file.protection ?? (mode === 'files' ? 'Will move to trash' : 'Eligible for trash · Will be kept')}
              {file.unassigned && (mode === 'release' || file.protection) && ' · No saved release assignment after deletion'}</span>
          </li>)}
        </ul>
      </>}
    </div>}
    <ModalFooter>
      <Button variant="secondary" disabled={busy} onClick={close}>{result ? 'Close' : 'Cancel'}</Button>
      {!result && error && <Button variant="secondary" onClick={() => { setError(''); setPreview(undefined); setLoad(value => value + 1); }}>
        Refresh preview</Button>}
      {!result && <Button icon={Trash2} className="!border-danger !text-danger" variant="secondary" onClick={() => void apply()}
        disabled={!canDelete || busy}>{busy ? 'Deleting…' : mode === 'files' ? 'Delete release and move files to trash' : 'Delete release only'}</Button>}
    </ModalFooter>
  </Modal>;
}
