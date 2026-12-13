import { FileSearch, RotateCcw, Tags } from 'lucide-react';
import { useEffect, useId, useRef, useState } from 'react';
import type { FormEvent } from 'react';
import { getCsrfToken } from './api';
import type { useInventorySelection } from './InventorySelection';
import { Select } from './Select';
import { useToast } from './Toast';
import { Button, Modal, ModalFooter } from './ui';

export const colorOptions = [
  { value: 'unknown', label: 'Unknown' }, { value: 'black-and-white', label: 'Black and white' },
  { value: 'full-color', label: 'Full color' }, { value: 'partial', label: 'Partial color' },
] as const;
export const censorshipOptions = [
  { value: 'unknown', label: 'Unknown' }, { value: 'uncensored', label: 'Uncensored' },
  { value: 'decensored', label: 'Decensored' }, { value: 'censored', label: 'Censored' }, { value: 'mixed', label: 'Mixed' },
] as const;
export const sourceTypeOptions = [
  { value: 'unknown', label: 'Unknown' }, { value: 'digital', label: 'Digital' }, { value: 'scan', label: 'Scan' },
] as const;

export type ReleaseTags = {
  language: string | null; color: typeof colorOptions[number]['value']; censorship: typeof censorshipOptions[number]['value'];
  edition: string | null; group: string | null; revision: number; sourceType: typeof sourceTypeOptions[number]['value'];
};
type Release = { contentId: string; relativePath: string; tags: ReleaseTags };
type EditorProps = { rootId: string; fileId: string; onSignedOut: () => void; onSaved?: () => void };

const languagePattern = '[A-Za-z]{2,8}(-[A-Za-z0-9]{1,8})*';
const releaseFields = [
  { value: 'language', label: 'Language code' }, { value: 'color', label: 'Color' },
  { value: 'censorship', label: 'Censorship' }, { value: 'edition', label: 'Edition' },
  { value: 'sourceType', label: 'Release source' }, { value: 'group', label: 'Release group' },
] as const;
type ReleaseField = typeof releaseFields[number]['value'];
type Observation = { field: ReleaseField; value: string; source: string; marker?: string; requiresReview?: boolean };
type SelectedRelease = Release & { fileId: string; evidence?: Observation[] };
type FieldValues = Record<ReleaseField, string | null>;
type FieldChanges = Partial<FieldValues>;
type FieldChoice = { value: string | null; label: string; key: string; title?: string };
type FieldEvidence = { field: ReleaseField; label: string; choices: FieldChoice[]; status?: string };

const fieldOptions: Partial<Record<ReleaseField, readonly { value: string; label: string }[]>> = {
  color: colorOptions, censorship: censorshipOptions, sourceType: sourceTypeOptions,
};
const valueLabel = (field: ReleaseField, value: string | null) =>
  fieldOptions[field]?.find(option => option.value === value)?.label ?? (value || 'Unset');

const maxReleaseBatchFiles = 5000;
const mixedValue = 'mixed-values';

export function ReleaseSelectionActions({ selection, pageIds, rootId, onSignedOut, onSaved, persistent = false, showSelectionControls = true }: {
  selection: ReturnType<typeof useInventorySelection>; pageIds: string[]; rootId: string; onSignedOut: () => void;
  onSaved: () => void; persistent?: boolean; showSelectionControls?: boolean;
}) {
  const ids = selection.selected;
  if (!selection.enabled) return <Button variant="secondary" icon={Tags} onClick={selection.start}>Select releases</Button>;
  return <>
    <EditSourceTags rootId={rootId} fileIds={[...ids]} label="Edit selected tags"
      onSignedOut={onSignedOut} onSaved={() => { selection.stop(); onSaved(); }} />
    {showSelectionControls && <>
      <Button variant="ghost" onClick={() => selection.select(pageIds)} disabled={!pageIds.some(id => !ids.has(id))}>Select this page</Button>
      <Button variant="ghost" onClick={selection.stop} disabled={persistent && ids.size === 0}>
        {persistent ? 'Clear selection' : 'Cancel selection'}
      </Button>
      <span role="status" className="w-28 text-sm text-muted tabular-nums">{ids.size.toLocaleString()} selected</span>
    </>}
  </>;
}

