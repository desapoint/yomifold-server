import { useEffect, useState } from 'react';
import { csrfFetch } from './api';
import { Select } from './Select';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter } from './ui';

const reasons = [
  { value: 'language', label: 'Different language or translation' },
  { value: 'group', label: 'Different release group' },
  { value: 'edition', label: 'Different edition' },
  { value: 'color', label: 'Different color treatment' },
  { value: 'censorship', label: 'Different censorship' },
  { value: 'quality', label: 'Different quality' },
  { value: 'revision', label: 'Different revision' },
  { value: 'other', label: 'Other reason' },
] as const;
type Reason = typeof reasons[number]['value'];
type Review = { revision: string; decision: { reason: Reason; note: string | null; current: boolean } | null };
type Props = { rootId: string; fileId: string; onSignedOut: () => void; onChanged?: () => void };

export function ReleaseAlternative(props: Props) {
  const [open, setOpen] = useState(false);
  return <>
    <Button variant="ghost" onClick={() => setOpen(true)}>Alternative decision</Button>
    {open && <AlternativeDialog {...props} close={() => setOpen(false)} />}
  </>;
}

function AlternativeDialog({ rootId, fileId, onSignedOut, onChanged, close }: Props & { close: () => void }) {
  const [review, setReview] = useState<Review | null>(null);
  const [reason, setReason] = useState<Reason>('edition');
  const [note, setNote] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const notify = useToast();
  const url = `/api/file-operations/duplicates/${rootId}/${fileId}/alternative`;

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      const response = await fetch(url, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const value = await response.json() as Review;
      if (request.signal.aborted) return;
      setReview(value);
      if (value.decision) {
        setReason(value.decision.reason);
        setNote(value.decision.note ?? '');
      }
    }
    void load().catch(() => { if (!request.signal.aborted) setError('Could not load the alternative decision.'); });
    return () => request.abort();
  }, [url, onSignedOut]);

  async function save(keep: boolean) {
    if (!review) return;
    setBusy(true);
    setError('');
    try {
      const response = await csrfFetch(url, { method: 'PUT', headers: {
        'Content-Type': 'application/json',
      }, body: JSON.stringify({ revision: review.revision, reason: keep ? reason : null, note: keep ? note.trim() : null }) });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const problem = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(problem?.message ?? 'Could not save the alternative decision.');
      }
      notify('success', keep ? 'Kept as an intentional alternative.' : 'Alternative returned to duplicate review.');
      close();
      onChanged?.();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not save the alternative decision.');
    } finally {
      setBusy(false);
    }
  }

  return <Modal title="Intentional alternative" onClose={() => { if (!busy) close(); }}>
    <div className="grid gap-3">
      {error && <p role="alert" className="m-0 text-danger">{error}</p>}
      {!review && !error && <p role="status">Loading alternative decision…</p>}
      {review && <>
        <p className="m-0 text-sm text-muted">{review.decision?.current ? 'This release is marked as an intentional alternative.' :
          review.decision ? 'Coverage or release tags changed. Review this decision again.' : 'Keep this release as an intentional alternative.'} Exact copies remain in duplicate review.</p>
        <Select label="Reason to keep" value={reason} onChange={setReason} options={reasons} disabled={busy} />
        <label className="grid gap-1">Note (optional)<input value={note} onChange={event => setNote(event.target.value)} maxLength={400} disabled={busy} /></label>
        <ModalFooter>
          <Button disabled={busy} onClick={() => void save(true)}>Keep as alternative</Button>
          {review.decision && <Button variant="secondary" disabled={busy} onClick={() => void save(false)}>Reopen review</Button>}
        </ModalFooter>
      </>}
    </div>
  </Modal>;
}
