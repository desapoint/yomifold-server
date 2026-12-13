import { Group } from 'lucide-react';
import { useEffect, useId, useState } from 'react';
import { getCsrfToken } from './api';
import type { Series } from './CatalogInventory';
import { CoverageFieldInputs, CoverageHelp } from './FileCoverageEditor';
import { coverageValues } from './fileCoverage';
import type { CoverageFields, CoverageNumbers } from './fileCoverage';
import { intakeSuggestion } from './IntakeSeriesMatch';
import type { SavedSeriesMatch } from './LibraryAssociation';
import { SelectionCheckbox } from './InventorySelection';
import { ROOTS_URL } from './library';
import { Select } from './Select';
import { draftForTags, SeriesTagFields, tagsFromDraft } from './SeriesTags';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter } from './ui';

const kinds = [{ value: 'manga', label: 'Manga' }, { value: 'doujin', label: 'Doujin' }] as const;

type IntakeChange = {
  id: number; kind: 'group' | 'split'; label: string; fileCount: number;
  state: 'queued' | 'complete' | 'review'; problem: string | null;
};

export function IntakeChanges({ rootId, version, onSignedOut }: {
  rootId: string; version: string; onSignedOut: () => void;
}) {
  const [changes, setChanges] = useState<IntakeChange[]>([]);
  const [pending, setPending] = useState<number>();
  const [retry, setRetry] = useState(0);
  const [failed, setFailed] = useState(false);
  const notify = useToast();
  const heading = useId();
  const url = ROOTS_URL + '/' + rootId + '/intake-changes';

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      const response = await fetch(url, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const result = await response.json() as IntakeChange[];
      if (!request.signal.aborted) {
        setChanges(result);
        setFailed(false);
      }
    }
    void load().catch(() => { if (!request.signal.aborted) setFailed(true); });
    return () => request.abort();
  }, [url, version, retry, onSignedOut]);

  async function dismiss(change: IntakeChange) {
    setPending(change.id);
    try {
      const response = await fetch(`${url}/${change.id}?state=${change.state}`, {
        method: 'DELETE', headers: { 'X-CSRF-Token': await getCsrfToken() },
      });
      if (response.status === 401) return onSignedOut();
      if (response.status === 409) {
        setRetry(value => value + 1);
        notify('info', 'This Import change already moved to a different status.');
        return;
      }
      if (!response.ok) throw new Error();
      setChanges(current => current.filter(item => item.id !== change.id));
      setRetry(value => value + 1);
    } catch {
      notify('error', 'Could not update the queued Import changes.');
    } finally {
      setPending(undefined);
    }
  }

  if (!changes.length && !failed) return null;
  return <section className="surface grid gap-2 p-3" aria-labelledby={heading}>
    <h3 id={heading} className="m-0 text-sm font-semibold">Queued Import changes</h3>
    {failed && <p role="alert" className="action-row m-0 text-sm">Could not load queued changes.
      <Button variant="secondary" size="compact" onClick={() => setRetry(value => value + 1)}>Retry</Button>
    </p>}
    <ul className="m-0 grid list-none divide-y divide-line p-0" aria-live="polite">
      {changes.map(change => {
        const action = change.kind === 'group' ? 'Grouping' : 'Split';
        const status = change.state === 'queued' ? 'Waiting for the next successful scan'
          : change.state === 'complete' ? 'Applied' : 'Needs review';
        return <li key={change.id} className="flex flex-wrap items-center justify-between gap-2 py-2 text-sm">
          <div className="min-w-0 wrap-anywhere">
            <strong>{action} · {change.fileCount} {change.fileCount === 1 ? 'file' : 'files'}{change.label && ` · ${change.label}`}</strong>
            <p className="m-0 text-muted">{status}</p>
            {change.problem && <p className="m-0 text-danger">{change.problem} Review the selection to submit it again.</p>}
          </div>
          <Button variant="secondary" size="compact" disabled={pending !== undefined} onClick={() => void dismiss(change)}>
            {change.state === 'queued' ? 'Cancel' : 'Dismiss'}
          </Button>
        </li>;
      })}
    </ul>
  </section>;
}

type IntakeNumbering = { fileId: string; path: string; revision: string; inferred: boolean };
type NumberingPreview = IntakeNumbering & { chapter: string | null; volume: string | null };
type NumberingEdit = Pick<IntakeNumbering, 'fileId' | 'revision'> & CoverageNumbers;
type DraftSource = { seriesKey: string; revision: string; label: string };