function ReleaseTagFields({ values, changes, mixed, disabled, onChange, onReset }: {
  values: FieldValues; changes?: FieldChanges; mixed?: Set<ReleaseField>; disabled: boolean;
  onChange: (field: ReleaseField, value: string | null) => void; onReset?: (field: ReleaseField) => void;
}) {
  function render(field: ReleaseField) {
    const label = releaseFields.find(option => option.value === field)!.label;
    const options = fieldOptions[field];
    const changed = !!changes && field in changes;
    const hasMixedValues = mixed?.has(field) && !changed;
    const resetLabel = `Keep existing ${label.toLowerCase()}`;
    return <div className="flex min-w-0 items-end gap-2">
      {options ? <Select label={label} className="flex-1" disabled={disabled} value={hasMixedValues ? mixedValue : values[field] ?? 'unknown'}
        options={hasMixedValues ? [{ value: mixedValue, label: 'Mixed values' }, ...options] : options}
        onChange={value => { if (value !== mixedValue) onChange(field, value); }} /> :
        <label className="grid min-w-0 flex-1 gap-1">{label}
          <input value={hasMixedValues ? '' : values[field] ?? ''} disabled={disabled}
            placeholder={hasMixedValues ? 'Mixed values' : field === 'language' ? 'en, ja, zh-Hant' :
              field === 'edition' ? 'e.g. Deluxe or Omnibus' : undefined}
            pattern={field === 'language' ? languagePattern : undefined} maxLength={field === 'language' ? 35 : 120}
            onChange={event => onChange(field, event.target.value || null)} />
        </label>}
      {onReset && <Button variant="secondary" size="compact" icon={RotateCcw} className="size-11 shrink-0"
        disabled={disabled || !changed} aria-label={resetLabel} title={resetLabel} onClick={() => onReset(field)} />}
    </div>;
  }
  return <div className="grid gap-3">
    {render('language')}
    <div className="grid items-start gap-3 sm:grid-cols-2">{render('color')}{render('censorship')}</div>
    <div className="grid items-start gap-3 sm:grid-cols-2">{render('sourceType')}{render('edition')}</div>
    {render('group')}
  </div>;
}

function EvidencePanel({ title, fields, disabled, onSelect }: {
  title: string; fields: FieldEvidence[]; disabled: boolean; onSelect: (field: ReleaseField, value: string | null) => void;
}) {
  return <section className="grid gap-2 rounded-lg border border-line bg-inset p-3" aria-label={title}>
    <strong className="text-sm">{title}</strong>
    {!fields.length && <p className="m-0 text-sm text-muted">No recognized release tags in the filenames, folders, or ComicInfo.</p>}
    {fields.map(({ field, label, choices, status }) => <div key={field} className="grid gap-1">
      <strong className="text-sm">{label}{status && <span className="font-normal text-warning"> · {status}</span>}</strong>
      <div className="flex flex-wrap gap-2">
        {choices.map(choice => <Button key={choice.key} variant="ghost" size="compact" title={choice.title}
          disabled={disabled} onClick={() => onSelect(field, choice.value)}>{choice.label}</Button>)}
      </div>
    </div>)}
  </section>;
}

function observedValues(files: SelectedRelease[] | null, field: ReleaseField) {
  return files?.map(file => [...new Set(file.evidence?.filter(item => item.field === field && !item.requiresReview).map(item => item.value))]) ?? [];
}

function countedChoices(field: ReleaseField, valuesByFile: (string | null)[][]): FieldChoice[] {
  const counts = new Map<string | null, number>();
  for (const values of valuesByFile) {
    for (const value of values) counts.set(value, (counts.get(value) ?? 0) + 1);
  }
  return [...counts].sort((left, right) => right[1] - left[1]).map(([value, count]) => ({
    value, key: JSON.stringify(value), label: `${valueLabel(field, value)} · ${count.toLocaleString()}/${valuesByFile.length.toLocaleString()} files`,
  }));
}

