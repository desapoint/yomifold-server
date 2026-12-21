import { ArrowDown, ArrowUp, Focus, GripVertical, Tag, Trash2 } from 'lucide-react';
import { memo, type RefObject } from 'react';
import { SelectionCheckbox } from './InventorySelection';
import { pageRoles } from './ReleaseCorrespondenceEditor';
import type { LayoutItem } from './ReleaseLayoutEditor';
import { Select } from './Select';
import { Button } from './ui';

export const mappedPageLimit = 80;

export type MappedPageActions = {
  select: (item: LayoutItem, pages: LayoutItem[], extend: boolean) => void;
  startDrag: (id: string) => void;
  endDrag: () => void;
  isDragging: () => boolean;
  drop: (item: LayoutItem, target: string | null, extra: boolean, after: boolean) => void;
  changeRole: (item: LayoutItem, role: string) => void;
  toggleRole: (id: string) => void;
  locate: (item: LayoutItem) => void;
  move: (item: LayoutItem, next: LayoutItem | undefined, after?: boolean) => void;
  remove: (id: string) => void;
  showPage: (target: string | null, extra: boolean, offset: number) => void;
};

type Props = {
  target: string | null;
  extra: boolean;
  entries: LayoutItem[];
  selection: LayoutItem[];
  offset: number;
  rolePage: string | null;
  revealMapped: string | null;
  filesByContent: ReadonlyMap<string | null | undefined, string>;
  actions: RefObject<MappedPageActions | null>;
};

function sameItems(previous: LayoutItem[], next: LayoutItem[]) {
  return previous === next || previous.length === next.length && previous.every((item, index) => item === next[index]);
}

export const MappedReleasePages = memo(function MappedReleasePages({ target, extra, entries, selection, offset, rolePage,
  revealMapped, filesByContent, actions }: Props) {
  const mappedPages = entries.filter(item => item.page);
  const lastOffset = Math.max(0, Math.ceil(mappedPages.length / mappedPageLimit) - 1) * mappedPageLimit;
  const pageOffset = Math.min(offset, lastOffset);
  const positions = new Map(entries.map((item, index) => [item.id, index]));
  const selectedIds = new Set(selection.map(item => item.id));
  return <>
    {mappedPages.length === 0 ? <p className="m-0 text-sm text-muted">No pages mapped here.</p> :
      <ul className="m-0 grid list-none content-start gap-1 p-0" aria-label="Mapped pages">
        {mappedPages.slice(pageOffset, pageOffset + mappedPageLimit).map((item, row) => {
          const number = pageOffset + row + 1;
          const label = `${extra ? 'Extra' : 'Reading page'} ${number}`;
          const page = item.page!;
          const selectedPage = selectedIds.has(item.id);
          const firstSelected = selectedPage ? selection[0]! : item;
          const lastSelected = selectedPage ? selection.at(-1)! : item;
          const before = positions.get(firstSelected.id)! - 1;
          const after = positions.get(lastSelected.id)! + 1;
          return <li key={item.id} draggable id={'mapped-' + item.id} tabIndex={-1}
            onDragStart={event => {
              actions.current?.startDrag(item.id);
              event.dataTransfer.effectAllowed = 'move';
              event.dataTransfer.setData('text/plain', item.id);
            }}
            onDragEnd={() => actions.current?.endDrag()}
            onDragOver={event => { if (actions.current?.isDragging()) event.preventDefault(); }}
            onDrop={event => {
              event.preventDefault();
              const bounds = event.currentTarget.getBoundingClientRect();
              actions.current?.drop(item, target, extra, event.clientY > (bounds.top + bounds.bottom) / 2);
            }}
            className={`grid min-w-0 gap-1 rounded-lg border border-line p-2 ${selectedPage || revealMapped === item.id ? 'bg-accent/10' : ''}`}>
            <div className="flex min-w-0 items-center gap-1">
              <span draggable aria-hidden="true" title="Drag page" className="hidden shrink-0 cursor-grab p-1 active:cursor-grabbing lg:block">
                <GripVertical className="size-4 text-muted" />
              </span>
              <SelectionCheckbox label={`Select ${label.toLowerCase()}`} checked={selectedPage}
                onChange={() => actions.current?.select(item, mappedPages, false)}
                onRangeSelect={() => actions.current?.select(item, mappedPages, true)} />
              <span className="min-w-0 text-sm wrap-anywhere">{label} · Source page {page.index + 1} · {filesByContent.get(page.contentId) ?? 'Unavailable source'}
                {item.role && <span className="text-muted"> · {pageRoles.find(role => role.value === item.role)?.label}</span>}</span>
            </div>
            {rolePage === item.id && <Select label="Page role" value={item.role ?? ''} options={pageRoles}
              onChange={role => actions.current?.changeRole(item, role)} />}
            <div className="action-row">
              <Button icon={Focus} variant="ghost" size="compact" title="Locate source" aria-label="Locate source" onClick={() => actions.current?.locate(item)} />
              <Button icon={Tag} variant="ghost" size="compact" aria-expanded={rolePage === item.id}
                title="Page role" aria-label="Page role" onClick={() => actions.current?.toggleRole(item.id)} />
              <Button icon={ArrowUp} variant="ghost" size="compact" aria-label="Move up" disabled={before < 0}
                onClick={() => actions.current?.move(item, entries[before])} />
              <Button icon={ArrowDown} variant="ghost" size="compact" aria-label="Move down" disabled={after >= entries.length}
                onClick={() => actions.current?.move(item, entries[after], true)} />
              <Button icon={Trash2} variant="ghost" size="compact" aria-label="Remove assignment"
                onClick={() => actions.current?.remove(item.id)} />
            </div>
          </li>;
        })}
      </ul>}
    {mappedPages.length > mappedPageLimit && <div className="action-row">
      <Button variant="secondary" size="compact" disabled={pageOffset === 0}
        onClick={() => actions.current?.showPage(target, extra, pageOffset - mappedPageLimit)}>Previous pages</Button>
      <span className="text-sm text-muted">{pageOffset + 1}–{Math.min(pageOffset + mappedPageLimit, mappedPages.length)} of {mappedPages.length}</span>
      <Button variant="secondary" size="compact" disabled={pageOffset + mappedPageLimit >= mappedPages.length}
        onClick={() => actions.current?.showPage(target, extra, pageOffset + mappedPageLimit)}>Next pages</Button>
    </div>}
  </>;
}, (previous, next) => previous.target === next.target && previous.extra === next.extra &&
  previous.offset === next.offset && previous.rolePage === next.rolePage && previous.revealMapped === next.revealMapped &&
  previous.filesByContent === next.filesByContent && previous.actions === next.actions &&
  sameItems(previous.entries, next.entries) && sameItems(previous.selection, next.selection));
