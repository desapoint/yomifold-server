import { Check, ListChecks, ListX, Minus } from 'lucide-react';
import { useLayoutEffect, useRef, useState } from 'react';
import type { ChangeEvent, ReactNode } from 'react';
import { Button } from './ui';

export function useInventorySelection(scope: string, eligibleIds: string[], persistent = false, retainOffPage = false) {
  const [stored, setStored] = useState<{ scope: string; ids: Set<string> } | null>(null);
  if (stored && stored.scope !== scope) setStored(null);
  const enabled = persistent || stored?.scope === scope;
  const eligible = new Set(eligibleIds);
  const selected = new Set(stored?.scope === scope ? [...stored.ids].filter(id => retainOffPage || eligible.has(id)) : []);

  function update(change: (ids: Set<string>) => void) {
    setStored(previous => {
      const ids = new Set(previous?.scope === scope ? previous.ids : []);
      change(ids);
      return { scope, ids };
    });
  }

  return {
    enabled, selected,
    start: () => setStored({ scope, ids: new Set() }),
    clear: () => update(ids => ids.clear()),
    stop: () => setStored(null),
    select: (ids: string[]) => update(current => ids.forEach(id => current.add(id))),
    remove: (id: string) => { if (selected.has(id)) update(current => current.delete(id)); },
    toggle: (ids: string[]) => update(current => {
      if (ids.every(id => current.has(id))) ids.forEach(id => current.delete(id));
      else ids.forEach(id => current.add(id));
    }),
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
    onClick={onRangeSelect && !disabled ? event => {
      if (!event.shiftKey || event.target === input.current) return;
      event.preventDefault();
      input.current?.focus({ preventScroll: true });
      onRangeSelect();
    } : undefined}>
    <input ref={input} className="peer sr-only" type="checkbox" aria-label={showLabel ? undefined : label} checked={checked === true}
      disabled={disabled} onChange={event => {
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
