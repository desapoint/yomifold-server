import { useId, useState } from 'react';
import { getCsrfToken } from './api';
import { ROOTS_URL } from './library';
import { coverageChange, coverageLabels, coverageTarget } from './fileCoverage';
import type { CoverageChange, CoverageFields, CoverageFile } from './fileCoverage';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter } from './ui';

export async function saveCoverageChanges(rootId: string, published: boolean, changes: CoverageChange[],
  onSignedOut: () => void) {
  const response = await fetch(`${ROOTS_URL}/${rootId}/file-coverage?published=${published}`, {
    method: 'PUT', headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
    body: JSON.stringify({ changes }),
  });
  if (response.status === 401) { onSignedOut(); return false; }
  if (!response.ok) {
    const failure = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(failure?.message ?? 'Could not save chapter coverage.');
  }
  return true;
}

export function CoverageFieldInputs({ relativePath, value, onChange, disabled, inheritedChapters }: {
  relativePath: string; value: CoverageFields; onChange: (field: keyof CoverageFields, value: string) => void;
  disabled?: boolean; inheritedChapters?: string;
}) {
  return <>
    <label className="grid min-w-0 gap-1 text-sm">Volume
      <input aria-label={`Volume for ${relativePath}`} maxLength={13} inputMode="decimal" value={value.volume}
        disabled={disabled} onChange={event => onChange('volume', event.target.value)} />
    </label>
    <label className="grid min-w-0 gap-1 text-sm">Chapters
      <input aria-label={`Chapters for ${relativePath}`} maxLength={7500} placeholder="1-12, 5.5"
        value={inheritedChapters ?? value.chapters} disabled={disabled} onChange={event => onChange('chapters', event.target.value)} />
      {inheritedChapters && <span className="text-xs text-muted">From the series map. Edit to override for this file.</span>}
    </label>
  </>;
}

export function CoverageHelp({ clearHint = 'Clear both fields to restore detected coverage.' }: { clearHint?: string }) {
  return <p className="m-0 text-sm text-muted">Enter a volume alone for a whole volume. Use commas or + to separate labels, such as 1-12, 7 Part 2, Extra: Afterword, or 2:7 for volume 2, chapter 7. You can enter qualified groups such as Vol.1 Ch.1-3 + Vol.2 Ch.4-6. {clearHint}</p>;
}

export function SingleFileCoverageDialog({ rootId, file, published, title, onSignedOut, onSaved, onClose }: {
  rootId: string; file: CoverageFile; published: boolean; title: string;
  onSignedOut: () => void; onSaved: () => void; onClose: () => void;
}) {
  const form = useId();
  const [value, setValue] = useState(() => file.coverage ? coverageLabels(file.coverage) : { volume: '', chapters: '' });
  const [target] = useState(() => coverageTarget(file));
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const notify = useToast();
  async function save() {
    if (!target || busy) return;
    setBusy(true);
    setError('');
    try {
      if (!await saveCoverageChanges(rootId, published, [coverageChange(target, value)], onSignedOut)) return;
      notify('success', 'Chapter coverage saved.');
      onSaved();
      onClose();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not save chapter coverage.');
    } finally { setBusy(false); }
  }
  return <Modal title={title} onClose={() => { if (!busy) onClose(); }}>
    <p className="m-0 mb-3 text-sm wrap-anywhere"><code>{file.relativePath}</code></p>
    {!target ? <p role="alert">Coverage is unavailable. Refresh the file list or scan the folder before editing.</p> :
      <form id={form} className="grid gap-3" onSubmit={event => { event.preventDefault(); void save(); }}>
        <div className="grid grid-cols-[5rem_minmax(0,1fr)] gap-2">
          <CoverageFieldInputs relativePath={file.relativePath} value={value} disabled={busy}
            onChange={(field, next) => setValue(current => ({ ...current, [field]: next }))} />
        </div>
        <CoverageHelp />
        {error && <p role="alert" className="m-0 text-danger">{error}</p>}
      </form>}
    <ModalFooter>
      <Button variant="secondary" disabled={busy} onClick={onClose}>Cancel</Button>
      <Button type="submit" form={form} disabled={busy || !target}>{busy ? 'Saving…' : 'Save coverage'}</Button>
    </ModalFooter>
  </Modal>;
}
