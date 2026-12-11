import { ArrowUpRight, BookOpen, ChevronDown, ChevronUp, FolderCog, Library } from 'lucide-react';
import { useEffect, useId, useState } from 'react';
import type { ReactNode } from 'react';
import { seriesHref, seriesReaderHref } from './library';
import type { LibraryRoot } from './library';
import { SeriesCoverPreview } from './SeriesCover';
import { ActionLink, Button, ProgressBar, ScanBadge, SectionHeader } from './ui';
import { WebLink } from './navigation';

type SeriesCard = { title: string; rootId: string; seriesKey: string; hasCover: boolean };
type Resume = SeriesCard & { contentId: string; lastScannedAt: string | null; pageIndex: number; pageCount: number;
  fileId?: string; atEnding?: boolean; mapping?: { chapter?: string; volume?: string; release?: string; node?: string } };
type RecentlyAdded = SeriesCard & { coverSeriesKey: string | null; coverRevision: string | null; addedAt: string };

const collapsedCount = 4;

function OverviewShelf({ title, children }: {
  title: string; children: ReactNode[];
}) {
  const [expanded, setExpanded] = useState(false);
  const heading = useId();
  const list = useId();
  return <section className="surface grid gap-4 p-4 sm:p-5" aria-labelledby={heading}>
    <div className="flex flex-wrap items-center justify-between gap-2">
      <SectionHeader id={heading} title={title} />
      {children.length > collapsedCount && <Button variant="secondary" size="compact" icon={expanded ? ChevronUp : ChevronDown}
        aria-expanded={expanded} aria-controls={list} onClick={() => setExpanded(value => !value)}>
        {expanded ? 'Show fewer' : 'Show more'}
      </Button>}
    </div>
    <ul id={list} className="m-0 grid list-none gap-3 p-0 sm:grid-cols-2 2xl:grid-cols-4" role="list">
      {expanded ? children : children.slice(0, collapsedCount)}
    </ul>
  </section>;
}

function OverviewCard({ series, coverKey, revision, linkSeries = false, children }: {
  series: SeriesCard; coverKey?: string | null; revision: string; linkSeries?: boolean; children: ReactNode;
}) {
  return <li className={`flex min-w-0 items-center gap-3 rounded-lg border border-line bg-inset p-3
    ${linkSeries ? 'relative isolate hover:border-control' : ''}`}>
    <div className={`shrink-0 ${linkSeries ? 'relative z-10' : ''}`}>
      <SeriesCoverPreview title={series.title} available={series.hasCover} seriesKey={coverKey ?? series.seriesKey} rootId={series.rootId}
        revision={revision} className="h-24 w-16 shrink-0 rounded-md" />
    </div>
    <div className="grid min-w-0 flex-1 gap-1.5">
      {linkSeries ? <WebLink href={seriesHref(series.rootId, series.seriesKey)} title={series.title}
        className="font-semibold text-ink no-underline before:absolute before:inset-0 before:rounded-lg
          focus-visible:outline-none focus-visible:before:outline-2 focus-visible:before:outline-accent-readable">
        <span className="line-clamp-2 wrap-anywhere">{series.title}</span>
      </WebLink> : <strong className="line-clamp-2 wrap-anywhere" title={series.title}>{series.title}</strong>}
      {children}
    </div>
  </li>;
}

