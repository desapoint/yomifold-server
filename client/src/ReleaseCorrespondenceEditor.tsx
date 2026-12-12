import { useState } from 'react';
import { Select } from './Select';
import { Button } from './ui';

export type SourceSpan = { chapterId: string; chapter: string; volume: string; firstPage: number; lastPage: number };
export type ReleasePortion = { id: string; node: string; chapterId: string; contentId: string; manifest: string;
  spanFirst: number; spanLast: number; first: number; last: number; occurrences: string[]; binding?: string };
export type PortionEvidence = Pick<ReleasePortion, 'chapterId' | 'contentId' | 'manifest' | 'spanFirst' | 'spanLast' | 'first' | 'last'>;
export type PortionReview = { id: string; node: string; verified: boolean; reason?: string; chapter?: string;
  volume?: string; evidence?: PortionEvidence | null };
export type ChapterCoverage = { id: string; label: string; title?: string; volume?: string; availability: string;
  pages: number; unresolvedPages: number; exclusive: boolean };
export type ReleaseOverview = { revision: number; volumes: number; chapters: number; normalPages: number; extras: number;
  availablePages: number; unassignedPages: number; canonicalChapters: number; coveredCanonicalChapters: number; partialCanonicalChapters: number;
  sources: number; unavailableSources: number; unknownSourcePageCounts: number;
  chapterDetails: ChapterCoverage[]; correspondence: PortionReview[] };

export const pageRoles = [
  { value: '', label: 'Unspecified' }, { value: 'front-cover', label: 'Front cover' },
  { value: 'back-cover', label: 'Back cover' }, { value: 'contents', label: 'Table of contents' },
  { value: 'credits', label: 'Credits' }, { value: 'story', label: 'Story' },
];

export function canonicalLabel(entry: { chapter?: string; volume?: string }) {
  return `${entry.volume ? `Volume ${entry.volume} · ` : ''}${entry.chapter ? `Chapter ${entry.chapter}` : 'Canonical chapter'}`;
}

export function ReleaseCorrespondenceEditor({ chapter, source, peerReviews, occurrences, portions, reviews, onAdd, onRemove, onExclusive }: {
  chapter: { id: string; exclusive?: boolean };
  source?: { contentId: string; path: string; manifest: string; spans: SourceSpan[] };
  peerReviews: PortionReview[];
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
  const options = [
    ...(source?.spans.map(span => ({ value: `source:${span.chapterId}:${span.firstPage}`, label: canonicalLabel(span),
      evidence: { chapterId: span.chapterId, contentId: source.contentId, manifest: source.manifest,
        spanFirst: span.firstPage, spanLast: span.lastPage, first: span.firstPage, last: span.lastPage } })) ?? []),
    ...peerReviews.flatMap(review => review.verified && review.evidence ? [{ value: `peer:${review.id}`,
      label: `${canonicalLabel(review)} · compared chapter`, evidence: review.evidence }] : []),
  ];
  const evidence = options.find(option => option.value === target)?.evidence;
  const canonicalPages = evidence ? evidence.spanLast - evidence.spanFirst + 1 : 0;
  const local = occurrences.slice(+localFirst - 1, +localLast);
  const overlap = portions.some(portion => portion.occurrences.some(id => local.includes(id)));
  const valid = (from: string, to: string, limit: number) =>
    Number.isInteger(+from) && Number.isInteger(+to) && +from >= 1 && +from <= +to && +to <= limit;
  const canAdd = !chapter.exclusive && !!evidence && valid(localFirst, localLast, occurrences.length) &&
    valid(first, last, canonicalPages) && !overlap;

  return <div className="grid gap-3">
      {!!portions.length && <ul className="m-0 list-none space-y-1 p-0 text-sm">
        {portions.map(portion => {
          const review = reviews.find(item => item.id === portion.id);
          const selectedSpan = source?.contentId === portion.contentId
            ? source.spans.find(item => item.chapterId === portion.chapterId) : undefined;
          const localIndex = occurrences.indexOf(portion.occurrences[0] ?? '');
          const contiguous = localIndex >= 0 && portion.occurrences.every((id, index) => occurrences[localIndex + index] === id);
          const localRange = contiguous ? `Pages ${localIndex + 1}–${localIndex + portion.occurrences.length}` : 'Moved pages';
          return <li key={portion.id} className="action-row">
            <span>{localRange} → {canonicalLabel(selectedSpan ?? review ?? {})} ·
              {' '}{portion.first - portion.spanFirst + 1}–{portion.last - portion.spanFirst + 1}
              <span className="text-muted"> · {review?.reason ?? (review?.verified ? 'Verified' : 'Draft link')}</span></span>
            <Button variant="ghost" size="compact" onClick={() => onRemove(portion.id)}>Remove link</Button>
          </li>;
        })}
      </ul>}
      <div><Button variant="secondary" size="compact" disabled={portions.length > 0} onClick={onExclusive}>
        {chapter.exclusive ? 'Clear exclusive status' : 'Mark chapter exclusive'}
      </Button></div>
      {!chapter.exclusive && (!options.length
        ? <p className="m-0 text-sm text-muted">Choose a source file or a compared chapter with verified chapter evidence.</p>
        : <>
          <Select label="Canonical chapter or portion" value={target} options={[{ value: '', label: 'Choose verified evidence' }, ...options]} onChange={id => {
            setTarget(id);
            const chosen = options.find(option => option.value === id)?.evidence;
            setFirst(String(chosen ? chosen.first - chosen.spanFirst + 1 : 1));
            setLast(String(chosen ? chosen.last - chosen.spanFirst + 1 : 1));
          }} />
          <div className="grid grid-cols-2 gap-2">
            <label className="grid gap-1 text-sm">Release first page<input type="number" min={1} max={occurrences.length}
              value={localFirst} onChange={event => setLocalFirst(event.target.value)} /></label>
            <label className="grid gap-1 text-sm">Release last page<input type="number" min={1} max={occurrences.length}
              value={localLast} onChange={event => setLocalLast(event.target.value)} /></label>
            <label className="grid gap-1 text-sm">Canonical first page<input type="number" min={1} max={canonicalPages}
              disabled={!evidence} value={first} onChange={event => setFirst(event.target.value)} /></label>
            <label className="grid gap-1 text-sm">Canonical last page<input type="number" min={1} max={canonicalPages}
              disabled={!evidence} value={last} onChange={event => setLast(event.target.value)} /></label>
          </div>
          {overlap && <p className="m-0 text-sm text-muted">Some release pages in this range already have a link.</p>}
          <div><Button size="compact" disabled={!canAdd} onClick={() => {
            if (evidence) onAdd({ ...evidence, node: chapter.id, first: evidence.spanFirst + +first - 1,
              last: evidence.spanFirst + +last - 1, occurrences: local });
          }}>Link page ranges</Button></div>
        </>)}
    </div>;
}
