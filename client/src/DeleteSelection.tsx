import { Trash2 } from 'lucide-react';
import { useEffect, useState } from 'react';
import { csrfFetch } from './api';
import { formatSize } from './library';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter } from './ui';

type Selection = { scope: 'library-series' | 'import-series' | 'import-files'; ids: string[] } |
  { scope: 'library-volumes' | 'library-chapters'; seriesKey: string; ids: string[] };
type Preview = { revision: string; rootPath: string; items: { path: string; size: number; cover: boolean }[];
  exclusions?: { path: string; reason: string }[]; series?: string[] };
type Result = { path: string; removed: boolean; error: string | null };
type DeleteProps = {
  rootId: string; selection: Selection; title: string;
  onSignedOut: () => void; onChanged: (allRemoved: boolean) => void;
};

export function DeleteSelectionAction({ disabled, iconOnly, ...props }: DeleteProps & { disabled?: boolean; iconOnly?: boolean }) {
  const [selected, setSelected] = useState<Selection>();
  return <>
    <Button variant={iconOnly ? 'ghost' : 'secondary'} icon={Trash2} size={iconOnly ? 'icon' : 'regular'} className="text-danger"
      aria-label={iconOnly ? props.title : undefined} title={iconOnly ? props.title : undefined}
      disabled={disabled || props.selection.ids.length === 0} onClick={() => setSelected(props.selection)}>{!iconOnly && props.title}</Button>
    {selected && <DeleteSelectionDialog {...props} selection={selected} onClose={() => setSelected(undefined)} />}
  </>;
}

export function DeleteSelectionDialog({ rootId, selection, title, onSignedOut, onChanged, onClose }: DeleteProps & {
  onClose: () => void;
}) {
  const url = `/api/file-operations/deletion/${rootId}`;
  const body = JSON.stringify(selection);
  const [preview, setPreview] = useState<Preview | null>(null);
  const [result, setResult] = useState<Result[] | null>(null);
  const [error, setError] = useState('');
  const [revision, setRevision] = useState(0);
  const [busy, setBusy] = useState(false);
  const notify = useToast();
  const files = preview?.items.filter(item => !item.cover).length ?? 0;
  const covers = preview?.items.length ? preview.items.length - files : 0;

  useEffect(() => {
    const abort = new AbortController();
    async function load() {
      const response = await csrfFetch(url + '/preview', {
        method: 'POST', signal: abort.signal, headers: { 'Content-Type': 'application/json' }, body,
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const problem = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(problem?.message ?? 'Could not preview the deletion.');
      }
      const data = await response.json() as Preview;
      if (!abort.signal.aborted) setPreview(data);
    }
    void load().catch(reason => {
      if (!abort.signal.aborted) setError(reason instanceof Error ? reason.message : 'Could not preview the deletion.');
    });
    return () => abort.abort();
  }, [url, body, revision, onSignedOut]);

  async function apply() {
    if (!preview || busy) return;
    setBusy(true);
    setError('');
    try {
      const response = await csrfFetch(url + '/apply', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ ...selection, revision: preview.revision }),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const problem = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(problem?.message ?? 'Could not delete the selected items.');
      }
      const outcomes = await response.json() as Result[];
      const count = outcomes.filter(item => item.removed).length;
      setResult(outcomes);
      if (count === outcomes.length) {
        notify('success', `Moved ${count.toLocaleString()} ${count === 1 ? 'item' : 'items'} to Managed trash.`);
        onChanged(!preview.exclusions?.length);
        onClose();
      }
    } catch (reason) {
      setPreview(null);
      setError(reason instanceof Error ? reason.message : 'Could not delete the selected items.');
    } finally {
      setBusy(false);
    }
  }

  function close() {
    if (busy) return;
    if (result?.some(item => item.removed)) onChanged(false);
    onClose();
  }

  return <Modal title={title} wide onClose={close}>
    <div className="grid gap-3">
      {!preview && !error && <p className="m-0" role="status">Checking the selected files…</p>}
      {error && <p className="m-0 text-danger" role="alert">{error}</p>}
      {preview && !result && <>
        {!!preview.series?.length && <ul aria-label="Selected series" className="m-0 list-disc ps-5 text-sm">
          {preview.series.map((name, index) => <li key={index}>{name}</li>)}
        </ul>}
        {files > 0 ? <p className="m-0">Move {files.toLocaleString()} {files === 1 ? 'file' : 'files'}
          {covers > 0 && ` and ${covers.toLocaleString()} standalone ${covers === 1 ? 'cover' : 'covers'}`} to Managed trash.</p> :
          <p className="m-0">There are no eligible files to move to trash.</p>}
        {(selection.scope === 'library-series' || selection.scope === 'import-series') && <p className="m-0 text-sm text-muted">
          Standalone covers are included when only the selected series uses them. Unshared cached artwork is cleared.
        </p>}
        <p className="m-0 text-sm wrap-anywhere"><code>{preview.rootPath}</code></p>
        {preview.items.length > 0 && <ul className="m-0 grid list-none gap-2 rounded-lg border border-line bg-inset p-3" aria-label="Items to move to trash">
          {preview.items.map(item => <li key={item.path} className="flex flex-wrap justify-between gap-x-3 gap-y-1 text-sm wrap-anywhere">
            <code>{item.path}</code><span className="text-muted">{item.cover && 'Cover · '}{formatSize(item.size)}</span>
          </li>)}
        </ul>}
        {!!preview.exclusions?.length && <section className="grid gap-2" aria-label="Skipped items">
          <strong>Skipped items</strong>
          <ul className="m-0 grid list-none gap-2 rounded-lg border border-line bg-inset p-3">
            {preview.exclusions.map(({ path, reason }) => <li key={path} className="grid gap-1 text-sm wrap-anywhere">
              <code>{path}</code><span className="text-muted">{reason}</span>
            </li>)}
          </ul>
        </section>}
      </>}
      {result && <ul className="m-0 grid list-none gap-2 p-0" aria-label="Deletion results" role="status">
        {result.map(item => <li key={item.path} className="grid gap-1 wrap-anywhere">
          <code>{item.path}</code><span className={item.removed ? 'text-positive' : 'text-danger'}>
            {item.removed ? 'Moved to Managed trash' : item.error}
          </span>
        </li>)}
      </ul>}
    </div>
    <ModalFooter>
      <Button variant="secondary" onClick={close} disabled={busy}>{result ? 'Done' : 'Cancel'}</Button>
      {error && <Button variant="secondary" disabled={busy} onClick={() => { setError(''); setRevision(value => value + 1); }}>Refresh preview</Button>}
      {preview && files > 0 && !result && <Button icon={Trash2} variant="secondary" className="text-danger" disabled={busy}
        onClick={() => void apply()}>{busy ? 'Moving to trash…' : 'Move to trash'}</Button>}
    </ModalFooter>
  </Modal>;
}
