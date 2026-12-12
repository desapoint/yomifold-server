import { useEffect, useMemo, useState } from 'react';
import type { LayoutItem } from './ReleaseLayoutEditor';
import { itemLabel } from './ReleaseMappingTrees';
import { canonicalLabel, ReleaseCorrespondenceEditor } from './ReleaseCorrespondenceEditor';
import type { ChapterCoverage, PortionReview, ReleaseOverview, ReleasePortion, SourceSpan } from './ReleaseCorrespondenceEditor';
import { Select } from './Select';
import { Button } from './ui';

type ReleaseOption = { value: string; label: string };
type EvidenceSource = { contentId: string; path: string; manifest: string; spans: SourceSpan[] };
const statuses = [{ value: 'all', label: 'All chapters' }, { value: 'verified', label: 'Verified links' },
  { value: 'unmatched', label: 'Unmatched' }, { value: 'exclusive', label: 'Release exclusive' },
  { value: 'review', label: 'Needs review' }] as const;
const pageSize = 12;

function chapterName(chapter: ChapterCoverage) {
  return `${chapter.volume ? `Volume ${chapter.volume} · ` : ''}Chapter ${chapter.label}${chapter.title ? ` · ${chapter.title}` : ''}`;
}

function statusFor(chapter: LayoutItem, portions: ReleasePortion[], reviews: Map<string, PortionReview>, coverage?: ChapterCoverage) {
  if (chapter.exclusive) return 'exclusive';
  if (!portions.length) return 'unmatched';
  return portions.some(portion => !reviews.get(portion.id)?.verified) || !!coverage?.unresolvedPages ? 'review' : 'verified';
}

