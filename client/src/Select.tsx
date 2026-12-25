import * as SelectPrimitive from '@radix-ui/react-select';
import { Check, ChevronDown } from 'lucide-react';
import type { LucideIcon } from 'lucide-react';
import { useContext, useId, useRef, useState } from 'react';
import type { KeyboardEvent } from 'react';
import { ModalPortalContext } from './ui';

export type SelectOption<Value extends string> = {
  value: Value;
  label: string;
  icon?: LucideIcon;
  labelDetail?: string;
  description?: string;
};

export function Select<Value extends string>({ label, value, options, onChange, disabled, hideLabel = false, iconOnly = false, emptyLabel, placeholder, showOptionCount = false, onOpenChange, iconPlacement = 'start', className = '', deferOptions = false }: {
  label: string;
  value: Value;
  options: readonly SelectOption<Value>[];
  onChange: (value: Value) => void;
  disabled?: boolean;
  hideLabel?: boolean;
  iconOnly?: boolean;
  emptyLabel?: string;
  placeholder?: string;
  showOptionCount?: boolean;
  onOpenChange?: (open: boolean) => void;
  iconPlacement?: 'start' | 'end';
  className?: string;
  deferOptions?: boolean;
}) {
  const id = useId();
  const portal = useContext(ModalPortalContext);
  const count = showOptionCount ? options.length : 0;
  const [open, setOpen] = useState(false);
  const typeahead = useRef({ text: '', at: 0 });
  // Radix retains a closed select's items in a detached fragment. Large
  // editable tables only need their selected option until the menu opens.
  // Preserve the selected ItemText and closed-trigger keyboard typeahead.
  const visibleOptions = deferOptions && !open ? options.filter(option => option.value === value) : options;
  function closedTypeahead(event: KeyboardEvent<HTMLButtonElement>) {
    if (!deferOptions || open || event.key.length !== 1 || event.key === ' ' ||
        event.altKey || event.ctrlKey || event.metaKey) return;
    event.preventDefault();
    const key = event.key.toLocaleLowerCase();
    const now = performance.now();
    const previous = now - typeahead.current.at < 1000 ? typeahead.current.text : '';
    const repeated = previous.length > 0 && [...previous].every(char => char === key);
    const query = repeated ? key : previous + key;
    typeahead.current = { text: query, at: now };
    const index = options.findIndex(option => option.value === value);
    const ordered = query.length === 1 && index >= 0
      ? [...options.slice(index + 1), ...options.slice(0, index + 1)] : options;
    const match = ordered.find(option => option.label.toLocaleLowerCase().startsWith(query));
    if (match) onChange(match.value);
  }

  return (
    <div className={`grid min-w-0 gap-1.5 select-none ${iconOnly ? 'w-11 shrink-0' : ''} ${className}`}>
      <label htmlFor={id} className={hideLabel || iconOnly ? 'sr-only' : undefined}>{label}</label>
      <SelectPrimitive.Root value={value} disabled={disabled} open={deferOptions ? open : undefined}
        onOpenChange={next => { if (deferOptions) setOpen(next); onOpenChange?.(next); }} onValueChange={value => {
        const option = options.find(option => option.value === value);
        if (option) onChange(option.value);
      }}>
        <SelectPrimitive.Trigger id={id} onKeyDown={closedTypeahead}
          aria-describedby={count ? id + '-choices' : undefined}
          className={`select-trigger group relative flex w-full items-center gap-2 text-start enabled:cursor-pointer
            enabled:hover:border-accent disabled:opacity-65 [&>span:first-child]:truncate [&_.select-option-label]:truncate
            ${iconOnly ? 'justify-center px-0' : 'justify-between'}`}>
          {!iconOnly && <SelectPrimitive.Value placeholder={placeholder} />}
          <SelectPrimitive.Icon asChild>
            <ChevronDown className="size-4 shrink-0 text-muted group-data-[state=open]:rotate-180" aria-hidden="true" />
          </SelectPrimitive.Icon>
          {count > 0 && <span aria-hidden="true" className="pointer-events-none absolute -end-1 -top-1 flex h-4 min-w-4 items-center
            justify-center rounded-full bg-accent px-1 text-[10px] font-bold leading-none text-accent-ink ring-1 ring-panel">
            {count}
          </span>}
        </SelectPrimitive.Trigger>
        {count > 0 && <span className="sr-only" id={id + '-choices'}>{count} available {count === 1 ? 'choice' : 'choices'}</span>}
        <SelectPrimitive.Portal container={portal ?? undefined}>
          <SelectPrimitive.Content position="popper" sideOffset={7} align={iconOnly ? 'end' : 'start'} collisionPadding={12}
            className={`select-list z-30 max-w-[var(--radix-select-content-available-width)] overflow-hidden rounded-xl
              border border-control bg-elevated text-ink shadow-lg select-none
              ${iconOnly ? 'w-56' : 'w-[var(--radix-select-trigger-width)]'}`}>
            <SelectPrimitive.Viewport className={`select-viewport p-1.5 ${iconOnly ? '[&>[role=option]+[role=option]]:mt-1.5' : ''}`}>
              {!options.length && emptyLabel && <p role="status" className="m-0 px-2.5 py-2 text-sm text-muted">{emptyLabel}</p>}
              {visibleOptions.map(option => (
                <SelectPrimitive.Item key={option.value} value={option.value} textValue={option.label}
                  className={`relative grid min-h-9 cursor-pointer content-center rounded-md py-2 text-sm leading-tight wrap-anywhere
                    outline-none data-[highlighted]:bg-nav-hover data-[state=checked]:bg-nav-active data-[state=checked]:text-accent-readable
                    ${iconOnly ? 'gap-1 border border-line bg-inset px-2.5 font-semibold text-ink data-[highlighted]:border-control' : 'pe-2 ps-8'}`}>
                  <SelectPrimitive.ItemIndicator className="absolute start-2.5 top-1/2 -translate-y-1/2">
                    <Check className="size-4 text-accent-readable" aria-hidden="true" />
                  </SelectPrimitive.ItemIndicator>
                  <SelectPrimitive.ItemText>
                    {option.icon || option.labelDetail ? <span className="flex min-w-0 items-center gap-2">
                      {option.icon && <option.icon className={`size-4 shrink-0 text-muted ${iconPlacement === 'end' ? 'order-last' : ''}`} aria-hidden="true" />}
                      <span className="select-option-label min-w-0 flex-1">
                        {option.label}{option.labelDetail && <span className="sr-only">, {option.labelDetail}</span>}
                      </span>
                    </span> : option.label}
                  </SelectPrimitive.ItemText>
                  {option.description && <span className={`text-xs font-normal text-muted ${iconOnly ? 'line-clamp-2' : ''}`}>{option.description}</span>}
                </SelectPrimitive.Item>
              ))}
            </SelectPrimitive.Viewport>
          </SelectPrimitive.Content>
        </SelectPrimitive.Portal>
      </SelectPrimitive.Root>
    </div>
  );
}
