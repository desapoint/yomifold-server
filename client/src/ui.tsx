import { LoaderCircle, Search, X } from 'lucide-react';
import { Component, Suspense, createContext, useContext, useId, useLayoutEffect, useRef, useState } from 'react';
import type { LucideIcon } from 'lucide-react';
import type { ComponentProps, CSSProperties, MouseEvent, ReactNode } from 'react';
import { createPortal } from 'react-dom';
import type { ScanState } from './library';
import { WebLink } from './navigation';
import { ToastAnchor } from './Toast';

const buttonVariants = {
  primary: 'border-transparent bg-accent text-accent-ink not-disabled:hover:bg-accent-hover',
  secondary: 'border-control bg-transparent text-secondary not-disabled:hover:bg-nav-hover',
  ghost: 'border-transparent bg-transparent text-muted not-disabled:hover:bg-nav-hover not-disabled:hover:text-ink',
};

type ActionStyle = { variant?: keyof typeof buttonVariants; icon?: LucideIcon };

export function WorkspaceLoading({ children }: { children: ReactNode }) {
  return <div className="grid min-h-40 place-items-center p-4">
    <div role="status" className="surface flex items-center gap-3 rounded-xl px-5 py-3 text-sm text-ink">
      <LoaderCircle aria-hidden="true" className="size-5 shrink-0 text-accent-readable motion-safe:animate-spin" />
      {children}
    </div>
  </div>;
}

export class WorkspacePanel extends Component<{ loading: string; children: ReactNode }, { failed: boolean }> {
  state = { failed: false };

  static getDerivedStateFromError() { return { failed: true }; }

  render() {
    if (this.state.failed) return <div className="surface action-row p-4">
      <p role="alert" className="m-0">Could not open this view.</p>
      <Button variant="secondary" onClick={() => window.location.reload()}>Reload page</Button>
    </div>;
    return <Suspense fallback={<WorkspaceLoading>{this.props.loading}</WorkspaceLoading>}>{this.props.children}</Suspense>;
  }
}

const actionClass = 'inline-flex items-center gap-2 rounded-lg border text-sm leading-tight font-semibold no-underline transition-colors motion-reduce:transition-none';
const buttonSizes = {
  regular: 'min-h-11 px-3.5 py-2.5',
  compact: 'min-h-9 px-1.5 py-1',
  icon: 'size-9 shrink-0 p-0',
};

export function Button({ type = 'button', variant = 'primary', size = 'regular', align = 'center', icon: Icon,
  className = '', children, ...props }:
  ComponentProps<'button'> & ActionStyle & { size?: keyof typeof buttonSizes; align?: 'center' | 'start' }) {
  const alignment = align === 'start' ? 'justify-start' : 'justify-center';
  return (
    <button {...props} type={type}
      className={`${actionClass} ${alignment} ${buttonSizes[size]} ${buttonVariants[variant]} cursor-pointer disabled:cursor-default disabled:opacity-65 ${className}`}>
      {Icon && <Icon className="size-4 shrink-0" aria-hidden="true" />}
      {children}
    </button>
  );
}

export function ActionLink({ variant = 'primary', size = 'regular', icon: Icon, className = '', children, ...props }:
  ComponentProps<'a'> & ActionStyle & { size?: keyof typeof buttonSizes }) {
  return (
    <WebLink {...props} className={`${actionClass} justify-center ${buttonSizes[size]} ${buttonVariants[variant]} ${className}`}>
      {Icon && <Icon className="size-4 shrink-0" aria-hidden="true" />}
      {children}
    </WebLink>
  );
}

export function Brand({ compact = false }: { compact?: boolean }) {
  return (
    <span className="inline-flex min-w-0 items-center gap-2.5 text-sm leading-tight font-bold tracking-tight text-ink desktop:text-base">
      <img src="/yomifold.svg" width={36} height={36} alt="" className="size-9 shrink-0" />
      <span className={compact ? 'sr-only' : undefined}>Yomifold</span>
    </span>
  );
}

export function AuthLayout({ children }: { children: ReactNode }) {
  return (
    <main className="grid min-h-svh place-items-center px-4 py-[clamp(2rem,8vw,5rem)]">
      <div className="grid w-full max-w-xl gap-6">
        <header className="flex justify-center"><Brand /></header>
        {children}
      </div>
    </main>
  );
}

