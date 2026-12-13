import { useState } from 'react';
import { PagePickerDialog } from './PagePickerDialog';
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
  occurrences: { id: string; page?: { contentId: string; index: number } }[];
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
  const [picker, setPicker] = useState<{ side: 'release' | 'canonical'; edge: 'first' | 'last' } | null>(null);
  const options = [
    ...(source?.spans.map(span => ({ value: `source:${span.chapterId}:${span.firstPage}`, label: canonicalLabel(span),
      evidence: { chapterId: span.chapterId, contentId: source.contentId, manifest: source.manifest,
        spanFirst: span.firstPage, spanLast: span.lastPage, first: span.firstPage, last: span.lastPage } })) ?? []),
    ...peerReviews.flatMap(review => review.verified && review.evidence ? [{ value: `peer:${review.id}`,
      label: `${canonicalLabel(review)} · compared chapter`, evidence: review.evidence }] : []),
  ];
  const evidence = options.find(option => option.value === target)?.evidence;
  const canonicalPages = evidence ? evidence.spanLast - evidence.spanFirst + 1 : 0;
  const local = occurrences.slice(+localFirst - 1, +localLast).map(item => item.id);
  const overlap = portions.some(portion => portion.occurrences.some(id => local.includes(id)));
  const valid = (from: string, to: string, limit: number) =>
    Number.isInteger(+from) && Number.isInteger(+to) && +from >= 1 && +from <= +to && +to <= limit;
  const canAdd = !chapter.exclusive && !!evidence && valid(localFirst, localLast, occurrences.length) &&
    valid(first, last, canonicalPages) && !overlap;
  function releasePage(page: number) {
    const physical = occurrences[page - 1]?.page;
    if (physical) return { url: `/api/reader/${physical.contentId}/pages/${physical.index}`, detail: `Archive page ${physical.index + 1}` };
  }
  function canonicalPage(page: number) {
    if (!evidence || page < 1 || page > canonicalPages) return;
    const index = evidence.spanFirst + page - 1;
    return { url: `/api/reader/${evidence.contentId}/pages/${index}`, detail: `Archive page ${index + 1}` };
  }
  const panels = [
    { side: 'release', heading: 'Release chapter pages', prefix: 'Release', pageCount: occurrences.length,
      from: localFirst, to: localLast, setFrom: setLocalFirst, setTo: setLocalLast, pageAt: releasePage },
    { side: 'canonical', heading: 'Verified source pages', prefix: 'Canonical', pageCount: canonicalPages,
      from: first, to: last, setFrom: setFirst, setTo: setLast, pageAt: canonicalPage },
  ] as const;
  const picking = picker && panels.find(panel => panel.side === picker.side);

  return <div className="grid gap-3">
      {!!portions.length && <ul className="m-0 list-none space-y-1 p-0 text-sm">
        {portions.map(portion => {
          const review = reviews.find(item => item.id === portion.id);
          const selectedSpan = source?.contentId === portion.contentId
            ? source.spans.find(item => item.chapterId === portion.chapterId) : undefined;
          const localIndex = occurrences.findIndex(item => item.id === portion.occurrences[0]);
          const contiguous = localIndex >= 0 && portion.occurrences.every((id, index) => occurrences[localIndex + index]?.id === id);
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
          <p className="m-0 text-sm text-muted">Match the first and last pages of the same story portion on both sides. Page numbers are relative to each chapter.</p>
          <div className="grid gap-2 sm:grid-cols-2">
            {panels.map(panel => <section key={panel.side} aria-label={panel.heading} className="grid min-w-0 gap-2 rounded-lg border border-line p-2">
              <h4 className="m-0 text-sm font-semibold">{panel.heading}</h4>
              {panel.pageCount > 0 ? <div className="grid grid-cols-2 gap-2">
                {(['first', 'last'] as const).map(edge => {
                  const value = edge === 'first' ? panel.from : panel.to;
                  const setValue = edge === 'first' ? panel.setFrom : panel.setTo;
                  const preview = Number.isInteger(+value) && +value >= 1 ? panel.pageAt(+value) : undefined;
                  const label = `${panel.prefix} ${edge} page`;
                  return <div key={edge} className="grid min-w-0 content-start gap-1">
                    <label className="grid gap-1 text-xs"><span className="sr-only">{label}</span>{edge === 'first' ? 'First page' : 'Last page'}
                      <input aria-label={label} type="number" min={1} max={panel.pageCount} value={value} onChange={event => setValue(event.target.value)} /></label>
                    <button type="button" aria-label={`Pick ${label.toLowerCase()}`} onClick={() => setPicker({ side: panel.side, edge })}
                      className="grid min-h-20 cursor-pointer justify-items-center gap-1 rounded-md border border-line bg-inset p-1 text-xs hover:border-accent">
                      {preview && <img src={preview.url} alt="" loading="lazy" className="h-20 max-w-full object-contain" />}
                      <span>{preview?.detail ?? 'Choose page'}</span>
                    </button>
                  </div>;
                })}
              </div> : <p className="m-0 text-sm text-muted">{panel.side === 'release' ? 'Map pages to this chapter first.' : 'Choose verified evidence to see its pages.'}</p>}
            </section>)}
          </div>
          {overlap && <p className="m-0 text-sm text-muted">Some release pages in this range already have a link.</p>}
          <div><Button size="compact" disabled={!canAdd} onClick={() => {
            if (evidence) onAdd({ ...evidence, node: chapter.id, first: evidence.spanFirst + +first - 1,
              last: evidence.spanFirst + +last - 1, occurrences: local });
          }}>Link page ranges</Button></div>
        </>)}
      {picker && picking && <PagePickerDialog title={`Pick ${picking.prefix.toLowerCase()} ${picker.edge} page`}
        pageCount={picking.pageCount} initialPage={Number(picker.edge === 'first' ? picking.from : picking.to) || 1}
        pageAt={picking.pageAt} chooseLabel={`Use as ${picker.edge} page`} onClose={() => setPicker(null)}
        onChoose={page => {
          if (picker.edge === 'first') {
            picking.setFrom(String(page));
            if (+picking.to < page) picking.setTo(String(page));
          } else {
            picking.setTo(String(page));
            if (+picking.from > page) picking.setFrom(String(page));
          }
          setPicker(null);
        }} />}
    </div>;
}
