import { ArrowRight, Image } from 'lucide-react';
import { useMemo, useState } from 'react';
import { SelectionCheckbox } from './InventorySelection';
import type { Layout } from './ReleaseLayoutEditor';
import type { ReleaseOverview } from './ReleaseCorrespondenceEditor';
import { itemLabel } from './ReleaseMappingTrees';
import { censorshipOptions, colorOptions, EditReleaseTags, EditSourceTags, sourceTypeOptions } from './ReleaseTagsEditor';
import { Select } from './Select';
import type { MapFile } from './seriesStructure';
import { Button, Modal, ModalFooter } from './ui';

export function ReleaseCoverageSummary({ overview, reportedTotal }: { overview: ReleaseOverview; reportedTotal?: number | null }) {
  const statuses = { available: 0, partial: 0, missing: 0, unavailable: 0 };
  let withoutCorrespondence = 0;
  for (const chapter of overview.chapterDetails) {
    if (Object.hasOwn(statuses, chapter.availability)) statuses[chapter.availability as keyof typeof statuses]++;
    withoutCorrespondence += chapter.unresolvedPages;
  }
  const needsReview = overview.correspondence.filter(portion => !portion.verified).length;
  return <dl className="m-0 grid gap-3 text-sm sm:grid-cols-2">
    <div><dt className="font-semibold">Chapter availability</dt><dd className="m-0 text-muted">
      {statuses.available} available · {statuses.partial} partial · {statuses.missing} missing · {statuses.unavailable} unavailable</dd></div>
    <div><dt className="font-semibold">Page assignments</dt><dd className="m-0 text-muted">
      {overview.availablePages} available of {overview.normalPages + overview.extras} mapped · {overview.unassignedPages} unassigned</dd>
      <dd className="m-0 text-muted">{overview.sources} sources{overview.unavailableSources > 0 && ` · ${overview.unavailableSources} unavailable`}
        {overview.unknownSourcePageCounts > 0 && ` · ${overview.unknownSourcePageCounts} with unknown page counts`}</dd></div>
    <div><dt className="font-semibold">Canonical coverage</dt><dd className="m-0 text-muted">
      {overview.coveredCanonicalChapters} fully covered here · {overview.partialCanonicalChapters} partially covered</dd>
      <dd className="m-0 text-muted">{overview.canonicalChapters} identified in the work
        {reportedTotal !== undefined && reportedTotal !== null && ` · ${reportedTotal} reported by metadata`}</dd></div>
    <div><dt className="font-semibold">Correspondence review</dt><dd className="m-0 text-muted">
      {withoutCorrespondence} reading pages without a verified link · {needsReview} links to review</dd></div>
  </dl>;
}

