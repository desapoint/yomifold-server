import { Pencil, Plus, Trash2 } from 'lucide-react';
import { memo, useId, useLayoutEffect, useRef, useState } from 'react';
import { Select } from './Select';
import { providerLabel } from './providerPresentation';
import { Button } from './ui';

export type OriginLink = { source: string; reference?: string | null };
export type CreditOrigin = { source: string; observedAt?: string; reference?: string;
  sources?: OriginLink[]; items?: { value: string; sources: OriginLink[] }[] };
export type StaffCredit = { name: string; role: string | null; origin: CreditOrigin };
export type StaffDraft = StaffCredit & { id: number; custom?: boolean };

export function creditSourceName(source: string) {
  return providerLabel(source);
}

const noJob = '__no_job__';
const customJob = '__custom_job__';
const roles = [
  'Story & Art', 'Story', 'Art', 'Original Story', 'Original Creator', 'Illustration', 'Character Design',
  'Cover Illustration', 'Assistant', 'Coloring', 'Editing', 'Translator', 'Translation', 'Lettering', 'Proofreading',
  'Design', 'Planning', 'Composition', 'Script', 'Publisher',
];
const roleOptions = [{ value: noJob, label: 'Unspecified job' }, ...roles.map(role => ({ value: role, label: role }))];
const customOption = { value: customJob, label: 'Custom job…' };
const standardOptions = [...roleOptions, customOption];
const manual = { source: 'manual' };

type StaffFieldsProps = {
  rows: StaffDraft[]; disabled: boolean;
  onChange: (row: StaffDraft) => void; onAdd: () => void; onRemove: (id: number) => void;
  editOnDemand?: boolean;
};

const StaffCreditRow = memo(function StaffCreditRow({ row, nameId, number, disabled, onChange, onRemove }:
  Pick<StaffFieldsProps, 'disabled' | 'onChange' | 'onRemove'> & { row: StaffDraft; nameId: string; number: number }) {
  const selected = row.custom ? customJob : row.role || noJob;
  const options = row.role && !roles.includes(row.role) && !row.custom
    ? [...roleOptions, { value: row.role, label: row.role }, customOption] : standardOptions;
  return <div className="grid min-w-0 grid-cols-[minmax(0,1fr)_minmax(0,1fr)_2rem] items-start gap-2
    sm:grid-cols-[minmax(0,1.2fr)_minmax(0,1fr)_6rem_2rem]">
    <label htmlFor={nameId} className="sr-only">Staff name {number}</label>
    <input id={nameId} required maxLength={300} value={row.name} placeholder="Name"
      onChange={event => onChange({ ...row, name: event.target.value, origin: manual })} />
    <div className="grid min-w-0 gap-2">
      <Select label={`Staff job ${number}`} hideLabel value={selected} options={options} disabled={disabled}
        onChange={value => onChange({ ...row, role: value === noJob || value === customJob ? null : value,
          custom: value === customJob, origin: manual })} />
      {row.custom && <input aria-label={`Custom staff job ${number}`} required maxLength={100} value={row.role ?? ''}
        onChange={event => onChange({ ...row, role: event.target.value, origin: manual })} />}
    </div>
    <span className="col-span-2 row-start-2 text-xs text-muted wrap-anywhere sm:col-span-1 sm:col-start-3 sm:row-start-1 sm:self-center"
      title={row.origin.observedAt ? new Date(row.origin.observedAt).toLocaleString() : undefined}>{creditSourceName(row.origin.source)}</span>
    <Button variant="ghost" size="icon" icon={Trash2} className="col-start-3 row-start-1 self-center sm:col-start-4"
      aria-label={`Remove staff credit ${number}`} title="Remove staff credit" onClick={() => onRemove(row.id)} disabled={disabled} />
  </div>;
});

export const SeriesStaffFields = memo(function SeriesStaffFields({
  rows, disabled, onChange, onAdd, onRemove, editOnDemand = false,
}: StaffFieldsProps) {
  const id = useId();
  const [editing, setEditing] = useState(false);
  const editor = useRef<HTMLDivElement>(null);
  // A saved draft can contain an incomplete row. Keep its required inputs accessible.
  const showEditor = !editOnDemand || editing || rows.some(row => !row.name || (row.custom && !row.role));
  useLayoutEffect(() => {
    if (editing) editor.current?.querySelector<HTMLElement>('input, button')?.focus({ preventScroll: true });
  }, [editing]);

  return <fieldset className="m-0 min-w-0 rounded-lg border border-line px-3 pb-3" disabled={disabled}>
    <legend className="px-1 font-semibold">Staff credits</legend>
    {!showEditor ? <div className="flex flex-wrap items-center justify-between gap-2 pt-1">
      <span className="text-sm text-muted">{rows.length
        ? `${rows.length.toLocaleString()} ${rows.length === 1 ? 'credit' : 'credits'}`
        : 'No staff credits'}</span>
      <Button type="button" variant="secondary" size="compact" icon={Pencil} onClick={() => setEditing(true)}>
        Edit staff credits
      </Button>
    </div> : <div ref={editor} className="grid gap-2 pt-1">
      {rows.length > 0 && <div className="hidden gap-2 text-xs font-semibold text-muted sm:grid sm:grid-cols-[minmax(0,1.2fr)_minmax(0,1fr)_6rem_2rem]">
        <span>Name</span><span>Job</span><span>Source</span>
      </div>}
      {rows.map((row, index) => <StaffCreditRow key={row.id} row={row} nameId={`${id}-${row.id}`} number={index + 1}
        disabled={disabled} onChange={onChange} onRemove={onRemove} />)}
      <Button variant="secondary" size="compact" icon={Plus} disabled={disabled || rows.length >= 200} onClick={onAdd}>Add staff credit</Button>
    </div>}
  </fieldset>;
});