function UnassignedMarkers({ observations, disabled, onSelect, multiple = false }: {
  observations: Observation[][]; disabled: boolean; multiple?: boolean;
  onSelect: (field: ReleaseField, value: string | null) => void;
}) {
  const markers = new Map<string, { fields: Set<ReleaseField>; files: Set<number>; sources: Set<string> }>();
  observations.forEach((observed, index) => {
    for (const { field, value, source, requiresReview } of observed) {
      if (!requiresReview) continue;
      let marker = markers.get(value);
      if (!marker) {
        marker = { fields: new Set(), files: new Set(), sources: new Set() };
        markers.set(value, marker);
      }
      marker.fields.add(field);
      marker.files.add(index);
      marker.sources.add(source);
    }
  });
  if (!markers.size) return null;
  return <section className="grid gap-2 rounded-lg border border-line bg-inset p-3" aria-label="Unassigned markers">
    <strong className="text-sm">Unassigned markers</strong>
    {[...markers].map(([value, { fields, files, sources }]) => <div key={value} className="flex flex-wrap items-center justify-between gap-2">
      <div className="grid min-w-0 wrap-anywhere">
        <strong className="text-sm">{value}</strong>
        <span className="text-xs text-muted">{multiple ? `${files.size.toLocaleString()}/${observations.length.toLocaleString()} files` : [...sources].join(' · ')}</span>
      </div>
      <div className="flex flex-wrap gap-2">
        {releaseFields.filter(option => fields.has(option.value)).map(option =>
          <Button key={option.value} variant="secondary" size="compact" disabled={disabled}
            onClick={() => onSelect(option.value, value)}>Use as {option.label.toLowerCase()}</Button>)}
      </div>
    </div>)}
  </section>;
}

