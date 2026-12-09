import { ArrowDown, ArrowUp, Plus, Trash2 } from 'lucide-react';
import { useEffect, useId, useRef, useState } from 'react';
import type { FormEvent } from 'react';
import { getCsrfToken } from './api';
import { ROOTS_URL } from './library';
import { Select } from './Select';
import { useToast } from './Toast';
import { Button, FormGroup, Modal, ModalFooter } from './ui';

const fieldLabels = {
  group: 'Release group', title: 'Series title', numbering: 'Volume and chapter',
  volume: 'Volume', chapter: 'Chapter', language: 'Language', edition: 'Edition',
  color: 'Color', censorship: 'Censorship', year: 'Year', original: 'Original filename',
};

type Field = keyof typeof fieldLabels;
type NamingBlock = {
  field: Field | null;
  text?: string | null;
  prefix?: string | null;
  suffix?: string | null;
  volumeLabel?: string | null;
  chapterLabel?: string | null;
  volumePadding?: number;
  chapterPadding?: number;
};
type Draft = { id: number; block: NamingBlock }[];
type Examples = { example: string; exampleWithoutOptionalFields: string };
type Settings = Examples & { blocks: NamingBlock[]; defaultBlocks: NamingBlock[]; fields: NamingBlock[] };

async function namingError(response: Response, fallback: string) {
  const details = await response.json().catch(() => null) as { message?: string } | null;
  return details?.message ?? fallback;
}

