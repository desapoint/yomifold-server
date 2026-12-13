import { ChevronDown, ChevronRight, Focus, GripVertical, Image, List } from 'lucide-react';
import { useEffect, useId, useMemo, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { Button } from './ui';
import type { LayoutItem } from './ReleaseLayoutEditor';
import { SelectionCheckbox } from './InventorySelection';

export type SourceEntry = { value: string; path: string; index?: number; detail?: string };
type Folder = { path: string; folders: Map<string, Folder>; entries: SourceEntry[]; count: number };
const chunk = 48;

export function SourceTree({ label, entries, active, activeRange, checked, onSelect, onCheck, onLocate, onDrag, onFolderDrag, preview,
  reveal, focusReveal = true, onFolderLocate, onEntryLabel, detailsEntry, showEntryContents, onEntryToggle, entryContents }: {
  label: string; entries: SourceEntry[]; active?: string; activeRange?: { first: number; last: number }; checked?: ReadonlySet<string>;
  onSelect: (entry: SourceEntry, range: boolean) => void; onCheck?: (entries: SourceEntry[], extend: boolean) => void;
  onLocate?: (entry: SourceEntry) => void; onDrag?: (entry: SourceEntry) => void;
  onFolderDrag?: (entries: SourceEntry[], path: string) => void; preview?: (entry: SourceEntry) => string | undefined;
  reveal?: string; focusReveal?: boolean; onFolderLocate?: (entries: SourceEntry[]) => void;
  onEntryLabel?: (entry: SourceEntry) => string;
  detailsEntry?: string; showEntryContents?: boolean; onEntryToggle?: (entry: SourceEntry) => void; entryContents?: ReactNode;
}) {
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(new Set());
  const [offsets, setOffsets] = useState<Record<string, number>>({});
  const [thumbs, setThumbs] = useState(false);
  const selectionAnchor = useRef<string>(undefined);
  const tree = useMemo(() => sourceFolders(entries), [entries]);
  const target = reveal ? entries.find(entry => entry.value === reveal) : undefined;
  const targetId = useId();

  useEffect(() => {
    if (!target || !focusReveal) return;
    const frame = requestAnimationFrame(() => {
      const element = document.getElementById(targetId);
      element?.focus({ preventScroll: true });
      element?.scrollIntoView({ block: 'nearest' });
    });
    return () => cancelAnimationFrame(frame);
  }, [reveal, target?.path, targetId, focusReveal]);

  function pageStart(length: number, key: string, required: number) {
    const last = Math.max(0, Math.floor((length - 1) / chunk) * chunk);
    return required >= 0 ? Math.floor(required / chunk) * chunk : Math.min(offsets[key] ?? 0, last);
  }

  function page<T>(entries: T[], key: string, start: number) {
    const controls = entries.length > chunk && <div className="action-row pl-1">
      <Button size="compact" variant="ghost" disabled={start === 0} onClick={() => setOffsets(current => ({...current, [key]: start - chunk}))}>Previous</Button>
      <span className="text-xs text-muted">{start + 1}–{Math.min(start + chunk, entries.length)} of {entries.length}</span>
      <Button size="compact" variant="ghost" disabled={start + chunk >= entries.length}
        onClick={() => setOffsets(current => ({...current, [key]: start + chunk}))}>Next</Button>
    </div>;
    return { entries: entries.slice(start, start + chunk), controls };
  }

  function folderRows(folder: Folder) {
    const folders = [...folder.folders];
    const folderKey = folder.path + ':folders';
    const entryKey = folder.path + ':entries';
    return { folders, folderKey, entryKey,
      folderStart: pageStart(folders.length, folderKey, folders.findIndex(([, child]) => !!target?.path.startsWith(child.path + '/'))),
      entryStart: pageStart(folder.entries.length, entryKey, folder.entries.findIndex(entry => entry.value === reveal)) };
  }

  function isOpen(folder: Folder) {
    return expanded.has(folder.path) || !!target?.path.startsWith(folder.path + '/');
  }

  function check(key: string, group: SourceEntry[], shift: boolean) {
    const anchor = checked?.size ? selectionAnchor.current : undefined;
    if (shift && anchor) {
      const rows: { key: string; folder?: Folder; entry?: SourceEntry }[] = [];
      function collect(folder: Folder) {
        const { folders, folderStart, entryStart } = folderRows(folder);
        for (const [, child] of folders.slice(folderStart, folderStart + chunk)) {
          rows.push({ key: 'folder:' + child.path, folder: child });
          if (isOpen(child)) collect(child);
        }
        for (const entry of folder.entries.slice(entryStart, entryStart + chunk)) rows.push({ key: 'entry:' + entry.value, entry });
      }
      collect(tree);
      const range = selectionBetween(rows, anchor, key, row => row.key);
      if (range) {
        const entries = range.flatMap(row => row.folder ? descendants(row.folder) : [row.entry!]);
        onCheck?.([...new Map(entries.map(entry => [entry.value, entry])).values()], true);
        return;
      }
    }
    selectionAnchor.current = key;
    onCheck?.(group, false);
  }

  function render(folder: Folder, level = 0) {
    const { folders, folderKey, entryKey, folderStart, entryStart } = folderRows(folder);
    const children = page(folders, folderKey, folderStart);
    const leaves = page(folder.entries, entryKey, entryStart);
    return <ul className={`m-0 grid list-none gap-1 ${level ? 'border-l border-line pl-2' : 'p-0'}`}>
      {children.entries.map(([name, child]) => {
        const open = isOpen(child);
        const checkedCount = checked?.size ? descendants(child).filter(entry => checked.has(entry.value)).length : 0;
        const folderChecked = checkedCount > 0 && (checkedCount === child.count || 'mixed');
        return <li key={child.path} className="min-w-0">
          <div className={`flex min-w-0 items-center gap-1 rounded-md border border-line px-1 ${folderChecked ? 'bg-accent/10' : ''}
            ${onFolderDrag ? 'cursor-grab active:cursor-grabbing' : ''}`}
            draggable={!!onFolderDrag} onDragStart={event => {
              event.stopPropagation();
              onFolderDrag?.(descendants(child), child.path);
              event.dataTransfer.effectAllowed = 'copyMove';
              event.dataTransfer.setData('text/plain', child.path);
            }}>
            {onFolderDrag && <GripVertical className="hidden size-4 shrink-0 text-muted lg:block" aria-hidden="true" />}
            {onCheck && <SelectionCheckbox label={`Select folder ${child.path}`} checked={folderChecked}
              onChange={() => check('folder:' + child.path, descendants(child), false)}
              onRangeSelect={() => check('folder:' + child.path, descendants(child), true)} />}
            <Button icon={open ? ChevronDown : ChevronRight} variant="ghost" size="compact" aria-expanded={open}
              title={child.path} className="min-w-0 justify-start wrap-anywhere"
              onClick={() => setExpanded(current => {
                const next = new Set(current);
                if (next.has(child.path)) next.delete(child.path);
                else next.add(child.path);
                return next;
              })}>{name} <span className="text-xs text-muted">({child.count})</span></Button>
            {onFolderLocate && <Button icon={Focus} variant="ghost" size="compact" title="Locate folder in mapping"
              aria-label={`Locate ${child.path} in mapping`} onClick={() => onFolderLocate(descendants(child))} />}
          </div>
          {open && render(child, level + 1)}
        </li>;
      })}
      {children.controls && <li>{children.controls}</li>}
      {leaves.entries.map(entry => {
        const selected = checked?.has(entry.value) || active === entry.value || !!(activeRange && entry.index !== undefined &&
          entry.index >= activeRange.first && entry.index <= activeRange.last);
        const hasDetails = detailsEntry === entry.value;
        const open = hasDetails && !!showEntryContents;
        return <li key={entry.value} className="min-w-0">
          <div className={`flex min-w-0 items-center gap-1 rounded-md border border-line px-1
          ${selected || reveal === entry.value ? 'bg-accent/15' : ''}`}
          draggable={!!onDrag} onDragStart={event => {
            event.stopPropagation(); onDrag?.(entry);
            event.dataTransfer.effectAllowed = 'copyMove';
            event.dataTransfer.setData('text/plain', entry.value);
          }}>
            {onEntryToggle && <Button icon={open ? ChevronDown : ChevronRight} variant="ghost" size="compact"
              aria-label={`Toggle pages for ${entry.path}`} title={open ? 'Hide pages' : 'Show pages'} aria-expanded={open}
              onClick={() => onEntryToggle(entry)} />}
            {onCheck && <SelectionCheckbox checked={checked?.has(entry.value) ?? false} label={`Select ${entry.path}`}
              onChange={() => check('entry:' + entry.value, [entry], false)}
              onRangeSelect={() => check('entry:' + entry.value, [entry], true)} />}
            {thumbs && preview?.(entry) && <img loading="lazy" alt="" className="my-1 h-12 w-8 shrink-0 rounded object-contain" src={preview(entry)} />}
            <button className="flex min-w-0 grow cursor-pointer items-center gap-1 rounded border-0 bg-transparent
              p-2 text-left text-sm text-ink hover:bg-nav-hover focus-visible:outline-2 focus-visible:outline-accent" type="button"
              id={reveal === entry.value ? targetId : undefined} aria-pressed={selected}
              title={entry.path} onClick={event => onSelect(entry, event.shiftKey)}>
              {onDrag && <GripVertical className="hidden size-4 shrink-0 text-muted lg:block" aria-hidden="true" />}
              <span className="min-w-0 wrap-anywhere">
                {onEntryLabel?.(entry) ?? entry.path.split('/').at(-1)}
                {entry.detail && <span className="block text-xs text-muted">{entry.detail}</span>}
              </span>
            </button>
            {onLocate && <Button icon={Focus} variant="ghost" size="compact" title="Locate in mapping" aria-label={`Locate ${entry.path} in mapping`}
              onClick={() => onLocate(entry)} />}
          </div>
          {hasDetails && <div className={open ? 'ms-3 grid min-w-0 gap-2 border-s border-line py-1 ps-2' : 'hidden'}>{entryContents}</div>}
        </li>;
      })}
      {leaves.controls && <li>{leaves.controls}</li>}
    </ul>;
  }

  return <div aria-label={label} role="group" className="grid min-w-0 gap-1">
    {preview && <div className="action-row">
      <Button variant="ghost" size="compact" icon={thumbs ? List : Image} onClick={() => setThumbs(value => !value)}>
        {thumbs ? 'List' : 'Thumbnails'}
      </Button>
    </div>}
    {entries.length ? render(tree) : <p className="m-0 text-sm text-muted">No sources match this view.</p>}
  </div>;
}

function sourceFolders(entries: SourceEntry[]): Folder {
  const root: Folder = { path: '', folders: new Map(), entries: [], count: 0 };
  for (const entry of entries) {
    let folder = root;
    folder.count++;
    for (const part of entry.path.split('/').slice(0, -1).slice(0, 32)) {
      if (!folder.folders.has(part)) folder.folders.set(part,
        { path: [folder.path, part].filter(Boolean).join('/'), folders: new Map(), entries: [], count: 0 });
      folder = folder.folders.get(part)!;
      folder.count++;
    }
    folder.entries.push(entry);
  }
  return root;
}

function descendants(folder: Folder): SourceEntry[] {
  return [...folder.entries, ...[...folder.folders.values()].flatMap(descendants)];
}

export function selectionBetween<T>(rows: readonly T[], anchor: string | undefined, key: string, value: (row: T) => string) {
  if (anchor === undefined) return undefined;
  const first = rows.findIndex(row => value(row) === anchor);
  const last = rows.findIndex(row => value(row) === key);
  return first < 0 || last < 0 ? undefined : rows.slice(Math.min(first, last), Math.max(first, last) + 1);
}

export function itemLabel(item: LayoutItem) {
  const label = item.kind === 'volume' ? 'Volume' : 'Chapter';
  return item.title ? `${label} ${item.label} · ${item.title}` : `${label} ${item.label}`;
}

export function StructureTree({ nodes, selected, expanded, search, onSelect, onExpand, dragging, onDrop,
  openGroups, renderPages, onTogglePages, selectPages, nodeEditor, onDragNode }: {
  nodes: LayoutItem[]; selected: string | null; expanded: ReadonlySet<string>; search: string;
  onSelect: (id: string) => void; onExpand: (id: string) => void; dragging: boolean; onDrop: (id: string, extra: boolean) => void;
  openGroups: ReadonlySet<string>; renderPages: (id: string, extra: boolean) => ReactNode; onTogglePages: (id: string) => void;
  selectPages: (id: string, label: string, branches: string[]) => ReactNode; nodeEditor: (item: LayoutItem) => ReactNode;
  onDragNode: (id: string) => void;
}) {
  const [hovered, setHovered] = useState<string | null>(null);
  const [offset, setOffset] = useState(0);
  const [queryOffset, setQueryOffset] = useState(search);
  const query = search.trim().toLowerCase();
  const chapters = new Map<string, LayoutItem[]>();
  for (const node of nodes) {
    if (!node.parentId) continue;
    const items = chapters.get(node.parentId) ?? [];
    items.push(node);
    chapters.set(node.parentId, items);
  }
  const matchesLabel = (item: LayoutItem) => itemLabel(item).toLowerCase().includes(query);
  const matches = (item: LayoutItem) => item.id === selected || matchesLabel(item);
  const isOpen = (item: LayoutItem) => expanded.has(item.id) || !!query && (chapters.get(item.id)?.some(matches) ?? false);
  const rows: LayoutItem[] = [];
  for (const item of nodes) {
    if (item.parentId) continue;
    const children = chapters.get(item.id) ?? [];
    const relevant = matchesLabel(item) ? children : children.filter(matches);
    if (!matches(item) && !relevant.length) continue;
    rows.push(item);
    if (isOpen(item)) rows.push(...relevant);
  }
  const start = Math.min(queryOffset === search ? offset : 0, Math.max(0, Math.floor((rows.length - 1) / chunk) * chunk));
  const visible = new Set(rows.slice(start, start + chunk).map(item => item.id));
  if (selected) visible.add(selected);
  for (const item of rows) {
    if (item.parentId && visible.has(item.id)) visible.add(item.parentId);
  }
  const roots = rows.filter(item => !item.parentId && visible.has(item.id));
  const visibleChildren = (item: LayoutItem) => chapters.get(item.id)?.filter(child => visible.has(child.id)) ?? [];
  function branchKeys(item: LayoutItem): string[] {
    return isOpen(item) ? [item.id, ...visibleChildren(item).flatMap(branchKeys), `${item.id}:extra`] : [item.id];
  }
  const branches = roots.flatMap(branchKeys);

  function dropProps(id: string, extra: boolean) {
    const key = extra ? id + ':extra' : id;
    return {
      className: `action-row min-w-0 rounded-md border p-1 ${dragging && hovered === key ? 'border-accent bg-accent/20 ring-1 ring-accent'
        : dragging ? 'border-dashed border-accent/65 bg-accent/5' : 'border-line'}`,
      onDragOver: (event: React.DragEvent) => { if (dragging) { event.preventDefault(); setHovered(key); } },
      onDragLeave: (event: React.DragEvent) => {
        if (!(event.relatedTarget instanceof Node) || !event.currentTarget.contains(event.relatedTarget)) setHovered(null);
      },
      onDrop: (event: React.DragEvent) => { if (dragging) { event.preventDefault(); setHovered(null); onDrop(id, extra); } },
    };
  }

  function render(item: LayoutItem): ReactNode {
    const label = itemLabel(item);
    const extraId = item.id + ':extra';
    const extrasOpen = openGroups.has(extraId);
    const open = isOpen(item);
    return <li key={item.id} className="min-w-0">
      <div {...dropProps(item.id, false)} id={'mapped-' + item.id} tabIndex={-1}>
        {selectPages(item.id, label, branches)}
        <Button variant="ghost" size="compact" icon={open ? ChevronDown : ChevronRight}
          aria-expanded={open} aria-label={`Toggle ${label}`} onClick={() => onExpand(item.id)} />
        <Button variant="ghost" size="compact" className="min-w-0 grow justify-start"
          draggable={item.kind === 'chapter'} onDragStart={event => {
            onDragNode(item.id);
            event.dataTransfer.effectAllowed = 'move';
            event.dataTransfer.setData('text/plain', item.id);
          }}
          aria-pressed={selected === item.id} onClick={() => onSelect(item.id)}>{label}</Button>
        {nodeEditor(item)}
      </div>
      {open && <ul className="m-0 ms-3 grid min-w-0 list-none gap-1 border-s border-line py-1 ps-2">
        {openGroups.has(item.id) && <li>{renderPages(item.id, false)}</li>}
        {visibleChildren(item).map(render)}
        <li className="min-w-0">
          <div {...dropProps(item.id, true)}>
            {selectPages(extraId, label + ' Extras', branches)}
            <Button variant="ghost" size="compact" icon={extrasOpen ? ChevronDown : ChevronRight}
              aria-label={label + ' Extras'} aria-expanded={extrasOpen} onClick={() => onTogglePages(extraId)}>Extras</Button>
          </div>
          {extrasOpen && <div className="ms-3 grid min-w-0 gap-2 border-s border-line py-1 ps-2">{renderPages(item.id, true)}</div>}
        </li>
      </ul>}
    </li>;
  }

  return <div aria-label="Publication structure tree" role="group" className="grid min-w-0 gap-1">
    <ul className="m-0 grid min-w-0 list-none gap-1 p-0">{roots.map(render)}</ul>
    {rows.length > chunk && <div className="action-row">
      <Button variant="ghost" size="compact" disabled={start === 0}
        onClick={() => { setQueryOffset(search); setOffset(start - chunk); }}>Previous destinations</Button>
      <span className="text-xs text-muted">{start + 1}–{Math.min(start + chunk, rows.length)} of {rows.length}</span>
      <Button variant="ghost" size="compact" disabled={start + chunk >= rows.length}
        onClick={() => { setQueryOffset(search); setOffset(start + chunk); }}>Next destinations</Button>
    </div>}
  </div>;
}
