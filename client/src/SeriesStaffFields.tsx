import { ChevronLeft, ChevronRight, ChevronsLeft, ChevronsRight, Pencil, Plus, Trash2 } from 'lucide-react';
import { memo, useId, useLayoutEffect, useRef, useState } from 'react';
import { Select } from './Select';
import { providerLabel } from './providerPresentation';
import { Button } from './ui';

export type OriginLink = { source: string; reference?: string | null };
export type CreditOrigin = { source: string; observedAt?: string; reference?: string;
  sources?: OriginLink[]; items?: { value: string; sources: OriginLink[] }[] };
export type StaffCredit = { name: string; role: string | null; origin: CreditOrigin };
export type StaffDraft = StaffCredit & { id: number; custom?: boolean };
export type StaffValidationTarget = { id: number; request: number };

export function invalidStaffCredit(row: StaffDraft): boolean {
  return !row.name.trim() || (row.custom === true && !row.role?.trim());
}

const staffPageSize = 12;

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
  validationTarget?: StaffValidationTarget;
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
      <Select label={`Staff job ${number}`} hideLabel value={selected} options={options} disabled={disabled} deferOptions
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
  rows, disabled, onChange, onAdd, onRemove, editOnDemand = false, validationTarget,
}: StaffFieldsProps) {
  const id = useId();
  const [editing, setEditing] = useState(false);
  const firstInvalid = rows.findIndex(invalidStaffCredit);
  const [page, setPage] = useState(() => Math.max(0, Math.floor(firstInvalid / staffPageSize)));
  const editor = useRef<HTMLDivElement>(null);
  const targetedIndex = validationTarget ? rows.findIndex(row => row.id === validationTarget.id) : -1;
  const pageCount = Math.max(1, Math.ceil(rows.length / staffPageSize));
  const visiblePage = Math.min(page, pageCount - 1);
  const start = visiblePage * staffPageSize;
  const shown = rows.slice(start, start + staffPageSize);
  // Keep the entire draft, including provenance, in parent state. Large lists
  // mount only one page (and only those role dropdowns), not hundreds of
  // detached Radix option trees and listeners. Small Library lists retain the
  // familiar inline editor; Import retains its edit-on-demand behavior.
  const showEditor = (!editOnDemand && rows.length <= staffPageSize) || editing || firstInvalid >= 0;

  useLayoutEffect(() => {
    if (editing) editor.current?.querySelector<HTMLElement>('input, button')?.focus({ preventScroll: true });
  }, [editing]);

  useLayoutEffect(() => {
    if (targetedIndex < 0 || !validationTarget) return;
    setEditing(true);
    setPage(Math.floor(targetedIndex / staffPageSize));
  }, [validationTarget?.request, targetedIndex]);

  useLayoutEffect(() => {
    if (targetedIndex < start || targetedIndex >= start + shown.length || !validationTarget) return;
    const row = rows[targetedIndex];
    if (!row || !invalidStaffCredit(row)) return;
    const target = !row.name.trim() ? document.getElementById(`${id}-${row.id}`)
      : editor.current?.querySelector<HTMLElement>(`[aria-label="Custom staff job ${targetedIndex + 1}"]`);
    target?.focus();
  }, [validationTarget?.request, targetedIndex, start, shown.length, id]);

  function changePage(next: number) {
    setEditing(true);
    setPage(Math.max(0, Math.min(next, pageCount - 1)));
  }

  function addCredit() {
    // Force the newly appended blank row into view, even across a page boundary.
    setEditing(true);
    setPage(Math.floor(rows.length / staffPageSize));
    onAdd();
  }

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
      {shown.map((row, index) => <StaffCreditRow key={row.id} row={row} nameId={`${id}-${row.id}`} number={start + index + 1}
        disabled={disabled} onChange={onChange} onRemove={onRemove} />)}
      {pageCount > 1 && <nav aria-label="Staff credit pages" className="flex flex-wrap items-center justify-between gap-2">
        <span className="text-sm text-muted" aria-live="polite">Credits {start + 1}–{start + shown.length} of {rows.length}</span>
        <div className="flex items-center gap-1">
          <Button type="button" variant="secondary" size="icon" icon={ChevronsLeft} aria-label="First staff page" disabled={visiblePage === 0} onClick={() => changePage(0)} />
          <Button type="button" variant="secondary" size="icon" icon={ChevronLeft} aria-label="Previous staff page" disabled={visiblePage === 0} onClick={() => changePage(visiblePage - 1)} />
          <Button type="button" variant="secondary" size="icon" icon={ChevronRight} aria-label="Next staff page" disabled={visiblePage === pageCount - 1} onClick={() => changePage(visiblePage + 1)} />
          <Button type="button" variant="secondary" size="icon" icon={ChevronsRight} aria-label="Last staff page" disabled={visiblePage === pageCount - 1} onClick={() => changePage(pageCount - 1)} />
        </div>
      </nav>}
      <Button type="button" variant="secondary" size="compact" icon={Plus} disabled={disabled || rows.length >= 200} onClick={addCredit}>Add staff credit</Button>
    </div>}
  </fieldset>;
});
