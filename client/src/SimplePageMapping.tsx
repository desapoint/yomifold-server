import { ArrowLeft, ArrowRight, ChevronRight, Eye, EyeOff, FileArchive, Folder, ListOrdered, Pencil, Settings2, X } from 'lucide-react';
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { getCsrfToken } from './api';
import { isReadableArchive } from './library';
import { planPageInsertion, planPageRenumbering } from './pageReviewNumbering';
import { canonicalNumericLabel, comparePublicationLabels } from './publicationLabelOrder';
import { Select } from './Select';
import type { MapFile } from './seriesStructure';
import type { Layout, LayoutItem } from './ReleaseLayoutEditor';
import { Button, Modal, ModalFooter, SegmentedControl } from './ui';
import { useMappingPreviewWindow, useMappingViewport } from './useMappingPreviewWindow';
import { previewRows } from './mappingPreviewRows';
import type { FolderRange, PreviewRow } from './mappingPreviewRows';

type SourceFile = MapFile & { extension?: string; volume?: string | null; chapter?: string | null };
type Mark = { index: number; chapter?: string | null; chapterEnd?: number | null; extrasEnd?: number | null; hidden?: boolean; restoreExtras?: boolean };
type Review = { revision: string; manifest: string; marks: Mark[] };
type Span = { chapter: string; firstPage: number; lastPage?: number };
type Archive = { review: Review; paths: string[]; spans: Span[]; starts?: Span[]; roles: Record<string, string> };
type FileTree = { folders: Map<string, FileTree>; files: SourceFile[] };
type RenameMode = 'single' | 'shift';
type MappingStart = { node: string; position: number; file: string; index: number; manifest: string; chapter: string; absolute: string; relative?: string; end?: number | null };
type MappingRange = { file: string; manifest: string; first: number; count: number };
type MappingJoin = { start: MappingStart; next: MappingStart; visibleCount: number; files: string[]; ranges: MappingRange[] };
type ChapterOutline = MappingRange & { color: string };
type SavedMapping = { files: string[]; starts: MappingStart[]; joins: MappingJoin[] };
const numberingOptions = [{ value: 'absolute', label: 'Absolute' }, { value: 'relative', label: 'Relative to volume' }] as const;
const chapterOutlines = ['inset-ring-chapter-turquoise', 'inset-ring-chapter-amber', 'inset-ring-chapter-blue',
  'inset-ring-chapter-rose', 'inset-ring-chapter-green', 'inset-ring-chapter-violet'];
type ChapterRename = {
  file: SourceFile; controlId: string; original: string; label: string; mode: RenameMode;
  single: ReturnType<typeof planPageRenumbering>; shift: ReturnType<typeof planPageRenumbering>;
  hasFollowing: boolean; error?: string;
};
type ChapterInsertion = {
  file: SourceFile; index: number; last?: number; controlId: string; label: string; mode: RenameMode; error?: string;
};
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

