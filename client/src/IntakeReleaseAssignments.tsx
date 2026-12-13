import { Layers } from 'lucide-react';
import { useEffect, useState } from 'react';
import { getCsrfToken } from './api';
import { ROOTS_URL } from './library';
import { Select } from './Select';
import { Button, Modal, ModalFooter } from './ui';

type IntakeReleaseFile = { fileId: string; contentId: string; path: string; choice: 'default' | 'existing' | 'new';
  releaseId?: string; newName?: string };
type ReleaseOption = { id: string; name: string };
type IntakeReleaseView = { files: IntakeReleaseFile[]; releases: ReleaseOption[] };
type ReviewedSource = { fileId: string; contentId?: string };
type Props = {
  rootId: string; seriesKey: string; sources: ReviewedSource[]; metadataId?: string;
  onSignedOut: () => void; onSaved?: () => void; label?: string; compact?: boolean;
};

const defaultRelease = 'default';
const newRelease = 'new';
function releaseValue(file: IntakeReleaseFile) {
  return file.choice === 'existing' ? file.releaseId ?? defaultRelease : file.choice;
}

export function IntakeReleaseButton({ compact, label, ...props }: Props) {
  const [open, setOpen] = useState(false);
  return <>
    <Button variant={compact ? 'ghost' : 'secondary'} size={compact ? 'compact' : 'regular'} icon={Layers}
      disabled={!props.sources.length} onClick={() => setOpen(true)}>
      {label ?? 'Choose release'}
    </Button>
    {open && <IntakeReleaseDialog {...props} onClose={() => setOpen(false)} />}
  </>;
}

function IntakeReleaseDialog({ rootId, seriesKey, sources, metadataId, onSignedOut, onSaved, onClose }: Props & { onClose: () => void }) {
  const endpoint = `${ROOTS_URL}/${rootId}/series/${seriesKey}/intake-releases`;
  const [snapshot] = useState(() => [...sources]);
  const [result, setResult] = useState<IntakeReleaseView | null>(null);
  const [draft, setDraft] = useState<Record<string, string>>({});
  const [name, setName] = useState('');
  const [bulk, setBulk] = useState(defaultRelease);
  const [page, setPage] = useState(0);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const perPage = 40;

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      const files: IntakeReleaseFile[] = [];
      let releases: ReleaseOption[] = [];
      for (let offset = 0; offset < snapshot.length; offset += 120) {
        const group = snapshot.slice(offset, offset + 120);
        const params = new URLSearchParams({ files: group.map(item => item.fileId).join(',') });
        if (metadataId) params.set('metadataId', metadataId);
        const response = await fetch(`${endpoint}?${params}`, { signal: request.signal });
        if (response.status === 401) { onSignedOut(); return; }
        if (!response.ok) throw new Error('Could not load the releases for these files.');
        const view = await response.json() as IntakeReleaseView;
        const identities = new Map(view.files.map(file => [file.fileId, file.contentId]));
        if (group.some(file => !identities.has(file.fileId) || file.contentId && identities.get(file.fileId) !== file.contentId))
          throw new Error('Some selected files changed or were confirmed. Reload Import and review the current selection.');
        files.push(...view.files);
        releases = view.releases;
      }
      if (request.signal.aborted) return;
      setResult({ files, releases });
      setDraft(Object.fromEntries(files.map(file => [file.fileId, releaseValue(file)])));
      setName(files.find(file => file.choice === 'new')?.newName ?? '');
    }
    void load().catch(failure => { if (!request.signal.aborted) setError(failure.message); });
    return () => request.abort();
  }, [endpoint, metadataId, onSignedOut, snapshot]);

  const options = [{ value: defaultRelease, label: 'Default' },
    ...(result?.releases ?? []).map(release => ({ value: release.id, label: release.name })),
    { value: newRelease, label: 'New release' }];
  const allowed = new Set(options.map(option => option.value));
  const needsName = Object.values(draft).includes(newRelease);
  const stale = Object.values(draft).some(value => !allowed.has(value));

  async function save() {
    if (!result || busy || stale || needsName && !name.trim()) return;
    setBusy(true);
    setError('');
    try {
      const choices = result.files.map(({ fileId, contentId }) => {
        const value = draft[fileId];
        return value === newRelease ? { fileId, contentId, choice: 'new', newName: name.trim() }
          : value && value !== defaultRelease ? { fileId, contentId, choice: 'existing', releaseId: value }
          : { fileId, contentId, choice: defaultRelease };
      });
      const response = await fetch(endpoint, {
        method: 'PUT', headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ metadataId, choices }),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const problem = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(problem?.message ?? 'Could not save the release choices.');
      }
      onSaved?.();
      onClose();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not save the release choices.');
    } finally { setBusy(false); }
  }

  return <Modal title="Choose release" wide onClose={() => { if (!busy) onClose(); }}>
    <div className="grid min-w-0 gap-3">
      <p className="m-0 text-sm text-muted">This is optional. Import uses Default automatically. Choose another release here if you want to organize these files separately.</p>
      {error && <p role="alert" className="m-0 text-sm text-danger">{error}</p>}
      {!result && !error && <p role="status" className="m-0 text-sm text-muted">Loading files and releases…</p>}
      {result && <>
        {result.files.length > 1 && <div className="action-row items-end">
          <Select label="Release for selected files" value={bulk} options={options} disabled={busy} onChange={setBulk} />
          <Button variant="secondary" disabled={busy} onClick={() => setDraft(Object.fromEntries(result.files.map(file => [file.fileId, bulk])))}>
            Apply to all {result.files.length.toLocaleString()} files
          </Button>
        </div>}
        {needsName && <label className="grid max-w-lg gap-1 text-sm">New release name
          <input value={name} maxLength={160} disabled={busy} onChange={event => setName(event.target.value)} />
        </label>}
        {stale && <p role="status" className="m-0 text-sm text-muted">Review any unavailable destinations before saving.</p>}
        <ul aria-label="File release choices" className="m-0 grid list-none gap-2 p-0">
          {result.files.slice(page * perPage, (page + 1) * perPage).map(file => {
            const value = draft[file.fileId] ?? defaultRelease;
            return <li key={file.fileId} className="grid min-w-0 items-end gap-2 rounded-lg border border-line p-3 sm:grid-cols-[minmax(0,1fr)_minmax(10rem,16rem)]">
              <span className="text-sm wrap-anywhere">{file.path}</span>
              <Select label={`Release for ${file.path}`} hideLabel value={value} disabled={busy}
                options={allowed.has(value) ? options : [...options, { value, label: 'Release unavailable' }]}
                onChange={next => setDraft(current => ({ ...current, [file.fileId]: next }))} />
            </li>;
          })}
        </ul>
        {result.files.length > perPage && <nav aria-label="File release choice pages" className="action-row">
          <Button variant="secondary" disabled={page === 0 || busy} onClick={() => setPage(page - 1)}>Previous files</Button>
          <span className="text-sm text-muted">{page * perPage + 1}–{Math.min((page + 1) * perPage, result.files.length)} of {result.files.length}</span>
          <Button variant="secondary" disabled={(page + 1) * perPage >= result.files.length || busy} onClick={() => setPage(page + 1)}>Next files</Button>
        </nav>}
      </>}
    </div>
    <ModalFooter>
      <Button variant="secondary" disabled={busy} onClick={onClose}>Cancel</Button>
      <Button disabled={!result || !result.files.length || busy || stale || needsName && !name.trim()}
        onClick={() => void save()}>{busy ? 'Saving…' : 'Save release choices'}</Button>
    </ModalFooter>
  </Modal>;
}
