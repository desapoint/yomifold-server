import { History, Shield, Trash2 } from 'lucide-react';
import { useState } from 'react';
import { csrfFetch } from './api';
import { PageControls, useInventoryPage } from './CatalogInventory';
import { postFileOperation } from './FileOperations';
import type { Operation } from './FileOperations';
import { formatSize } from './library';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter, SectionHeader } from './ui';

type Entry = {
  id: string; state: Operation['state']; originalPath: string; trashPath: string; size: number;
  expiresAt: string | null; protected: boolean; revision: number;
};
type RestoreResult = { id: string; result: Operation | null; error: string | null };
const url = '/api/file-operations/trash';

export function ManagedTrash({ version, onSignedOut, onChanged }: {
  version: string; onSignedOut: () => void; onChanged: () => void;
}) {
  const { page, error, offset, setOffset, retry } = useInventoryPage<Entry>(url, version, onSignedOut);
  const [selected, setSelected] = useState<string[]>([]);
  const [editing, setEditing] = useState<Entry | null>(null);
  const [restoring, setRestoring] = useState<Entry[] | null>(null);
  const [results, setResults] = useState<RestoreResult[] | null>(null);
  const [restoreError, setRestoreError] = useState('');
  const [busy, setBusy] = useState(false);
  const notify = useToast();
  const restorable = (entry: Entry) => entry.state === 'completed' || entry.state === 'review';
  const chosen = page?.items.filter(entry => restorable(entry) && selected.includes(entry.id)) ?? [];

  async function restore() {
    if (!restoring) return;
    setBusy(true);
    setRestoreError('');
    try {
      const result = await postFileOperation<RestoreResult[]>('/trash/restore', onSignedOut, { ids: restoring.map(entry => entry.id) });
      if (!result) return;
      const restored = result.filter(item => item.result?.state === 'restored').length;
      if (restored) notify('success', restored === 1 ? 'Restored 1 file.' : `Restored ${restored} files.`);
      setResults(result);
      setSelected([]);
      retry();
      onChanged();
    } catch (failure) {
      setRestoreError(failure instanceof Error ? failure.message : 'Could not restore selected files.');
    } finally {
      setBusy(false);
    }
  }

  return <section className="surface grid gap-3 p-4 sm:p-5" aria-labelledby="managed-trash-heading">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <SectionHeader id="managed-trash-heading" title="Managed trash" />
      <Button variant="secondary" icon={History} disabled={chosen.length === 0}
        onClick={() => { setResults(null); setRestoreError(''); setRestoring(chosen); }}>
        Restore selected{chosen.length > 0 && ` (${chosen.length})`}
      </Button>
    </div>
    {!page && !error && <p role="status" className="m-0 text-sm text-muted">Loading managed trash…</p>}
    {error && <div className="action-row"><p role="alert" className="m-0 text-danger">Could not load managed trash.</p>
      <Button variant="secondary" onClick={retry}>Retry</Button></div>}
    {page?.total === 0 && <p className="m-0 text-sm text-muted">Files explicitly sent to managed trash appear here.</p>}
    {page?.items.map(entry => <article key={entry.id} className="grid gap-2 rounded-lg border border-line bg-inset p-3">
      <label className="flex items-start gap-2 text-sm">
        <input type="checkbox" disabled={!restorable(entry)} checked={restorable(entry) && selected.includes(entry.id)}
          onChange={event => setSelected(event.target.checked ? [...selected, entry.id] : selected.filter(id => id !== entry.id))} />
        <span className="wrap-anywhere">{entry.originalPath}</span>
      </label>
      <p className="m-0 flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted">
        <span>{entry.state === 'completed' ? 'In trash' : entry.state === 'restored' ? 'Restored' :
          entry.state === 'review' ? 'Needs review' : 'Restoring'} · {formatSize(entry.size)}</span>
        {entry.state !== 'restored' && <span>{entry.expiresAt ? `Retention through ${new Date(entry.expiresAt).toLocaleDateString()}` : 'Retained indefinitely'}</span>}
        {entry.protected && <span className="inline-flex items-center gap-1"><Shield className="size-3" aria-hidden="true" /> Protected</span>}
      </p>
      <p className="m-0 flex items-start gap-2 text-xs text-muted">
        <Trash2 className="size-4 shrink-0" aria-hidden="true" /><code className="wrap-anywhere">{entry.trashPath}</code>
      </p>
      {entry.state === 'completed' && <Button className="justify-self-start" variant="ghost" size="compact"
        onClick={() => setEditing(entry)}>Retention and protection</Button>}
    </article>)}
    {page && <PageControls label="Managed trash pages" offset={offset} count={page.items.length} total={page.total}
      onChange={value => { setSelected([]); setOffset(value); }} />}
    {editing && <TrashSettings entry={editing} onSignedOut={onSignedOut} close={() => setEditing(null)}
      onSaved={() => { setEditing(null); retry(); }} />}
    {restoring && <Modal title="Restore selected files" onClose={() => { if (!busy) setRestoring(null); }}>
      <div className="grid gap-3">
        <ul className="m-0 grid gap-2 pl-5 text-sm">
          {restoring.map(entry => {
            const result = results?.find(item => item.id === entry.id);
            return <li key={entry.id} className="wrap-anywhere">
              {entry.originalPath}
              {result && <p className={result.result?.state === 'restored' ? 'm-0 text-positive' : 'm-0 text-danger'}>
                {result.result?.state === 'restored' ? 'Restored' : result.error ?? result.result?.message ?? 'Needs review'}
              </p>}
            </li>;
          })}
        </ul>
        {restoreError && <p role="alert" className="m-0 text-sm text-danger">{restoreError}</p>}
        <ModalFooter>
          {results ? <Button onClick={() => setRestoring(null)}>Done</Button> : <>
            <Button variant="secondary" disabled={busy} onClick={() => setRestoring(null)}>Cancel</Button>
            <Button icon={History} disabled={busy} onClick={() => void restore()}>{busy ? 'Restoring…' : 'Confirm restoration'}</Button>
          </>}
        </ModalFooter>
      </div>
    </Modal>}
  </section>;
}

