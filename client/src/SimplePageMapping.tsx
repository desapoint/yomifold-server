import { ArrowLeft, ArrowRight, ChevronRight, Eye, EyeOff, FileArchive, Folder, ListOrdered, Pencil, Settings2, X } from 'lucide-react';
import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { getCsrfToken } from './api';
import { isReadableArchive } from './library';
import { planPageRenumbering } from './pageReviewNumbering';
import type { ChapterRenumbering, ChapterStart } from './pageReviewNumbering';
import { canonicalNumericLabel, comparePublicationLabels } from './publicationLabelOrder';
import { Select } from './Select';
import type { MapFile } from './seriesStructure';
import { Button, Modal, ModalFooter, SegmentedControl } from './ui';

type SourceFile = MapFile & { extension?: string; volume?: string | null; chapter?: string | null };
type Mark = { index: number; chapter?: string | null; chapterEnd?: number | null; extrasEnd?: number | null; hidden?: boolean; skippedStart?: boolean };
type Review = { revision: string; manifest: string; marks: Mark[] };
type Span = { chapter: string; firstPage: number; lastPage?: number };
type Archive = { review: Review; paths: string[]; spans: Span[]; starts?: Span[]; roles: Record<string, string> };
type FolderRange = { id: string; name: string; first: number; last: number; children: FolderRange[] };
type FileTree = { folders: Map<string, FileTree>; files: SourceFile[] };
type RenameMode = 'single' | 'shift';
type MappingStart = { file: string; index: number; manifest: string; chapter: string; absolute: string; relative?: string; end?: number | null };
type MappingRange = { file: string; manifest: string; first: number; count: number };
type MappingJoin = { start: MappingStart; next: MappingStart; visibleCount: number; files: string[]; ranges: MappingRange[] };
type ChapterOutline = MappingRange & { color: string };
type SavedMapping = { files: string[]; starts: MappingStart[]; joins: MappingJoin[] };
const emptyMapping: SavedMapping = { files: [], starts: [], joins: [] };
const numberingOptions = [{ value: 'absolute', label: 'Absolute' }, { value: 'relative', label: 'Relative to volume' }] as const;
const chapterOutlines = ['inset-ring-chapter-turquoise', 'inset-ring-chapter-amber', 'inset-ring-chapter-blue',
  'inset-ring-chapter-rose', 'inset-ring-chapter-green', 'inset-ring-chapter-violet'];
type ChapterRename = {
  file: SourceFile; controlId: string; original: string; label: string; mode: RenameMode;
  reviews: Map<string, Review>; single: ReturnType<typeof planPageRenumbering>; shift: ReturnType<typeof planPageRenumbering>;
  hasFollowing: boolean; draftStart: boolean; error?: string; stale?: boolean;
};
const batchSize = 36;
const scopeOptions = [{ value: 'all', label: 'All files' }, { value: 'one', label: 'Selected file' }] as const;
const previewColumnsKey = 'yomifold-page-mapping-preview-columns';
const previewColumnOptions = [{ value: 'auto', label: 'Auto' }, ...Array.from({ length: 8 }, (_, index) => ({
  value: String(index + 1), label: String(index + 1),
}))];

function savedPreviewColumns() {
  try {
    const saved = localStorage.getItem(previewColumnsKey);
    if (saved && previewColumnOptions.some(option => option.value === saved)) return saved;
  } catch { /* The toolbar still works when storage is unavailable. */ }
  return 'auto';
}

const parts = (path: string) => path.split(/[\\/]/).filter(Boolean);
const leaf = (path: string) => parts(path).at(-1) ?? path;
const volumeOf = (file: SourceFile) => file.coverage?.multipleVolumes ? null : file.coverage?.volume ?? file.volume ?? null;
const chapterControlId = (file: string, page: number) => `map-chapter-${file}-${page}`;
const pagePreviewId = (file: string, page: number) => `map-preview-${file}-${page}`;

function withVolumeStart(marks: Mark[]): Mark[] {
  return [{ ...marks.find(mark => mark.index === 0), index: 0, chapter: '1' }, ...marks.filter(mark => mark.index !== 0)];
}

function folderRanges(paths: string[]) {
  const roots: FolderRange[] = [];
  const starts = new Map<number, FolderRange[]>();
  let active: FolderRange[] = [];
  paths.forEach((path, index) => {
    const folders = parts(path).slice(0, -1);
    let depth = 0;
    while (depth < folders.length && active[depth]?.name === folders[depth]) {
      active[depth]!.last = index;
      depth++;
    }
    active = active.slice(0, depth);
    for (; depth < folders.length; depth++) {
      const parent = active[depth - 1];
      const range = { id: `${index}-${depth}`, name: folders[depth]!, first: index, last: index, children: [] };
      (parent?.children ?? roots).push(range);
      active.push(range);
      const sections = starts.get(index) ?? [];
      if (!starts.has(index)) starts.set(index, sections);
      sections.push(range);
    }
  });
  return { roots, starts };
}

const emptyFolders = folderRanges([]);

function detectedFolderEnd(archive: Archive | undefined, index: number, folders: FolderRange[] | undefined) {
  const last = archive?.spans.find(span => span.firstPage === index)?.lastPage;
  return folders?.some(folder => folder.last === last) ? last : undefined;
}

function fileTree(files: SourceFile[]) {
  const root: FileTree = { folders: new Map(), files: [] };
  for (const file of files) {
    let parent = root;
    for (const folder of parts(file.relativePath).slice(0, -1)) {
      let child = parent.folders.get(folder);
      if (!child) { child = { folders: new Map(), files: [] }; parent.folders.set(folder, child); }
      parent = child;
    }
    parent.files.push(file);
  }
  return root;
}

function ArchiveFolders({ folders, onJump }: { folders: FolderRange[]; onJump: (range: FolderRange) => void }) {
  return <ul className="m-0 grid list-none gap-1 border-l border-line pl-2">
    {folders.map(folder => <li key={folder.id}>
      {folder.children.length > 0 ? <details open>
        <summary className="cursor-pointer py-1 text-sm text-muted wrap-anywhere">{folder.name}</summary>
        <Button variant="ghost" size="compact" icon={Folder} onClick={() => onJump(folder)}>Go to {folder.name}</Button>
        <ArchiveFolders folders={folder.children} onJump={onJump} />
      </details> : <Button variant="ghost" size="compact" icon={Folder} className="max-w-full justify-start wrap-anywhere"
        onClick={() => onJump(folder)}>{folder.name}</Button>}
    </li>)}
  </ul>;
}

