import { useState } from 'react';
import type { Details } from './SeriesInfo';
import type { buildSeriesStructure, MapFile, StructureChapter } from './seriesStructure';
import { Button } from './ui';

type Structure = ReturnType<typeof buildSeriesStructure>;

type Props = {
  structure: Structure; details?: Details | null; files: MapFile[] | null;
  onFiles: () => void; onEditions: (volume: string) => void; onAssignments: () => void;
  onMapping?: (volume?: string) => void;
};

function ChapterRows({ chapters }: { chapters: StructureChapter[] }) {
  return <ul className="m-0 grid list-none gap-1 p-0">
    {chapters.map(chapter => <li key={chapter.label} className="grid gap-1 border-b border-line py-2 last:border-b-0 sm:grid-cols-[minmax(0,1fr)_minmax(0,1fr)]">
      <div className="min-w-0">
        <strong className="text-sm">Chapter {chapter.label}</strong>
        <p className="m-0 text-xs text-muted">{[...chapter.sources].join(' · ')}</p>
        {chapter.volumeOptions.length > 1 && <p className="m-0 text-sm text-warning">Conflicting volumes: {chapter.volumeOptions.join(', ')}</p>}
        {chapter.volume !== null && [...chapter.localVolumes].some(volume => volume !== chapter.volume) &&
          <p className="m-0 text-sm text-warning">Local volume evidence differs: {[...chapter.localVolumes].join(', ')}</p>}
      </div>
      <div className="min-w-0 text-sm text-muted">
        <p className="m-0">{chapter.files.size ? `${chapter.files.size} file location${chapter.files.size === 1 ? '' : 's'} listing this chapter` : 'No individually listed file coverage'}</p>
        <p className="m-0 text-xs">Physical page boundaries not verified here</p>
      </div>
    </li>)}
  </ul>;
}

