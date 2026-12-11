import { ArrowDown, ArrowUp, Copy, Plus, Redo2, Trash2, Undo2 } from 'lucide-react';
import { useEffect, useState } from 'react';
import { getCsrfToken } from './api';
import { Select } from './Select';
import type { MapFile } from './seriesStructure';
import { Button, Modal, ModalFooter, SegmentedControl } from './ui';

type PageReference = { contentId: string; manifest: string; index: number };
type LayoutItem = { id: string; parentId: string | null; kind: 'volume' | 'chapter' | 'page'; label?: string;
  title?: string; page?: PageReference; extra?: boolean };
type Layout = { name: string; language?: string; publisher?: string; description?: string; edition?: string;
  group?: string; cover?: PageReference; items: LayoutItem[] };
type DefaultSources = { mapped: number; alternatives: number; unavailable: number; beyondLayoutLimit: number };
type Edition = { id: string; revision: number; isDefault: boolean; layout: Layout; defaultSources?: DefaultSources };
type Summary = { id: string; revision: number; name: string; isDefault?: boolean };
type Revision = { revision: number; savedAt: string };
type MihonExport = { releaseId: string; order: 'layout' | 'number'; numbering: 'release' | 'sequential' };
type Draft = { baseline: Layout | null; revision: number; past: Layout[]; current: Layout; future: Layout[];
  defaultSources?: DefaultSources };
const visibleLimit = 80;
const assignmentModes = [{ value: 'move', label: 'Move' }, { value: 'add', label: 'Add' }] as const;

type SourceSpan = { chapter: string; volume: string; firstPage: number; lastPage: number };
type Book = { manifestFingerprint: string; pageCount: number; spans: SourceSpan[] };

function releaseId() {
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, '0')).join('');
}

function itemLabel(item: LayoutItem) {
  const label = item.kind === 'volume' ? 'Volume' : 'Chapter';
  return item.title ? `${label} ${item.label} · ${item.title}` : `${label} ${item.label}`;
}

function emptyDraft(layout: Layout, revision: number, newRelease = false): Draft {
  return { baseline: newRelease ? null : layout, current: layout, revision, past: [], future: [] };
}

function dirty(draft: Draft) {
  return JSON.stringify(draft.current) !== JSON.stringify(draft.baseline);
}