export function ReleaseManagementView({ layout, coverUrl, overview, reportedTotal, showSavedCoverage, checking, onPreview, onChange,
  onMapping, onCorrespondence, rootId, sourceFiles, onSignedOut, onTagsSaved }: {
  layout: Layout; coverUrl?: string; overview?: ReleaseOverview; reportedTotal?: number | null;
  showSavedCoverage: boolean; checking: boolean; onPreview?: () => void; onChange: (changes: Partial<Layout>) => void;
  onMapping: () => void; onCorrespondence: () => void;
  rootId: string; sourceFiles: MapFile[]; onSignedOut: () => void; onTagsSaved: () => void;
}) {
  const [tagFileId, setTagFileId] = useState('');
  const [tagFileSearch, setTagFileSearch] = useState('');
  const tagFile = sourceFiles.find(file => file.id === tagFileId) ?? sourceFiles[0];
  const tagFileMatches = tagFile ? [tagFile, ...sourceFiles.filter(file => file.id !== tagFile.id &&
    file.relativePath.toLowerCase().includes(tagFileSearch.trim().toLowerCase())).slice(0, 49)] : [];
  const volumes = layout.items.filter(item => item.kind === 'volume').length;
  const chapters = layout.items.filter(item => item.kind === 'chapter').length;
  const reading = layout.items.filter(item => item.page && !item.extra).length;
  const extras = layout.items.filter(item => item.extra).length;
  return <section aria-label="Release management" className="grid min-w-0 gap-4">
    <section aria-label="Release details" className="grid min-w-0 gap-4 rounded-lg border border-line p-3 sm:grid-cols-[minmax(7rem,10rem)_minmax(0,1fr)]">
      <div className="grid justify-items-start content-start gap-2">
        <h3 className="m-0 text-sm">Release artwork</h3>
        {coverUrl && <img className="max-h-40 rounded border border-line object-contain" alt="Release cover" src={coverUrl} />}
        <Button icon={Image} variant="secondary" size="compact" onClick={onMapping}>{coverUrl ? 'Choose another page' : 'Choose cover page'}</Button>
        {coverUrl && <Button variant="ghost" size="compact" onClick={() => onChange({ cover: undefined })}>Clear release cover</Button>}
      </div>
      <div className="grid min-w-0 gap-2 sm:grid-cols-2">
        <h3 className="m-0 text-sm sm:col-span-2">Release details</h3>
        <label className="grid gap-1 text-sm">Release name<input value={layout.name} maxLength={160}
          onChange={event => onChange({ name: event.target.value })} /></label>
        <label className="grid gap-1 text-sm">Language code<input value={layout.language ?? ''} maxLength={35}
          onChange={event => onChange({ language: event.target.value })} /></label>
        <label className="grid gap-1 text-sm">Edition<input value={layout.edition ?? ''} maxLength={120}
          onChange={event => onChange({ edition: event.target.value })} /></label>
        <label className="grid gap-1 text-sm">Release group<input value={layout.group ?? ''} maxLength={120}
          onChange={event => onChange({ group: event.target.value })} /></label>
        <label className="grid gap-1 text-sm">Publisher<input value={layout.publisher ?? ''} maxLength={160}
          onChange={event => onChange({ publisher: event.target.value })} /></label>
        <label className="grid gap-1 text-sm sm:col-span-2">Description<textarea value={layout.description ?? ''} maxLength={8000}
          onChange={event => onChange({ description: event.target.value })} /></label>
        <fieldset className="m-0 grid min-w-0 gap-2 border-0 p-0 text-sm sm:col-span-2 lg:grid-cols-3">
          <legend className="mb-2 font-semibold">Release tags</legend>
          <Select label="Censorship" value={layout.censorship ?? 'unknown'} options={censorshipOptions}
            onChange={censorship => onChange({ censorship })} />
          <Select label="Color" value={layout.color ?? 'unknown'} options={colorOptions}
            onChange={color => onChange({ color })} />
          <Select label="Source type" value={layout.sourceType ?? 'unknown'} options={sourceTypeOptions}
            onChange={sourceType => onChange({ sourceType })} />
        </fieldset>
      </div>
    </section>
    <section aria-label="Source file tags" className="grid min-w-0 gap-2 rounded-lg border border-line p-3">
      <h3 className="m-0 text-sm">Source file tags</h3>
      <p className="m-0 text-sm text-muted">Edit censorship, color, source type, language, edition, or group. Tags are saved to the selected files.</p>
      {sourceFiles.length > 50 && <label className="grid min-w-0 gap-1 text-sm">Find a source file
        <input type="search" value={tagFileSearch} onChange={event => setTagFileSearch(event.target.value)} />
      </label>}
      {tagFile ? <div className="grid items-end gap-2 lg:grid-cols-[minmax(0,1fr)_auto]">
        <Select label="Source file" value={tagFile.id} onChange={setTagFileId}
          options={tagFileMatches.map(file => ({ value: file.id, label: file.relativePath }))} />
        <div className="action-row">
          <EditReleaseTags rootId={rootId} fileId={tagFile.id} onSignedOut={onSignedOut} onSaved={onTagsSaved} />
          {sourceFiles.length > 1 && <EditSourceTags rootId={rootId} fileIds={sourceFiles.map(file => file.id)}
            onSignedOut={onSignedOut} onSaved={onTagsSaved} label={`Edit tags for all ${sourceFiles.length} sources`} />}
        </div>
      </div> : <p className="m-0 text-sm text-muted">This layout has no source files yet.</p>}
    </section>
    <section aria-label="Release coverage" className="grid gap-3 rounded-lg border border-line p-3">
      <div className="action-row justify-between">
        <div><h3 className="m-0 text-sm">Release coverage</h3>
          <p className="m-0 text-sm text-muted">{volumes} volumes · {chapters} chapters · {reading} reading pages · {extras} Extras</p></div>
        <div className="action-row">
          {onPreview && <Button variant="secondary" size="compact" disabled={checking} onClick={onPreview}>Preview draft coverage</Button>}
          <Button variant="ghost" size="compact" icon={ArrowRight} onClick={onCorrespondence}>Review correspondence</Button>
        </div>
      </div>
      {checking && <span role="status" className="text-sm text-muted">Checking release coverage…</span>}
      {overview && <>
        {showSavedCoverage && <p className="m-0 text-sm text-muted">Availability and correspondence below reflect the saved revision.</p>}
        <ReleaseCoverageSummary overview={overview} reportedTotal={reportedTotal} />
      </>}
      {onPreview && !overview && !checking && <p className="m-0 text-sm text-muted">Preview the draft to check availability and correspondence before saving.</p>}
    </section>
  </section>;
}