export function PageHeader({ id, section, title, children }: { id: string; section: string; title: string; children?: ReactNode }) {
  return (
    <header className="grid gap-2 pb-2">
      <span className="text-xs font-semibold tracking-[.16em] text-accent-readable uppercase">{section}</span>
      <h1 id={id} className="m-0 text-[clamp(2rem,4vw,3.65rem)] leading-[1.05] font-bold tracking-[-.045em] wrap-anywhere">{title}</h1>
      {children}
    </header>
  );
}

export function SectionHeader({ id, title }: { id?: string; title: string }) {
  return <h2 id={id} className="m-0 text-lg font-semibold tracking-tight">{title}</h2>;
}

export function ProgressBar({ variant = 'solid', animated = false, className = '', ...props }:
  ComponentProps<'progress'> & { variant?: 'solid' | 'striped'; animated?: boolean }) {
  return <progress {...props} className={`progress-bar ${variant === 'striped' ? 'progress-bar-striped' : ''} ${className}`}
    data-animated={animated} />;
}

export function RangeSlider({ min, max, value, className = '', style, ...props }:
  Omit<ComponentProps<'input'>, 'type' | 'min' | 'max' | 'value'> & { min: number; max: number; value: number }) {
  const fill = max > min ? 100 * (value - min) / (max - min) : 0;
  return <input {...props} type="range" min={min} max={max} value={value}
    className={`range-slider m-0 h-11 min-w-0 cursor-pointer rounded-md disabled:cursor-default disabled:opacity-60 ${className}`}
    style={{ ...style, '--range-fill': `${fill}%` } as CSSProperties} />;
}

export function StickyActionBar({ label, children, trailing }: { label: string; children: ReactNode; trailing?: ReactNode }) {
  return <div role="group" aria-label={label}
    className="surface sticky top-[env(safe-area-inset-top)] z-10 flex flex-wrap items-center justify-between gap-2 p-2 shadow-sm">
    <div className="action-row">{children}</div>
    {trailing && <div className="action-row ms-auto justify-end">{trailing}</div>}
  </div>;
}

export function FormGroup({ label, children, className = '', contentClassName = '', ...props }:
  ComponentProps<'fieldset'> & { label: string; contentClassName?: string }) {
  return <fieldset {...props} className={`m-0 min-w-0 rounded-xl border border-line bg-inset p-3.5 ${className}`}>
    <legend className="sr-only">{label}</legend>
    <p aria-hidden="true" className="m-0 text-sm leading-snug font-semibold text-ink wrap-anywhere">{label}</p>
    <div className={`mt-2.5 grid min-w-0 gap-2.5 ${contentClassName}`}>{children}</div>
  </fieldset>;
}

export const ModalPortalContext = createContext<HTMLElement | null>(null);
const ModalFooterContext = createContext<HTMLElement | null>(null);

export function ModalFooter({ children }: { children: ReactNode }) {
  const footer = useContext(ModalFooterContext);
  return footer ? createPortal(children, footer) : null;
}