export function IntakeNamingEditor({ rootId, title, onSignedOut, onClose, onSaved }: {
  rootId: string; title: string; onSignedOut: () => void; onClose: () => void; onSaved: () => void;
}) {
  const [settings, setSettings] = useState<Settings | null>(null);
  const [draft, setDraft] = useState<Draft>([]);
  const [preview, setPreview] = useState<{ draft: Draft; examples?: Examples; error?: string } | null>(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const formId = useId();
  const nextId = useRef(0);
  const notify = useToast();
  const url = `${ROOTS_URL}/${rootId}/intake-naming`;
  const currentPreview = preview?.draft === draft ? preview : null;

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      const response = await fetch(url, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const loaded = await response.json() as Settings;
      if (request.signal.aborted) return;
      const initial = loaded.blocks.map(block => ({ id: ++nextId.current, block }));
      setSettings(loaded);
      setDraft(initial);
      setPreview({ draft: initial, examples: loaded });
    }
    void load().catch(() => { if (!request.signal.aborted) setError('Could not load the naming pattern.'); });
    return () => request.abort();
  }, [url, onSignedOut]);

  useEffect(() => {
    if (!settings || currentPreview) return;
    const request = new AbortController();
    const delay = window.setTimeout(async () => {
      try {
        const response = await fetch(`${url}/preview`, {
          method: 'POST', headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ blocks: draft.map(item => item.block) }), signal: request.signal,
        });
        if (response.status === 401) return onSignedOut();
        if (!response.ok) throw new Error(await namingError(response, 'Could not preview the naming pattern.'));
        const examples = await response.json() as Examples;
        if (!request.signal.aborted) setPreview({ draft, examples });
      } catch (failure) {
        if (!request.signal.aborted) setPreview({ draft, error: failure instanceof Error ? failure.message : 'Could not preview the naming pattern.' });
      }
    }, 150);
    return () => { window.clearTimeout(delay); request.abort(); };
  }, [currentPreview, draft, onSignedOut, settings, url]);

  function add(block: NamingBlock) {
    const item = { id: ++nextId.current, block };
    setDraft(items => [...items, item]);
  }

  function move(index: number, offset: -1 | 1) {
    setDraft(items => {
      const current = items[index];
      const neighbor = items[index + offset];
      if (!current || !neighbor) return items;
      const next = [...items];
      next[index] = neighbor;
      next[index + offset] = current;
      return next;
    });
  }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!currentPreview?.examples) return;
    setError('');
    setBusy(true);
    try {
      const response = await fetch(url, { method: 'PUT', headers: {
        'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken(),
      }, body: JSON.stringify({ blocks: draft.map(item => item.block) }) });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error(await namingError(response, 'Could not save the naming pattern.'));
      notify('success', 'Intake naming pattern saved.');
      onSaved();
      onClose();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not save the naming pattern.');
    } finally {
      setBusy(false);
    }
  }

  return <Modal title="Intake file naming" wide bodyClassName="flex flex-col" onClose={() => { if (!busy) onClose(); }}>
    <p className="mb-3 shrink-0 text-sm text-muted wrap-anywhere">{title}</p>
    {error && <p role="alert" className="shrink-0 text-danger">{error}</p>}
    {!settings && !error && <p role="status">Loading naming pattern…</p>}
    {settings && <form id={formId} className="min-h-0 grid-rows-[auto_minmax(0,1fr)]" onSubmit={save}>
      <p className="m-0 text-sm text-muted">A field is skipped with its prefix and suffix when it has no value. The original extension is added automatically.</p>
      <div className="grid min-h-0 min-w-0 grid-rows-[auto_minmax(0,1fr)] gap-3 md:grid-cols-[minmax(0,1fr)_minmax(14rem,32%)]">
        <div role="group" aria-label="Add filename blocks"
          className="flex min-w-0 flex-wrap items-center gap-2 md:col-start-2 md:row-start-1">
          <Select label="Add a field" hideLabel value="choose" disabled={busy || draft.length >= 100}
            className="min-w-28 flex-1"
            options={[
              { value: 'choose', label: 'Add a field' },
              ...settings.fields.flatMap(({ field }) => field ? [{ value: field, label: fieldLabels[field] }] : []),
            ]}
            onChange={field => {
              const block = settings.fields.find(block => block.field === field);
              if (block) add(block);
            }} />
          <Button icon={Plus} disabled={busy || draft.length >= 100} variant="secondary"
            onClick={() => add({ field: null, text: '' })}>Add text</Button>
        </div>
        <div className="grid min-h-0 min-w-0 content-start gap-3 overflow-y-auto overscroll-contain p-1 md:contents">
          <ol aria-label="Filename blocks"
            className="m-0 grid min-h-0 min-w-0 list-none content-start gap-2.5 p-0
              md:col-start-1 md:row-span-2 md:row-start-1 md:overflow-y-auto md:overscroll-contain md:p-1">
            {draft.map(({ block, id }, index) => <li key={id} className="relative min-w-0">
              <NamingBlockEditor block={block} disabled={busy}
                canMoveUp={index > 0} canMoveDown={index < draft.length - 1}
                onChange={block => setDraft(items => items.map(item => item.id === id ? { id, block } : item))}
                onMove={offset => move(index, offset)}
                onRemove={() => setDraft(items => items.filter(item => item.id !== id))} />
            </li>)}
          </ol>
          <section aria-label="Destination preview"
            className="grid gap-3 rounded-xl border border-line bg-inset p-3.5
              md:col-start-2 md:row-start-2 md:max-h-full md:self-start md:overflow-y-auto md:overscroll-contain">
            <h3 className="m-0 text-sm font-semibold">Destination preview</h3>
            <p className="m-0 text-sm text-muted">A release with multiple chapter or volume assignments keeps its original path if the pattern cannot preserve its exact numbering.</p>
            <div aria-live="polite" className="grid gap-3">
              {currentPreview?.examples ? <>
                <div className="grid gap-1">
                  <span className="text-sm text-muted">With metadata</span>
                  <code className="text-sm wrap-anywhere">{currentPreview.examples.example}</code>
                </div>
                <div className="grid gap-1">
                  <span className="text-sm text-muted">Without optional metadata</span>
                  <code className="text-sm wrap-anywhere">{currentPreview.examples.exampleWithoutOptionalFields}</code>
                </div>
              </> : currentPreview?.error ? <span className="text-sm text-danger">{currentPreview.error}</span> :
                <span className="text-sm text-muted">Updating preview…</span>}
            </div>
            <p className="m-0 text-sm text-muted">Keeping both copies adds a numbered variant suffix.</p>
          </section>
        </div>
      </div>
      <ModalFooter>
        <Button variant="ghost" disabled={busy} onClick={() => {
          setDraft(settings.defaultBlocks.map(block => ({ id: ++nextId.current, block })));
          setError('');
        }}>Restore default</Button>
        <Button variant="secondary" disabled={busy} onClick={onClose}>Cancel</Button>
        <Button type="submit" form={formId} disabled={busy || !currentPreview?.examples}>{busy ? 'Saving…' : 'Save pattern'}</Button>
      </ModalFooter>
    </form>}
  </Modal>;
}