function SourceTree({ tree, render }: { tree: FileTree; render: (file: SourceFile) => ReactNode }) {
  return <>
    {tree.files.map(render)}
    {[...tree.folders].map(([folder, child]) => <details key={folder} open className="min-w-0">
      <summary className="cursor-pointer p-1 text-sm font-medium text-muted wrap-anywhere">{folder}</summary>
      <div className="ml-1 grid gap-1 border-l border-line pl-2"><SourceTree tree={child} render={render} /></div>
    </details>)}
  </>;
}

function ChapterNumber({ id, value, disabled, labeled, onSave }: {
  id: string; value: string; disabled: boolean; labeled?: boolean; onSave: (label: string | null) => void;
}) {
  const [editing, setEditing] = useState(false);
  const [label, setLabel] = useState(value);
  const [invalid, setInvalid] = useState(false);
  return editing ? <form className="action-row" onSubmit={event => {
    event.preventDefault();
    const next = canonicalNumericLabel(label);
    setInvalid(next === null);
    if (next === null) return;
    if (next !== value) onSave(next);
    setEditing(false);
  }}>
    <input aria-label="Chapter number" aria-invalid={invalid} inputMode="decimal" className="max-w-28" maxLength={13}
      autoFocus value={label} disabled={disabled} onChange={event => { setLabel(event.target.value); setInvalid(false); }} />
    <Button size="compact" disabled={disabled} type="submit">Review</Button>
    <Button variant="ghost" size="compact" disabled={disabled} aria-label="Cancel chapter edit" icon={X} onClick={() => setEditing(false)} />
    <Button variant="ghost" size="compact" disabled={disabled} onClick={() => { onSave(null); setEditing(false); }}>Remove start</Button>
    {invalid && <span role="alert" className="text-sm text-danger">Enter a chapter number.</span>}
  </form> : <Button id={id} variant="ghost" size="compact" icon={Pencil} disabled={disabled}
    aria-label={`Edit Chapter ${value}`} onClick={() => { setLabel(value); setEditing(true); }}>
    {labeled ? `Edit Chapter ${value}` : `Chapter ${value}`}
  </Button>;
}

function PageChapterControl({ id, chapter, disabled, labeled, onStart, onChange }: {
  id: string; chapter?: string | null; disabled: boolean; labeled?: boolean; onStart: () => void; onChange: (label: string | null) => void;
}) {
  return chapter ? <ChapterNumber id={id} value={chapter} disabled={disabled} labeled={labeled} onSave={onChange} />
    : <Button id={id} variant="secondary" size="compact" icon={ListOrdered} disabled={disabled} onClick={onStart}>
      Start chapter here
    </Button>;
}

function PageVisibilityButton({ index, hidden, disabled, labeled = false, onToggle }: {
  index: number; hidden?: boolean; disabled: boolean; labeled?: boolean; onToggle: () => void;
}) {
  return <Button variant={labeled ? 'secondary' : 'ghost'} size={labeled ? 'compact' : 'icon'} icon={hidden ? Eye : EyeOff}
    aria-label={hidden ? `Restore page ${index + 1} to reader` : `Hide page ${index + 1} from reader`}
    title={hidden ? 'Restore page to reader' : 'Hide page from reader'} disabled={disabled} onClick={onToggle}>
    {labeled && (hidden ? 'Restore page' : 'Hide page')}
  </Button>;
}