function BulkReleaseTagsDialog({ rootId, fileIds, onSignedOut, onClose, onSaved }: {
  rootId: string; fileIds: string[]; onSignedOut: () => void; onClose: () => void; onSaved: () => void;
}) {
  const url = `/api/releases/${rootId}`;
  const selection = JSON.stringify({ fileIds });
  const bulkForm = useId();
  const [files, setFiles] = useState<SelectedRelease[] | null>(null);
  const [evidence, setEvidence] = useState<SelectedRelease[] | null>(null);
  const [changes, setChanges] = useState<FieldChanges>({});
  const [findingEvidence, setFindingEvidence] = useState(false);
  const evidenceRequest = useRef<AbortController>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const notify = useToast();
  const [stale, setStale] = useState(false);
  const count = new Set(files?.map(file => file.contentId)).size;
  const current = Object.fromEntries(releaseFields.map(({ value }) => [value, files?.[0]?.tags[value] ?? null])) as FieldValues;
  const mixed = new Set(releaseFields.flatMap(({ value }) =>
    files?.some(file => file.tags[value] !== current[value]) ? [value] : []));
  const savedConflicts = releaseFields.flatMap(({ value: field, label }) => mixed.has(field) ? [{
    field, label,
    choices: countedChoices(field, files?.map(file => [file.tags[field]]) ?? []),
  }] : []);
  const observations = releaseFields.flatMap(({ value: field, label }) => {
    const observationsByFile = observedValues(evidence, field);
    const choices = countedChoices(field, observationsByFile);
    if (!choices.length) return [];
    return [{ field, label, choices, status: choices.length > 1 ? 'Conflicting evidence' :
      observationsByFile.some(values => values.length === 0) ? 'Evidence on some files' : undefined }];
  });
  const formBusy = busy || findingEvidence || stale;
  useEffect(() => () => evidenceRequest.current?.abort(), []);

  useEffect(() => {
    const controller = new AbortController();
    async function load() {
      const token = await getCsrfToken();
      if (controller.signal.aborted) return;
      const response = await fetch(`${url}/batch-preview`, { signal: controller.signal, method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': token }, body: selection });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error('Could not load the selected files. Reopen the editor to review the current selection.');
      const preview = await response.json() as SelectedRelease[];
      if (!controller.signal.aborted) setFiles(preview);
    }
    void load().catch(reason => {
      if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : 'Could not load the selected files.');
    });
    return () => controller.abort();
  }, [url, selection, onSignedOut]);

  function update(field: ReleaseField, value: string | null) {
    setChanges(draft => {
      const next = { ...draft };
      if (!mixed.has(field) && value === current[field]) delete next[field];
      else next[field] = value;
      return next;
    });
  }

  async function fillFromFiles() {
    if (!files) return;
    const request = new AbortController();
    evidenceRequest.current = request;
    setFindingEvidence(true);
    setError('');
    try {
      const response = await fetch(`${url}/batch-preview`, { method: 'POST',
        signal: request.signal,
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ fileIds, includeEvidence: true }) });
      if (response.status === 401) return onSignedOut();
      if (response.status === 409) setStale(true);
      if (!response.ok) throw new Error(response.status === 409
        ? 'A selected file changed. Reopen the editor to review the selection again.' : 'Could not read release evidence.');
      const observed = await response.json() as SelectedRelease[];
      if (observed.length !== files.length || observed.some((file, index) => {
        const original = files[index];
        return !original || file.fileId !== original.fileId || file.contentId !== original.contentId ||
          file.relativePath !== original.relativePath || file.tags.revision !== original.tags.revision;
      })) {
        setStale(true);
        throw new Error('A selected file or its release tags changed. Reopen the editor to review the latest values.');
      }
      setEvidence(observed);
      setChanges(draft => {
        const next = { ...draft };
        for (const { value: field } of releaseFields) {
          if (field in next || mixed.has(field) || current[field] && current[field] !== 'unknown') continue;
          const values = observedValues(observed, field);
          const value = values[0]?.[0];
          if (value && values.every(list => list.length === 1 && list[0] === value)) next[field] = value;
        }
        return next;
      });
    } catch (reason) {
      if (!request.signal.aborted) setError(reason instanceof Error ? reason.message : 'Could not read release evidence.');
    } finally {
      if (!request.signal.aborted) setFindingEvidence(false);
    }
  }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!files || formBusy || !Object.keys(changes).length) return;
    setBusy(true);
    setError('');
    try {
      const response = await fetch(`${url}/batch`, { method: 'PUT',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ changes, recordEvidence: !!evidence?.some(file => file.evidence?.length), targets: files.map(({ fileId, contentId, relativePath, tags }) =>
          ({ fileId, contentId, relativePath, revision: tags.revision })) }) });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        setStale(response.status === 409);
        const details = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(details?.message ?? 'Could not save release tags.');
      }
      notify('success', 'Release tags saved.');
      onSaved();
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not save release tags.');
    } finally {
      setBusy(false);
    }
  }

  return <Modal title="Edit selected release tags" onClose={() => { if (!busy) onClose(); }}>
    {error && <p role="alert" className="m-0 text-danger">{error}</p>}
    {!files && !error && <p role="status">Loading selected releases…</p>}
    {files && <form id={bulkForm} onSubmit={save}>
      <p className="m-0 text-sm text-muted">{files.length} file {files.length === 1 ? 'location' : 'locations'} · {count} distinct {count === 1 ? 'release' : 'releases'}</p>
      <p className="m-0 text-sm text-muted">Changes apply to every selected file. Other fields keep their saved values.</p>
      <ReleaseTagFields values={{ ...current, ...changes }} changes={changes} mixed={mixed} disabled={formBusy} onChange={update}
        onReset={field => setChanges(draft => { const next = { ...draft }; delete next[field]; return next; })} />
      {!!savedConflicts.length && <EvidencePanel title="Conflicting saved values" fields={savedConflicts} disabled={formBusy} onSelect={update} />}
      <Button variant="secondary" icon={FileSearch} className="justify-self-start" disabled={formBusy}
        onClick={() => void fillFromFiles()}>{findingEvidence ? 'Checking files…' : 'Fill from files'}</Button>
      {evidence && <>
        {(observations.length > 0 || !evidence.some(file => file.evidence?.length)) &&
          <EvidencePanel title="Release tag evidence" fields={observations} disabled={formBusy} onSelect={update} />}
        <UnassignedMarkers observations={evidence.map(file => file.evidence ?? [])} multiple disabled={formBusy} onSelect={update} />
      </>}
      <details className="rounded-lg border border-line p-3">
        <summary className="cursor-pointer">Selected files ({files.length.toLocaleString()})</summary>
        <ul className="mb-0 grid gap-1 wrap-anywhere">
          {files.map(file => <li key={file.fileId}>
            <code>{file.relativePath}</code><ReleaseTagSummary tags={file.tags} />
          </li>)}
        </ul>
      </details>
      <ModalFooter>
        <Button type="submit" form={bulkForm} disabled={formBusy || !Object.keys(changes).length}>{busy ? 'Saving…' : 'Save release tags'}</Button>
        <Button variant="secondary" disabled={busy} onClick={onClose}>Cancel</Button>
      </ModalFooter>
    </form>}
  </Modal>;
}

