import { Check, ListChecks, ListX, Minus } from 'lucide-react';
import { useCallback, useLayoutEffect, useRef, useState } from 'react';
import type { ChangeEvent, MouseEvent as ReactMouseEvent, ReactNode } from 'react';
import { Button } from './ui';

export function useInventorySelection(scope: string, eligibleIds: string[], persistent = false, retainOffPage = false) {
  const [stored, setStored] = useState<{ scope: string; ids: Set<string>; anchor?: string } | null>(null);
  if (stored && stored.scope !== scope) setStored(null);
  const enabled = persistent || stored?.scope === scope;
  const eligible = new Set(eligibleIds);
  const selected = new Set(stored?.scope === scope ? [...stored.ids].filter(id => retainOffPage || eligible.has(id)) : []);

  const update = useCallback((change: (ids: Set<string>) => void, anchor?: string) => {
    setStored(previous => {
      const current = previous?.scope === scope ? previous : undefined;
      const ids = new Set(current?.ids);
      change(ids);
      return { scope, ids, anchor: ids.size ? anchor ?? current?.anchor : undefined };
    });
  }, [scope]);

  const toggle = useCallback((ids: string[]) => update(current => {
    if (ids.every(id => current.has(id))) ids.forEach(id => current.delete(id));
    else ids.forEach(id => current.add(id));
  }), [update]);

  const stop = useCallback(() => setStored(null), []);
  const toggleRow = useCallback((id: string, extend = false) => {
    setStored(previous => {
      const current = previous?.scope === scope ? previous : undefined;
      const ids = new Set(current?.ids);
      const range = extend ? selectionBetween(eligibleIds, current?.anchor, id, value => value) : undefined;
      if (range) range.forEach(value => ids.add(value));
      else if (!ids.delete(id)) ids.add(id);
      return { scope, ids, anchor: ids.size ? (range ? current?.anchor : id) : undefined };
    });
  }, [eligibleIds, scope]);

  return {
    enabled, selected,
    start: () => setStored({ scope, ids: new Set() }),
    clear: () => update(ids => ids.clear()),
    stop,
    select: (ids: string[]) => update(current => ids.forEach(id => current.add(id))),
    remove: (id: string) => { if (selected.has(id)) update(current => current.delete(id)); },
    toggleRow,
    toggle,
  };
}

export function selectionBetween<T>(rows: readonly T[], anchor: string | undefined, key: string, value: (row: T) => string) {
  if (anchor === undefined) return undefined;
  const first = rows.findIndex(row => value(row) === anchor);
  const last = rows.findIndex(row => value(row) === key);
  return first < 0 || last < 0 ? undefined : rows.slice(Math.min(first, last), Math.max(first, last) + 1);
}

export function preventShiftTextSelection(event: ReactMouseEvent) {
  if (event.shiftKey && event.button === 0) event.preventDefault();
}

export function selectionRangeRow(onRangeSelect: (() => void) | undefined) {
  if (!onRangeSelect) return {};
  function selectsRange(event: ReactMouseEvent) {
    return event.shiftKey && event.button === 0 && event.target instanceof Element &&
      !event.target.closest('a, button, input, label, select, textarea, [contenteditable]');
  }
  return {
    onMouseDown: (event: ReactMouseEvent) => { if (selectsRange(event)) event.preventDefault(); },
    onClick: (event: ReactMouseEvent) => {
      if (!selectsRange(event)) return;
      event.currentTarget.querySelector<HTMLInputElement>('input[type="checkbox"]')?.focus({ preventScroll: true });
      onRangeSelect();
    },
  };
}

export function SelectionCheckbox({ label, checked, onChange, disabled = false, showLabel = false,
  children, className, indicatorClassName, onRangeSelect }: {
  label: string; checked: boolean | 'mixed'; onChange: (event: ChangeEvent<HTMLInputElement>) => void; disabled?: boolean; showLabel?: boolean;
  children?: ReactNode; className?: string; indicatorClassName?: string;
  onRangeSelect?: () => void;
}) {
  const input = useRef<HTMLInputElement>(null);
  const Mark = checked === 'mixed' ? Minus : Check;
  useLayoutEffect(() => {
    if (input.current) input.current.indeterminate = checked === 'mixed';
  }, [checked]);

  // Keep the visually hidden input inside its own row's scroll container.
  return <label className={`relative shrink-0 has-enabled:cursor-pointer ${className ?? (showLabel ? 'flex min-h-11 w-fit items-center gap-2' : 'grid size-11 place-items-center')}`}
    onMouseDown={onRangeSelect ? preventShiftTextSelection : undefined}
    onClick={onRangeSelect && !disabled ? event => {
      if (!event.shiftKey || event.target === input.current) return;
      event.preventDefault();
      input.current?.focus({ preventScroll: true });
      onRangeSelect();
    } : undefined}>
    <input ref={input} className="peer sr-only" type="checkbox" aria-label={showLabel ? undefined : label} checked={checked === true}
      disabled={disabled} onKeyDown={onRangeSelect ? event => {
        if (event.key !== ' ' || !event.shiftKey) return;
        event.preventDefault();
        onRangeSelect();
      } : undefined} onChange={event => {
        if (onRangeSelect && event.nativeEvent instanceof MouseEvent && event.nativeEvent.shiftKey) onRangeSelect();
        else onChange(event);
      }} />
    <span aria-hidden="true" className={`size-5 shrink-0 rounded-full border border-control bg-field
      peer-checked:border-accent peer-checked:bg-accent peer-checked:text-accent-ink
      peer-indeterminate:border-accent peer-indeterminate:text-accent-readable peer-disabled:opacity-45
      peer-focus-visible:outline-2 peer-focus-visible:outline-offset-2 peer-focus-visible:outline-accent ${indicatorClassName ?? 'relative'}`}>
      {checked !== false && <Mark className="absolute inset-0 m-auto size-3.5" strokeWidth={3} />}
    </span>
    {showLabel && <span className="font-medium peer-disabled:opacity-45">{label}</span>}
    {children}
  </label>;
}

export function InventorySelectionControls({ selection, pageIds, disabled = false, children, keepMode = false }: {
  selection: ReturnType<typeof useInventorySelection>; pageIds: string[]; disabled?: boolean; children?: ReactNode; keepMode?: boolean;
}) {
  const ids = selection.selected;
  return <>
    <span role="status" className="text-sm text-muted tabular-nums">{ids.size.toLocaleString()} selected</span>
    {children}
    <Button icon={ListChecks} variant="ghost" className="size-11 px-0 py-0" aria-label="Select this page" title="Select this page"
      disabled={disabled || !pageIds.some(id => !ids.has(id))} onClick={() => selection.select(pageIds)} />
    <Button icon={ListX} variant="ghost" className="size-11 px-0 py-0" aria-label="Clear selection" title="Clear selection"
      disabled={disabled || !ids.size} onClick={keepMode ? selection.clear : selection.stop} />
  </>;
}
