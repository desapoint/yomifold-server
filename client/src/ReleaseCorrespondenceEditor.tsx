import { useState } from 'react';
import { Select } from './Select';
import { Button } from './ui';

export type SourceSpan = { chapterId: string; chapter: string; volume: string; firstPage: number; lastPage: number };
export type ReleasePortion = { id: string; node: string; chapterId: string; contentId: string; manifest: string;
  spanFirst: number; spanLast: number; first: number; last: number; occurrences: string[]; binding?: string };
export type ReleaseOverview = { revision: number; volumes: number; chapters: number; normalPages: number; extras: number;
  availablePages: number; unassignedPages: number; canonicalChapters: number; coveredCanonicalChapters: number; partialCanonicalChapters: number;
  chapterDetails: { id: string; availability: string; pages: number; unresolvedPages: number; exclusive: boolean }[];
  correspondence: { id: string; verified: boolean; reason?: string; chapter?: string; volume?: string }[] };

export const pageRoles = [
  { value: '', label: 'Unspecified' }, { value: 'front-cover', label: 'Front cover' },
  { value: 'back-cover', label: 'Back cover' }, { value: 'contents', label: 'Table of contents' },
  { value: 'credits', label: 'Credits' }, { value: 'story', label: 'Story' },
];

export function ReleaseCorrespondenceEditor({ chapter, source, occurrences, portions, reviews, onAdd, onRemove, onExclusive }: {
  chapter: { id: string; exclusive?: boolean };
  source?: { contentId: string; path: string; manifest: string; spans: SourceSpan[] };
  occurrences: string[];
  portions: ReleasePortion[];
  reviews: ReleaseOverview['correspondence'];
  onAdd: (portion: Omit<ReleasePortion, 'id'>) => void;
  onRemove: (id: string) => void;
  onExclusive: () => void;
}) {
  const [target, setTarget] = useState('');
  const [localFirst, setLocalFirst] = useState('1');
  const [localLast, setLocalLast] = useState(String(occurrences.length));
  const [first, setFirst] = useState('1');
  const [last, setLast] = useState('1');
  const span = source?.spans.find(item => item.chapterId === target);
  const canonicalPages = span ? span.lastPage - span.firstPage + 1 : 0;
  const local = occurrences.slice(+localFirst - 1, +localLast);
  const overlap = portions.some(portion => portion.occurrences.some(id => local.includes(id)));
  const valid = (from: string, to: string, limit: number) =>
    Number.isInteger(+from) && Number.isInteger(+to) && +from >= 1 && +from <= +to && +to <= limit;
  const canAdd = !chapter.exclusive && valid(localFirst, localLast, occurrences.length) &&
    valid(first, last, canonicalPages) && !overlap;
  const label = (entry: { chapter: string; volume?: string }) =>
    `${entry.volume ? `Volume ${entry.volume} · ` : ''}Chapter ${entry.chapter}`;

  return <details className="rounded-lg border border-line p-3">
    <summary className="cursor-pointer text-sm font-semibold">Chapter correspondence</summary>
    <div className="mt-3 grid gap-3">
      {!!portions.length && <ul className="m-0 list-none space-y-1 p-0 text-sm">
        {portions.map(portion => {
          const review = reviews.find(item => item.id === portion.id);
          const selectedSpan = source?.contentId === portion.contentId
            ? source.spans.find(item => item.chapterId === portion.chapterId) : undefined;
          const localIndex = occurrences.indexOf(portion.occurrences[0] ?? '');
          const localRange = localIndex >= 0 ? `Pages ${localIndex + 1}–${localIndex + portion.occurrences.length}` : 'Moved pages';
          return <li key={portion.id} className="action-row">
            <span>{localRange} → {selectedSpan ? label(selectedSpan) : review?.chapter
              ? label({ chapter: review.chapter, volume: review.volume }) : 'Canonical chapter'} ·
              {' '}{portion.first - portion.spanFirst + 1}–{portion.last - portion.spanFirst + 1}
              {review?.reason && <span className="text-muted"> · {review.reason}</span>}</span>
            <Button variant="ghost" size="compact" onClick={() => onRemove(portion.id)}>Remove link</Button>
          </li>;
        })}
      </ul>}
      <div><Button variant="secondary" size="compact" disabled={portions.length > 0} onClick={onExclusive}>
        {chapter.exclusive ? 'Clear exclusive status' : 'Mark chapter exclusive'}
      </Button></div>
      {!chapter.exclusive && (!source?.spans.length
        ? <p className="m-0 text-sm text-muted">Choose a source file with verified chapters to link all or part of this chapter.</p>
        : <>
          <p className="m-0 text-sm text-muted">{source.path}</p>
          <Select label="Canonical chapter" value={target} options={[
            { value: '', label: 'Choose a chapter' },
            ...source.spans.map(item => ({ value: item.chapterId, label: label(item) })),
          ]} onChange={id => {
            setTarget(id);
            setFirst('1');
            const selected = source.spans.find(item => item.chapterId === id);
            setLast(String(selected ? selected.lastPage - selected.firstPage + 1 : 1));
          }} />
          <div className="grid grid-cols-2 gap-2">
            <label className="grid gap-1 text-sm">Release first page<input type="number" min={1} max={occurrences.length}
              value={localFirst} onChange={event => setLocalFirst(event.target.value)} /></label>
            <label className="grid gap-1 text-sm">Release last page<input type="number" min={1} max={occurrences.length}
              value={localLast} onChange={event => setLocalLast(event.target.value)} /></label>
            <label className="grid gap-1 text-sm">Canonical first page<input type="number" min={1} max={canonicalPages}
              disabled={!span} value={first} onChange={event => setFirst(event.target.value)} /></label>
            <label className="grid gap-1 text-sm">Canonical last page<input type="number" min={1} max={canonicalPages}
              disabled={!span} value={last} onChange={event => setLast(event.target.value)} /></label>
          </div>
          {overlap && <p className="m-0 text-sm text-muted">Some release pages in this range already have a link.</p>}
          <div><Button size="compact" disabled={!canAdd} onClick={() => {
            if (span) onAdd({ node: chapter.id, chapterId: span.chapterId, contentId: source.contentId, manifest: source.manifest,
              spanFirst: span.firstPage, spanLast: span.lastPage, first: span.firstPage + +first - 1,
              last: span.firstPage + +last - 1, occurrences: local });
          }}>Link page ranges</Button></div>
        </>)}
    </div>
  </details>;
}