export function EditReleaseTags({ iconOnly, className, ...props }: EditorProps & { iconOnly?: boolean; className?: string }) {
  const [open, setOpen] = useState(false);
  return <>
    <Button variant="ghost" icon={Tags} size={iconOnly ? 'icon' : 'regular'} className={className}
      aria-label="Edit release tags" title="Edit release tags" onClick={() => setOpen(true)}>
      {!iconOnly && 'Edit release tags'}
    </Button>
    {open && <ReleaseTagsDialog {...props} onClose={() => setOpen(false)} />}
  </>;
}

export function EditSourceTags({ rootId, fileIds, onSignedOut, onSaved, label, compact }: {
  rootId: string; fileIds: string[]; onSignedOut: () => void; onSaved: () => void; label: string; compact?: boolean;
}) {
  const [targets, setTargets] = useState<string[] | null>(null);
  return <>
    <Button variant="secondary" size={compact ? 'compact' : undefined} icon={Tags} disabled={!fileIds.length || fileIds.length > maxReleaseBatchFiles}
      onClick={() => setTargets([...fileIds])}>{label}</Button>
    {fileIds.length > maxReleaseBatchFiles && <p role="alert" className="m-0 text-sm text-warning">Select up to 5,000 files per batch.</p>}
    {targets && <BulkReleaseTagsDialog rootId={rootId} fileIds={targets} onSignedOut={onSignedOut}
      onClose={() => setTargets(null)} onSaved={() => { setTargets(null); onSaved(); }} />}
  </>;
}

export function releaseTagLabels(tags: ReleaseTags) {
  return [tags.language, tags.color !== 'unknown' && colorOptions.find(item => item.value === tags.color)?.label,
    tags.censorship !== 'unknown' && censorshipOptions.find(item => item.value === tags.censorship)?.label,
    tags.sourceType !== 'unknown' && sourceTypeOptions.find(item => item.value === tags.sourceType)?.label,
    tags.edition, tags.group].filter(Boolean);
}

export function ReleaseTagSummary({ tags }: { tags: ReleaseTags }) {
  const text = releaseTagLabels(tags);
  return <p className="m-0 text-sm text-muted wrap-anywhere">{text.length ? text.join(' · ') : tags.revision ? 'Reviewed · No tags set' : 'Awaiting tag review'}</p>;
}