function ArchiveGrid({ file, archive, folders, endpoint, scope, columns, selected, pending, disabled, draftStart,
  chapterLabels, joinedStarts, outlines, continuation, onSave, onRename, onLoad, onPreview }: {
  file: SourceFile; archive?: Archive; folders: ReturnType<typeof folderRanges>; endpoint: string; scope: HTMLElement | null; columns: string;
  selected?: number; pending: boolean; disabled: boolean; draftStart: boolean;
  chapterLabels: Map<number, string>; joinedStarts: Map<number, MappingJoin>; outlines?: ChapterOutline[]; continuation?: string;
  onSave: (index: number, change: Partial<Mark>, startChapter?: boolean) => void;
  onRename: (index: number, label: string, controlId: string) => void;
  onLoad: () => void; onPreview: (index: number) => void;
}) {
  const [limit, setLimit] = useState(batchSize);
  const [edge, setEdge] = useState<HTMLDivElement | null>(null);
  const marks = useMemo(() => {
    const saved = archive?.review.marks ?? [];
    return new Map((draftStart ? withVolumeStart(saved) : saved).map(mark => [mark.index, mark]));
  }, [archive?.review.marks, draftStart]);
  const spans = useMemo(() => new Map([...(archive?.spans ?? []), ...(archive?.starts ?? [])].map(span => [span.firstPage, span.chapter])), [archive?.spans, archive?.starts]);
  const extras = useMemo(() => [...marks.values()].filter(mark => mark.extrasEnd != null), [marks]);
  const lastChapter = [...marks.values()].filter(mark => mark.chapter).at(-1);
  const gridTemplateColumns = columns === 'auto' ? undefined :
    `repeat(auto-fill, minmax(min(100%, max(10rem, calc((100% + var(--preview-gap)) / ${columns} - var(--preview-gap) - .01px))), 1fr))`;
  const visible = Math.max(limit, selected == null ? 0 : selected + batchSize);
  const outlineByPage = useMemo(() => {
    if (!archive) return [];
    const colors: (string | undefined)[] = [];
    const saved = outlines?.filter(range => range.manifest === archive.review.manifest);
    const detected = archive.spans.filter(span => span.lastPage != null && !marks.get(span.firstPage)?.skippedStart)
      .map((span, index) => ({ first: span.firstPage, count: span.lastPage! - span.firstPage + 1,
        color: chapterOutlines[index % chapterOutlines.length]! }));
    for (const range of saved?.length ? saved : detected)
      for (let index = range.first; index < Math.min(range.first + range.count, visible); index++) colors[index] = range.color;
    return colors;
  }, [archive, marks, outlines, visible]);

  useEffect(() => {
    if (selected != null) setLimit(value => Math.max(value, selected + batchSize));
  }, [selected]);

  useEffect(() => {
    if (!scope || !edge) return;
    const observer = new IntersectionObserver(([entry]) => {
      if (entry?.isIntersecting) {
        if (archive) setLimit(value => Math.max(value, visible) + batchSize);
        else onLoad();
      }
    }, { root: scope, rootMargin: '45%' });
    observer.observe(edge);
    return () => observer.disconnect();
  }, [archive, edge, onLoad, scope, visible]);

  function chapterControl(index: number, folder?: FolderRange) {
    const id = folder ? `${chapterControlId(file.id, index)}-folder-${folder.id}` : chapterControlId(file.id, index);
    return <PageChapterControl id={id} chapter={marks.get(index)?.chapter} disabled={disabled}
      onStart={() => onSave(index, { chapterEnd: folder?.last ?? detectedFolderEnd(archive, index, folders.starts.get(index)) ?? null }, true)}
      onChange={value => {
        if (value === null) onSave(index, { chapter: null, chapterEnd: null });
        else onRename(index, value, id);
      }} />;
  }

  return <section id={`map-file-${file.id}`} aria-label={leaf(file.relativePath)} className="grid min-w-0 gap-3 scroll-mt-3">
    <div className="min-w-0 border-b border-line pb-2">
      <h3 className="m-0 text-base wrap-anywhere">{leaf(file.relativePath)}</h3>
      <p className="m-0 text-sm text-muted wrap-anywhere">{file.relativePath}</p>
      {continuation && <p className="m-0 text-sm text-accent-readable">Continues Chapter {continuation}</p>}
    </div>
    {archive && <div className="grid grid-cols-[repeat(auto-fill,minmax(min(100%,10rem),1fr))] items-start gap-(--preview-gap) [--preview-gap:0.75rem]"
      style={{ gridTemplateColumns }}>
      {archive.paths.slice(0, visible).map((path, index) => {
        const mark = marks.get(index);
        const inExtras = extras.some(extra => extra.index <= index && extra.extrasEnd! >= index);
        const detected = mark?.skippedStart ? undefined : spans.get(index);
        const joined = joinedStarts.get(index);
        const endsAtLastPage = mark?.chapterEnd === archive.paths.length - 1;
        const endsAtNextStart = joined?.next.index === 0 && joined.files.length === 1;
        return <Fragment key={index}>
          {(folders.starts.get(index) ?? []).map(folder => <header id={`map-folder-${file.id}-${folder.id}`} key={folder.id}
            className="action-row col-span-full scroll-mt-3 justify-between rounded-lg border border-line bg-page px-3 py-2">
            <span className="flex min-w-0 items-center gap-2 text-sm font-semibold wrap-anywhere"><Folder size={16} />{folder.name}</span>
            <span className="action-row">{(index !== 0 || !draftStart) && chapterControl(index, folder)}
              <Button variant="ghost" size="compact" disabled={disabled} onClick={() =>
                onSave(index, { extrasEnd: mark?.extrasEnd === folder.last ? null : folder.last })}>
                {mark?.extrasEnd === folder.last ? 'Restore folder to reader' : 'Mark folder as extras'}
              </Button>
            </span>
          </header>)}
          <article className={`grid min-w-0 gap-2 rounded-lg border border-line bg-panel p-2 ${outlineByPage[index] ? `inset-ring-2 ${outlineByPage[index]}` : ''}`}
            aria-label={`Page ${index + 1}`}>
            <button id={pagePreviewId(file.id, index)} type="button" className="group relative grid aspect-[3/4] w-full cursor-pointer place-items-center overflow-hidden rounded border-0 bg-page p-0"
              aria-label={`Preview page ${index + 1}`} title="Preview page" onClick={() => onPreview(index)}>
              <img loading="lazy" decoding="async" src={pageUrl(endpoint, archive, file, index, true)} alt=""
                className={`size-full object-contain ${mark?.hidden || inExtras ? 'opacity-50' : ''}`}
                onError={event => {
                  if (new URL(event.currentTarget.src).searchParams.has('thumbnail'))
                    event.currentTarget.src = pageUrl(endpoint, archive, file, index);
                }} />
              <span aria-hidden="true" className="pointer-events-none absolute top-1 right-1 grid size-9 place-items-center rounded-lg border border-control bg-panel text-ink group-hover:bg-elevated">
                <Eye className="size-4" />
              </span>
            </button>
            <div className="action-row justify-between"><span className="text-sm font-medium">Page {index + 1}</span>
              <PageVisibilityButton index={index} hidden={mark?.hidden} disabled={disabled}
                onToggle={() => onSave(index, { hidden: !mark?.hidden })} />
            </div>
            {(mark?.hidden || inExtras || detected || archive.roles[index] === 'front-cover') &&
              <span className="text-xs text-muted">{[mark?.hidden && 'Hidden', inExtras && 'Extra',
                detected && detected !== mark?.chapter && `Detected chapter ${detected}`, archive.roles[index] === 'front-cover' && 'Cover'].filter(Boolean).join(' · ')}</span>}
            {chapterControl(index)}
            {index === 0 && draftStart && <span className="text-xs text-muted">Draft start</span>}
            {index === 0 && detected && !draftStart && !mark?.chapter && <Button variant="ghost" size="compact" disabled={disabled}
              onClick={() => onSave(0, { chapter: null, chapterEnd: null })}>Remove detected start</Button>}
            {chapterLabels.has(index) && chapterLabels.get(index) !== (mark?.chapter ?? detected) &&
              <span className="text-xs text-muted">Shown as Chapter {chapterLabels.get(index)}</span>}
            {joined && <span className="text-xs text-muted">{joined.files.length > 1 ? 'Continues into the next file · ' : ''}
              {joined.visibleCount.toLocaleString()} pages</span>}
            {lastChapter?.index === index && mark?.chapterEnd == null && !joined &&
              !archive.spans.some(span => span.firstPage === index && span.chapter === mark?.chapter) &&
              <span className="text-xs text-muted">End not yet verified</span>}
            {endsAtNextStart && !endsAtLastPage && <span className="text-xs text-muted">
              Ends at page {archive.paths.length.toLocaleString()} · Next file starts a new chapter
            </span>}
            {lastChapter?.index === index && <Button variant="secondary" size="compact" icon={endsAtLastPage ? X : undefined}
              disabled={disabled} title={endsAtLastPage ? 'Clear chapter end' : undefined}
              aria-label={endsAtLastPage ? `Clear end for Chapter ${lastChapter.chapter}` : undefined}
              onClick={() => onSave(index, { chapterEnd: endsAtLastPage ? null : archive.paths.length - 1 })}>
              {endsAtLastPage ? `Ends at page ${archive.paths.length.toLocaleString()}` : endsAtNextStart ? 'Keep this ending' : 'End at last page'}
            </Button>}
          </article>
        </Fragment>;
      })}
    </div>}
    {(!archive || visible < archive.paths.length) && <div ref={setEdge} className={archive ? 'min-h-4' : 'min-h-52'}>
      {pending && <p role="status" className="m-0 text-sm text-muted">Loading archive pages…</p>}
    </div>}
  </section>;
}