export function ReleaseLayoutEditor({ url, files, onClose, onSignedOut }: {
  url: string; files: MapFile[]; onClose: () => void; onSignedOut: () => void;
}) {
  const [releases, setReleases] = useState<Summary[]>([]);
  const [drafts, setDrafts] = useState<Record<string, Draft>>({});
  const [selected, setSelected] = useState('');
  const [destination, setDestination] = useState('');
  const [assignmentMode, setAssignmentMode] = useState<'move' | 'add'>('add');
  const [dragged, setDragged] = useState<string | null>(null);
  const [offset, setOffset] = useState(0);
  const [selectedFile, setSelectedFile] = useState('');
  const [book, setBook] = useState<Book | null>(null);
  const [first, setFirst] = useState('1');
  const [last, setLast] = useState('1');
  const [history, setHistory] = useState<Revision[] | null>(null);
  const [error, setError] = useState('');
  const [autoMapResult, setAutoMapResult] = useState<{ assigned: number; unresolved: number; issues: string[] } | null>(null);
  const [saving, setSaving] = useState(false);
  const [confirmClose, setConfirmClose] = useState(false);
  const [confirmRemoval, setConfirmRemoval] = useState(false);
  const [mihon, setMihon] = useState<MihonExport | null>(null);
  const [exportOpen, setExportOpen] = useState(false);

  const draft = drafts[selected];
  const summary = releases.find(item => item.id === selected);
  const layout = draft?.current;
  const cover = layout?.cover;
  const savedCover = draft?.baseline?.cover;
  const revision = draft?.revision ?? 0;
  const coverUrl = cover && (revision > 0 && cover.contentId === savedCover?.contentId &&
    cover.manifest === savedCover.manifest && cover.index === savedCover.index
    ? `${url}/${selected}/cover?revision=${revision}`
    : `/api/reader/${cover.contentId}/pages/${cover.index}`);
  const nodes = layout?.items.filter(item => item.kind !== 'page') ?? [];
  const nodesById = new Map(nodes.map(item => [item.id, item]));
  const filesByContent = new Map(files.map(file => [file.contentId, file.relativePath]));
  const source = files.find(file => file.id === selectedFile);
  const destinationId = destination.split(':')[0] ?? '';
  const parent = nodesById.has(destinationId) ? destinationId : null;
  const extras = destination.endsWith(':extra');
  const items = layout?.items.filter(item => item.parentId === parent && !!item.extra === extras) ?? [];
  const changed = Object.entries(drafts).filter(([, value]) => dirty(value));
  const canSave = changed.length > 0 && changed.length <= 50 && changed.every(([, value]) => !!value.current.name.trim());
  const pageOffset = Math.min(offset, Math.max(0, Math.ceil(items.length / visibleLimit) - 1) * visibleLimit);
  const parentsWithChildren = new Set(layout?.items.map(item => item.parentId) ?? []);
  const assigned = layout?.items.filter(item => item.page?.contentId === source?.contentId).length ?? 0;

  async function request<T>(path: string, init?: RequestInit) {
    const response = await fetch(path, init);
    if (response.status === 401) onSignedOut();
    if (!response.ok) {
      const failure = await response.json().catch(() => null) as { message?: string } | null;
      throw new Error(failure?.message ?? 'Could not update release layouts.');
    }
    return response.json() as Promise<T>;
  }

  function failed(failure: unknown) {
    setError(failure instanceof Error ? failure.message : 'Could not update release layouts.');
  }

  useEffect(() => {
    const abort = new AbortController();
    void fetch(url, { signal: abort.signal }).then(async response => {
      if (response.status === 401) onSignedOut();
      if (!response.ok) throw new Error('Could not load release layouts.');
      const available = await response.json() as Summary[];
      if (abort.signal.aborted) return;
      setReleases(available);
      setSelected(available[0]?.id ?? '');
    }).catch(failure => { if (!abort.signal.aborted) failed(failure); });
    return () => abort.abort();
  }, [url, onSignedOut]);

  const hasDraft = !!draft;
  useEffect(() => {
    if (!selected || hasDraft) return;
    const abort = new AbortController();
    void fetch(`${url}/${selected}`, { signal: abort.signal }).then(async response => {
      if (response.status === 401) onSignedOut();
      if (!response.ok) throw new Error('Could not load this release.');
      const edition = await response.json() as Edition;
      if (!abort.signal.aborted) setDrafts(current => ({ ...current, [edition.id]: {
        ...emptyDraft(edition.layout, edition.revision), defaultSources: edition.defaultSources,
      } }));
    }).catch(failure => { if (!abort.signal.aborted) failed(failure); });
    return () => abort.abort();
  }, [url, selected, hasDraft, onSignedOut]);

  const contentId = source?.contentId;
  useEffect(() => {
    if (!contentId) return;
    const abort = new AbortController();
    const query = new URLSearchParams({ file: selectedFile });
    void fetch(`${url}/source/${contentId}?${query}`, { signal: abort.signal }).then(async response => {
      if (response.status === 401) onSignedOut();
      if (!response.ok) throw new Error('Could not inspect this source file.');
      const details = await response.json() as Book;
      if (!abort.signal.aborted) {
        setBook(details);
        setLast(String(details.pageCount));
      }
    }).catch(failure => { if (!abort.signal.aborted) failed(failure); });
    return () => abort.abort();
  }, [contentId, url, selectedFile, onSignedOut]);

  function update(next: Layout) {
    setError('');
    setDrafts(current => {
      const previous = current[selected];
      if (!previous) return current;
      return { ...current, [selected]: { ...previous, current: next, past: [...previous.past, previous.current], future: [] } };
    });
  }

  function step(backward: boolean) {
    if (!draft) return;
    const stack = backward ? draft.past : draft.future;
    const next = stack.at(-1);
    if (!next) return;
    setDrafts(current => ({ ...current, [selected]: {
      ...draft, current: next,
      past: backward ? stack.slice(0, -1) : [...draft.past, draft.current],
      future: backward ? [...draft.future, draft.current] : stack.slice(0, -1),
    } }));
  }

  function select(id: string) {
    setError('');
    setAutoMapResult(null);
    setHistory(null);
    setConfirmRemoval(false);
    setDestination('');
    setOffset(0);
    setSelected(id);
  }

  function create(copy?: Layout, includePages = true) {
    const id = releaseId();
    const source = copy?.items.filter(item => includePages || item.kind !== 'page') ?? [];
    const ids = new Map(source.map(item => [item.id, releaseId()]));
    const next = { ...copy, cover: includePages ? copy?.cover : undefined,
      name: copy ? `${copy.name.slice(0, 154)} copy` : 'New release',
      items: source.map(item => ({ ...item, id: ids.get(item.id)!, parentId: item.parentId ? ids.get(item.parentId)! : null })) };
    setReleases(current => [...current, { id, name: next.name, revision: 0 }]);
    setDrafts(current => ({ ...current, [id]: emptyDraft(next, 0, true) }));
    select(id);
  }

  function addNode(kind: 'volume' | 'chapter') {
    if (!layout || extras || parent && (kind === 'volume' || nodesById.get(parent)?.kind !== 'volume')) return;
    const siblings = items.filter(item => item.kind === kind);
    const labels = new Set(siblings.map(item => item.label));
    let candidate = 1;
    while (labels.has(String(candidate))) candidate++;
    const item: LayoutItem = { id: releaseId(), parentId: parent, kind, label: String(candidate) };
    update({ ...layout, items: [...layout.items, item] });
  }

  function addPages() {
    if (!layout || !book || !contentId || !Number.isInteger(+first) || !Number.isInteger(+last) ||
        +first < 1 || +first > +last || +last > book.pageCount) return;
    const used = new Map(layout.items.flatMap(item =>
      item.page?.contentId === contentId ? [[item.page.index, item] as const] : []));
    const moved = new Set<string>();
    const pages: LayoutItem[] = [];
    for (let index = +first - 1; index < +last; index++) {
      const existing = used.get(index);
      if (existing && assignmentMode === 'add') continue;
      if (existing) moved.add(existing.id);
      pages.push({ id: existing?.id ?? releaseId(), kind: 'page', parentId: parent, extra: extras,
        page: { contentId, manifest: book.manifestFingerprint, index } });
    }
    if (pages.length === 0) return setError('Those pages are already in this release.');
    if (layout.items.length + pages.length - moved.size > 16000) return setError('A release can contain up to 16,000 mapped items.');
    update({ ...layout, items: [...layout.items.filter(item => !moved.has(item.id)), ...pages] });
    setOffset(Math.floor((items.filter(item => !moved.has(item.id)).length + pages.length - 1) / visibleLimit) * visibleLimit);
  }

  function autoMap() {
    if (!layout || !book || !contentId) return;
    const destinationNode = parent ? nodesById.get(parent) : undefined;
    const destinationVolume = destinationNode?.kind === 'volume' ? destinationNode
      : destinationNode?.parentId ? nodesById.get(destinationNode.parentId) : undefined;
    const draftItems = [...layout.items];
    const assignedPages = new Map(layout.items.flatMap(item =>
      item.page?.contentId === contentId ? [[item.page.index, item] as const] : []));
    const issues: string[] = [];
    let added = 0;

    for (const span of book.spans) {
      const heading = span.volume ? `Volume ${span.volume} · Chapter ${span.chapter}` : `Chapter ${span.chapter}`;
      if (destinationVolume && destinationVolume.label !== span.volume ||
          destinationNode?.kind === 'chapter' && (destinationNode.label !== span.chapter ||
            (destinationVolume?.label ?? '') !== span.volume)) {
        issues.push(`${heading} is outside the selected destination.`);
        continue;
      }

      const volumes = span.volume ? draftItems.filter(item => item.kind === 'volume' && item.label === span.volume) : [];
      const volume = destinationVolume ?? volumes[0];
      const chapters = draftItems.filter(item => item.kind === 'chapter' && item.parentId === (volume?.id ?? null) &&
        item.label === span.chapter);
      const chapter = destinationNode?.kind === 'chapter' ? destinationNode : chapters[0];
      if ((!destinationVolume && volumes.length > 1) || (destinationNode?.kind !== 'chapter' && chapters.length > 1) ||
          chapter && draftItems.some(item => item.parentId === chapter.id && item.page?.contentId !== contentId && !item.extra)) {
        issues.push(`${heading} has a competing chapter or source assignment.`);
        continue;
      }

      const indices = Array.from({ length: span.lastPage - span.firstPage + 1 }, (_, index) => span.firstPage + index);
      if (indices.some(index => {
        const item = assignedPages.get(index);
        return item && (item.extra || item.parentId !== chapter?.id);
      })) {
        issues.push(`Pages for ${heading} are already assigned to another destination.`);
        continue;
      }

      const volumeId = span.volume ? volume?.id ?? releaseId() : null;
      if (volumeId && !volume) draftItems.push({ id: volumeId, parentId: null, kind: 'volume', label: span.volume });
      const chapterId = chapter?.id ?? releaseId();
      if (!chapter) draftItems.push({ id: chapterId, parentId: volumeId, kind: 'chapter', label: span.chapter });
      for (const index of indices.filter(index => !assignedPages.has(index))) {
        const item: LayoutItem = { id: releaseId(), parentId: chapterId, kind: 'page',
          page: { index, contentId, manifest: book.manifestFingerprint } };
        draftItems.push(item);
        assignedPages.set(index, item);
        added++;
      }
    }

    if (draftItems.length > 16000) return setError('A release can contain up to 16,000 mapped items.');
    if (added) update({ ...layout, items: draftItems });
    if (!book.spans.length) issues.push('The source has no verified chapter page ranges.');
    setAutoMapResult({ assigned: added, unresolved: book.pageCount - assignedPages.size, issues });
  }

  function move(item: LayoutItem, next: LayoutItem | undefined, after = false) {
    if (!layout || !next || next === item) return;
    const reordered = layout.items.filter(candidate => candidate !== item);
    reordered.splice(reordered.indexOf(next) + Number(after), 0, item);
    update({ ...layout, items: reordered });
  }

  function editItem(item: LayoutItem, changes: Partial<LayoutItem>) {
    if (layout) update({ ...layout, items: layout.items.map(current => current.id === item.id ? { ...current, ...changes } : current) });
  }

  async function save(close = false) {
    if (saving || !canSave) return;
    setSaving(true);
    setError('');
    try {
      const editions = await request<Edition[]>(url, { method: 'PUT',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify(changed.map(([id, draft]) => ({ id, layout: draft.current, revision: draft.revision }))) });
      setDrafts(current => {
        const next = { ...current };
        for (const edition of editions) {
          const draft = next[edition.id];
          if (draft) next[edition.id] = { ...draft, revision: edition.revision, current: edition.layout,
            baseline: edition.layout, defaultSources: edition.defaultSources };
        }
        return next;
      });
      setReleases(current => current.map(item => {
        const edition = editions.find(edition => edition.id === item.id);
        return edition ? { id: item.id, name: edition.layout.name, revision: edition.revision, isDefault: edition.isDefault } : item;
      }));
      setHistory(null);
      if (close) onClose();
    } catch (failure) { failed(failure); } finally { setSaving(false); }
  }

  async function retire() {
    if (!draft || !summary || summary.isDefault || !draft.revision || dirty(draft)) return;
    setSaving(true);
    setError('');
    try {
      const response = await fetch(`${url}/${selected}?revision=${draft.revision}`, { method: 'DELETE',
        headers: { 'X-CSRF-Token': await getCsrfToken() } });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error('Could not remove this layout. It may have changed since you opened it.');
      setReleases(current => current.filter(release => release.id !== selected));
      setDrafts(current => {
        const next = { ...current };
        delete next[selected];
        return next;
      });
      select(releases.find(release => release.isDefault)?.id ?? '');
    } catch (failure) { failed(failure); } finally { setSaving(false); }
  }

  async function prior(revision?: number) {
    try {
      if (revision === undefined) setHistory(await request<Revision[]>(`${url}/${selected}/history`));
      else update((await request<Edition>(`${url}/${selected}?revision=${revision}`)).layout);
    } catch (failure) { failed(failure); }
  }

  async function openExport() {
    try {
      const { export: choice } = await request<{ export: MihonExport | null }>(url + '/mihon');
      setMihon(choice ?? { releaseId: '', order: 'layout', numbering: 'sequential' });
      setExportOpen(true);
    } catch (failure) { failed(failure); }
  }

  async function saveExport() {
    if (!mihon || saving) return;
    setSaving(true);
    setError('');
    try {
      const response = await fetch(url + '/mihon', { method: 'PUT',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ export: mihon.releaseId ? mihon : null }) });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(failure?.message ?? 'Could not save Mihon export.');
      }
      setExportOpen(false);
    } catch (failure) { failed(failure); } finally { setSaving(false); }
  }

  function close() {
    if (saving) return;
    if (changed.length > 0) setConfirmClose(true);
    else onClose();
  }

  return <Modal title="Release layouts" wide onClose={close}>
    {error && <p role="alert" className="m-0 text-sm text-danger">{error}</p>}
    <fieldset disabled={saving} className="grid min-w-0 gap-4 border-0 p-0">
      <div className="action-row">
        {releases.length > 0 && <Select label="Release" value={selected} onChange={select}
          options={releases.map(release => ({ value: release.id, label: drafts[release.id]?.current.name ?? release.name }))} />}
        <Button icon={Plus} variant="secondary" onClick={() => create()}>New release</Button>
        <Button icon={Copy} variant="secondary" disabled={!layout} onClick={() => create(layout)}>Copy layout</Button>
        <Button variant="ghost" disabled={!layout} onClick={() => create(layout, false)}>Copy structure</Button>
        <Button icon={Undo2} variant="ghost" disabled={!draft?.past.length} onClick={() => step(true)}>Undo</Button>
        <Button icon={Redo2} variant="ghost" disabled={!draft?.future.length} onClick={() => step(false)}>Redo</Button>
        <Button variant="ghost" disabled={!draft?.revision} onClick={() => void prior()}>History</Button>
        <Button variant="ghost" onClick={() => void openExport()}>Mihon export</Button>
        {summary && !summary.isDefault && <Button icon={Trash2} variant="ghost" disabled={!draft?.revision || dirty(draft)}
          onClick={() => setConfirmRemoval(true)}>Remove release</Button>}
      </div>
      {exportOpen && mihon && <section className="grid gap-2 rounded-lg border border-line p-3" aria-label="Mihon export">
        <h3 className="m-0 text-sm">Mihon export</h3>
        <div className="grid gap-2 sm:grid-cols-3">
          <Select label="Export release" value={mihon.releaseId} onChange={releaseId => setMihon({ ...mihon, releaseId })}
            options={[{ value: '', label: 'Existing library chapters' },
              ...releases.filter(release => release.revision > 0).map(release => ({ value: release.id, label: release.name }))]} />
          <Select label="Export order" value={mihon.order} onChange={order => setMihon({ ...mihon, order })}
            options={[{ value: 'layout', label: 'Release order' }, { value: 'number', label: 'Volume and chapter number' }]} />
          <Select label="Mihon chapter numbers" value={mihon.numbering} onChange={numbering => setMihon({ ...mihon, numbering })}
            options={[{ value: 'sequential', label: 'Sequential numbers' }, { value: 'release', label: 'Release labels' }]} />
        </div>
        <div className="action-row">
          <Button variant="secondary" onClick={() => setExportOpen(false)}>Cancel</Button>
          <Button onClick={() => void saveExport()}>Save Mihon export</Button>
        </div>
      </section>}
      {confirmRemoval && <div className="action-row rounded-lg border border-line p-3">
        <span className="text-sm">Remove {layout?.name} and keep its source files?</span>
        <Button variant="secondary" onClick={() => setConfirmRemoval(false)}>Cancel</Button>
        <Button variant="secondary" onClick={() => void retire()}>Remove layout only</Button>
      </div>}
      {history && <section aria-label="Saved revisions" className="action-row">
        {history.map(revision => <Button key={revision.revision} variant="secondary" size="compact" onClick={() => void prior(revision.revision)}>
          Revision {revision.revision} · {new Date(revision.savedAt).toLocaleDateString()}</Button>)}
      </section>}
      {layout && <div className="grid gap-4 md:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]">
        <section aria-label="Source files" className="grid content-start gap-3 rounded-lg border border-line p-3">
          <h3 className="m-0 text-sm">Source files</h3>
          {draft?.defaultSources && <p className="m-0 text-sm text-muted">
            {draft.defaultSources.mapped} sources mapped from this folder.
            {draft.defaultSources.alternatives > 0 && ` ${draft.defaultSources.alternatives} alternatives are available below.`}
            {draft.defaultSources.unavailable > 0 && ` ${draft.defaultSources.unavailable} could not be read.`}
            {draft.defaultSources.beyondLayoutLimit > 0 && ` ${draft.defaultSources.beyondLayoutLimit} exceed this layout’s page limit.`}
          </p>}
          <Select label="Source file" value={selectedFile} onChange={id => { setBook(null); setAutoMapResult(null); setSelectedFile(id); setFirst('1'); }}
            options={[{ value: '', label: 'Choose a file' }, ...files.filter(file => !!file.contentId)
              .map(file => ({ value: file.id, label: file.relativePath }))]} />
          {book && <><p className="m-0 text-sm text-muted">{assigned} of {book.pageCount} pages assigned in this release</p>
            <div className="grid grid-cols-2 gap-2">
            <label className="grid gap-1 text-sm">First page<input type="number" min="1" max={book.pageCount}
              value={first} onChange={event => setFirst(event.target.value)} /></label>
            <label className="grid gap-1 text-sm">Last page<input type="number" min={first || '1'} max={book.pageCount}
              value={last} onChange={event => setLast(event.target.value)} /></label>
          </div>
          <SegmentedControl label="Page assignment mode" value={assignmentMode} options={assignmentModes} onChange={setAssignmentMode} />
          <Button variant="secondary" onClick={addPages}>{assignmentMode === 'add' ? 'Add' : 'Move'} pages to destination</Button>
          <Button variant="ghost" disabled={extras} onClick={autoMap}>Auto-map verified chapters</Button>
          <Button variant="ghost" disabled={!contentId || !Number.isInteger(+first) || +first < 1 || +first > book.pageCount}
            onClick={() => {
              if (contentId) update({ ...layout, cover: { contentId, manifest: book.manifestFingerprint, index: +first - 1 } });
            }}>Use first selected page as release cover</Button></>}
          {coverUrl && <div className="grid justify-items-start gap-2">
            <img className="max-h-40 max-w-full rounded-md object-contain" alt="Release cover"
              src={coverUrl} />
            <Button variant="ghost" onClick={() => update({ ...layout, cover: undefined })}>Clear release cover</Button>
          </div>}
          {autoMapResult && <details open className="rounded-lg border border-line p-2 text-sm">
            <summary>{autoMapResult.assigned} pages added · {autoMapResult.unresolved} still unassigned</summary>
            {!!autoMapResult.issues.length && <ul className="mb-0 grid gap-1 pl-5">
              {autoMapResult.issues.map(issue => <li key={issue}>{issue}</li>)}
            </ul>}
          </details>}
        </section>
        <section aria-label="Mapped structure" className="grid min-w-0 gap-3 rounded-lg border border-line p-3">
          <div className="grid gap-2 sm:grid-cols-2">
            <label className="grid gap-1 text-sm">Release name<input value={layout.name} maxLength={160}
              onChange={event => update({ ...layout, name: event.target.value })} /></label>
            <label className="grid gap-1 text-sm">Language code<input value={layout.language ?? ''} maxLength={35}
              onChange={event => update({ ...layout, language: event.target.value })} /></label>
            <label className="grid gap-1 text-sm">Edition<input value={layout.edition ?? ''} maxLength={120}
              onChange={event => update({ ...layout, edition: event.target.value })} /></label>
            <label className="grid gap-1 text-sm">Release group<input value={layout.group ?? ''} maxLength={120}
              onChange={event => update({ ...layout, group: event.target.value })} /></label>
            <label className="grid gap-1 text-sm">Publisher<input value={layout.publisher ?? ''} maxLength={160}
              onChange={event => update({ ...layout, publisher: event.target.value })} /></label>
            <label className="grid gap-1 text-sm">Description<textarea value={layout.description ?? ''} maxLength={8000}
              onChange={event => update({ ...layout, description: event.target.value })} /></label>
          </div>
          <Select label="Destination" value={(parent ?? '') + (extras ? ':extra' : '')} onChange={value => { setDestination(value); setOffset(0); }} options={[
            { value: '', label: 'Series pages' }, { value: ':extra', label: 'Series Extras' },
            ...nodes.flatMap(item => [
              { value: item.id, label: itemLabel(item) },
              { value: item.id + ':extra', label: itemLabel(item) + ' · Extras' },
            ]),
          ]} />
          <div className="action-row">
            <Button variant="secondary" disabled={!!parent || extras} onClick={() => addNode('volume')}>Add volume</Button>
            <Button variant="secondary" disabled={extras || !!parent && nodesById.get(parent)?.kind !== 'volume'}
              onClick={() => addNode('chapter')}>Add chapter</Button>
          </div>
          <ul className="m-0 grid max-h-80 list-none content-start gap-1 overflow-auto p-0" aria-label="Mapped pages and publication entries">
            {items.slice(pageOffset, pageOffset + visibleLimit).map((item, row) => <li key={item.id} draggable
              onDragStart={event => { setDragged(item.id); event.dataTransfer.effectAllowed = 'move'; }}
              onDragEnd={() => setDragged(null)}
              onDragOver={event => { if (dragged) event.preventDefault(); }}
              onDrop={event => {
                event.preventDefault();
                const source = items.find(entry => entry.id === dragged);
                const bounds = event.currentTarget.getBoundingClientRect();
                if (source) move(source, item, event.clientY > (bounds.top + bounds.bottom) / 2);
                setDragged(null);
              }}
              className="grid min-w-0 grid-cols-[minmax(0,1fr)_auto] items-center gap-2 rounded-lg border border-line p-2">
              {item.page ? <span className="text-sm wrap-anywhere">Page {item.page.index + 1} · {filesByContent.get(item.page.contentId) ?? 'Unavailable source'}</span> :
                <div className="grid gap-1 sm:grid-cols-[5rem_minmax(0,1fr)]">
                  <input aria-label={item.kind === 'volume' ? 'Volume number' : 'Chapter number'} maxLength={100}
                    value={item.label ?? ''} onChange={event => editItem(item, { label: event.target.value })} />
                  <input aria-label="Title" placeholder={item.kind === 'volume' ? 'Volume title' : 'Chapter title'} maxLength={200}
                    value={item.title ?? ''} onChange={event => editItem(item, { title: event.target.value })} />
                </div>}
              <div className="action-row">
                <Button icon={ArrowUp} variant="ghost" size="compact" aria-label="Move up" disabled={pageOffset + row === 0}
                  onClick={() => move(item, items[pageOffset + row - 1])} />
                <Button icon={ArrowDown} variant="ghost" size="compact" aria-label="Move down" disabled={pageOffset + row === items.length - 1}
                  onClick={() => move(item, items[pageOffset + row + 1], true)} />
                <Button icon={Trash2} variant="ghost" size="compact" aria-label="Remove assignment"
                  disabled={parentsWithChildren.has(item.id)}
                  onClick={() => update({ ...layout, items: layout.items.filter(entry => entry.id !== item.id) })} />
              </div>
            </li>)}
          </ul>
          {items.length > visibleLimit && <div className="action-row">
            <Button variant="secondary" size="compact" disabled={pageOffset === 0} onClick={() => setOffset(pageOffset - visibleLimit)}>Previous entries</Button>
            <span className="text-sm text-muted">{pageOffset + 1}–{Math.min(pageOffset + visibleLimit, items.length)} of {items.length}</span>
            <Button variant="secondary" size="compact" disabled={pageOffset + visibleLimit >= items.length}
              onClick={() => setOffset(pageOffset + visibleLimit)}>Next entries</Button>
          </div>}
        </section>
      </div>}
    </fieldset>
    <ModalFooter>
      {confirmClose ? <>
        <span role="status" className="text-sm text-muted">Discard unsaved layout changes?</span>
        <Button variant="secondary" onClick={() => setConfirmClose(false)}>Keep editing</Button>
        <Button variant="ghost" onClick={onClose}>Discard drafts</Button>
      </> : <Button variant="secondary" disabled={saving} onClick={close}>Close</Button>}
      <Button disabled={saving || !canSave} onClick={() => void save(confirmClose)}>
        {saving ? 'Saving…' : changed.length > 1 ? 'Save release layouts' : 'Save release layout'}</Button>
    </ModalFooter>
  </Modal>;
}