export function Modal({ title, onClose, children, className = '', headerClassName = '', bodyClassName = '', wide = false,
  dismissOnBackdrop = false, scrollBody = true }: {
  title: string; onClose: () => void; children: ReactNode; className?: string; headerClassName?: string; bodyClassName?: string;
  wide?: boolean; dismissOnBackdrop?: boolean; scrollBody?: boolean;
}) {
  const id = useId();
  const dialog = useRef<HTMLDialogElement>(null);
  const pointerStartedOutside = useRef(false);
  const [portal, setPortal] = useState<HTMLElement | null>(null);
  const [footer, setFooter] = useState<HTMLElement | null>(null);

  useLayoutEffect(() => {
    const element = dialog.current;
    const previous = document.activeElement;
    element?.showModal();
    return () => {
      element?.close();
      if (previous instanceof HTMLElement && previous.isConnected) previous.focus({ preventScroll: true });
    };
  }, []);

  function isBackdrop(event: MouseEvent<HTMLDialogElement>) {
    if (event.target !== event.currentTarget) return false;
    const { left, right, top, bottom } = event.currentTarget.getBoundingClientRect();
    return event.clientX < left || event.clientX >= right || event.clientY < top || event.clientY >= bottom;
  }

  return <dialog ref={dialog} aria-labelledby={id}
    onPointerDown={dismissOnBackdrop ? event => { pointerStartedOutside.current = isBackdrop(event); } : undefined}
    onClick={dismissOnBackdrop ? event => {
      if (pointerStartedOutside.current && isBackdrop(event)) onClose();
      pointerStartedOutside.current = false;
    } : undefined}
    onCancel={event => {
      event.preventDefault();
      event.stopPropagation();
      onClose();
    }}
    className={`m-auto ${wide ? 'w-[min(64rem,calc(100%-2rem))]' : 'w-[min(36rem,calc(100%-2rem))]'}
      max-h-[calc(100dvh-2rem)] grid-rows-[auto_minmax(0,1fr)_auto] overflow-clip rounded-xl
      border border-line bg-panel p-0 text-ink backdrop:bg-scrim/70 open:grid ${className}`}>
    <header className="min-w-0 px-4 pt-4 pb-2 sm:px-5 sm:pt-5">
      <div className={`flex items-center justify-between gap-3 wrap-anywhere ${headerClassName}`}>
        <SectionHeader id={id} title={title} />
        <Button variant="ghost" icon={X} className="shrink-0" aria-label="Close dialog" onClick={onClose} autoFocus />
      </div>
    </header>
    <div className={`relative min-h-0 min-w-0 overscroll-contain px-4 pt-2 pb-4 sm:px-5 sm:pb-5
      ${scrollBody ? 'overflow-y-auto' : 'overflow-clip'} ${bodyClassName}`}>
      <ModalPortalContext.Provider value={portal}>
        <ModalFooterContext.Provider value={footer}>{children}</ModalFooterContext.Provider>
      </ModalPortalContext.Provider>
    </div>
    <footer ref={setFooter} className="action-row min-w-0 justify-end border-t border-line px-4 py-3 empty:hidden sm:px-5" />
    <div className="absolute size-0">
      <div ref={setPortal} />
      <ToastAnchor />
    </div>
  </dialog>;
}

export function SegmentedControl<Value extends string>({ label, value, options, onChange, compactOnNarrowScreens = false, disabled }: {
  label: string;
  value: Value;
  options: readonly { value: Value; label: string; disabled?: boolean }[];
  onChange: (value: Value) => void;
  compactOnNarrowScreens?: boolean;
  disabled?: boolean;
}) {
  const padding = compactOnNarrowScreens ? 'min-w-11 px-1.5 min-[360px]:px-3' : 'px-3';
  return (
    <div role="group" aria-label={label} className="inline-flex w-fit flex-wrap gap-1 rounded-xl border border-line bg-field p-1">
      {options.map(option => (
        <button key={option.value} type="button" aria-pressed={value === option.value} disabled={disabled || option.disabled}
          className={`min-h-11 cursor-pointer rounded-lg border border-transparent bg-transparent
            text-sm font-semibold text-muted enabled:hover:bg-nav-hover disabled:cursor-default disabled:opacity-60
            aria-pressed:border-nav-line aria-pressed:bg-nav-active
            aria-pressed:text-ink ${padding}`}
          onClick={() => onChange(option.value)}>{option.label}</button>
      ))}
    </div>
  );
}

const statusStyles = {
  idle: { label: 'Ready', style: 'text-muted' },
  queued: { label: 'Queued', style: 'text-accent-readable' },
  scanning: { label: 'Scanning', style: 'text-accent-readable' },
  paused: { label: 'Paused', style: 'text-warning' },
  stopped: { label: 'Stopped', style: 'text-muted' },
  complete: { label: 'Indexed', style: 'text-positive' },
  unavailable: { label: 'Unavailable', style: 'text-warning' },
  incomplete: { label: 'Incomplete', style: 'text-warning' },
  emptyReview: { label: 'Needs review', style: 'text-warning' },
  interrupted: { label: 'Interrupted', style: 'text-warning' },
} satisfies Record<ScanState, { label: string; style: string }>;

export function ScanBadge({ state }: { state: ScanState }) {
  const { label, style } = statusStyles[state];
  return <span className={`inline-flex items-center gap-1.5 text-sm font-medium ${style}`}>
    <span className="size-1.5 shrink-0 rounded-full bg-current" aria-hidden="true" />{label}
  </span>;
}

export function SearchField({ className = '', ...props }: Omit<ComponentProps<'input'>, 'type'>) {
  return (
    <div className={`relative min-w-0 ${className}`}>
      <Search className="pointer-events-none absolute start-3 top-1/2 size-4 -translate-y-1/2 text-muted" aria-hidden="true" />
      <input {...props} type="search" className="w-full ps-9" />
    </div>
  );
}