function useOverviewList<T>(url: string, inventoryVersion: string, onSignedOut: () => void) {
  const [items, setItems] = useState<T[]>([]);
  useEffect(() => {
    const request = new AbortController();
    async function load() {
      const response = await fetch(url, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      const list = response.ok ? await response.json() as T[] : [];
      if (!request.signal.aborted) setItems(list);
    }
    void load().catch(() => { if (!request.signal.aborted) setItems([]); });
    return () => request.abort();
  }, [url, inventoryVersion, onSignedOut]);
  return items;
}

export function Overview({ roots, onSignedOut }: { roots: LibraryRoot[]; onSignedOut: () => void }) {
  const inventoryVersion = roots.map(root => `${root.id}:${root.lastScannedAt}`).join('|');
  const recentReads = useOverviewList<Resume>('/api/reader/recent', inventoryVersion, onSignedOut);
  const recentlyAdded = useOverviewList<RecentlyAdded>('/api/library/recently-added', inventoryVersion, onSignedOut);
  const coverRevisions = new Map(roots.map(root => [root.id, root.lastScannedAt ?? '']));
  const scanned = roots.filter(root => root.lastScannedAt !== null);
  const indexed = roots.reduce((total, root) => total + root.fileCount, 0);
  const review = roots.filter(root => ['unavailable', 'incomplete', 'emptyReview', 'interrupted'].includes(root.state));
  const hasLibrary = roots.some(root => root.kind !== 'import');
  const activity = [...roots].sort((first, second) => (second.lastScannedAt ?? '').localeCompare(first.lastScannedAt ?? ''));

  return (
    <>
      {recentReads.length > 0 && <OverviewShelf title="Continue reading">
        {recentReads.map(read => <OverviewCard key={read.contentId} series={read} linkSeries revision={read.lastScannedAt ?? ''}>
          {read.atEnding ? <p className="m-0 text-sm text-muted">{read.mapping ? 'Ready to continue' : 'Gap before the next file'}</p> : <div className="grid gap-1 text-sm text-muted">
            <span>Page {read.pageIndex + 1} of {read.pageCount}</span>
            <ProgressBar aria-label="Reading position" value={read.pageIndex + 1} max={read.pageCount} />
          </div>}
          <ActionLink size="compact" className="relative z-10 justify-self-start" icon={BookOpen}
            href={seriesReaderHref(read.contentId, read.rootId, read.seriesKey, false,
              { ...read.mapping, fileId: read.fileId, atEnding: read.atEnding })}>Resume reading</ActionLink>
        </OverviewCard>)}
      </OverviewShelf>}
      {recentlyAdded.length > 0 && <OverviewShelf title="Recently added">
        {recentlyAdded.map(series => <OverviewCard key={`${series.rootId}/${series.seriesKey}`} series={series}
          coverKey={series.coverSeriesKey} revision={series.coverRevision ?? coverRevisions.get(series.rootId) ?? ''}>
          <time className="text-sm text-muted" dateTime={series.addedAt}>{new Date(series.addedAt).toLocaleDateString()}</time>
          <ActionLink size="compact" className="justify-self-start" variant="secondary"
            href={seriesHref(series.rootId, series.seriesKey)}>Open series</ActionLink>
        </OverviewCard>)}
      </OverviewShelf>}
      <section className="surface grid gap-5 rounded-2xl p-[clamp(1rem,3vw,2rem)]" aria-labelledby="collection-heading">
        <SectionHeader id="collection-heading" title="Collection at a glance" />
        <dl className="m-0 grid grid-cols-3 gap-3 border-y border-line py-4">
          {[
            { label: 'Folders', value: roots.length },
            { label: 'Indexed files', value: indexed },
            { label: 'Need review', value: review.length },
          ].map(item => (
            <div key={item.label} className="flex min-w-0 flex-col-reverse gap-1">
              <dt className="text-sm text-muted">{item.label}</dt>
              <dd className="m-0 text-2xl font-bold tracking-tight sm:text-4xl">{item.value.toLocaleString()}</dd>
            </div>
          ))}
        </dl>
        <div className="action-row">
          {hasLibrary && <ActionLink icon={Library} href="/library">Open library</ActionLink>}
          <ActionLink variant={roots.length ? 'secondary' : 'primary'} icon={FolderCog} href="/settings">
            {roots.length ? 'Manage folders' : 'Add a library folder'}
          </ActionLink>
        </div>
      </section>
      <section className="grid gap-3" aria-labelledby="scan-activity-heading">
        <SectionHeader id="scan-activity-heading" title="Folder activity" />
        {roots.length === 0 ? <p className="m-0 text-muted">Folder status appears after you add a folder.</p> : (
          <ul className="surface m-0 list-none divide-y divide-line p-0" role="list">
            {activity.map(root => (
              <li key={root.id} className="flex flex-wrap items-center justify-between gap-3 px-4 py-3">
                <div className="grid gap-0.5">
                  <strong>{root.name || root.path}</strong>
                  {root.lastScannedAt && <time className="text-sm text-muted" dateTime={root.lastScannedAt}>{new Date(root.lastScannedAt).toLocaleString()}</time>}
                </div>
                <ScanBadge state={root.state} />
              </li>
            ))}
          </ul>
        )}
        {scanned.length === 0 && roots.length > 0 && <WebLink href={hasLibrary ? '/library' : '/intake'} className="inline-flex w-fit items-center gap-1 text-sm text-accent-readable">
          Start an inventory scan <ArrowUpRight className="size-4" aria-hidden="true" />
        </WebLink>}
      </section>
    </>
  );
}
