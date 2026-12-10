import { useEffect, useState } from 'react';
import { getCsrfToken } from './api';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter } from './ui';

type Scheme = 'volume-local' | 'absolute';
type Observation = { source: string; path: string; volume: string | null; labels: string[]; detail: string | null };
type Preview = {
  path: string; volume: string | null; edition: string | null;
  status: Scheme | 'conflict' | 'volume-one' | 'unresolved'; explanation: string;
  verifiedScheme: Scheme | null; reviewedScheme: Scheme | null; reviewNeedsAttention: boolean;
  revision: string | null; operationId: string; observations: Observation[];
};

const schemes: Record<Scheme, string> = { 'volume-local': 'Restarts in each volume', absolute: 'Continues across volumes' };
const statuses: Record<Preview['status'], string> = {
  ...schemes, conflict: 'Conflicting evidence', 'volume-one': 'First volume', unresolved: 'Numbering unclear',
};

export function ChapterNumberingDialog({ endpoint, onClose, onSignedOut }: {
  endpoint: string; onClose: () => void; onSignedOut: () => void;
}) {
  const [preview, setPreview] = useState<Preview | null>(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [reload, setReload] = useState(0);
  const notify = useToast();

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      setPreview(null);
      setError('');
      try {
        const response = await fetch(endpoint, { signal: request.signal });
        if (response.status === 401) { onSignedOut(); return; }
        if (response.status === 404) throw Error('Current evidence is unavailable. Scan the folder to refresh this release.');
        if (!response.ok) throw Error('Could not load numbering evidence.');
        const result = await response.json() as Preview;
        if (!request.signal.aborted) setPreview(result);
      } catch (failure) {
        if (!request.signal.aborted) setError(failure instanceof Error ? failure.message : 'Could not load numbering evidence.');
      }
    }
    void load();
    return () => request.abort();
  }, [endpoint, onSignedOut, reload]);

  async function save(scheme: Scheme | null) {
    if (!preview?.revision || busy) return;
    setBusy(true);
    try {
      const response = await fetch(endpoint, { method: 'PUT', headers: {
        'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken(),
      }, body: JSON.stringify({ revision: preview.revision, scheme, operationId: preview.operationId }) });
      if (response.status === 401) { onSignedOut(); return; }
      if (response.status === 409) {
        notify('info', 'The evidence or saved review changed. Review the updated comparison.');
        setReload(value => value + 1);
        return;
      }
      if (!response.ok) throw Error('Could not save the numbering review.');
      notify('success', scheme ? 'Numbering review saved.' : 'Numbering review cleared.');
      setReload(value => value + 1);
    } catch (failure) {
      notify('error', failure instanceof Error ? failure.message : 'Could not save the numbering review.');
    } finally { setBusy(false); }
  }

  return <Modal title="Review chapter numbering" wide onClose={() => { if (!busy) onClose(); }}>
    <div className="grid gap-3">
      {!preview && !error && <p role="status" className="m-0 text-muted">Loading numbering evidence…</p>}
      {error && <div className="action-row"><p role="alert" className="m-0 text-danger">{error}</p>
        <Button variant="secondary" onClick={() => setReload(value => value + 1)}>Retry</Button></div>}
      {preview && <>
        <div className="grid gap-1 rounded-lg border border-line bg-panel p-3">
          <strong className="wrap-anywhere">{preview.path}</strong>
          <p className="m-0 text-sm text-muted">{preview.volume ? `Volume ${preview.volume}` : 'Volume unknown'}{preview.edition && ` · ${preview.edition}`}</p>
          <strong className={preview.status === 'conflict' ? 'text-warning' : ''}>{statuses[preview.status]}</strong>
          <p className="m-0 text-sm text-muted">{preview.explanation}</p>
        </div>
        {preview.verifiedScheme && <p className="m-0 text-sm"><strong>Verified edition</strong> · {schemes[preview.verifiedScheme]}</p>}
        {preview.reviewedScheme && <p className="m-0 text-sm"><strong>Recorded review</strong> · {schemes[preview.reviewedScheme]}
          {preview.reviewNeedsAttention && <span className="text-warning"> · Evidence changed since review</span>}
          {preview.verifiedScheme && preview.verifiedScheme !== preview.reviewedScheme && <span className="text-warning"> · Differs from the verified edition</span>}</p>}
        <ul className="m-0 grid list-none gap-2 p-0" aria-label="Numbering sources">
          {preview.observations.map((entry, index) => <li key={`${entry.source}:${entry.path}:${index}`} className="grid gap-1 rounded-lg border border-line p-3 text-sm">
            <strong>{entry.source}{entry.volume && ` · Volume ${entry.volume}`}</strong>
            <span className="wrap-anywhere text-muted">{entry.path}</span>
            {entry.labels.length > 12 ? <details>
              <summary className="cursor-pointer">{entry.labels.length} observed labels</summary>
              <p className="m-0 wrap-anywhere">{entry.labels.join(', ')}</p>
            </details> : entry.labels.length > 0 && <span className="wrap-anywhere">{entry.labels.join(', ')}</span>}
            {entry.detail && <span className="text-muted">{entry.detail}</span>}
          </li>)}
        </ul>
        {preview.revision && <p className="m-0 text-sm text-muted">Record how this release is numbered. Use Chapter identities to link matching chapters.</p>}
      </>}
    </div>
    <ModalFooter>
      <Button variant="secondary" disabled={busy} onClick={onClose}>Close</Button>
      {preview?.revision && <>
        {preview.reviewedScheme && <Button variant="ghost" disabled={busy} onClick={() => void save(null)}>Clear review</Button>}
        <Button variant="secondary" disabled={busy} onClick={() => void save('volume-local')}>Record volume-local</Button>
        <Button variant="secondary" disabled={busy} onClick={() => void save('absolute')}>Record absolute</Button>
      </>}
    </ModalFooter>
  </Modal>;
}