export function IntakeGroupingDialog({ rootId, series, pendingTargets, libraryTargets = [], draftSources, onClose, onSaved, onSignedOut }: {
  rootId: string;
  series: Series[];
  pendingTargets: Series[];
  libraryTargets?: SavedSeriesMatch[];
  draftSources: DraftSource[];
  onClose: () => void;
  onSaved: () => void;
  onSignedOut: () => void;
}) {
  const formId = useId();
  const [title, setTitle] = useState('');
  const [kind, setKind] = useState<'manga' | 'doujin'>('manga');
  const [confirm, setConfirm] = useState(false);
  const [tags, setTags] = useState(() => draftForTags([]));
  const [numbering, setNumbering] = useState<(IntakeNumbering & CoverageFields)[] | null>(null);
  const [draftSourceKey, setDraftSourceKey] = useState('');
  const [busy, setBusy] = useState(false);
  const notify = useToast();
  const saved = series.filter(item => item.hasMetadata);
  const [pendingTargetKey, setPendingTargetKey] = useState(
    libraryTargets.length === 1 && libraryTargets[0]?.preferred ? 'library/' + libraryTargets[0].id : pendingTargets[0]?.key ?? 'new');
  const libraryTarget = saved.length === 0 ? libraryTargets.find(match => 'library/' + match.id === pendingTargetKey) : undefined;
  const pendingTarget = saved.length === 0 ? pendingTargets.find(item => item.key === pendingTargetKey) : undefined;
  const target = saved.length === 1 ? saved[0] : pendingTarget;
  const pendingMatch = pendingTarget && intakeSuggestion(pendingTarget);
  const publish = confirm && !pendingTarget;
  const draftSource = publish ? undefined : draftSources.length === 1 ? draftSources[0] :
    draftSources.find(source => source.seriesKey === draftSourceKey);
  const reviewed = series.flatMap(item => (item.reviewFiles ?? []).map(file => ({ ...file, seriesKey: item.key })));
  const canReview = series.every(item => item.fileCount > 0 && item.reviewFiles?.length === item.fileCount);
  const canGroup = canReview && (libraryTarget ? confirm : !!target || !!title.trim()) &&
    (publish || draftSources.length < 2 || !!draftSource);
  const edits = (numbering ?? []).map(({ fileId, revision, volume, chapters }) =>
    ({ fileId, revision, ...coverageValues({ volume, chapters }) }))
    .filter(({ volume, chapters }) => volume || chapters.length);

  async function submit(action: 'automatic' | 'preview' | 'reviewed' | 'keep') {
    if (busy || !canGroup) return;
    setBusy(true);
    try {
      const manualTags = confirm && !target && !libraryTarget ? tagsFromDraft(tags) : [];
      const token = await getCsrfToken();
      const group = { seriesKeys: series.map(item => item.key), reviewFiles: reviewed, title: libraryTarget?.title ?? title.trim(), kind,
        targetSeriesKey: target?.key, libraryWorkId: libraryTarget?.id, confirm: publish,
        draftSource: draftSource ? { seriesKey: draftSource.seriesKey, revision: draftSource.revision } : undefined,
        pendingMatch: pendingMatch?.cachedSuggestion && pendingMatch.references?.[0] ? {
          revision: pendingMatch.cachedSuggestion.revision, reference: pendingMatch.references[0] } : undefined,
        tags: manualTags.length > 0 ? manualTags : undefined };
      const send = async (options: { previewNumbering?: true; numbering?: NumberingEdit[] }) => {
        const response = await fetch(ROOTS_URL + '/' + rootId + '/group-series', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': token },
          body: JSON.stringify({ ...group, ...options }),
        });
        if (response.status === 401) { onSignedOut(); return null; }
        if (!response.ok) {
          const failure = await response.json().catch(() => null) as { message?: string } | null;
          throw new Error(failure?.message ?? 'Could not group these entries.');
        }
        return response;
      };
      if (action === 'preview') {
        const preview = await send({ previewNumbering: true });
        if (!preview) return;
        const proposed = await preview.json() as NumberingPreview[];
        setNumbering(proposed.map(({ chapter, volume, ...row }) => ({ ...row, volume: volume ?? '', chapters: chapter ?? '' })));
        return;
      }
      const response = await send(action === 'automatic' ? {} : { numbering: action === 'keep' ? [] : edits });
      if (!response) return;
      if (response.status === 202) notify('info', `Grouping queued · ${reviewed.length} files.`);
      else notify('success', 'Selected entries grouped.');
      onSaved();
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not group these entries.');
    } finally {
      setBusy(false);
    }
  }

  function setNumber(row: IntakeNumbering, field: keyof CoverageFields, value: string) {
    setNumbering(current => current?.map(item => item.fileId === row.fileId ? { ...item, [field]: value } : item) ?? null);
  }

  return <Modal title="Group selected entries" onClose={() => { if (!busy) onClose(); }}>
    <form id={formId} className="grid min-w-0 gap-3" onSubmit={event => {
      event.preventDefault(); void submit(numbering === null ? 'automatic' : 'reviewed');
    }}>
      <p className="m-0 text-sm text-muted">{reviewed.length} reviewed {reviewed.length === 1 ? 'file' : 'files'}.
        {numbering === null && ' Detected numbers are used automatically.'}</p>
      {!canReview && <p role="alert" className="m-0 text-sm text-danger">Verify the selected files in a scan before grouping them.</p>}
      <ul aria-label="Selected entries" className="m-0 rounded-lg border border-line px-6 py-2 text-sm text-muted">
        {series.map(item => <li key={item.key} className="wrap-anywhere">
          {item.title} · {item.fileCount} {item.fileCount === 1 ? 'file' : 'files'}
        </li>)}
      </ul>
      {saved.length > 1 ? <p role="alert" className="m-0 text-sm text-danger">
        This selection has multiple saved associations. Select at most one saved series as the destination.
      </p> : <>
        {saved.length === 0 && (pendingTargets.length > 0 || libraryTargets.length > 0) && <Select label="Group into"
          value={pendingTargetKey} disabled={busy} onChange={value => { setPendingTargetKey(value); setNumbering(null); }}
          options={[...libraryTargets.map(match => ({ value: 'library/' + match.id, label: match.title + ' (Library)' })),
            ...pendingTargets.map(item => ({ value: item.key, label: item.title })), { value: 'new', label: 'Create a new group' }]} />}
        {target || libraryTarget ? <p className="m-0 text-sm">Add the selected files to <strong>{libraryTarget?.title ?? target?.title}</strong>{libraryTarget ? ' without replacing saved metadata.' : '.'}</p> :
          <label className="grid gap-1">Series title<input required maxLength={300} value={title} disabled={busy}
            onChange={event => { setTitle(event.target.value); setNumbering(null); }} /></label>}
        {pendingMatch ? <p className="m-0 text-sm text-muted">
          <strong>{pendingMatch.title}</strong> will stay selected for confirmation on the Import list.
        </p> : <SelectionCheckbox label={libraryTarget ? 'Confirm files and attach to the existing Library series' : target ? 'Confirm the selected files for this series' : 'Confirm with manual metadata'}
          checked={confirm} disabled={busy} showLabel onChange={() => setConfirm(!confirm)} />}
        {confirm && !target && !libraryTarget && <>
          <Select label="Publication type" value={kind} onChange={setKind} options={kinds} />
          <SeriesTagFields draft={tags} onChange={setTags} disabled={busy} />
        </>}
        {!publish && draftSources.length > 1 && <>
          <Select label="Metadata draft for the grouped files" value={draftSourceKey} disabled={busy}
            placeholder="Choose a draft" options={draftSources.map(source => ({ value: source.seriesKey, label: source.label }))}
            onChange={key => { setDraftSourceKey(key); setNumbering(null); }} />
          <p className="m-0 text-sm text-muted">The chosen draft supplies the metadata and artwork for the new group.</p>
        </>}
        {!target && !libraryTarget && <p className="m-0 text-sm text-muted">You can link the grouped series to a metadata provider from its Import row.</p>}
        {numbering && <section aria-label="Review chapter and volume assignments" className="grid gap-2">
          <h3 className="m-0 text-sm font-semibold">Optional numbering review</h3>
          {numbering.length ? <CoverageHelp clearHint="Leave both fields blank to skip a file." />
            : <p className="m-0 text-sm text-muted">There are no numbering suggestions for these files. You can group them as they are.</p>}
          <div className="grid max-h-80 gap-2 overflow-auto">
            {numbering.map(row => <fieldset key={row.fileId} disabled={busy} className="m-0 min-w-0 rounded-lg border border-line p-3">
              <legend className="max-w-full break-all px-1 text-sm">{row.path}</legend>
              {row.inferred && <p className="m-0 mb-2 text-xs text-muted">The sequence suggests this is Chapter 1.</p>}
              <div className="grid grid-cols-[5rem_minmax(0,1fr)] gap-2">
                <CoverageFieldInputs relativePath={row.path} value={row} disabled={busy}
                  onChange={(field, value) => setNumber(row, field, value)} />
              </div>
            </fieldset>)}
          </div>
        </section>}
        <ModalFooter>
          {numbering === null ? <Button type="button" variant="ghost" disabled={busy || !canGroup}
            onClick={() => void submit('preview')}>Review numbering</Button> :
            edits.length > 0 && <Button type="button" variant="secondary" disabled={busy || !canGroup}
              onClick={() => void submit('keep')}>Group with current numbering</Button>}
          <Button type="submit" form={formId} icon={Group} disabled={busy || !canGroup}>
            {busy ? 'Working…' : edits.length ? 'Group with reviewed numbers' : 'Group files'}
          </Button>
        </ModalFooter>
      </>}
    </form>
  </Modal>;
}