function TrashSettings({ entry, close, onSaved, onSignedOut }: {
  entry: Entry; close: () => void; onSaved: () => void; onSignedOut: () => void;
}) {
  const [protectedEntry, setProtectedEntry] = useState(entry.protected);
  const [days, setDays] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const notify = useToast();
  const retentionDays = days === '' ? null : Number(days);
  const invalid = retentionDays !== null && (!Number.isInteger(retentionDays) || retentionDays < 0 || retentionDays > 3650);

  async function save() {
    setBusy(true);
    setError('');
    try {
      const response = await csrfFetch(`${url}/${entry.id}`, { method: 'PUT', headers: {
        'Content-Type': 'application/json',
      }, body: JSON.stringify({ revision: entry.revision, protected: protectedEntry, retentionDays }) });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const problem = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(problem?.message ?? 'Could not update the trash entry.');
      }
      notify('success', 'Updated trash retention and protection.');
      onSaved();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not update the trash entry.');
    } finally {
      setBusy(false);
    }
  }

  return <Modal title="Retention and protection" onClose={() => { if (!busy) close(); }}>
    <div className="grid gap-3">
      <p className="m-0 text-sm wrap-anywhere">{entry.originalPath}</p>
      <label className="flex items-center gap-2"><input type="checkbox" checked={protectedEntry}
        onChange={event => setProtectedEntry(event.target.checked)} disabled={busy} /> Protect this entry</label>
      <label className="grid gap-1">Days to retain from today
        <input type="number" min={0} max={3650} step={1} value={days} onChange={event => setDays(event.target.value)} disabled={busy} />
        <span className="text-sm text-muted">Leave blank to keep the current date. Enter 0 to retain indefinitely.</span>
      </label>
      {error && <p role="alert" className="m-0 text-danger">{error}</p>}
      <ModalFooter>
        <Button variant="secondary" disabled={busy} onClick={close}>Cancel</Button>
        <Button disabled={busy || invalid} onClick={() => void save()}>Save settings</Button>
      </ModalFooter>
    </div>
  </Modal>;
}
