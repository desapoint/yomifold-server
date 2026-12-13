import { ChevronDown, ChevronRight, Focus, GripVertical, Image, List } from 'lucide-react';
import { useEffect, useMemo, useState } from 'react';
import { Button } from './ui';
import type { LayoutItem } from './ReleaseLayoutEditor';
import { SelectionCheckbox } from './InventorySelection';

export type SourceEntry = { value: string; path: string; index?: number; detail?: string };
type Folder = { path: string; folders: Map<string, Folder>; entries: SourceEntry[]; count: number };
const chunk = 48;

export function SourceTree({ label, entries, active, activeRange, checked, onSelect, onCheck, onLocate, onDrag, onFolderDrag, preview,
  reveal, onFolderSelect, onFolderLocate, onEntryLabel }: {
  label: string; entries: SourceEntry[]; active?: string; activeRange?: { first: number; last: number }; checked?: ReadonlySet<string>;
  onSelect: (entry: SourceEntry, range: boolean) => void; onCheck?: (entry: SourceEntry) => void;
  onLocate?: (entry: SourceEntry) => void; onDrag?: (entry: SourceEntry) => void;
  onFolderDrag?: (entries: SourceEntry[], path: string) => void; preview?: (entry: SourceEntry) => string | undefined;
  reveal?: string; onFolderSelect?: (entries: SourceEntry[]) => void; onFolderLocate?: (entries: SourceEntry[]) => void;
  onEntryLabel?: (entry: SourceEntry) => string;
}) {
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(new Set());
  const [offsets, setOffsets] = useState<Record<string, number>>({});
  const [thumbs, setThumbs] = useState(false);
  const tree = useMemo(() => sourceFolders(entries), [entries]);
  const target = reveal ? entries.find(entry => entry.value === reveal) : undefined;
  const targetId = useMemo(() => `mapping-${crypto.getRandomValues(new Uint32Array(1))[0]}`, []);

  useEffect(() => {
    if (!target) return;
    const frame = requestAnimationFrame(() => {
      const element = document.getElementById(targetId);
      element?.focus({ preventScroll: true });
      element?.scrollIntoView({ block: 'nearest' });
    });
    return () => cancelAnimationFrame(frame);
  }, [reveal, target?.path, targetId]);

  function page<T>(entries: T[], key: string, required = -1) {
    const last = Math.max(0, Math.floor((entries.length - 1) / chunk) * chunk);
    const start = required >= 0 ? Math.floor(required / chunk) * chunk : Math.min(offsets[key] ?? 0, last);
    const controls = entries.length > chunk && <div className="action-row pl-1">
      <Button size="compact" variant="ghost" disabled={start === 0} onClick={() => setOffsets(current => ({...current, [key]: start - chunk}))}>Previous</Button>
      <span className="text-xs text-muted">{start + 1}–{Math.min(start + chunk, entries.length)} of {entries.length}</span>
      <Button size="compact" variant="ghost" disabled={start + chunk >= entries.length}
        onClick={() => setOffsets(current => ({...current, [key]: start + chunk}))}>Next</Button>
    </div>;
    return { entries: entries.slice(start, start + chunk), controls };
  }

  function render(folder: Folder, level = 0) {
    const folders = [...folder.folders];
    const children = page(folders, folder.path + ':folders',
      folders.findIndex(([, child]) => target?.path.startsWith(child.path + '/')));
    const leaves = page(folder.entries, folder.path + ':entries', folder.entries.findIndex(entry => entry.value === reveal));
    return <ul className={`m-0 grid list-none gap-1 ${level ? 'border-l border-line pl-2' : 'p-0'}`}>
      {children.entries.map(([name, child]) => {
        const open = expanded.has(child.path) || !!target?.path.startsWith(child.path + '/');
        const folderEntries = onFolderSelect ? descendants(child) : [];
        const checkedCount = folderEntries.filter(entry => checked?.has(entry.value)).length;
        const folderChecked = checkedCount > 0 && (checkedCount === folderEntries.length || 'mixed');
        return <li key={child.path} className="min-w-0">
          <div className={`flex min-w-0 items-center gap-1 rounded-md border border-line px-1 ${folderChecked ? 'bg-accent/10' : ''}`}
            draggable={!!onFolderDrag} onDragStart={event => {
              event.stopPropagation();
              onFolderDrag?.(onFolderSelect ? folderEntries : descendants(child), child.path);
              event.dataTransfer.effectAllowed = 'copyMove';
              event.dataTransfer.setData('text/plain', child.path);
            }}>
            {onFolderSelect && <SelectionCheckbox label={`Select folder ${child.path}`} checked={folderChecked}
              onChange={() => onFolderSelect(folderEntries)} />}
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
        return <li key={entry.value} className={`flex min-w-0 items-center gap-1 rounded-md border border-line px-1
          ${selected || reveal === entry.value ? 'bg-accent/15' : ''}`}
          draggable={!!onDrag} onDragStart={event => {
            event.stopPropagation(); onDrag?.(entry);
            event.dataTransfer.effectAllowed = 'copyMove';
            event.dataTransfer.setData('text/plain', entry.value);
          }}>
          {onCheck && <SelectionCheckbox checked={checked?.has(entry.value) ?? false} label={`Select ${entry.path}`} onChange={() => onCheck(entry)} />}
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

export function itemLabel(item: LayoutItem) {
  const label = item.kind === 'volume' ? 'Volume' : 'Chapter';
  return item.title ? `${label} ${item.label} · ${item.title}` : `${label} ${item.label}`;
}

export function StructureTree({ nodes, selected, expanded, search, onSelect, onExpand, dragging, onDrop }: {
  nodes: LayoutItem[]; selected: string | null; expanded: ReadonlySet<string>; search: string;
  onSelect: (id: string) => void; onExpand: (id: string) => void; dragging: boolean; onDrop: (id: string, extra: boolean) => void;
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
  const matches = (item: LayoutItem) => itemLabel(item).toLowerCase().includes(query);
  const rows: LayoutItem[] = [];
  for (const item of nodes.filter(item => !item.parentId)) {
    const children = chapters.get(item.id) ?? [];
    const relevant = query ? children.filter(matches) : children;
    if (!matches(item) && relevant.length === 0 && item.id !== selected) continue;
    rows.push(item);
    if (expanded.has(item.id) || query.length > 0 || children.some(child => child.id === selected)) {
      rows.push(...(query ? relevant : children));
    }
  }
  const pageSize = 48;
  const selectedIndex = rows.findIndex(item => item.id === selected);
  const start = Math.min(queryOffset === search ? offset : 0, Math.max(0, Math.floor((rows.length - 1) / pageSize) * pageSize));
  const visible = selectedIndex >= 0 && (selectedIndex < start || selectedIndex >= start + pageSize)
      ? [rows[selectedIndex]!, ...rows.slice(start, start + pageSize)] : rows.slice(start, start + pageSize);
  return <div aria-label="Publication structure tree" role="group" className="grid gap-1">
    {visible.map(item => <div key={item.id}
      className={`action-row min-w-0 rounded-md border p-1 ${item.parentId ? 'ml-4' : ''}
        ${dragging && hovered === item.id ? 'border-accent bg-accent/20 ring-1 ring-accent'
          : dragging ? 'border-dashed border-accent/65 bg-accent/5' : 'border-line'}
        ${selected === item.id ? 'bg-accent/10' : ''}`}
      onDragOver={event => { if (dragging) { event.preventDefault(); setHovered(item.id); } }}
      onDragLeave={event => {
        if (!(event.relatedTarget instanceof Node) || !event.currentTarget.contains(event.relatedTarget)) setHovered(null);
      }}
      onDrop={event => { if (dragging) { event.preventDefault(); setHovered(null); onDrop(item.id, false); } }}>
      {item.kind === 'volume' && <Button variant="ghost" size="compact" aria-expanded={expanded.has(item.id)}
        aria-label={`Toggle ${itemLabel(item)}`} onClick={() => onExpand(item.id)}>{expanded.has(item.id) ? '−' : '+'}</Button>}
      <Button variant="ghost" size="compact" className="min-w-0 grow justify-start"
        aria-pressed={selected === item.id} onClick={() => onSelect(item.id)}>{itemLabel(item)}</Button>
      <Button variant="ghost" size="compact" onClick={() => onSelect(item.id + ':extra')}
        aria-label={itemLabel(item) + ' Extras'}
        onDrop={event => { if (dragging) { event.preventDefault(); event.stopPropagation(); setHovered(null); onDrop(item.id, true); } }}>Extras</Button>
    </div>)}
    {rows.length > pageSize && <div className="action-row">
      <Button variant="ghost" size="compact" disabled={start === 0}
        onClick={() => { setQueryOffset(search); setOffset(start - pageSize); }}>Previous destinations</Button>
      <span className="text-xs text-muted">{start + 1}–{Math.min(start + pageSize, rows.length)} of {rows.length}</span>
      <Button variant="ghost" size="compact" disabled={start + pageSize >= rows.length}
        onClick={() => { setQueryOffset(search); setOffset(start + pageSize); }}>Next destinations</Button>
    </div>}
  </div>;
}