export function CopyReleaseChaptersDialog({ layout, onClose, onCopy }: {
  layout: Layout; onClose: () => void; onCopy: (chapters: ReadonlySet<string>) => void;
}) {
  const [query, setQuery] = useState('');
  const [page, setPage] = useState(0);
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
  const chapters = useMemo(() => {
    const volumes = new Map(layout.items.filter(item => item.kind === 'volume').map(item => [item.id, itemLabel(item)]));
    return layout.items.filter(item => item.kind === 'chapter').map(item => ({ id: item.id,
      label: `${item.parentId ? `${volumes.get(item.parentId)} · ` : ''}${itemLabel(item)}` }));
  }, [layout.items]);
  const filtered = chapters.filter(item => item.label.toLocaleLowerCase().includes(query.trim().toLocaleLowerCase()));
  const size = 24;
  const visible = filtered.slice(page * size, (page + 1) * size);
  const checked = visible.length > 0 && visible.every(item => selected.has(item.id));
  const partial = !checked && visible.some(item => selected.has(item.id));

  function toggle(ids: string[], remove: boolean) {
    setSelected(current => {
      const next = new Set(current);
      for (const id of ids) {
        if (remove) next.delete(id); else next.add(id);
      }
      return next;
    });
  }

  return <Modal title="Copy selected chapters" onClose={onClose}>
    <div className="grid gap-3 text-sm">
      <p className="m-0 text-muted">The new draft includes each selected chapter’s reading pages, Extras and correspondence.</p>
      <label className="grid gap-1">Find chapters to copy<input type="search" value={query}
        onChange={event => { setQuery(event.target.value); setPage(0); }} /></label>
      {visible.length > 0 ? <>
        <SelectionCheckbox label="Select this page" showLabel checked={partial ? 'mixed' : checked}
          onChange={() => toggle(visible.map(item => item.id), checked)} />
        <ul className="m-0 grid list-none gap-1 p-0">
          {visible.map(item => <li key={item.id} className="rounded-lg border border-line p-2">
            <SelectionCheckbox label={item.label} showLabel checked={selected.has(item.id)}
              onChange={() => toggle([item.id], selected.has(item.id))} />
          </li>)}
        </ul>
      </> : <p className="m-0 text-muted">No matching chapters.</p>}
      {filtered.length > size && <nav aria-label="Chapters to copy" className="action-row">
        <Button size="compact" variant="secondary" disabled={page === 0} onClick={() => setPage(page - 1)}>Previous</Button>
        <span className="text-muted">Page {page + 1} of {Math.ceil(filtered.length / size)}</span>
        <Button size="compact" variant="secondary" disabled={(page + 1) * size >= filtered.length} onClick={() => setPage(page + 1)}>Next</Button>
      </nav>}
    </div>
    <ModalFooter>
      <Button variant="secondary" onClick={onClose}>Cancel</Button>
      <Button disabled={!selected.size} onClick={() => onCopy(selected)}>Copy {selected.size} selected</Button>
    </ModalFooter>
  </Modal>;
}
