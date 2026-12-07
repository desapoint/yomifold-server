import { Check, ChevronDown, Columns2, Eye, Plus } from 'lucide-react';
import { useId, useLayoutEffect, useRef, useState } from 'react';
import type { CandidateReview } from './MetadataCandidateReview';
import { CoverImage } from './SeriesCover';
import { publicationSummary } from './SeriesInfo';
import type { Metadata } from './SeriesInfo';
import { Button } from './ui';
import { libraryCover, type SavedSeriesMatch } from './LibraryAssociation';

export function MetadataSuggestionMenu({ matches, selected, disabled, onSelect, onReview, onOpen, onSearch, loading, localCover, onClear, onAdd, defaultLabel, libraryMatches = [], selectedLibraryId, onSelectLibrary }: {
  matches: Metadata[]; selected: number; disabled: boolean; onClear?: () => void; onAdd?: (candidate: Metadata) => void; defaultLabel?: string; onSelect: (candidate: Metadata) => void;
  onReview?: (review: CandidateReview) => void;
  onOpen?: () => void; onSearch?: () => void; loading?: boolean; localCover?: string;
  libraryMatches?: SavedSeriesMatch[]; selectedLibraryId?: string; onSelectLibrary?: (match: SavedSeriesMatch) => void;
}) {
  const id = useId();
  const trigger = useRef<HTMLButtonElement>(null);
  const popover = useRef<HTMLDivElement>(null);
  const [open, setOpen] = useState(false);

  useLayoutEffect(() => {
    if (!open) return;
    function position() {
      const panel = popover.current;
      const anchor = trigger.current?.parentElement?.getBoundingClientRect();
      if (!panel || !anchor) return;
      const margin = 12;
      const gap = 4;
      const below = window.innerHeight - anchor.bottom - gap - margin;
      const above = anchor.top - gap - margin;
      const width = Math.min(window.innerWidth - 2 * margin, Math.max(anchor.width, 288));
      const opensAbove = below < Math.min(320, panel.scrollHeight) && above > below;
      panel.style.width = `${width}px`;
      panel.style.left = `${Math.max(margin, Math.min(anchor.right - width, window.innerWidth - width - margin))}px`;
      panel.style.maxHeight = `${Math.max(0, opensAbove ? above : below)}px`;
      panel.style.top = `${opensAbove ? anchor.top - gap - panel.offsetHeight : anchor.bottom + gap}px`;
    }
    position();
    popover.current?.querySelector<HTMLElement>('[aria-pressed=true]')?.focus({ preventScroll: true });
    const observer = new ResizeObserver(position);
    const list = popover.current?.querySelector('ul');
    if (list) observer.observe(list);
    window.addEventListener('resize', position);
    window.addEventListener('scroll', position, true);
    return () => {
      observer.disconnect();
      window.removeEventListener('resize', position);
      window.removeEventListener('scroll', position, true);
    };
  }, [open]);

  function act(action: () => void) {
    popover.current?.hidePopover();
    trigger.current?.focus({ preventScroll: true });
    action();
  }

  return <>
    <Button variant="ghost" icon={ChevronDown} ref={trigger} className="size-11 shrink-0 px-0 py-0"
      aria-label="Show metadata matches" title={defaultLabel ?? 'Show metadata matches'} popoverTarget={id} disabled={disabled} />
    <div id={id} ref={popover} popover="auto" role="group" aria-label="Metadata suggestions"
      onToggle={event => { setOpen(event.newState === 'open'); if (event.newState === 'open') onOpen?.(); }}
      className="fixed inset-auto m-0 max-h-[50dvh] w-72 overflow-auto overscroll-contain rounded-xl
        border border-control bg-elevated p-1.5 text-ink shadow-lg">
      <ul className="m-0 grid list-none gap-1 p-0" role="list">
        {onClear && <li><Button variant="ghost" align="start" className="w-full" aria-pressed={selected < 0 && !selectedLibraryId}
          onClick={() => act(onClear)}>No selection</Button></li>}
        {onSelectLibrary && libraryMatches.map(match => <li key={'library/' + match.id}>
          <Button variant="ghost" align="start" className="w-full gap-2 p-1.5 text-start text-ink" disabled={disabled}
            aria-pressed={selectedLibraryId === match.id} onClick={() => act(() => onSelectLibrary(match))}>
            <CoverImage src={libraryCover(match)} className="h-12 w-8 shrink-0 rounded" />
            <span className="min-w-0 flex-1">
              <strong className="block truncate">{match.title}</strong>
              <span className="block text-xs text-muted">Existing Library series · {match.evidence ?? 'Selected work'}</span>
            </span>
            {selectedLibraryId === match.id && <Check className="size-3.5 shrink-0 text-accent-readable" aria-hidden="true" />}
          </Button>
        </li>)}
        {matches.map((candidate, index) => <li key={candidate.sourceKey ?? 'local'}
          className={`flex min-w-0 items-center gap-1 rounded-md pe-0.5 ${index === selected ? 'bg-nav-active' : ''}`}>
          <Button variant="ghost" align="start" className="min-w-0 flex-1 gap-2 p-1.5 text-start text-ink"
            aria-pressed={index === selected} title={`Select ${candidate.title}`} disabled={disabled}
            onClick={() => act(() => onSelect(candidate))}>
            <CoverImage src={!candidate.sourceKey ? localCover : candidate.providerDetails?.coverUrl ?? undefined} className="h-12 w-8 shrink-0 rounded" />
            <span className="min-w-0 flex-1">
              <strong className="block truncate">{candidate.title}</strong>
              <span className="block text-xs text-muted">{candidate.sourceLabel ?? (candidate.sourceKey ? 'Metadata provider' : 'Local metadata')}</span>
              {candidate.sourceKey && <span className="block text-xs text-muted">{publicationSummary(candidate)}</span>}
            </span>
            {index === selected && <Check className="size-3.5 shrink-0 text-accent-readable" aria-hidden="true" />}
          </Button>
          {onAdd && index !== selected && candidate.sourceKey && <Button variant="ghost" icon={Plus}
            size="icon" aria-label={`Add ${candidate.title} to match`} title="Add to match"
            disabled={disabled} onClick={() => act(() => onAdd(candidate))} />}
          {onReview && candidate.sourceKey && <><Button variant="ghost" icon={Columns2} className="size-11 shrink-0 px-0 py-0" aria-label={`Compare ${candidate.title}`}
            title="Compare match" disabled={disabled} onClick={() => act(() => onReview({ index, view: 'compare' }))} />
          <Button variant="ghost" icon={Eye} className="size-11 shrink-0 px-0 py-0" aria-label={`View details for ${candidate.title}`}
            title="View metadata details" disabled={disabled} onClick={() => act(() => onReview({ index, view: 'details' }))} /></>}
        </li>)}
      </ul>
      {loading && <p className="m-2 text-xs text-muted" role="status">Looking up matches…</p>}
      {onSearch && <Button variant="ghost" align="start" className="w-full" onClick={() => act(onSearch)}>Search providers</Button>}
    </div>
  </>;
}