function pageUrl(endpoint: string, archive: Archive, file: SourceFile, index: number, thumbnail = false) {
  return `${endpoint}/${file.contentId}/pages/${index}?${new URLSearchParams({
    file: file.id, manifest: archive.review.manifest, ...(thumbnail && { thumbnail: 'true' }),
  })}`;
}

export function SimplePageMapping({ url, files, initialFile, initialVolume, preferredContent, onClose, onAdvanced, onSaved, onSignedOut }: {
  url: string; files: SourceFile[]; initialFile?: string; initialVolume?: string; preferredContent?: string;
  onClose: () => void; onAdvanced: () => void; onSaved: () => void; onSignedOut: () => void;
}) {
  const endpoint = url + '/page-review';
  const [mapping, setMapping] = useState(emptyMapping);
  const [numbering, setNumbering] = useState<'absolute' | 'relative'>('absolute');
  const [mappingRefresh, setMappingRefresh] = useState(0);
  const availableSources = useMemo(() => files.filter(file => file.contentId && file.pageCount !== 0 &&
    (!file.extension || isReadableArchive(file.extension))).sort((a, b) => {
    const left = volumeOf(a), right = volumeOf(b);
    const leftChapter = a.coverage?.chapters[0] ?? '', rightChapter = b.coverage?.chapters[0] ?? '';
    return (left && right ? comparePublicationLabels(left, right) : Number(!!right) - Number(!!left)) ||
      (leftChapter && rightChapter ? comparePublicationLabels(leftChapter, rightChapter) : 0) ||
      a.relativePath.localeCompare(b.relativePath, undefined, { numeric: true });
  }), [files]);
  const sources = useMemo(() => {
    const order = new Map(mapping.files.map((file, index) => [file, index]));
    return [...availableSources].sort((a, b) => (order.get(a.id) ?? order.size) - (order.get(b.id) ?? order.size));
  }, [availableSources, mapping.files]);
  const sourceById = useMemo(() => new Map(sources.map(file => [file.id, file])), [sources]);
  const firstFile = sources.find(file => file.id === initialFile) ??
    sources.find(file => preferredContent && file.contentId === preferredContent) ??
    sources.find(file => initialVolume != null && volumeOf(file) === initialVolume) ?? sources[0];
  const [active, setActive] = useState(firstFile?.id);
  const [scope, setScope] = useState<'all' | 'one'>(initialFile || initialVolume ? 'one' : 'all');
  const [columns, setColumns] = useState(savedPreviewColumns);
  const [port, setPort] = useState<HTMLDivElement | null>(null);
  const [archives, setArchives] = useState<Record<string, Archive>>({});
  const [allReviews, setAllReviews] = useState<Record<string, Review> | null>(null);
  const [reviewRefresh, setReviewRefresh] = useState(0);
  const [loading, setLoading] = useState(new Set<string>());
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [saving, setSaving] = useState<string | null>(null);
  const [rename, setRename] = useState<ChapterRename | null>(null);
  const [previewTarget, setPreview] = useState<{ file: SourceFile; index: number } | null>(null);
  const [target, setTarget] = useState<{ id: string; folder?: FolderRange; page?: number }>();
  const requests = useRef(new Map<string, AbortController>());
  const groups = useMemo(() => {
    const result = new Map<string, SourceFile[]>();
    for (const file of sources) {
      const key = volumeOf(file) ?? '';
      const group = result.get(key) ?? [];
      if (!result.has(key)) result.set(key, group);
      group.push(file);
    }
    return [...result].map(([volume, items]) => ({ volume, items, tree: fileTree(items) }));
  }, [sources]);

  const labelsByFile = useMemo(() => {
    const labels = new Map<string, Map<number, string>>();
    for (const start of mapping.starts) {
      const entries = labels.get(start.file) ?? new Map<number, string>();
      entries.set(start.index, numbering === 'relative' ? start.relative ?? start.absolute : start.absolute);
      labels.set(start.file, entries);
    }
    return labels;
  }, [mapping.starts, numbering]);

  const outlinesByFile = useMemo(() => {
    const outlines = new Map<string, ChapterOutline[]>();
    const joins = new Map(mapping.joins.map(join => [`${join.start.file}:${join.start.index}`, join]));
    mapping.starts.forEach((start, index) => {
      const join = joins.get(`${start.file}:${start.index}`);
      const ranges = join?.ranges ?? [{ file: start.file, manifest: start.manifest, first: start.index,
        count: (start.end ?? start.index) - start.index + 1 }];
      for (const range of ranges) {
        const entries = outlines.get(range.file) ?? [];
        entries.push({ ...range, color: chapterOutlines[index % chapterOutlines.length]! });
        outlines.set(range.file, entries);
      }
    });
    return outlines;
  }, [mapping]);

  useEffect(() => {
    const request = new AbortController();
    void fetch(endpoint + '/mapping', { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw Error();
      const saved = await response.json() as SavedMapping;
      if (!request.signal.aborted) setMapping(saved);
    }).catch(() => { if (!request.signal.aborted) setMapping(emptyMapping); });
    return () => request.abort();
  }, [endpoint, mappingRefresh, onSignedOut]);

  useEffect(() => {
    const request = new AbortController();
    void fetch(endpoint + '?revisions=true', { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw Error();
      const reviews = await response.json() as Record<string, Review>;
      if (!request.signal.aborted) setAllReviews(reviews);
    }).catch(() => { if (!request.signal.aborted) setErrors(prior => ({ ...prior, series: 'Could not load existing page review.' })); });
    const pending = requests.current;
    return () => { request.abort(); pending.forEach(controller => controller.abort()); pending.clear(); };
  }, [endpoint, onSignedOut, reviewRefresh]);

  useEffect(() => {
    if (!target) return;
    const key = target.page != null ? pagePreviewId(target.id, target.page)
      : target.folder ? `map-folder-${target.id}-${target.folder.id}` : `map-file-${target.id}`;
    const element = document.getElementById(key);
    if (element) {
      if (target.page != null) element.focus({ preventScroll: true });
      element.scrollIntoView({ block: target.page == null ? 'start' : 'center', inline: 'nearest' });
      setTarget(undefined);
    }
  }, [target, scope, archives]);

  const load = useCallback((file: SourceFile, retry = false) => {
    if (archives[file.id] || !retry && errors[file.id] || requests.current.has(file.id)) return;
    const request = new AbortController();
    requests.current.set(file.id, request);
    setLoading(prior => new Set(prior).add(file.id));
    setErrors(prior => ({ ...prior, [file.id]: '' }));
    const source = `${endpoint}/${file.contentId}?${new URLSearchParams({ file: file.id })}`;
    void fetch(source, { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw Error();
      const archive = await response.json() as Archive;
      if (!request.signal.aborted) {
        setArchives(prior => ({ ...prior, [file.id]: archive }));
      }
    }).catch(() => {
      if (!request.signal.aborted) setErrors(prior => ({ ...prior, [file.id]: 'Could not read this archive.' }));
    }).finally(() => {
      if (request.signal.aborted) return;
      requests.current.delete(file.id);
      setLoading(prior => { const next = new Set(prior); next.delete(file.id); return next; });
    });
  }, [archives, errors, endpoint, onSignedOut]);

  function jump(file: SourceFile, folder?: FolderRange) {
    setActive(file.id);
    setTarget({ id: file.id, folder });
    load(file);
  }

  function hasDraftStart(file: SourceFile, archive?: Archive) {
    if (!archive?.paths.length || !file.contentId || canonicalNumericLabel(volumeOf(file)) !== '1' || file.chapter ||
        archive.starts?.length || archive.spans.some(span => span.firstPage === 0)) return false;
    return !archive.review.marks.some(mark => mark.chapter || (mark.index === 0 && (mark.hidden || mark.extrasEnd != null || mark.skippedStart)));
  }

  function chapterAfter(file: SourceFile, index: number, archive: Archive, marks: Mark[]) {
    const evidence = [...archive.spans, ...(archive.starts ?? [])].filter(span => !marks.some(mark => mark.index === span.firstPage && mark.skippedStart));
    const mapped = mapping.starts.filter(start => start.file === file.id && start.manifest === archive.review.manifest);
    const candidates = [...evidence.map(span => ({ index: span.firstPage,
      chapter: mapped.find(start => start.index === span.firstPage)?.absolute ?? span.chapter })), ...marks]
      .filter(mark => mark.index < index && mark.chapter && canonicalNumericLabel(mark.chapter) !== null)
      .sort((a, b) => a.index - b.index);
    let previous = candidates.at(-1)?.chapter;
    for (let position = sources.indexOf(file) - 1; previous == null && position >= 0; position--) {
      const earlier = sources[position]!;
      if (earlier.contentId === file.contentId) continue;
      const earlierSource = archives[earlier.id];
      const previousEvidence = [...(earlierSource?.spans ?? []), ...(earlierSource?.starts ?? [])]
        .map(span => ({ index: span.firstPage, chapter: span.chapter }));
      const reviewed = [...previousEvidence, ...(allReviews?.[earlier.contentId!]?.marks ?? [])]
        .filter(mark => mark.chapter && canonicalNumericLabel(mark.chapter) !== null)
        .sort((a, b) => a.index - b.index).at(-1)?.chapter;
      const detected = earlier.coverage?.chapters.map(label => label.split(':').at(-1)!)
        .filter(label => canonicalNumericLabel(label) !== null).sort(comparePublicationLabels).at(-1);
      const mappedEarlier = mapping.starts.filter(start => start.file === earlier.id).at(-1)?.absolute;
      previous = mappedEarlier ?? reviewed ?? detected;
    }
    const assigned = new Set(marks.map(mark => mark.chapter));
    let next = previous == null ? 1 : Math.floor(Number(previous)) + 1;
    while (assigned.has(String(next))) next++;
    const exact = mapped.find(start => start.index === index)?.absolute ?? evidence.find(span => span.firstPage === index)?.chapter;
    return exact && canonicalNumericLabel(exact) !== null && !assigned.has(exact) &&
      (previous == null || comparePublicationLabels(exact, previous) > 0) ? exact : String(next);
  }

  function updateReviews(reviews: Record<string, Review>) {
    const staleLoads = new Set<string>();
    for (const [id, request] of requests.current) {
      const content = sourceById.get(id)?.contentId;
      if (content && reviews[content]) {
        request.abort();
        requests.current.delete(id);
        staleLoads.add(id);
      }
    }
    if (staleLoads.size) setLoading(prior => new Set([...prior].filter(id => !staleLoads.has(id))));
    setArchives(prior => Object.fromEntries(Object.entries(prior).map(([id, current]) => {
      const content = sourceById.get(id)?.contentId;
      const review = content && reviews[content];
      return [id, review ? { ...current, review } : current];
    })));
    setAllReviews(prior => ({ ...prior, ...reviews }));
    setMappingRefresh(value => value + 1);
    onSaved();
  }

  async function save(file: SourceFile, index: number, change: Partial<Mark>, startChapter?: boolean) {
    const archive = archives[file.id];
    if (!archive || saving) return;
    const draft = hasDraftStart(file, archive);
    const removingFirst = index === 0 && change.chapter === null;
    const reviewed = draft && !removingFirst && (startChapter || change.chapterEnd !== undefined)
      ? withVolumeStart(archive.review.marks) : archive.review.marks;
    const marks = reviewed.filter(mark => mark.index !== index);
    const mark = { index, ...reviewed.find(entry => entry.index === index), ...change };
    if (startChapter) {
      mark.chapter = chapterAfter(file, index, archive, reviewed);
      mark.skippedStart = false;
    } else if (removingFirst) mark.skippedStart = true;
    if (mark.chapter || mark.hidden || mark.extrasEnd != null || mark.skippedStart) marks.push(mark);
    setSaving(file.id);
    setErrors(prior => ({ ...prior, save: '' }));
    try {
      const response = await fetch(`${endpoint}/${file.contentId}?${new URLSearchParams({ file: file.id })}`, {
        method: 'PUT', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': await getCsrfToken() },
        body: JSON.stringify({ manifest: archive.review.manifest, revision: archive.review.revision, marks }),
      });
      if (response.status === 401) return onSignedOut();
      const result = await response.json();
      if (!response.ok) throw Error(result.message ?? 'Could not save the page review.');
      updateReviews({ [file.contentId!]: result as Review });
    } catch (error) {
      setErrors(prior => ({ ...prior, save: error instanceof Error ? error.message : 'Could not save the page review.' }));
    } finally { setSaving(null); }
  }

  function reviewRename(file: SourceFile, page: number, label: string, controlId: string) {
    const seen = new Set<string>();
    const reviews = new Map<string, Review>();
    const starts: ChapterStart[] = [];
    const draftStart = page === 0 && hasDraftStart(file, archives[file.id]);
    for (const source of sources) {
      if (!source.contentId || seen.has(source.contentId) || (source.contentId === file.contentId && source.id !== file.id)) continue;
      seen.add(source.contentId);
      const review = archives[source.id]?.review ?? allReviews?.[source.contentId];
      if (!review) continue;
      reviews.set(source.id, review);
      for (const mark of draftStart && source.id === file.id ? withVolumeStart(review.marks) : review.marks) {
        if (mark.chapter) starts.push({ file: source.id, index: mark.index, chapter: mark.chapter });
      }
    }
    const index = starts.findIndex(start => start.file === file.id && start.index === page);
    if (index === -1) return;
    const single = planPageRenumbering(starts, index, label, false);
    const shift = planPageRenumbering(starts, index, label, true);
    const hasFollowing = index < starts.length - 1;
    setRename({ file, controlId, original: starts[index]!.chapter, label, reviews, single, shift, hasFollowing, draftStart,
      mode: hasFollowing && !shift.error && (shift.changes.length > 1 || single.error) ? 'shift' : 'single' });
  }

  async function confirmRename() {
    if (!rename || saving) return;
    const plan = rename[rename.mode];
    if (plan.error || rename.stale) return;
    const perFile = new Map<string, ChapterRenumbering[]>();
    for (const item of plan.changes) {
      const group = perFile.get(item.file) ?? [];
      group.push(item);
      perFile.set(item.file, group);
    }
    const changes = [];
    for (const [id, chapters] of perFile) {
      const source = sourceById.get(id);
      const snapshot = rename.reviews.get(id);
      if (!source?.contentId || !snapshot) {
        setRename({ ...rename, stale: true, error: 'The files changed. Reload the reviews and try the rename again.' });
        return;
      }
      changes.push({ file: id, content: source.contentId, manifest: snapshot.manifest, revision: snapshot.revision,
        chapters: chapters.map(({ index, label }) => ({ index, label, addStart: rename.draftStart && id === rename.file.id && index === 0 })) });
    }
    setSaving(rename.file.id);
    setRename({ ...rename, error: undefined });
    try {
      const response = await fetch(endpoint + '/chapter-numbers', {
        method: 'PUT', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': await getCsrfToken() }, body: JSON.stringify(changes),
      });
      if (response.status === 401) return onSignedOut();
      const result = await response.json();
      if (response.status === 409) {
        setRename({ ...rename, stale: true, error: 'An affected file changed. Reload the reviews and try the rename again.' });
        return;
      }
      if (!response.ok) throw Error(result.message ?? 'Could not rename the chapters.');
      updateReviews(result as Record<string, Review>);
      closeRename(rename);
    } catch (error) {
      setRename({ ...rename, error: error instanceof Error ? error.message : 'Could not rename the chapters.' });
    } finally { setSaving(null); }
  }

  function reloadReviews() {
    setRename(null);
    setPreview(null);
    setAllReviews(null);
    setArchives({});
    setLoading(new Set());
    setErrors({});
    setReviewRefresh(value => value + 1);
    setMappingRefresh(value => value + 1);
  }

  function closeRename(request: ChapterRename) {
    setRename(null);
    window.requestAnimationFrame(() => document.getElementById(request.controlId)?.focus());
  }

  const previewArchive = previewTarget && archives[previewTarget.file.id];
  const previewPageCount = previewArchive?.paths.length ?? 0;
  const preview = previewTarget && { ...previewTarget, index: previewTarget.index < 0 ? Math.max(0, previewPageCount - 1) : previewTarget.index };
  const previewFileId = preview?.file.id;
  const previewSourceIndex = sources.findIndex(file => file.id === previewFileId);
  const previousPreviewFile = previewSourceIndex > 0 ? sources[previewSourceIndex - 1] : undefined;
  const nextPreviewFile = previewSourceIndex >= 0 ? sources[previewSourceIndex + 1] : undefined;
  const previewIndex = preview?.index;
  const previewMark = preview && previewArchive?.review.marks.find(mark => mark.index === preview.index);
  const previewDraftStart = preview?.index === 0 && hasDraftStart(preview.file, previewArchive ?? undefined);
  const previewDetected = preview?.index === 0 && !previewDraftStart && !previewMark?.chapter && !previewMark?.skippedStart &&
    [...(previewArchive?.spans ?? []), ...(previewArchive?.starts ?? [])].some(span => span.firstPage === 0);
  const previewControlId = preview ? `${chapterControlId(preview.file.id, preview.index)}-preview` : '';
  const editsDisabled = !!saving || allReviews === null;
  const folderTrees = useMemo(() => Object.fromEntries(Object.entries(archives).map(([id, archive]) =>
    [id, folderRanges(archive.paths)])), [archives]);
  const movePreview = useCallback((amount: number) => {
    if (previewIndex == null) return;
    const index = previewIndex + amount;
    if (index >= 0 && index < previewPageCount) {
      setPreview(prior => prior && { ...prior, index });
      return;
    }
    const file = amount < 0 ? previousPreviewFile : nextPreviewFile;
    if (!file) return;
    load(file);
    setPreview({ file, index: amount < 0 ? -1 : 0 });
  }, [previewIndex, previewPageCount, previousPreviewFile, nextPreviewFile, load]);
  useEffect(() => {
    if (!previewFileId || rename) return;
    function key(event: KeyboardEvent) {
      if (event.defaultPrevented || (event.target instanceof HTMLElement &&
        (event.target.closest('input, textarea, select') || event.target.isContentEditable))) return;
      if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return;
      event.preventDefault();
      movePreview(event.key === 'ArrowLeft' ? -1 : 1);
    }
    window.addEventListener('keydown', key);
    return () => window.removeEventListener('keydown', key);
  }, [previewFileId, rename, movePreview]);
  function closePreview() {
    if (saving || !preview) return;
    setActive(preview.file.id);
    setTarget(previewPageCount ? { id: preview.file.id, page: preview.index } : { id: preview.file.id });
    setPreview(null);
  }
  const renderSource = (file: SourceFile) => {
    const archive = archives[file.id];
    const hierarchy = archive && folderTrees[file.id]?.roots;
    return <div key={file.id} className="min-w-0">
      <div className="flex min-w-0 items-start gap-1">
        <Button variant={active === file.id ? 'secondary' : 'ghost'} size="compact" icon={FileArchive}
          className="min-w-0 flex-1 justify-start wrap-anywhere" onClick={() => jump(file)}>{leaf(file.relativePath)}</Button>
        <Button variant="ghost" size="compact" icon={ChevronRight} aria-label={`Load folders in ${leaf(file.relativePath)}`}
          className="shrink-0" disabled={!!archive || loading.has(file.id)} onClick={() => load(file, true)} />
      </div>
      {hierarchy && hierarchy.length > 0 && <ArchiveFolders folders={hierarchy} onJump={folder => jump(file, folder)} />}
      {archive && hierarchy?.length === 0 && <p className="mx-2 my-0 text-xs text-muted">Pages at archive root</p>}
    </div>;
  };

  return <>
    <Modal title="Map pages" wide scrollBody={false} onClose={() => { if (!saving) onClose(); }} bodyClassName="!p-0"
      className="!h-[min(84rem,calc(100dvh-2rem))] !w-[min(89rem,calc(100%-2rem))]">
      <div className="grid h-full min-h-0 grid-rows-[auto_minmax(0,1fr)]">
        <div className="action-row justify-between border-b border-line px-3 py-2 sm:px-5">
          <SegmentedControl label="Files to show" value={scope} options={scopeOptions} onChange={value => {
            setScope(value); if (active) setTarget({ id: active });
          }} />
          <div className="action-row items-end">
            {mapping.starts.some(start => start.relative != null) &&
              <Select label="Chapter numbers" value={numbering} options={numberingOptions} onChange={setNumbering} />}
            <Select label="Previews per row" value={columns} options={previewColumnOptions} onChange={value => {
              setColumns(value);
              try { localStorage.setItem(previewColumnsKey, value); } catch { /* Keep the change for this dialog. */ }
            }} />
            <Button variant="secondary" size="compact" icon={Settings2} disabled={!!saving} onClick={onAdvanced}>Advanced</Button>
          </div>
          {(errors.series || errors.save) && <p role="alert" className="m-0 basis-full text-sm text-danger">{errors.series || errors.save}</p>}
          {mapping.files.length > 1 && <p className="m-0 basis-full text-xs text-muted">Chapters follow the reading order of the Default release.</p>}
        </div>
        <div className="grid min-h-0 grid-cols-1 grid-rows-[auto_minmax(0,1fr)] md:grid-cols-[minmax(12rem,17rem)_minmax(0,1fr)] md:grid-rows-1">
          <aside aria-label="File and archive folders" className="max-h-[24dvh] overflow-y-auto border-b border-line p-2 md:max-h-none md:border-r md:border-b-0">
            {groups.map(({ volume, tree }) => <details open key={volume} className="min-w-0 border-b border-line py-1">
              <summary className="cursor-pointer p-1 text-sm font-semibold">{volume ? `Volume ${volume}` : 'Files without a volume'}</summary>
              <SourceTree tree={tree} render={renderSource} />
            </details>)}
          </aside>
          <div ref={setPort} className="min-h-0 overflow-y-auto overscroll-contain p-3 sm:p-5" aria-label="Source pages">
            <div className="grid gap-6">
              {!sources.length && <p className="text-muted">There are no readable files for this series.</p>}
              {(scope === 'all' ? sources : sources.filter(file => file.id === active)).map(file => <div key={file.id} className="min-w-0">
                <ArchiveGrid file={file} archive={archives[file.id]} folders={folderTrees[file.id] ?? emptyFolders}
                  endpoint={endpoint} scope={port} columns={columns} pending={loading.has(file.id)}
                  selected={target?.id === file.id ? target.page ?? target.folder?.first : undefined} disabled={editsDisabled}
                  draftStart={hasDraftStart(file, archives[file.id])}
                  chapterLabels={labelsByFile.get(file.id) ?? new Map()}
                  joinedStarts={new Map(mapping.joins.filter(join => join.start.file === file.id).map(join => [join.start.index, join]))}
                  outlines={outlinesByFile.get(file.id)}
                  continuation={mapping.joins.find(join => join.start.file !== file.id && join.files.includes(file.id))?.start.absolute}
                  onLoad={() => load(file)} onSave={(index, change, start) => void save(file, index, change, start)}
                  onRename={(index, label, controlId) => reviewRename(file, index, label, controlId)}
                  onPreview={index => setPreview({ file, index })} />
                {errors[file.id] && <div className="action-row"><p role="alert" className="text-sm text-danger">{errors[file.id]}</p>
                  <Button variant="ghost" onClick={() => load(file, true)}>Retry</Button></div>}
              </div>)}
            </div>
          </div>
        </div>
      </div>
      <ModalFooter>
        {saving && <span role="status" className="text-sm text-muted">Saving…</span>}
        <Button variant="secondary" disabled={!!saving} onClick={onClose}>Close</Button>
      </ModalFooter>
    </Modal>
    {preview && <Modal title={previewPageCount ? `Page ${preview.index + 1}` : 'Page preview'} wide dismissOnBackdrop onClose={closePreview}>
      {previewArchive && previewPageCount > 0
        ? <img src={pageUrl(endpoint, previewArchive, preview.file, preview.index)} alt={leaf(previewArchive.paths[preview.index]!)}
          className="mx-auto block max-h-[min(68dvh,calc(100dvh-16rem))] max-w-full object-contain" />
        : <div className="grid min-h-32 place-content-center gap-2 text-center">
          {errors[preview.file.id] ? <>
            <p role="alert" className="m-0 text-sm text-danger">{errors[preview.file.id]}</p>
            <Button variant="secondary" onClick={() => load(preview.file, true)}>Retry</Button>
          </> : <p role="status" className="m-0 text-sm text-muted">{previewArchive ? 'No pages in this file.' : 'Loading archive pages…'}</p>}
        </div>}
      <ModalFooter>
        {errors.save && <p role="alert" className="m-0 w-full text-sm text-danger">{errors.save}</p>}
        <div className="grid w-full gap-1">
          <div className="flex flex-wrap items-baseline justify-between gap-x-3 text-sm">
            <span className="font-medium wrap-anywhere">{preview.file.relativePath}</span>
            {previewPageCount > 0 && <span className="text-muted">Page {preview.index + 1} of {previewPageCount}</span>}
          </div>
          {previewPageCount > 1 && <input type="range" aria-label="Go to page" min={1} max={previewPageCount} value={preview.index + 1}
            className="w-full cursor-pointer accent-accent" onChange={event => setPreview({ file: preview.file, index: Number(event.target.value) - 1 })} />}
        </div>
        <div className="action-row w-full justify-between">
          <div className="action-row">
            <Button variant="ghost" size="compact" icon={ArrowLeft} disabled={preview.index === 0 && !previousPreviewFile} onClick={() => movePreview(-1)}>Previous</Button>
            <Button variant="ghost" size="compact" icon={ArrowRight} disabled={preview.index + 1 >= previewPageCount && !nextPreviewFile} onClick={() => movePreview(1)}>Next</Button>
          </div>
          {previewArchive && previewPageCount > 0 && <div className="action-row" key={previewControlId}>
            <PageChapterControl id={previewControlId} chapter={previewDraftStart ? '1' : previewMark?.chapter} disabled={editsDisabled} labeled
              onStart={() => void save(preview.file, preview.index, {
                chapterEnd: detectedFolderEnd(previewArchive, preview.index, folderTrees[preview.file.id]?.starts.get(preview.index)) ?? null,
              }, true)} onChange={value => {
                if (value === null) void save(preview.file, preview.index, { chapter: null, chapterEnd: null });
                else reviewRename(preview.file, preview.index, value, previewControlId);
              }} />
            <PageVisibilityButton index={preview.index} hidden={previewMark?.hidden} disabled={editsDisabled} labeled
              onToggle={() => void save(preview.file, preview.index, { hidden: !previewMark?.hidden })} />
            {previewDetected && <Button variant="ghost" size="compact" disabled={editsDisabled}
              onClick={() => void save(preview.file, 0, { chapter: null, chapterEnd: null })}>Remove detected start</Button>}
            {previewDraftStart && <span className="text-xs text-muted">Draft start</span>}
            {saving && !rename && <span role="status" className="text-sm text-muted">Saving…</span>}
          </div>}
        </div>
      </ModalFooter>
    </Modal>}
    {rename && <Modal title={`Rename Chapter ${rename.original} to ${rename.label}`} onClose={() => { if (!saving) closeRename(rename); }}>
      <div className="grid min-w-0 gap-3">
        {rename.hasFollowing && <SegmentedControl label="Chapter numbering" value={rename.mode} disabled={!!saving || rename.stale}
          options={[{ value: 'single', label: 'This chapter only' }, { value: 'shift', label: 'Shift following chapters' }]}
          onChange={mode => setRename({ ...rename, mode, error: undefined })} />}
        {rename[rename.mode].restart && <p className="m-0 text-sm text-muted">The shift stops where chapter numbering restarts.</p>}
        {(rename.error || rename[rename.mode].error) && <p className="m-0 text-sm text-danger" role="alert">
          {rename.error ?? rename[rename.mode].error}</p>}
        {rename[rename.mode].changes.length > 0 && <ul aria-label="Chapter number changes" className="m-0 grid list-none divide-y divide-line rounded-lg border border-line p-0">
          {rename[rename.mode].changes.slice(0, 50).map(change => <li key={`${change.file}:${change.index}`} className="grid gap-1 px-3 py-2 text-sm">
            <strong>Chapter {change.chapter} → {change.label}</strong>
            <span className="text-xs text-muted wrap-anywhere">{sourceById.get(change.file)?.relativePath} · Page {change.index + 1}</span>
          </li>)}
          {rename[rename.mode].changes.length > 50 && <li className="px-3 py-2 text-sm text-muted">{rename[rename.mode].changes.length - 50} additional changes</li>}
        </ul>}
      </div>
      <ModalFooter>
        <Button variant="secondary" disabled={!!saving} onClick={() => closeRename(rename)}>Cancel</Button>
        {rename.stale ? <Button onClick={reloadReviews}>Reload reviews</Button> :
          <Button disabled={!!saving || !!rename[rename.mode].error} onClick={() => void confirmRename()}>
            {saving ? 'Saving…' : rename[rename.mode].changes.length > 1 ? 'Rename chapters' : 'Rename chapter'}
          </Button>}
      </ModalFooter>
    </Modal>}
  </>;
}
