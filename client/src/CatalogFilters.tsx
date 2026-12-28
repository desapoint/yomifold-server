import { SlidersHorizontal } from 'lucide-react';
import { useId, useState } from 'react';
import type { FormEvent } from 'react';
import { TagRulesFields, useTagNames } from './CollectionControls';
import type { TagRules } from './CollectionControls';
import { publicationStatuses, ROOTS_URL } from './library';
import { readingBadges } from './LibraryCoverSettings';
import { Select } from './Select';
import { Button, FormGroup, Modal, ModalFooter } from './ui';

const ranges = [
  { label: 'Released chapters', min: 'minTotalChapters', max: 'maxTotalChapters', step: 1 },
  { label: 'Indexed chapters', min: 'minAvailableChapters', max: 'maxAvailableChapters', step: 1 },
  { label: 'Indexed pages per released chapter', min: 'minPagesPerChapter', max: 'maxPagesPerChapter', step: 0.01 },
] as const;
type Boundary = typeof ranges[number]['min' | 'max'];
type Availability = 'all' | 'complete' | 'missing' | 'unknown';
const publicationOptions = [{ value: 'all', label: 'Any status' }, ...publicationStatuses] as const;
export const readingOptions = [
  { value: 'all', label: 'All series' },
  { value: 'started', label: 'Started' },
  { value: 'reading', label: readingBadges.reading.label, icon: readingBadges.reading.Icon },
  { value: 'waiting', label: readingBadges.waiting.label, icon: readingBadges.waiting.Icon },
  { value: 'completed', label: readingBadges.completed.label, icon: readingBadges.completed.Icon },
  { value: 'not-started', label: 'Not started' },
] as const;
export type ReadingStatus = typeof readingOptions[number]['value'];
export type CatalogFilterValues = TagRules & {
  coverOnly: boolean; availability: Availability; publicationStatus: typeof publicationOptions[number]['value'];
} & Record<Boundary, string>;
export const defaultCatalogFilters: CatalogFilterValues = {
  includeTags: [], excludeTags: [], coverOnly: false, availability: 'all', publicationStatus: 'all',
  minTotalChapters: '', maxTotalChapters: '', minAvailableChapters: '', maxAvailableChapters: '',
  minPagesPerChapter: '', maxPagesPerChapter: '',
};

export function filterCounts(filters: CatalogFilterValues) {
  const advanced = Number(filters.availability !== 'all') + Number(filters.publicationStatus !== 'all') +
    ranges.filter(range => !!(filters[range.min] || filters[range.max])).length;
  return { advanced, total: advanced + Number(filters.coverOnly) + filters.includeTags.length + filters.excludeTags.length };
}

export function catalogFilterQuery(filters: CatalogFilterValues, library: boolean, reading: ReadingStatus = 'all') {
  const query = new URLSearchParams();
  if (filters.coverOnly) query.set('coverOnly', 'true');
  filters.includeTags.forEach(tag => query.append('includeTag', tag));
  filters.excludeTags.forEach(tag => query.append('excludeTag', tag));
  if (library) {
    if (reading !== 'all') query.set('reading', reading);
    if (filters.publicationStatus !== 'all') query.set('publicationStatus', filters.publicationStatus);
    if (filters.availability !== 'all') query.set('availability', filters.availability);
    for (const range of ranges) {
      if (filters[range.min] !== '') query.set(range.min, filters[range.min]);
      if (filters[range.max] !== '') query.set(range.max, filters[range.max]);
    }
  }
  return query;
}

type Props = {
  rootId: string; version: string; onSignedOut: () => void; library: boolean;
  filters: CatalogFilterValues; onChange: (filters: CatalogFilterValues) => void;
};

export function CatalogFilters({ filters, onChange, ...context }: Props) {
  const [open, setOpen] = useState(false);
  const count = filterCounts(filters).total;
  return <>
    <Button icon={SlidersHorizontal} variant={count ? 'primary' : 'secondary'}
      aria-label={count ? `Filters (${count} active)` : 'Filters'} title="Filters"
      aria-haspopup="dialog" className="h-11 min-w-11 shrink-0 px-2" onClick={() => setOpen(true)}>
      {count > 0 && count}
    </Button>
    {open && <FiltersDialog {...context} filters={filters}
      onChange={next => { onChange(next); setOpen(false); }} onClose={() => setOpen(false)} />}
  </>;
}

function FiltersDialog({ rootId, version, onSignedOut, library, filters, onChange, onClose }: Props & { onClose: () => void }) {
  const formId = useId();
  const [draft, setDraft] = useState(filters);
  const [error, setError] = useState('');
  const { tags, error: tagsError } = useTagNames(`${ROOTS_URL}/${rootId}/tags${library ? '?linkedWorks=true' : ''}`, version, onSignedOut);

  function apply(event: FormEvent) {
    event.preventDefault();
    const invalid = ranges.find(range => draft[range.min] !== '' && draft[range.max] !== '' &&
      Number(draft[range.min]) > Number(draft[range.max]));
    if (invalid) {
      setError(`${invalid.label} minimum must be less than or equal to the maximum.`);
      return;
    }
    onChange(draft);
  }

  return <Modal title="Filters" onClose={onClose}>
    <form id={formId} className="grid gap-4" onSubmit={apply}>
      {tagsError && <p role="alert" className="m-0 text-danger">Could not load saved tags.</p>}
      <FormGroup label="Tags and artwork">
        <TagRulesFields tags={tags} rules={draft} onChange={rules => setDraft(current => ({ ...current, ...rules }))} />
        <label className="flex min-h-11 items-center gap-2 text-sm">
          <input type="checkbox" checked={draft.coverOnly} onChange={event => setDraft(current => ({ ...current, coverOnly: event.target.checked }))} />
          Has cover artwork
        </label>
      </FormGroup>
      {library && <div className="grid min-w-0 gap-3">
        <Select label="Publication status" value={draft.publicationStatus} options={publicationOptions}
          onChange={publicationStatus => setDraft(current => ({ ...current, publicationStatus }))} />
        <Select label="File availability" value={draft.availability}
          options={[{ value: 'all', label: 'All series' }, { value: 'complete', label: 'Known local coverage complete' },
            { value: 'missing', label: 'Known missing' }, { value: 'unknown', label: 'Unknown coverage' }]}
          onChange={availability => setDraft(current => ({ ...current, availability }))} />
        {ranges.map(range => <FormGroup key={range.min} label={range.label} contentClassName="grid-cols-2">
          {[range.min, range.max].map((key, index) => <label key={key} className="grid min-w-0 gap-1 text-sm text-muted">
            {index === 0 ? 'Minimum' : 'Maximum'}
            <input type="number" min="0" max="100000" step={range.step} value={draft[key]}
              aria-label={`${range.label} ${index === 0 ? 'minimum' : 'maximum'}`}
              onChange={event => { setError(''); setDraft(current => ({ ...current, [key]: event.target.value })); }} />
          </label>)}
        </FormGroup>)}
        <p className="m-0 text-xs text-muted">Page ratios use indexed archive pages and the known released chapter total.</p>
      </div>}
      <ModalFooter>
        {error && <p role="alert" className="m-0 w-full text-sm text-danger">{error}</p>}
        <Button variant="ghost" onClick={() => { setError(''); setDraft(defaultCatalogFilters); }}>Reset</Button>
        <Button type="submit" form={formId}>Apply filters</Button>
      </ModalFooter>
    </form>
  </Modal>;
}