export function ReleaseCorrespondenceView({ url, release, items, portions, overview, peerOptions, fileOptions, selectedFile,
  source, chapter, onFile, onChapter, onMapping, onAdd, onRemove, onExclusive, onSignedOut }: {
  url: string; release: string; items: LayoutItem[]; portions: ReleasePortion[]; overview?: ReleaseOverview;
  peerOptions: (ReleaseOption & { revision: number })[]; fileOptions: ReleaseOption[]; selectedFile: string; source?: EvidenceSource;
  chapter?: LayoutItem; onFile: (id: string) => void; onChapter: (id: string) => void;
  onMapping: (release: string, chapter: string) => void;
  onAdd: (portion: Omit<ReleasePortion, 'id'>) => void; onRemove: (id: string) => void;
  onExclusive: () => void; onSignedOut: () => void;
}) {
  const [search, setSearch] = useState('');
  const [filter, setFilter] = useState<typeof statuses[number]['value']>('all');
  const [page, setPage] = useState(0);
  const [comparison, setComparison] = useState('');
  const [comparedChapter, setComparedChapter] = useState('');
  const [comparedSearch, setComparedSearch] = useState('');
  const [fileSearch, setFileSearch] = useState('');
  const [peerReport, setPeerReport] = useState<{ id: string; version: number; coverage: ReleaseOverview }>();
  const [failure, setFailure] = useState<{ id: string; message: string }>();
  const peerOption = peerOptions.find(option => option.value === comparison);
  const peerId = peerOption?.value ?? '';
  const peerVersion = peerOption?.revision ?? 0;
  const peer = peerReport?.id === peerId && peerReport.version === peerVersion ? peerReport.coverage : undefined;

  useEffect(() => {
    if (!peerId) return;
    const abort = new AbortController();
    void fetch(`${url}/${peerId}/overview?includeSources=false`, { signal: abort.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error('Could not load the compared release.');
      const coverage = await response.json() as ReleaseOverview;
      if (!abort.signal.aborted) { setPeerReport({ id: peerId, version: peerVersion, coverage }); setFailure(undefined); }
    }).catch(error => { if (!abort.signal.aborted) setFailure({ id: peerId, message: error.message }); });
    return () => abort.abort();
  }, [peerId, peerVersion, url, onSignedOut]);

  const { chapters, byId, coverage, reviews, byNode, byCanonical } = useMemo(() => {
    const byId = new Map(items.map(item => [item.id, item]));
    const coverage = new Map(overview?.chapterDetails.map(row => [row.id, row]));
    const reviews = new Map(overview?.correspondence.map(row => [row.id, row]));
    const byNode = new Map<string, ReleasePortion[]>();
    const byCanonical = new Map<string, Set<string>>();
    for (const portion of portions) {
      const entries = byNode.get(portion.node) ?? [];
      entries.push(portion);
      byNode.set(portion.node, entries);
      if (reviews.get(portion.id)?.verified) {
        const nodes = byCanonical.get(portion.chapterId) ?? new Set<string>();
        nodes.add(portion.node);
        byCanonical.set(portion.chapterId, nodes);
      }
    }
    return { chapters: items.filter(item => item.kind === 'chapter'), byId, coverage, reviews, byNode, byCanonical };
  }, [items, portions, overview]);
  const name = (row: LayoutItem) => `${row.parentId ? `${itemLabel(byId.get(row.parentId)!)} · ` : ''}${itemLabel(row)}`;
  const visible = chapters.filter(row => name(row).toLocaleLowerCase().includes(search.trim().toLocaleLowerCase()) &&
    (filter === 'all' || statusFor(row, byNode.get(row.id) ?? [], reviews, coverage.get(row.id)) === filter));
  const lastPage = Math.max(0, Math.ceil(visible.length / pageSize) - 1);
  const currentPage = Math.min(lastPage, page);
  const selected = chapter ? byNode.get(chapter.id) ?? [] : [];
  const verifiedIds = new Set(selected.filter(portion => reviews.get(portion.id)?.verified).map(portion => portion.chapterId));
  const relatedNodes = new Set(peer?.correspondence.flatMap(row => row.evidence && verifiedIds.has(row.evidence.chapterId) ? [row.node] : []));
  const peerChapters = peer?.chapterDetails ?? [];
  const peerChapter = peerChapters.find(row => row.id === comparedChapter) ?? peerChapters.find(row => relatedNodes.has(row.id));
  const peerMatches = peerChapters.filter(row => chapterName(row).toLocaleLowerCase().includes(comparedSearch.trim().toLocaleLowerCase()));
  const peerRows = peerMatches.slice(0, 50);
  const peerReviews = peer?.correspondence.filter(row => row.node === peerChapter?.id && row.verified) ?? [];
  const occurrences = chapter ? items.filter(item => item.parentId === chapter.id && item.page && !item.extra).map(item => item.id) : [];
  const fileRows = fileOptions.filter(option => option.label.toLocaleLowerCase().includes(fileSearch.trim().toLocaleLowerCase())).slice(0, 50);
  const currentFile = fileOptions.find(option => option.value === selectedFile);

  return <section aria-label="Release correspondence" className="grid min-w-0 gap-4 lg:grid-cols-[minmax(15rem,2fr)_minmax(0,3fr)]">
    <div className="grid min-w-0 content-start gap-3 rounded-lg border border-line p-3">
      <div className="action-row items-end">
        <label className="grid gap-1 text-sm">Find release chapters<input type="search" value={search}
          onChange={event => { setSearch(event.target.value); setPage(0); }} /></label>
        <Select label="Correspondence status" value={filter} options={statuses}
          onChange={value => { setFilter(value); setPage(0); }} />
      </div>
      {visible.length === 0 && <p className="m-0 text-sm text-muted">{chapters.length ? 'No matching chapters.' : 'This layout has no chapter nodes.'}</p>}
      <ul className="m-0 grid list-none gap-1 p-0">
        {visible.slice(currentPage * pageSize, (currentPage + 1) * pageSize).map(row => {
          const entries = byNode.get(row.id) ?? [];
          const label = statuses.find(value => value.value === statusFor(row, entries, reviews, coverage.get(row.id)))?.label;
          return <li key={row.id}>
            <Button variant="ghost" className="w-full wrap-anywhere aria-pressed:border-nav-line aria-pressed:bg-nav-active" align="start"
              aria-pressed={chapter?.id === row.id} onClick={() => onChapter(row.id)}>
              <span className="grid text-left"><span>{name(row)}</span><span className="font-normal text-muted">{label}</span></span>
            </Button>
          </li>;
        })}
      </ul>
      {lastPage > 0 && <nav aria-label="Release chapter pages" className="action-row">
        <Button variant="secondary" size="compact" disabled={currentPage === 0} onClick={() => setPage(currentPage - 1)}>Previous</Button>
        <span className="text-sm text-muted">Page {currentPage + 1} of {lastPage + 1}</span>
        <Button variant="secondary" size="compact" disabled={currentPage === lastPage} onClick={() => setPage(currentPage + 1)}>Next</Button>
      </nav>}
    </div>
    <div className="grid min-w-0 content-start gap-3 rounded-lg border border-line p-3">
      <div className="action-row items-end">
        <Select label="Compare release" value={peerId} options={[{ value: '', label: 'Choose a release' }, ...peerOptions]}
          onChange={id => { setComparison(id); setComparedChapter(''); setComparedSearch(''); setFailure(undefined); }} />
        {peerChapters.length > 50 && <label className="grid gap-1 text-sm">Find compared chapters<input type="search" value={comparedSearch}
          onChange={event => setComparedSearch(event.target.value)} /></label>}
        {peer && <Select label="Compared chapter" value={peerChapter?.id ?? ''} options={[
          { value: '', label: 'Choose a chapter' },
          ...(peerChapter && !peerRows.some(row => row.id === peerChapter.id) ? [peerChapter] : []), ...peerRows,
        ].map(row => 'id' in row ? { value: row.id, label: chapterName(row) } : row)} onChange={setComparedChapter} />}
      </div>
      {peerId && failure?.id === peerId && <p role="alert" className="m-0 text-sm text-danger">{failure.message}</p>}
      {peerId && !peer && failure?.id !== peerId && <p role="status" className="m-0 text-sm text-muted">Checking compared chapters…</p>}
      {peer && peerChapters.length === 0 && <p className="m-0 text-sm text-muted">The compared release has no chapter nodes.</p>}
      {peer && relatedNodes.size > 0 && <div className="action-row">
        <span className="text-sm text-muted">{relatedNodes.size} with shared canonical links</span>
        {peerChapters.filter(row => relatedNodes.has(row.id)).slice(0, 8).map(row =>
          <Button key={row.id} variant="ghost" size="compact" onClick={() => setComparedChapter(row.id)}>{chapterName(row)}</Button>)}
      </div>}
      {peerChapter && <div className="grid gap-2 rounded-lg border border-line bg-field p-3 text-sm">
        <div className="action-row justify-between"><strong>{chapterName(peerChapter)}</strong>
          <Button variant="ghost" size="compact" onClick={() => onMapping(peerId, peerChapter.id)}>Open compared mapping</Button></div>
        {peerReviews.length ? <ul className="m-0 grid gap-1 pl-4">
          {peerReviews.map(review => <li key={review.id}>{canonicalLabel(review)} · pages
            {' '}{review.evidence!.first - review.evidence!.spanFirst + 1}–{review.evidence!.last - review.evidence!.spanFirst + 1}</li>)}
        </ul> : <span className="text-muted">{peerChapter.exclusive ? 'Release exclusive' : 'No verified canonical link'}</span>}
      </div>}
      {chapter ? <div className="grid gap-3 border-t border-line pt-3">
        <div className="action-row justify-between"><h3 className="m-0 text-sm">{name(chapter)}</h3>
          <Button variant="ghost" size="compact" onClick={() => onMapping(release, chapter.id)}>Open chapter mapping</Button></div>
        <p className="m-0 text-sm text-muted">{occurrences.length} reading pages
          {coverage.get(chapter.id) && ` · ${coverage.get(chapter.id)!.availability}`}
          {verifiedIds.size > 1 && ' · Combined canonical chapters'}
          {[...verifiedIds].some(id => (byCanonical.get(id)?.size ?? 0) > 1) && ' · Split across release chapters'}</p>
        {!chapter.exclusive && <div className="action-row items-end">
          {fileOptions.length > 50 && <label className="grid gap-1 text-sm">Find canonical source files<input type="search"
            value={fileSearch} onChange={event => setFileSearch(event.target.value)} /></label>}
          <Select label="Canonical source file" value={currentFile?.value ?? ''} options={[
            { value: '', label: 'Choose a source file' },
            ...(currentFile && !fileRows.some(option => option.value === selectedFile) ? [currentFile] : []), ...fileRows,
          ]} onChange={onFile} />
        </div>}
        <ReleaseCorrespondenceEditor key={`${chapter.id}:${selectedFile}:${peerChapter?.id ?? ''}`} chapter={chapter} source={source}
          peerReviews={peerReviews} occurrences={occurrences} portions={selected} reviews={overview?.correspondence ?? []}
          onAdd={onAdd} onRemove={onRemove} onExclusive={onExclusive} />
      </div> : <p className="m-0 text-sm text-muted">Choose a release chapter to edit its correspondence.</p>}
    </div>
  </section>;
}
