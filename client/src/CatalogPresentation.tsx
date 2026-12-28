import type { ReactNode, MouseEventHandler } from 'react';
import { ChevronLeft, ChevronRight } from 'lucide-react';
import { CoverDensity, defaultCoverColumns } from './LibraryCoverSettings';
import { WebLink } from './navigation';
import { Button, PageHeader, SearchField, SectionHeader, SegmentedControl } from './ui';

export function CatalogShell({ section, title, actions, children }: {
  section: string; title: string; actions?: ReactNode; children: ReactNode;
}) {
  return <section className="workspace-page" aria-labelledby="catalog-heading">
    <PageHeader id="catalog-heading" section={section} title={title}>{actions}</PageHeader>
    {children}
  </section>;
}

export function SeriesHero({ cover, section, title, children }: {
  cover: ReactNode; section: string; title: string; children: ReactNode;
}) {
  return <div className="surface grid min-w-0 gap-4 bg-linear-to-br from-nav-active/45 to-panel p-4 sm:grid-cols-[auto_minmax(0,1fr)] sm:items-center sm:gap-6 sm:p-6">
    {cover}
    <div className="grid min-w-0 gap-3">
      <PageHeader id="series-heading" section={section} title={title} />
      {children}
    </div>
  </div>;
}

export function CatalogSearch({ files, value, onChange, maxLength = 160 }: {
  files?: boolean; value: string; onChange: (value: string) => void; maxLength?: number;
}) {
  const label = files ? 'Search files' : 'Search series';
  return <SearchField className="flex-[1_1_13rem]" placeholder={label} aria-label={label}
    maxLength={maxLength} value={value} onChange={event => onChange(event.target.value)} />;
}

export function CatalogMessage({ loading, children }: { loading?: boolean; children: ReactNode }) {
  return <p role={loading ? 'status' : undefined}>{children}</p>;
}

export function SeriesGrid({ coverColumns = defaultCoverColumns, children }: { coverColumns?: number; children: ReactNode }) {
  const gridTemplateColumns = coverColumns === defaultCoverColumns ? undefined :
    `repeat(auto-fill, minmax(min(100%, max(5.5rem, calc((100% + var(--cover-gap)) / ${coverColumns} - var(--cover-gap) - .01px))), 1fr))`;
  return (
    <ul className="m-0 grid list-none grid-cols-[repeat(auto-fill,minmax(min(100%,8rem),1fr))] gap-(--cover-gap) p-0
      [--cover-gap:1rem] sm:[--cover-gap:1.25rem]" role="list" aria-label="Series covers" style={{ gridTemplateColumns }}>
      {children}
    </ul>
  );
}

export const coverCardStyle = 'relative appearance-none bg-transparent grid h-full content-start gap-1 rounded-xl border border-transparent p-1 text-ink no-underline hover:border-line hover:bg-panel';

export function CoverCard({ cover, title, summary }: { cover: ReactNode; title: string; summary: ReactNode }) {
  return <>
    {cover}
    <span className="line-clamp-2 min-h-10 px-1 pt-1 text-sm font-semibold wrap-anywhere" title={title}>{title}</span>
    <span className="px-1 pb-1 text-xs text-muted">{summary}</span>
  </>;
}

export function SeriesList({ intake, children }: { intake?: boolean; children: ReactNode }) {
  return <ul className={`m-0 grid min-w-0 list-none gap-2 p-0 ${intake ? 'intake-series-list' : ''}`} role="list" aria-label="Series groups">{children}</ul>;
}

export function CatalogRow({ cover, title, summary, href, onOpen }: {
  cover: ReactNode; title: string; summary: ReactNode;
} & ({ href: string; onOpen?: never } | { href?: never; onOpen: MouseEventHandler<HTMLButtonElement> })) {
  const style = 'grid min-w-0 grid-cols-[minmax(0,1fr)_auto] items-center gap-2 rounded-xl text-ink no-underline after:absolute after:inset-0 after:rounded-xl sm:gap-3';
  const contents = <>
    <span className="min-w-0 wrap-anywhere">
      <span className="block font-semibold">{title}</span>
      <span className="block text-sm text-muted">{summary}</span>
    </span>
    <ChevronRight className="size-4 shrink-0 text-muted" aria-hidden="true" />
  </>;
  return <li className="surface relative grid min-w-0 grid-cols-[auto_minmax(0,1fr)] items-center gap-2 p-3 hover:bg-nav-hover sm:gap-3 sm:px-4">
    {cover}
    {onOpen ? <button type="button" aria-label={'View series ' + title} className={style + ' appearance-none bg-transparent cursor-pointer text-start'} onClick={onOpen}>{contents}</button>
      : <WebLink className={style} href={href}>{contents}</WebLink>}
  </li>;
}

export function PageStep({ next, disabled, onClick }: { next?: boolean; disabled: boolean; onClick: () => void }) {
  const label = next ? 'Next page' : 'Previous page';
  return <Button variant="secondary" size="compact" className="min-w-9" icon={next ? ChevronRight : ChevronLeft}
    aria-label={label} title={label} disabled={disabled} onClick={onClick} />;
}

export function InventoryHeading<T extends string>({ title, children, view, options, coverView, columns,
  onColumns, onSignedOut, onChange }: {
  title: string; children?: ReactNode; view: T; options: { value: T; label: string }[];
  coverView: boolean; columns: number; onColumns: (value: number) => void;
  onSignedOut: () => void; onChange: (view: T) => void;
}) {
  return <div className="flex flex-wrap items-center justify-between gap-3">
    <SectionHeader id="inventory-heading" title={title} />
    <div className="ms-auto flex max-w-full flex-wrap items-center justify-end gap-2">
      {children}
      {coverView && <CoverDensity columns={columns} visible={view === 'covers'}
        onChange={onColumns} onSignedOut={onSignedOut} />}
      <div className="shrink-0">
        <SegmentedControl label="Inventory view" value={view} options={options}
          compactOnNarrowScreens={coverView} onChange={onChange} />
      </div>
    </div>
  </div>;
}