function ReleaseTagsDialog({ rootId, fileId, onSignedOut, onSaved, onClose }: EditorProps & { onClose: () => void }) {
  const url = `/api/releases/${rootId}/files/${fileId}`;
  const releaseForm = useId();
  const [release, setRelease] = useState<Release | null>(null);
  const [evidence, setEvidence] = useState<Observation[] | null>(null);
  const [findingEvidence, setFindingEvidence] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const notify = useToast();
  useEffect(() => {
    const controller = new AbortController();
    void fetch(url, { signal: controller.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const current = await response.json() as Release;
      if (!controller.signal.aborted) setRelease(current);
    }).catch(() => { if (!controller.signal.aborted) setError('Could not load release tags for this file.'); });
    return () => controller.abort();
  }, [url, onSignedOut]);

  function setField(field: ReleaseField, value: string | null) {
    setRelease(current => current && ({ ...current, tags: { ...current.tags, [field]: value } }));
  }

  async function fillFromFile() {
    setFindingEvidence(true);
    setError('');
    try {
      const response = await fetch(url + '/evidence');
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const observed = await response.json() as Observation[];
      setEvidence(observed);
      setRelease(current => {
        if (!current) return current;
        const missing = releaseFields.flatMap(({ value: field }) => {
          if (current.tags[field] && current.tags[field] !== 'unknown') return [];
          const values = new Set(observed.filter(item => item.field === field && !item.requiresReview).map(item => item.value));
          return values.size === 1 ? [[field, [...values][0]]] : [];
        });
        return { ...current, tags: { ...current.tags, ...Object.fromEntries(missing) } };
      });
    } catch {
      setError('Could not read release evidence.');
    } finally {
      setFindingEvidence(false);
    }
  }

  const observations = releaseFields.flatMap(({ value: field, label }) => {
    const matches = evidence?.filter(item => item.field === field && !item.requiresReview) ?? [];
    return matches.length ? [{
      field, label, status: new Set(matches.map(item => item.value)).size > 1 ? 'Conflicting evidence' : undefined,
      choices: matches.map(({ source, value, marker }) => ({
        value, key: JSON.stringify([source, value, marker]), label: `${source} · ${valueLabel(field, value)}`,
        title: marker ? `${source} marker ${marker}` : undefined,
      })),
    }] : [];
  });
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!release || findingEvidence) return;
    setBusy(true);
    setError('');
    try {
      const response = await fetch(url, {
        method: 'PUT', headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ ...release.tags, contentId: release.contentId, recordEvidence: !!evidence?.length }),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const details = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(details?.message ?? 'Could not save release tags.');
      }
      notify('success', 'Release tags saved.');
      onSaved?.();
      onClose();
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not save release tags.');
    } finally {
      setBusy(false);
    }
  }

  return <Modal title="Edit release tags" onClose={() => { if (!busy) onClose(); }}>
    {error && <p role="alert" className="m-0 text-danger">{error}</p>}
    {!release && !error && <p role="status">Loading release tags…</p>}
    {release && <form id={releaseForm} onSubmit={save}>
      <p className="m-0 text-sm text-muted wrap-anywhere">{release.relativePath}</p>
      <ReleaseTagFields values={release.tags} disabled={busy || findingEvidence} onChange={setField} />
      <Button variant="secondary" icon={FileSearch} className="justify-self-start" disabled={busy || findingEvidence}
        onClick={() => void fillFromFile()}>{findingEvidence ? 'Checking file…' : 'Fill from file'}</Button>
      {evidence && <>
        {(observations.length > 0 || !evidence.length) &&
          <EvidencePanel title="Release tag evidence" fields={observations} disabled={busy || findingEvidence} onSelect={setField} />}
        <UnassignedMarkers observations={[evidence]} disabled={busy || findingEvidence} onSelect={setField} />
      </>}
      <ModalFooter>
        <Button type="submit" form={releaseForm} disabled={busy || findingEvidence}>{busy ? 'Saving…' : 'Save release tags'}</Button>
        <Button variant="secondary" disabled={busy} onClick={onClose}>Cancel</Button>
      </ModalFooter>
    </form>}
  </Modal>;
}
