import { ListOrdered } from 'lucide-react';
import { providerNames } from './providerPresentation';
import { canPreviewChapters } from './provisionalChapters';
import type { Details } from './SeriesInfo';
import { Button } from './ui';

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
  summary: Summary; allowPreview: boolean; onViewChapters: () => void;
}) {
  const { reportedChapterCount: total, identifiedChapterCount: identified, reportedChapterSource, reportedCountScope } = summary;
  const canPreview = allowPreview && (canPreviewChapters(total) || identified > 0);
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
    {canPreview && <Button variant="secondary" icon={ListOrdered} className="justify-self-start" onClick={onViewChapters}>
      View chapters
    </Button>}
  </div>;
}
