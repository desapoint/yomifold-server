import { ChevronLeft, ChevronRight, ChevronsLeft, ChevronsRight, ListOrdered } from 'lucide-react';
import { useState } from 'react';
import { providerNames } from './providerPresentation';
import { canPreviewChapters, provisionalChapterPage } from './provisionalChapters';
import type { Details } from './SeriesInfo';
import { Button, Modal, ModalFooter } from './ui';

type Summary = NonNullable<Details['chapterSummary']>;

function chapterSource(source: string | undefined) {
  if (!source || source === 'unknown') return 'Source unknown';
  if (source === 'manual') return 'Manually entered';
  if (source === 'combined') return 'Combined metadata';
  return providerNames[source] ?? source;
}

function chapterScope(scope: string) {
  switch (scope) {
    case 'main': return 'Main chapters';
    case 'including-extras': return 'Includes extras';
    case 'edition-specific': return 'Edition-specific scope';
    default: return 'Scope unknown';
  }
}

export function ChapterCountOverview({ summary, allowPreview, onViewChapters }: {
  summary: Summary; allowPreview: boolean; onViewChapters?: () => void;
}) {
  const [open, setOpen] = useState(false);
  const { reportedChapterCount: total, identifiedChapterCount: identified, reportedChapterSource, reportedCountScope } = summary;
  const canPreview = allowPreview && canPreviewChapters(total);
  const source = chapterSource(reportedChapterSource);
  const scope = chapterScope(reportedCountScope);
  const context = total === null ? null : `${source} · ${scope}`;

  return <div className="grid min-w-0 gap-2 border-b border-line pb-3 sm:flex sm:flex-wrap sm:items-center sm:justify-between sm:gap-4">
    <div className="grid min-w-0 gap-1">
      <h2 className="m-0 text-sm font-semibold">Chapter counts</h2>
      <p className="m-0 flex flex-wrap items-baseline gap-x-2 text-lg font-semibold tabular-nums">
        <span>{total === null ? 'Reported total unknown' : `${total.toLocaleString()} reported`}</span>
        <span aria-hidden="true" className="text-muted">·</span>
        <span>{identified.toLocaleString()} identified</span>
      </p>
      {context && <p className="m-0 text-xs text-muted wrap-anywhere">{context}</p>}
    </div>
    {canPreview && <Button variant="secondary" icon={ListOrdered} className="justify-self-start"
      aria-haspopup={onViewChapters ? undefined : 'dialog'} onClick={onViewChapters ?? (() => setOpen(true))}>
      {onViewChapters ? 'View chapters' : total === 1 ? 'Preview chapter 1' : `Preview chapters 1–${total.toLocaleString()}`}
    </Button>}
    {open && canPreview && <ProvisionalChapterDialog total={total} source={source} scope={scope} onClose={() => setOpen(false)} />}
  </div>;
}

function ProvisionalChapterDialog({ total, source, scope, onClose }: {
  total: number; source: string; scope: string; onClose: () => void;
}) {
  const [requestedPage, setPage] = useState(0);
  const range = provisionalChapterPage(total, requestedPage);
  if (!range) return null;
  const { first, last, page, pageCount } = range;
  return <Modal title="Provisional chapters" wide onClose={onClose}>
    <div className="grid min-w-0 gap-3">
      <div className="grid gap-1 rounded-lg border border-line bg-inset p-3">
        <strong className="text-sm">{total.toLocaleString()} reported · {source}</strong>
        <span className="text-xs text-muted">{scope}</span>
        <p className="m-0 text-sm text-muted">
          This preview assumes consecutive numbering from 1. The publication may use chapter zero, decimals, extras or numbering that restarts.
        </p>
      </div>
      <p role="status" className="m-0 text-sm text-muted tabular-nums">
        Showing {first.toLocaleString()}–{last.toLocaleString()} of {total.toLocaleString()}
      </p>
      <ol role="list" aria-label="Provisional chapter numbers" start={first}
        className="m-0 grid grid-cols-2 gap-1.5 p-0 sm:grid-cols-4">
        {Array.from({ length: last - first + 1 }, (_, index) => first + index).map(number =>
          <li key={number} className="list-none rounded-md border border-line px-3 py-2 text-sm tabular-nums wrap-anywhere">
            Chapter {number.toLocaleString()}
          </li>)}
      </ol>
    </div>
    <ModalFooter>
      {pageCount > 1 && <nav aria-label="Provisional chapter pages" className="action-row me-auto">
        <Button variant="secondary" size="compact" icon={ChevronsLeft} aria-label="First preview page"
          disabled={page === 0} onClick={() => setPage(0)} />
        <Button variant="secondary" size="compact" icon={ChevronLeft} aria-label="Previous preview page"
          disabled={page === 0} onClick={() => setPage(page - 1)} />
        <span className="text-sm text-muted tabular-nums">Page {(page + 1).toLocaleString()} of {pageCount.toLocaleString()}</span>
        <Button variant="secondary" size="compact" icon={ChevronRight} aria-label="Next preview page"
          disabled={page + 1 >= pageCount} onClick={() => setPage(page + 1)} />
        <Button variant="secondary" size="compact" icon={ChevronsRight} aria-label="Last preview page"
          disabled={page + 1 >= pageCount} onClick={() => setPage(pageCount - 1)} />
      </nav>}
      <Button variant="secondary" onClick={onClose}>Close</Button>
    </ModalFooter>
  </Modal>;
}