export function SeriesStructureOverview({ structure, details, files, onFiles, onEditions, onAssignments, onMapping }: Props) {
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(0);
  const perPage = 40;
  const byId = new Map((files ?? []).map(file => [file.id, file]));
  const owned = new Set([...(details?.ownedVolumes ?? []), ...(details?.volumeReading ?? []).map(item => item.volume),
    ...Object.entries(details?.volumeCoverage ?? {}).filter(([, coverage]) => coverage.owned).map(([volume]) => volume)]);
  const reportedVolumes = details?.metadata?.totalVolumes ?? null;
  const reportedChapters = details?.chapterSummary?.reportedChapterCount ?? null;
  const query = search.trim().toLowerCase();
  const filtered = structure.volumes.filter(item => !query || item.volume.toLowerCase().includes(query) ||
    item.chapters.some(chapter => chapter.label.toLowerCase().includes(query)) ||
    item.editions.some(edition => edition.edition.toLowerCase().includes(query) || edition.chapters.some(chapter => chapter.toLowerCase().includes(query))));
  const lastPage = Math.max(0, Math.ceil(filtered.length / perPage) - 1);
  const current = Math.min(page, lastPage);
  return <section className="grid min-w-0 gap-3" aria-label="Series structure overview">
    <div className="grid grid-cols-2 gap-2 sm:grid-cols-4">
      {[
        { label: 'Volume entries', value: structure.volumes.length.toLocaleString(), detail: reportedVolumes === null ? 'Published total unknown' : `${reportedVolumes.toLocaleString()} reported volumes` },
        { label: 'Owned volumes', value: details ? String(owned.size) : '—', detail: 'From library coverage' },
        { label: 'Identified chapters', value: details?.chapterSummary?.identifiedChapterCount.toLocaleString() ?? '—', detail: reportedChapters === null ? 'Published count unknown' : `${reportedChapters.toLocaleString()} reported · scope unknown` },
        { label: 'Unassigned files', value: files ? String(structure.unassignedFiles.size) : '—', detail: 'Without indexed coverage' },
      ].map(stat => <div key={stat.label} className="grid min-w-0 gap-1 rounded-lg border border-line bg-inset p-3">
        <span className="text-xs text-muted">{stat.label}</span>
        <strong className="text-xl tabular-nums">{stat.value}</strong>
        <span className="text-xs text-muted">{stat.detail}</span>
      </div>)}
    </div>
    {details?.chapterSummary && <p className="m-0 text-sm text-muted">{details.chapterSummary.knownMissingChapterCount} known missing · {details.chapterSummary.unavailableChapterCount} unavailable · {details.chapterSummary.unresolvedChapterCount} unresolved · {details.chapterSummary.declaredChapterCount} user-declared · {details.chapterSummary.historicalReadCount} historical reads outside the identified catalog.</p>}
    <p className="m-0 text-sm text-muted">Known labels come from local coverage, user declarations, reviewed assignments and editions. Existing inferred coverage is retained, not proof of physical boundaries. Decimal chapters, chapter zero and named extras count separately. Reported chapter totals do not establish a final chapter number. No publication-structure provider is configured; volume slots suggested by a total are not individually verified.</p>
    <div className="action-row">
      {onMapping && <Button variant="secondary" onClick={() => onMapping()}>Publication mapping</Button>}
      <Button variant="secondary" onClick={onAssignments}>Manage chapter assignments</Button>
      <Button variant="secondary" onClick={onFiles}>Open file associations</Button>
    </div>
    {structure.volumes.length > 0 && <label className="grid max-w-sm gap-1 text-sm">Find volume or chapter
      <input value={search} onChange={event => { setSearch(event.target.value); setPage(0); }} placeholder="Volume, chapter or edition" />
    </label>}
    {!structure.volumes.length && <p className="m-0 rounded-lg border border-line p-3 text-sm text-muted">No volume records are known. This series may be chapter-only, or its volume metadata may be unavailable.</p>}
    {structure.volumes.length > 0 && !filtered.length && <p className="m-0 text-sm text-muted">No matching volumes.</p>}
    <div className="grid gap-2">
      {filtered.slice(current * perPage, (current + 1) * perPage).map(item => {
        const status = owned.has(item.volume) ? 'Owned' : item.files.size ? 'Files linked' :
          !files || !details ? 'Checking coverage' : 'No linked files';
        return <details key={item.volume} className="rounded-lg border border-line">
          <summary className="grid cursor-pointer gap-2 p-3 sm:grid-cols-[minmax(0,1fr)_auto] sm:items-center">
            <div className="flex min-w-0 items-center gap-3">
              <span className="grid min-w-12 place-items-center rounded-md border border-line bg-inset p-2">
                <span className="text-xs text-muted">VOL</span><strong className="text-lg">{item.volume}</strong>
              </span>
              <div className="min-w-0">
                <strong className="text-sm wrap-anywhere">Volume {item.volume}{details?.volumeTitles[item.volume] ? ` · ${details.volumeTitles[item.volume]}` : ''}</strong>
                <p className="m-0 text-sm text-muted wrap-anywhere">{item.chapters.length ? `Known chapters: ${item.chapters.map(chapter => chapter.label).join(', ')}` : 'Chapter composition unknown'}</p>
                <p className="m-0 text-xs text-muted">{item.files.size} file location{item.files.size === 1 ? '' : 's'} · {item.chapters.length} known chapter label{item.chapters.length === 1 ? '' : 's'}</p>
                {item.conflicts.length > 0 && <p className="m-0 text-xs text-warning">{item.conflicts.length} unresolved chapter assignment{item.conflicts.length === 1 ? '' : 's'}</p>}
              </div>
            </div>
            <span className={owned.has(item.volume) ? 'text-sm font-semibold text-success' : 'text-sm text-muted'}>{status}</span>
          </summary>
          <div className="grid gap-3 border-t border-line p-3">
            <div className="grid gap-1 text-sm text-muted">
              <p className="m-0">Evidence: {[...item.sources].join(' · ')}</p>
              <p className="m-0">Published volume page count: unknown</p>
              <p className="m-0">Chapter membership is not proof of the physical pages in a local archive.</p>
            </div>
            <div className="grid gap-1">
              <h3 className="m-0 text-sm font-semibold">Known chapter composition</h3>
              {item.chapters.length ? <ChapterRows chapters={item.chapters} /> : <p className="m-0 text-sm text-muted">No resolved chapter labels.</p>}
              {item.conflicts.length > 0 && <><h3 className="m-0 text-sm font-semibold">Conflicting chapter candidates</h3><ChapterRows chapters={item.conflicts} /></>}
            </div>
            {item.editions.length > 0 && <div className="grid gap-2">
              <h3 className="m-0 text-sm font-semibold">Reviewed edition composition</h3>
              {item.editions.map(edition => <div key={edition.id} className="rounded-md border border-line p-2">
                <strong className="text-sm">{edition.edition}</strong>
                <p className="m-0 text-xs text-muted wrap-anywhere">{edition.chapters.join(', ') || 'Unknown chapter labels'}</p>
                <p className="m-0 text-xs text-muted">{edition.absoluteNumbering ? 'Absolute numbering' : 'Edition-specific numbering'}</p>
              </div>)}
            </div>}
            <div className="grid gap-2">
              <h3 className="m-0 text-sm font-semibold">Associated file locations</h3>
              {item.files.size ? <ul className="m-0 grid list-none gap-2 p-0">
                {[...item.files].map(id => byId.get(id)).filter((file): file is MapFile => !!file).map(file =>
                  <li key={file.id} className="rounded-md border border-line p-2">
                    <strong className="text-sm wrap-anywhere">{file.relativePath}</strong>
                    <p className="m-0 text-xs text-muted">Local archive pages: {file.pageCount ?? 'unknown'} · {file.coverage?.reviewed ? 'Reviewed coverage' : 'Indexed coverage'}</p>
                  </li>)}
              </ul> : <p className="m-0 text-sm text-muted">No indexed file locations for this volume.</p>}
              <div className="action-row">
                <Button variant="secondary" size="compact" onClick={onFiles}>Review file associations</Button>
                <Button variant="secondary" size="compact" onClick={onAssignments}>Edit chapter assignments</Button>
                <Button variant="secondary" size="compact" onClick={() => onEditions(item.volume)}>Manage editions</Button>
                {onMapping && <Button variant="secondary" size="compact" onClick={() => onMapping(item.volume)}>Map volume pages</Button>}
              </div>
            </div>
          </div>
        </details>;
      })}
    </div>
    {lastPage > 0 && <div className="action-row justify-between">
      <Button variant="secondary" disabled={current === 0} onClick={() => setPage(current - 1)}>Previous</Button>
      <span className="text-sm text-muted">Page {current + 1} of {lastPage + 1}</span>
      <Button variant="secondary" disabled={current === lastPage} onClick={() => setPage(current + 1)}>Next</Button>
    </div>}
    {(structure.unassignedChapters.length > 0 || !structure.volumes.length) && <details open={!structure.volumes.length} className="rounded-lg border border-line p-3">
      <summary className="cursor-pointer font-semibold">Chapters without a resolved volume ({structure.unassignedChapters.length})</summary>
      {structure.unassignedChapters.length ? <ChapterRows chapters={structure.unassignedChapters} /> :
        <p className="m-0 pt-2 text-sm text-muted">No explicit chapter labels are currently known. A reported chapter count alone cannot supply labels.</p>}
    </details>}
    <details className="rounded-lg border border-line p-3">
      <summary className="cursor-pointer font-semibold">Unassigned local files ({files ? structure.unassignedFiles.size : 'loading'})</summary>
      <div className="grid gap-2 pt-2">
        {[...structure.unassignedFiles].map(id => <p key={id} className="m-0 text-sm wrap-anywhere">{byId.get(id)?.relativePath ?? id}</p>)}
        {!structure.unassignedFiles.size && <p className="m-0 text-sm text-muted">{files ? 'No unassigned file locations.' : 'Loading file coverage…'}</p>}
        <div className="action-row"><Button variant="secondary" size="compact" onClick={onFiles}>Open file associations</Button></div>
      </div>
    </details>
  </section>;
}