function mapRelease(layout: Layout, files: SourceFile[]) {
  const byContent = new Map<string, SourceFile>();
  for (const file of files) if (file.contentId && !byContent.has(file.contentId)) byContent.set(file.contentId, file);
  const children = new Map<string | null, LayoutItem[]>();
  for (const item of layout.items) {
    const entries = children.get(item.parentId) ?? [];
    entries.push(item);
    children.set(item.parentId, entries);
  }
  const filesInOrder = new Set<string>();
  const starts: MappingStart[] = [];
  const joins: MappingJoin[] = [];
  const marks = new Map<string, Map<number, Mark>>();
  const mapped = new Set<string>();
  const pagePositions = new Map<string, Map<number, number>>();
  let position = 0;
  function walk(parent: string | null, volume?: Map<number, number>) {
    for (const item of children.get(parent) ?? []) {
      if (item.page) {
        const file = byContent.get(item.page.contentId);
        if (file) {
          const pages = pagePositions.get(item.page.contentId) ?? new Map<number, number>();
          pages.set(item.page.index, position);
          pagePositions.set(item.page.contentId, pages);
          filesInOrder.add(file.id);
          mapped.add(item.page.contentId);
          if (item.extra) {
            const entries = marks.get(item.page.contentId) ?? new Map<number, Mark>();
            entries.set(item.page.index, { ...entries.get(item.page.index), index: item.page.index, hidden: true });
            marks.set(item.page.contentId, entries);
          }
        }
        position++;
      } else if (item.kind === 'volume') walk(item.id, new Map());
      else {
        const pages = (children.get(item.id) ?? []).flatMap(page => page.page && byContent.has(page.page.contentId) ? [page] : []);
        if (pages.length && item.label) {
          const first = pages[0]!.page!;
          const file = byContent.get(first.contentId)!;
          const numeric = canonicalNumericLabel(item.label);
          const whole = Math.floor(Number(numeric));
          if (volume && numeric && !volume.has(whole)) volume.set(whole, volume.size + 1);
          const relative = volume && numeric ? String(volume.get(whole)! + Number(numeric) - whole) : undefined;
          const ranges: MappingRange[] = [];
          for (const page of pages) {
            const physical = page.page!;
            const source = byContent.get(physical.contentId)!;
            const previous = ranges.at(-1);
            if (previous?.file === source.id && previous.manifest === physical.manifest && previous.first + previous.count === physical.index)
              previous.count++;
            else ranges.push({ file: source.id, manifest: physical.manifest, first: physical.index, count: 1 });
          }
          const last = pages.at(-1)!.page!;
          const start = { node: item.id, position, file: file.id, manifest: first.manifest, index: first.index,
            chapter: item.label, absolute: item.label, relative, end: !item.open && ranges.length === 1 ? last.index : null };
          starts.push(start);
          const entries = marks.get(first.contentId) ?? new Map<number, Mark>();
          entries.set(first.index, { ...entries.get(first.index), index: first.index, chapter: item.label,
            chapterEnd: item.fixedEnd ? last.index : null });
          marks.set(first.contentId, entries);
          if (!item.open) joins.push({ start, next: start, visibleCount: pages.filter(page => !page.extra).length,
            files: [...new Set(ranges.map(range => range.file))], ranges });
        }
        walk(item.id, volume);
      }
    }
  }
  walk(null);
  return { files: [...filesInOrder], starts, joins, marks, mapped, pagePositions };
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

function ArchiveGrid({ file, archive, folders, endpoint, columns, rows, top, height, measureRow, pending, error, disabled,
  chapterLabels, joinedStarts, outlines, continuation, onAttach, onSave, onStart, onRename, onRetry, onPreview }: {
  file: SourceFile; archive?: Archive; folders: ReturnType<typeof folderRanges>; endpoint: string; columns: number;
  rows: { row: PreviewRow; offset: number }[]; top: number; height: number;
  measureRow: (element: HTMLDivElement | null) => void | (() => void);
  pending: boolean; error?: string; disabled: boolean;
  chapterLabels: Map<number, string>; joinedStarts: Map<number, MappingJoin>; outlines?: ChapterOutline[]; continuation?: string;
  onAttach?: () => void;
  onSave: (index: number, change: Partial<Mark>) => void;
  onStart: (index: number, last: number | undefined, controlId: string) => void;
  onRename: (index: number, label: string, controlId: string) => void;
  onRetry: () => void; onPreview: (index: number) => void;
}) {
  const marks = useMemo(() => new Map((archive?.review.marks ?? []).map(mark => [mark.index, mark])), [archive?.review.marks]);
  const spans = useMemo(() => new Map([...(archive?.spans ?? []), ...(archive?.starts ?? [])]
    .map(span => [span.firstPage, span.chapter])), [archive?.spans, archive?.starts]);
  const lastChapter = [...marks.values()].filter(mark => mark.chapter).at(-1);
  const outlineByPage = useMemo(() => {
    if (!archive) return [];
    const colors: (string | undefined)[] = [];
    const saved = outlines?.filter(range => range.manifest === archive.review.manifest);
    const detected = archive.spans.filter(span => span.lastPage != null)
      .map((span, index) => ({ first: span.firstPage, count: span.lastPage! - span.firstPage + 1,
        color: chapterOutlines[index % chapterOutlines.length]! }));
    for (const range of saved?.length ? saved : detected)
      for (let index = range.first; index < Math.min(range.first + range.count, archive.paths.length); index++) colors[index] = range.color;
    return colors;
  }, [archive, outlines]);

  function chapterControl(index: number, folder?: FolderRange) {
    const id = folder ? `${chapterControlId(file.id, index)}-folder-${folder.id}` : chapterControlId(file.id, index);
    return <PageChapterControl id={id} chapter={marks.get(index)?.chapter} disabled={disabled}
      onStart={() => onStart(index, folder?.last ?? detectedFolderEnd(archive, index, folders.starts.get(index)), id)}
      onChange={value => {
        if (value === null) onSave(index, { chapter: null, chapterEnd: null });
        else onRename(index, value, id);
      }} />;
  }

  function renderFolder(folder: FolderRange) {
    const index = folder.first;
    const hidden = Array.from({ length: folder.last - index + 1 }, (_, offset) => index + offset)
      .every(page => marks.get(page)?.hidden);
    return <header id={`map-folder-${file.id}-${folder.id}`} key={folder.id}
      className="action-row justify-between rounded-lg border border-line bg-page px-3 py-2">
      <span className="flex min-w-0 items-center gap-2 text-sm font-semibold wrap-anywhere"><Folder size={16} />{folder.name}</span>
      <span className="action-row">{chapterControl(index, folder)}
        <Button variant="ghost" size="compact" disabled={disabled} onClick={() =>
          onSave(index, { extrasEnd: folder.last, restoreExtras: hidden })}>
          {hidden ? 'Restore folder to reader' : 'Mark folder as extras'}
        </Button>
      </span>
    </header>;
  }

  function renderPage(index: number) {
    if (!archive) return null;
    const mark = marks.get(index);
    const detected = spans.get(index);
    const joined = joinedStarts.get(index);
    const endsAtLastPage = mark?.chapterEnd === archive.paths.length - 1;
    const endsAtNextStart = joined?.start.end === archive.paths.length - 1 && joined.files.length === 1;
    return <article key={index} className={`grid min-w-0 gap-2 rounded-lg border border-line bg-panel p-2 ${outlineByPage[index] ? `inset-ring-2 ${outlineByPage[index]}` : ''}`}
      aria-label={`Page ${index + 1}`}>
      <button id={pagePreviewId(file.id, index)} type="button" className="group relative grid aspect-[3/4] w-full cursor-pointer place-items-center overflow-hidden rounded border-0 bg-page p-0"
        aria-label={`Preview page ${index + 1}`} title="Preview page" onClick={() => onPreview(index)}>
        <img loading="lazy" decoding="async" src={pageUrl(endpoint, archive, file, index, true)} alt=""
          className={`size-full object-contain ${mark?.hidden ? 'opacity-50' : ''}`}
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
      {(mark?.hidden || detected || archive.roles[index] === 'front-cover') &&
        <span className="text-xs text-muted">{[mark?.hidden && 'Hidden', detected && detected !== mark?.chapter && `Detected chapter ${detected}`, archive.roles[index] === 'front-cover' && 'Cover'].filter(Boolean).join(' · ')}</span>}
      {chapterControl(index)}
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
    </article>;
  }

  return <section id={`map-file-${file.id}`} aria-label={leaf(file.relativePath)}
    className="absolute inset-x-0 min-w-0" style={{ top, height }}>
    {rows.map(({ row, offset }) => <div key={row.key} ref={measureRow} data-mapping-row={row.key}
      className="absolute inset-x-0 min-w-0" style={{ top: offset }}>
      {row.kind === 'file' && <div className="min-w-0 border-b border-line pb-2">
        <h3 className="m-0 text-base wrap-anywhere">{leaf(file.relativePath)}</h3>
        <p className="m-0 text-sm text-muted wrap-anywhere">{file.relativePath}</p>
        {continuation && <p className="m-0 text-sm text-accent-readable">Continues Chapter {continuation}</p>}
        {archive && onAttach && <Button variant="secondary" size="compact" onClick={onAttach}>Add file to layout</Button>}
      </div>}
      {row.kind === 'loading' && <div className="min-h-52">
        {pending && <p role="status" className="m-0 text-sm text-muted">Loading archive pages…</p>}
        {error && <div className="action-row"><p role="alert" className="m-0 text-sm text-danger">{error}</p>
          <Button variant="ghost" onClick={onRetry}>Retry</Button></div>}
      </div>}
      {row.kind === 'folder' && renderFolder(row.folder)}
      {row.kind === 'pages' && <div className="grid items-start gap-3"
        style={{ gridTemplateColumns: `repeat(${columns}, minmax(0, 1fr))` }}>
        {Array.from({ length: row.end - row.first }, (_, offset) => row.first + offset)
          .map(index => renderPage(index))}
      </div>}
    </div>)}
  </section>;
}

function pageUrl(endpoint: string, archive: Archive, file: SourceFile, index: number, thumbnail = false) {
  return `${endpoint}/${file.contentId}/pages/${index}?${new URLSearchParams({
    file: file.id, manifest: archive.review.manifest, ...(thumbnail && { thumbnail: 'true' }),
  })}`;
}

export function SimplePageMapping({ url, release, layout, files, initialFile, initialVolume, toolbar, footer, busy,
  onClose, onAdvanced, onChange, onSignedOut }: {
  url: string; release: string; layout: Layout; files: SourceFile[]; initialFile?: string; initialVolume?: string;
  toolbar: ReactNode; footer: ReactNode; busy: boolean; onClose: () => void; onAdvanced: () => void;
  onChange: (layout: Layout) => void; onSignedOut: () => void;
}) {
  const endpoint = url + '/page-review';
  const mapping = useMemo(() => mapRelease(layout, files), [layout, files]);
  const [numbering, setNumbering] = useState<'absolute' | 'relative'>('absolute');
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
    sources.find(file => initialVolume != null && volumeOf(file) === initialVolume) ?? sources[0];
  const [active, setActive] = useState(firstFile?.id);
  const [scope, setScope] = useState<'all' | 'one'>(initialFile || initialVolume ? 'one' : 'all');
  const [columns, setColumns] = useState(savedPreviewColumns);
  const [port, setPort] = useState<HTMLDivElement | null>(null);
  const [sourceArchives, setArchives] = useState<Record<string, Archive>>({});
  const archives: Record<string, Archive> = useMemo(() => Object.fromEntries(Object.entries(sourceArchives).map(([id, archive]) => {
    const file = sourceById.get(id);
    const marks = file?.contentId ? mapping.marks.get(file.contentId) : undefined;
    return [id, { ...archive, review: { ...archive.review, marks: [...(marks?.values() ?? [])].sort((a, b) => a.index - b.index) } }];
  })), [sourceArchives, mapping, sourceById]);
  const [loading, setLoading] = useState(new Set<string>());
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [saving, setSaving] = useState<string | null>(null);
  const [rename, setRename] = useState<ChapterRename | null>(null);
  const [insertion, setInsertion] = useState<ChapterInsertion | null>(null);
  const [previewTarget, setPreview] = useState<{ file: SourceFile; index: number } | null>(null);
  const [target, setTarget] = useState<{ id: string; folder?: FolderRange; page?: number }>();
  const [focusedRow, setFocusedRow] = useState<string>();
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
    const pending = requests.current;
    return () => { pending.forEach(controller => controller.abort()); pending.clear(); };
  }, []);
  useEffect(() => {
    if (!active || !sources.some(file => file.id === active)) setActive(firstFile?.id);
  }, [active, firstFile?.id, sources]);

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

  function insertionIndex(file: SourceFile, index: number) {
    const position = mapping.pagePositions.get(file.contentId!)?.get(index);
    const next = position === undefined ? -1 : mapping.starts.findIndex(start => start.position >= position);
    return next < 0 ? mapping.starts.length : next;
  }

  function startChapter(file: SourceFile, index: number, last: number | undefined, controlId: string) {
    const archive = archives[file.id];
    if (!archive || saving || busy) return;
    const nextIndex = insertionIndex(file, index);
    const before = canonicalNumericLabel(mapping.starts[nextIndex - 1]?.chapter ?? null);
    const next = before === null ? 1 : Math.floor(Number(before)) + 1;
    const detected = canonicalNumericLabel(archive.spans.find(span => span.firstPage === index)?.chapter ?? null);
    const label = detected !== null && Number(detected) >= next ? detected : String(next);
    const request: ChapterInsertion = { file, index, last, controlId, label, mode: 'single' };
    const plan = planPageInsertion(mapping.starts, nextIndex, label, false);
    if (plan.error) {
      setErrors(prior => ({ ...prior, save: '' }));
      setInsertion(request);
      return;
    }
    void edit(file, index, 'start', last, label, layout, (message, code) => {
      if (code === 'chapter-number-conflict') setInsertion({ ...request, error: message });
      else setErrors(prior => ({ ...prior, save: message }));
    });
  }

  async function edit(file: SourceFile, index: number, action: string, last?: number, label?: string,
    draft = layout, onFailure = (message: string, _code?: string) => setErrors(prior => ({ ...prior, save: message }))) {
    const archive = archives[file.id];
    if (!archive || saving || busy) return false;
    setSaving(file.id);
    setErrors(prior => ({ ...prior, save: '' }));
    try {
      const response = await fetch(`${url}/${release}/simple-edit`, {
        method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': await getCsrfToken() },
        body: JSON.stringify({ layout: draft, file: file.id, content: file.contentId, manifest: archive.review.manifest,
          index, action, last, label, volume: volumeOf(file) }),
      });
      if (response.status === 401) { onSignedOut(); return false; }
      const result = await response.json();
      if (!response.ok) { onFailure(result.message ?? 'Could not update the release draft.', result.code); return false; }
      onChange(result as Layout);
      return true;
    } catch (error) {
      onFailure(error instanceof Error ? error.message : 'Could not update the release draft.');
      return false;
    } finally { setSaving(null); }
  }

  function save(file: SourceFile, index: number, change: Partial<Mark>) {
    if (change.chapter === null) return edit(file, index, 'remove');
    if (change.hidden !== undefined) return edit(file, index, change.hidden ? 'hide' : 'show');
    if (change.extrasEnd !== undefined) return edit(file, index, change.restoreExtras ? 'restore-folder' : 'extras', change.extrasEnd ?? undefined);
    if (change.chapterEnd !== undefined) return edit(file, index, change.chapterEnd === null ? 'clear-end' : 'end', change.chapterEnd ?? undefined);
  }

  function renumberDraft(changes: ReturnType<typeof planPageRenumbering>['changes']) {
    const labels = new Map(changes.map(change =>
      [mapping.starts.find(start => start.file === change.file && start.index === change.index)?.node, change.label]));
    const items = layout.items.map(item => labels.has(item.id) ? { ...item, label: labels.get(item.id) } : item);
    const chapters = items.filter(item => item.kind === 'chapter');
    if (chapters.some(chapter => labels.has(chapter.id) && chapters.some(other => other.id !== chapter.id &&
      other.parentId === chapter.parentId && comparePublicationLabels(other.label ?? '', chapter.label ?? '') === 0))) return null;
    return { ...layout, items };
  }

  function reviewRename(file: SourceFile, page: number, label: string, controlId: string) {
    const starts = mapping.starts;
    const index = starts.findIndex(start => start.file === file.id && start.index === page);
    if (index === -1) return;
    const single = planPageRenumbering(starts, index, label, false);
    const shift = planPageRenumbering(starts, index, label, true);
    const hasFollowing = index < starts.length - 1;
    setRename({ file, controlId, original: starts[index]!.chapter, label, single, shift, hasFollowing,
      mode: hasFollowing && !shift.error && (shift.changes.length > 1 || single.error) ? 'shift' : 'single' });
  }

  function confirmRename() {
    if (!rename || saving || busy) return;
    const plan = rename[rename.mode];
    if (plan.error) return;
    const draft = renumberDraft(plan.changes);
    if (!draft) {
      setRename({ ...rename, error: 'That chapter number is already used in this volume.' });
      return;
    }
    onChange(draft);
    closeRename(rename);
  }

  function closeRename(request: ChapterRename) {
    setRename(null);
    window.requestAnimationFrame(() => document.getElementById(request.controlId)?.focus());
  }

  const insertionPoint = insertion ? insertionIndex(insertion.file, insertion.index) : -1;
  const insertionPlan = insertion ? planPageInsertion(mapping.starts, insertionPoint, insertion.label, insertion.mode === 'shift') : null;

  function closeInsertion(request: ChapterInsertion) {
    setInsertion(null);
    window.requestAnimationFrame(() => document.getElementById(request.controlId)?.focus());
  }

  async function confirmInsertion() {
    if (!insertion || !insertionPlan || insertionPlan.error || saving || busy) return;
    const label = canonicalNumericLabel(insertion.label);
    if (label === null) return;
    const draft = renumberDraft(insertionPlan.changes);
    if (!draft) {
      setInsertion({ ...insertion, error: 'A shifted chapter would use a number already assigned in its volume.' });
      return;
    }
    const { file, index, last } = insertion;
    if (await edit(file, index, 'start', last, label, draft, message => setInsertion({ ...insertion, error: message })))
      closeInsertion(insertion);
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
  const previewControlId = preview ? `${chapterControlId(preview.file.id, preview.index)}-preview` : '';
  const editsDisabled = !!saving || busy;
  const folderTrees = useMemo(() => Object.fromEntries(Object.entries(sourceArchives).map(([id, archive]) =>
    [id, folderRanges(archive.paths)])), [sourceArchives]);
  const viewport = useMappingViewport(port);
  const gap = .75 * viewport.rem;
  const fittingColumns = Math.max(1, Math.floor((viewport.width + gap) / (10 * viewport.rem + gap)));
  const columnCount = columns === 'auto' ? fittingColumns : Math.min(Number(columns), fittingColumns);
  const shownSources = useMemo(() => scope === 'all' ? sources : sources.filter(file => file.id === active), [scope, sources, active]);
  const { rows, fileRanges } = useMemo(() => previewRows(shownSources, sourceArchives, folderTrees,
    columnCount, viewport.width, viewport.rem), [shownSources, sourceArchives, folderTrees, columnCount, viewport.width, viewport.rem]);
  const { offsets, start, end, measureRow, jumpTo } = useMappingPreviewWindow(port, rows, viewport, columnCount);
  const windowRows = useMemo(() => rows.slice(start, end), [rows, start, end]);
  useEffect(() => {
    for (const row of windowRows) {
      if (row.kind === 'loading') {
        const file = sourceById.get(row.file);
        if (file) load(file);
      }
    }
  }, [windowRows, sourceById, load]);

  const targetIndex = target ? rows.findIndex(row => row.file === target.id && (target.page != null
    ? row.kind === 'pages' && row.first <= target.page && row.end > target.page
    : target.folder ? row.kind === 'folder' && row.folder.id === target.folder.id : row.kind === 'file')) : -1;
  const focusIndex = focusedRow ? rows.findIndex(row => row.key === focusedRow) : -1;
  // Keep the jump destination and the focused control available while the scroll window moves.
  const mountedIndices = new Set(windowRows.map((_, index) => start + index));
  if (targetIndex >= 0) mountedIndices.add(targetIndex);
  if (focusIndex >= 0) {
    for (let index = Math.max(0, focusIndex - 1); index <= Math.min(rows.length - 1, focusIndex + 1); index++)
      mountedIndices.add(index);
  }
  const visibleFiles = new Map<string, { row: PreviewRow; offset: number }[]>();
  for (const index of [...mountedIndices].sort((a, b) => a - b)) {
    const row = rows[index]!;
    const group = visibleFiles.get(row.file) ?? [];
    group.push({ row, offset: offsets[index]! - offsets[fileRanges.get(row.file)!.start]! });
    visibleFiles.set(row.file, group);
  }

  const targetLoaded = !!target && (!!sourceArchives[target.id] || !!errors[target.id]);
  useLayoutEffect(() => {
    if (!port || !target || targetIndex < 0) return;
    const id = target.page != null ? pagePreviewId(target.id, target.page)
      : target.folder ? `map-folder-${target.id}-${target.folder.id}` : `map-file-${target.id}`;
    const element = document.getElementById(id);
    if (!element) return;
    const bounds = element.getBoundingClientRect();
    const delta = bounds.top - port.getBoundingClientRect().top;
    const inset = target.page == null ? viewport.padding : (port.clientHeight - bounds.height) / 2;
    jumpTo(port.scrollTop + delta - inset);
    if (target.page != null && document.activeElement !== element) element.focus({ preventScroll: true });
  }, [port, target, targetIndex, viewport.padding, jumpTo]);

  useLayoutEffect(() => {
    // An unloaded file at the end can only be aligned once its page rows have a height.
    if (targetLoaded && targetIndex >= start && targetIndex < end) setTarget(undefined);
  }, [targetIndex, start, end, targetLoaded]);
  const cancelJump = () => setTarget(undefined);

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
    if (!previewFileId || rename || insertion) return;
    function key(event: KeyboardEvent) {
      if (event.defaultPrevented || (event.target instanceof HTMLElement &&
        (event.target.closest('input, textarea, select') || event.target.isContentEditable))) return;
      if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return;
      event.preventDefault();
      movePreview(event.key === 'ArrowLeft' ? -1 : 1);
    }
    window.addEventListener('keydown', key);
    return () => window.removeEventListener('keydown', key);
  }, [previewFileId, rename, insertion, movePreview]);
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
          <fieldset disabled={editsDisabled} className="action-row m-0 w-full border-0 p-0">{toolbar}</fieldset>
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
          {errors.save && <p role="alert" className="m-0 basis-full text-sm text-danger">{errors.save}</p>}
        </div>
        <div className="grid min-h-0 grid-cols-1 grid-rows-[auto_minmax(0,1fr)] md:grid-cols-[minmax(12rem,17rem)_minmax(0,1fr)] md:grid-rows-1">
          <aside aria-label="File and archive folders" className="max-h-[24dvh] overflow-y-auto border-b border-line p-2 md:max-h-none md:border-r md:border-b-0">
            {groups.map(({ volume, tree }) => <details open key={volume} className="min-w-0 border-b border-line py-1">
              <summary className="cursor-pointer p-1 text-sm font-semibold">{volume ? `Volume ${volume}` : 'Files without a volume'}</summary>
              <SourceTree tree={tree} render={renderSource} />
            </details>)}
          </aside>
          <div ref={setPort} className="min-h-0 overflow-y-auto overscroll-contain p-3 [overflow-anchor:none] sm:p-5"
            aria-label="Source pages"
            onWheel={cancelJump} onPointerDown={cancelJump}
            onKeyDown={event => {
              if (['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Home', 'End', ' '].includes(event.key)) cancelJump();
            }}
            onFocusCapture={event => setFocusedRow((event.target as HTMLElement).closest<HTMLElement>('[data-mapping-row]')?.dataset.mappingRow)}
            onBlurCapture={event => { if (!event.currentTarget.contains(event.relatedTarget)) setFocusedRow(undefined); }}>
            {!sources.length && <p className="text-muted">There are no readable files for this series.</p>}
            <div className="relative min-w-0" style={{ height: offsets.at(-1) }}>
              {[...visibleFiles].map(([fileId, visibleRows]) => {
                const file = sourceById.get(fileId)!;
                const range = fileRanges.get(fileId)!;
                const top = offsets[range.start]!;
                return <ArchiveGrid key={fileId} file={file} archive={archives[fileId]} folders={folderTrees[fileId] ?? emptyFolders}
                  endpoint={endpoint} columns={columnCount} rows={visibleRows} top={top} height={offsets[range.end]! - top} measureRow={measureRow}
                  pending={loading.has(fileId)} error={errors[fileId]} disabled={editsDisabled || !mapping.mapped.has(file.contentId!)}
                  onAttach={!editsDisabled && !mapping.mapped.has(file.contentId!) ? () => void edit(file, 0, 'attach') : undefined}
                  chapterLabels={labelsByFile.get(fileId) ?? new Map()}
                  joinedStarts={new Map(mapping.joins.filter(join => join.start.file === fileId).map(join => [join.start.index, join]))}
                  outlines={outlinesByFile.get(fileId)}
                  continuation={mapping.joins.find(join => join.start.file !== fileId && join.files.includes(fileId))?.start.absolute}
                  onRetry={() => load(file, true)} onSave={(index, change) => void save(file, index, change)}
                  onStart={(index, last, controlId) => startChapter(file, index, last, controlId)}
                  onRename={(index, label, controlId) => reviewRename(file, index, label, controlId)}
                  onPreview={index => setPreview({ file, index })} />;
              })}
            </div>
          </div>
        </div>
      </div>
      <ModalFooter>
        {saving && <span role="status" className="text-sm text-muted">Saving…</span>}
        <fieldset className="action-row m-0 border-0 p-0" disabled={editsDisabled}>{footer}</fieldset>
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
            <PageChapterControl id={previewControlId} chapter={previewMark?.chapter} disabled={editsDisabled || !mapping.mapped.has(preview.file.contentId!)} labeled
              onStart={() => startChapter(preview.file, preview.index,
                detectedFolderEnd(previewArchive, preview.index, folderTrees[preview.file.id]?.starts.get(preview.index)), previewControlId)}
              onChange={value => {
                if (value === null) void save(preview.file, preview.index, { chapter: null, chapterEnd: null });
                else reviewRename(preview.file, preview.index, value, previewControlId);
              }} />
            <PageVisibilityButton index={preview.index} hidden={previewMark?.hidden} disabled={editsDisabled || !mapping.mapped.has(preview.file.contentId!)} labeled
              onToggle={() => void save(preview.file, preview.index, { hidden: !previewMark?.hidden })} />
            {saving && !rename && <span role="status" className="text-sm text-muted">Saving…</span>}
          </div>}
        </div>
      </ModalFooter>
    </Modal>}
    {insertion && insertionPlan && <Modal title={`Start chapter at page ${insertion.index + 1}`} onClose={() => {
      if (!saving) closeInsertion(insertion);
    }}>
      <form id="simple-chapter-insertion" className="grid min-w-0 gap-3" onSubmit={event => {
        event.preventDefault();
        void confirmInsertion();
      }}>
        <p className="m-0 text-sm text-muted wrap-anywhere">{insertion.file.relativePath}</p>
        <label className="grid gap-1 text-sm">Chapter number
          <input className="max-w-40" inputMode="decimal" maxLength={13} autoFocus value={insertion.label} disabled={editsDisabled}
            onChange={event => setInsertion({ ...insertion, label: event.target.value, error: undefined })} />
        </label>
        {insertionPoint < mapping.starts.length && <SegmentedControl label="Chapter numbering" value={insertion.mode} disabled={editsDisabled}
          options={[{ value: 'single', label: 'Only this chapter' }, { value: 'shift', label: 'Shift following chapters' }]}
          onChange={mode => setInsertion({ ...insertion, mode, error: undefined })} />}
        {(insertion.error || insertionPlan.error) && <p className="m-0 text-sm text-danger" role="alert">
          {insertion.error ?? insertionPlan.error}</p>}
        {insertionPlan.restart && <p className="m-0 text-sm text-muted">The shift stops where chapter numbering restarts.</p>}
        <ChapterNumberChanges changes={insertionPlan.changes} sourceById={sourceById} />
      </form>
      <ModalFooter>
        <Button variant="secondary" disabled={!!saving} onClick={() => closeInsertion(insertion)}>Cancel</Button>
        <Button type="submit" form="simple-chapter-insertion" disabled={editsDisabled || !!insertionPlan.error}>Add chapter</Button>
      </ModalFooter>
    </Modal>}
    {rename && <Modal title={`Rename Chapter ${rename.original} to ${rename.label}`} onClose={() => { if (!saving) closeRename(rename); }}>
      <div className="grid min-w-0 gap-3">
        {rename.hasFollowing && <SegmentedControl label="Chapter numbering" value={rename.mode} disabled={editsDisabled}
          options={[{ value: 'single', label: 'This chapter only' }, { value: 'shift', label: 'Shift following chapters' }]}
          onChange={mode => setRename({ ...rename, mode, error: undefined })} />}
        {rename[rename.mode].restart && <p className="m-0 text-sm text-muted">The shift stops where chapter numbering restarts.</p>}
        {(rename.error || rename[rename.mode].error) && <p className="m-0 text-sm text-danger" role="alert">
          {rename.error ?? rename[rename.mode].error}</p>}
        <ChapterNumberChanges changes={rename[rename.mode].changes} sourceById={sourceById} />
      </div>
      <ModalFooter>
        <Button variant="secondary" disabled={!!saving} onClick={() => closeRename(rename)}>Cancel</Button>
        <Button disabled={editsDisabled || !!rename[rename.mode].error} onClick={confirmRename}>
          {rename[rename.mode].changes.length > 1 ? 'Rename chapters' : 'Rename chapter'}
        </Button>
      </ModalFooter>
    </Modal>}
  </>;
}


function ChapterNumberChanges({ changes, sourceById }: {
  changes: ReturnType<typeof planPageRenumbering>['changes']; sourceById: ReadonlyMap<string, SourceFile>;
}) {
  if (!changes.length) return null;
  return <ul aria-label="Chapter number changes" className="m-0 grid list-none divide-y divide-line rounded-lg border border-line p-0">
    {changes.slice(0, 50).map(change => <li key={`${change.file}:${change.index}`} className="grid gap-1 px-3 py-2 text-sm">
      <strong>Chapter {change.chapter} → {change.label}</strong>
      <span className="text-xs text-muted wrap-anywhere">{sourceById.get(change.file)?.relativePath} · Page {change.index + 1}</span>
    </li>)}
    {changes.length > 50 && <li className="px-3 py-2 text-sm text-muted">{changes.length - 50} additional changes</li>}
  </ul>;
}