function NamingBlockEditor({ block, disabled, canMoveUp, canMoveDown, onChange, onMove, onRemove }: {
  block: NamingBlock;
  disabled: boolean;
  canMoveUp: boolean;
  canMoveDown: boolean;
  onChange: (block: NamingBlock) => void;
  onMove: (offset: -1 | 1) => void;
  onRemove: () => void;
}) {
  const name = block.field ? fieldLabels[block.field] : 'Text';
  return <FormGroup label={name} className="relative [&>p]:pe-28" disabled={disabled}>
    <div className="absolute end-2 top-1.5 flex gap-0.5">
      <Button variant="ghost" size="compact" icon={ArrowUp} disabled={!canMoveUp}
        aria-label={`Move ${name} up`} title="Move up" onClick={() => onMove(-1)} />
      <Button variant="ghost" size="compact" icon={ArrowDown} disabled={!canMoveDown}
        aria-label={`Move ${name} down`} title="Move down" onClick={() => onMove(1)} />
      <Button variant="ghost" size="compact" icon={Trash2} aria-label={`Remove ${name}`} title="Remove" onClick={onRemove} />
    </div>
    {block.field === null ? <label className="grid gap-1">
      <span className="sr-only">Literal text</span>
      <input value={block.text ?? ''} maxLength={300} placeholder="Text, spaces or punctuation" spellCheck={false}
        onChange={event => onChange({ ...block, text: event.target.value })} />
    </label> : <>
      <div className="grid grid-cols-2 gap-2">
        <label className="grid gap-1 text-sm">Prefix
          <input value={block.prefix ?? ''} maxLength={32} spellCheck={false}
            onChange={event => onChange({ ...block, prefix: event.target.value })} />
        </label>
        <label className="grid gap-1 text-sm">Suffix
          <input value={block.suffix ?? ''} maxLength={32} spellCheck={false}
            onChange={event => onChange({ ...block, suffix: event.target.value })} />
        </label>
      </div>
      {(block.field === 'numbering' || block.field === 'volume') && <NumberFormatInputs name="Volume"
        label={block.volumeLabel ?? ''} padding={block.volumePadding ?? 0}
        onLabel={volumeLabel => onChange({ ...block, volumeLabel })}
        onPadding={volumePadding => onChange({ ...block, volumePadding })} />}
      {(block.field === 'numbering' || block.field === 'chapter') && <NumberFormatInputs name="Chapter"
        label={block.chapterLabel ?? ''} padding={block.chapterPadding ?? 0}
        onLabel={chapterLabel => onChange({ ...block, chapterLabel })}
        onPadding={chapterPadding => onChange({ ...block, chapterPadding })} />}
    </>}
  </FormGroup>;
}

function NumberFormatInputs({ name, label, padding, onLabel, onPadding }: {
  name: string; label: string; padding: number; onLabel: (label: string) => void; onPadding: (padding: number) => void;
}) {
  return <div className="grid grid-cols-2 gap-2">
    <label className="grid gap-1 text-sm">{name} label
      <input value={label} maxLength={16} spellCheck={false} onChange={event => onLabel(event.target.value)} />
    </label>
    <label className="grid gap-1 text-sm">{name} digits
      <input type="number" value={padding || ''} placeholder="No padding" min={0} max={8} step={1}
        onChange={event => onPadding(Number(event.target.value))} />
    </label>
  </div>;
}
