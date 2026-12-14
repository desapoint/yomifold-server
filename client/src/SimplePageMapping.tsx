import { ArrowLeft, ArrowRight, ChevronRight, Eye, EyeOff, FileArchive, Folder, ListOrdered, Pencil, Settings2, X } from 'lucide-react';
import { Fragment, useEffect, useMemo, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { getCsrfToken } from './api';
import { isReadableArchive } from './library';
import { canonicalNumericLabel, comparePublicationLabels } from './publicationLabelOrder';
import { Select } from './Select';
import type { MapFile } from './seriesStructure';
import { Button, Modal, ModalFooter, SegmentedControl } from './ui';

type SourceFile = MapFile & { extension?: string; volume?: string | null };
type Mark = { index: number; chapter?: string | null; chapterEnd?: number | null; extrasEnd?: number | null; hidden?: boolean };
type Review = { revision: string; manifest: string; marks: Mark[] };
type Span = { chapter: string; firstPage: number; lastPage?: number };
type Archive = { review: Review; paths: string[]; spans: Span[]; starts?: Span[]; roles: Record<string, string> };
type FolderRange = { id: string; name: string; first: number; last: number; children: FolderRange[] };
type FileTree = { folders: Map<string, FileTree>; files: SourceFile[] };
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

function ChapterNumber({ value, disabled, onSave }: { value: string; disabled: boolean; onSave: (label: string | null) => void }) {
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
    <Button size="compact" disabled={disabled} type="submit">Save</Button>
    <Button variant="ghost" size="compact" disabled={disabled} aria-label="Cancel chapter edit" icon={X} onClick={() => setEditing(false)} />
    <Button variant="ghost" size="compact" disabled={disabled} onClick={() => { onSave(null); setEditing(false); }}>Remove start</Button>
    {invalid && <span role="alert" className="text-sm text-danger">Enter a chapter number.</span>}
  </form> : <Button variant="ghost" size="compact" icon={Pencil} disabled={disabled}
    aria-label={`Edit Chapter ${value}`} onClick={() => { setLabel(value); setEditing(true); }}>Chapter {value}</Button>;
}

function ArchiveGrid({ file, archive, endpoint, scope, columns, selected, pending, disabled, onSave, onLoad, onPreview }: {
  file: SourceFile; archive?: Archive; endpoint: string; scope: HTMLElement | null; columns: string;
  selected?: number; pending: boolean; disabled: boolean;
  onSave: (index: number, change: Partial<Mark>, startChapter?: boolean) => void;
  onLoad: () => void; onPreview: (index: number) => void;
}) {
  const [limit, setLimit] = useState(batchSize);
  const [edge, setEdge] = useState<HTMLDivElement | null>(null);
  const folders = useMemo(() => folderRanges(archive?.paths ?? []), [archive?.paths]);
  const marks = useMemo(() => new Map(archive?.review.marks.map(mark => [mark.index, mark])), [archive?.review.marks]);
  const spans = useMemo(() => new Map([...(archive?.spans ?? []), ...(archive?.starts ?? [])].map(span => [span.firstPage, span.chapter])), [archive?.spans, archive?.starts]);
  const extras = useMemo(() => [...marks.values()].filter(mark => mark.extrasEnd != null), [marks]);
  const lastChapter = archive?.review.marks.filter(mark => mark.chapter).at(-1);
  const gridTemplateColumns = columns === 'auto' ? undefined :
    `repeat(auto-fill, minmax(min(100%, max(10rem, calc((100% + var(--preview-gap)) / ${columns} - var(--preview-gap) - .01px))), 1fr))`;
  const visible = Math.max(limit, selected == null ? 0 : selected + batchSize);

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

  function chapterControl(index: number, end?: number) {
    const mark = marks.get(index);
    const knownEnd = archive?.spans.find(span => span.firstPage === index)?.lastPage;
    const detectedFolderEnd = folders.starts.get(index)?.some(folder => folder.last === knownEnd) ? knownEnd : undefined;
    return mark?.chapter ? <ChapterNumber value={mark.chapter} disabled={disabled} onSave={value =>
      onSave(index, { chapter: value, chapterEnd: value ? mark.chapterEnd : null })} />
      : <Button variant="secondary" size="compact" icon={ListOrdered} disabled={disabled}
        onClick={() => onSave(index, { chapterEnd: end ?? detectedFolderEnd ?? null }, true)}>Start chapter here</Button>;
  }

  return <section id={`map-file-${file.id}`} aria-label={leaf(file.relativePath)} className="grid min-w-0 gap-3 scroll-mt-3">
    <div className="min-w-0 border-b border-line pb-2">
      <h3 className="m-0 text-base wrap-anywhere">{leaf(file.relativePath)}</h3>
      <p className="m-0 text-sm text-muted wrap-anywhere">{file.relativePath}</p>
    </div>
    {archive && <div className="grid grid-cols-[repeat(auto-fill,minmax(min(100%,10rem),1fr))] items-start gap-(--preview-gap) [--preview-gap:0.75rem]"
      style={{ gridTemplateColumns }}>
      {archive.paths.slice(0, visible).map((path, index) => {
        const mark = marks.get(index);
        const inExtras = extras.some(extra => extra.index <= index && extra.extrasEnd! >= index);
        const detected = spans.get(index);
        const endsAtLastPage = mark?.chapterEnd === archive.paths.length - 1;
        return <Fragment key={index}>
          {(folders.starts.get(index) ?? []).map(folder => <header id={`map-folder-${file.id}-${folder.id}`} key={folder.id}
            className="action-row col-span-full scroll-mt-3 justify-between rounded-lg border border-line bg-page px-3 py-2">
            <span className="flex min-w-0 items-center gap-2 text-sm font-semibold wrap-anywhere"><Folder size={16} />{folder.name}</span>
            <span className="action-row">{chapterControl(index, folder.last)}
              <Button variant="ghost" size="compact" disabled={disabled} onClick={() =>
                onSave(index, { extrasEnd: mark?.extrasEnd === folder.last ? null : folder.last })}>
                {mark?.extrasEnd === folder.last ? 'Restore folder to reader' : 'Mark folder as extras'}
              </Button>
            </span>
          </header>)}
          <article className="grid min-w-0 gap-2 rounded-lg border border-line bg-panel p-2" aria-label={`Page ${index + 1}`}>
            <button type="button" className="group relative grid aspect-[3/4] w-full cursor-pointer place-items-center overflow-hidden rounded border-0 bg-page p-0"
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
              <Button variant="ghost" size="icon" icon={mark?.hidden ? Eye : EyeOff}
                aria-label={mark?.hidden ? `Restore page ${index + 1} to reader` : `Hide page ${index + 1} from reader`}
                title={mark?.hidden ? 'Restore page to reader' : 'Hide page from reader'} disabled={disabled}
                onClick={() => onSave(index, { hidden: !mark?.hidden })} />
            </div>
            {(mark?.hidden || inExtras || detected || archive.roles[index] === 'front-cover') &&
              <span className="text-xs text-muted">{[mark?.hidden && 'Hidden', inExtras && 'Extra',
                detected && detected !== mark?.chapter && `Detected chapter ${detected}`, archive.roles[index] === 'front-cover' && 'Cover'].filter(Boolean).join(' · ')}</span>}
            {chapterControl(index)}
            {lastChapter?.index === index && <Button variant="secondary" size="compact" icon={endsAtLastPage ? X : undefined}
              disabled={disabled} title={endsAtLastPage ? 'Clear chapter end' : undefined}
              aria-label={endsAtLastPage ? `Clear end for Chapter ${lastChapter.chapter}` : undefined}
              onClick={() => onSave(index, { chapterEnd: endsAtLastPage ? null : archive.paths.length - 1 })}>
              {endsAtLastPage ? `Ends at page ${archive.paths.length.toLocaleString()}` : 'End at last page'}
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
  const sources = useMemo(() => files.filter(file => file.contentId && file.pageCount !== 0 &&
    (!file.extension || isReadableArchive(file.extension))).sort((a, b) => {
    const left = volumeOf(a), right = volumeOf(b);
    const leftChapter = a.coverage?.chapters[0] ?? '', rightChapter = b.coverage?.chapters[0] ?? '';
    return (left && right ? comparePublicationLabels(left, right) : Number(!!right) - Number(!!left)) ||
      (leftChapter && rightChapter ? comparePublicationLabels(leftChapter, rightChapter) : 0) ||
      a.relativePath.localeCompare(b.relativePath, undefined, { numeric: true });
  }), [files]);
  const firstFile = sources.find(file => file.id === initialFile) ??
    sources.find(file => preferredContent && file.contentId === preferredContent) ??
    sources.find(file => initialVolume != null && volumeOf(file) === initialVolume) ?? sources[0];
  const [active, setActive] = useState(firstFile?.id);
  const [scope, setScope] = useState<'all' | 'one'>(initialFile || initialVolume ? 'one' : 'all');
  const [columns, setColumns] = useState(savedPreviewColumns);
  const [port, setPort] = useState<HTMLDivElement | null>(null);
  const [archives, setArchives] = useState<Record<string, Archive>>({});
  const [allMarks, setAllMarks] = useState<Record<string, Mark[]> | null>(null);
  const [loading, setLoading] = useState(new Set<string>());
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [saving, setSaving] = useState<string | null>(null);
  const [preview, setPreview] = useState<{ file: SourceFile; index: number } | null>(null);
  const [target, setTarget] = useState<{ id: string; folder?: FolderRange }>();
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

  useEffect(() => {
    const request = new AbortController();
    void fetch(endpoint, { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw Error();
      const marks = await response.json() as Record<string, Mark[]>;
      if (!request.signal.aborted) setAllMarks(marks);
    }).catch(() => { if (!request.signal.aborted) setErrors(prior => ({ ...prior, series: 'Could not load existing page review.' })); });
    const pending = requests.current;
    return () => { request.abort(); pending.forEach(controller => controller.abort()); pending.clear(); };
  }, [endpoint, onSignedOut]);

  useEffect(() => {
    if (!target) return;
    const key = target.folder ? `map-folder-${target.id}-${target.folder.id}` : `map-file-${target.id}`;
    const element = document.getElementById(key);
    if (element) { element.scrollIntoView({ block: 'start' }); setTarget(undefined); }
  }, [target, scope, archives]);

  function load(file: SourceFile, retry = false) {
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
  }

  function jump(file: SourceFile, folder?: FolderRange) {
    setActive(file.id);
    setTarget({ id: file.id, folder });
    load(file);
  }

  function chapterAfter(file: SourceFile, index: number, archive: Archive) {
    const evidence = [...archive.spans, ...(archive.starts ?? [])];
    const candidates = [...evidence.map(span => ({ index: span.firstPage, chapter: span.chapter })), ...archive.review.marks]
      .filter(mark => mark.index < index && mark.chapter && canonicalNumericLabel(mark.chapter) !== null)
      .sort((a, b) => a.index - b.index);
    let previous = candidates.at(-1)?.chapter;
    for (let position = sources.indexOf(file) - 1; previous == null && position >= 0; position--) {
      const earlier = sources[position]!;
      if (earlier.contentId === file.contentId) continue;
      const earlierSource = archives[earlier.id];
      const previousEvidence = [...(earlierSource?.spans ?? []), ...(earlierSource?.starts ?? [])]
        .map(span => ({ index: span.firstPage, chapter: span.chapter }));
      const reviewed = [...previousEvidence, ...(allMarks?.[earlier.contentId!] ?? [])]
        .filter(mark => mark.chapter && canonicalNumericLabel(mark.chapter) !== null)
        .sort((a, b) => a.index - b.index).at(-1)?.chapter;
      const detected = earlier.coverage?.chapters.map(label => label.split(':').at(-1)!)
        .filter(label => canonicalNumericLabel(label) !== null).sort(comparePublicationLabels).at(-1);
      previous = reviewed ?? detected;
    }
    const assigned = new Set(archive.review.marks.map(mark => mark.chapter));
    let next = previous == null ? 1 : Math.floor(Number(previous)) + 1;
    while (assigned.has(String(next))) next++;
    return String(next);
  }

  async function save(file: SourceFile, index: number, change: Partial<Mark>, startChapter?: boolean) {
    const archive = archives[file.id];
    if (!archive || saving) return;
    const marks = archive.review.marks.filter(mark => mark.index !== index);
    const mark = { index, ...archive.review.marks.find(entry => entry.index === index), ...change };
    if (startChapter) mark.chapter = chapterAfter(file, index, archive);
    if (mark.chapter || mark.hidden || mark.extrasEnd != null) marks.push(mark);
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
      setArchives(prior => Object.fromEntries(Object.entries(prior).map(([id, current]) => {
        if (sources.find(source => source.id === id)?.contentId !== file.contentId) return [id, current];
        const updated = { ...current, review: result as Review };
        return [id, updated];
      })));
      setAllMarks(prior => ({ ...prior, [file.contentId!]: (result as Review).marks }));
      onSaved();
    } catch (error) {
      setErrors(prior => ({ ...prior, save: error instanceof Error ? error.message : 'Could not save the page review.' }));
    } finally { setSaving(null); }
  }

  const previewArchive = preview && archives[preview.file.id];
  const folderTrees = useMemo(() => Object.fromEntries(Object.entries(archives).map(([id, archive]) =>
    [id, folderRanges(archive.paths).roots])), [archives]);
  useEffect(() => {
    if (!previewArchive) return;
    function key(event: KeyboardEvent) {
      if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return;
      event.preventDefault();
      const last = previewArchive!.paths.length - 1;
      const step = event.key === 'ArrowLeft' ? -1 : 1;
      setPreview(prior => prior && { ...prior, index: Math.max(0, Math.min(last, prior.index + step)) });
    }
    window.addEventListener('keydown', key);
    return () => window.removeEventListener('keydown', key);
  }, [previewArchive]);
  function movePreview(amount: number) {
    if (!preview || !previewArchive) return;
    setPreview({ ...preview, index: Math.max(0, Math.min(previewArchive.paths.length - 1, preview.index + amount)) });
  }
  const renderSource = (file: SourceFile) => {
    const archive = archives[file.id];
    const hierarchy = archive && folderTrees[file.id];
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
            <Select label="Previews per row" value={columns} options={previewColumnOptions} onChange={value => {
              setColumns(value);
              try { localStorage.setItem(previewColumnsKey, value); } catch { /* Keep the change for this dialog. */ }
            }} />
            <Button variant="secondary" size="compact" icon={Settings2} disabled={!!saving} onClick={onAdvanced}>Advanced</Button>
          </div>
          {(errors.series || errors.save) && <p role="alert" className="m-0 basis-full text-sm text-danger">{errors.series || errors.save}</p>}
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
                <ArchiveGrid file={file} archive={archives[file.id]} endpoint={endpoint} scope={port} columns={columns} pending={loading.has(file.id)}
                  selected={target?.id === file.id ? target.folder?.first : undefined} disabled={!!saving || allMarks === null}
                  onLoad={() => load(file)} onSave={(index, change, start) => void save(file, index, change, start)}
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
    {preview && previewArchive && <Modal title={`Page ${preview.index + 1}`} wide dismissOnBackdrop onClose={() => setPreview(null)}>
      <div>
        <img src={pageUrl(endpoint, previewArchive, preview.file, preview.index)} alt={leaf(previewArchive.paths[preview.index]!)}
          className="mx-auto block max-h-[72dvh] max-w-full object-contain" />
        <div className="action-row justify-center">
          <Button variant="ghost" size="compact" icon={ArrowLeft} autoFocus disabled={preview.index === 0} onClick={() => movePreview(-1)}>Previous</Button>
          <Button variant="ghost" size="compact" icon={ArrowRight} disabled={preview.index + 1 >= previewArchive.paths.length} onClick={() => movePreview(1)}>Next</Button>
        </div>
      </div>
    </Modal>}
  </>;
}
