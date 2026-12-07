import { useEffect, useMemo, useState } from 'react';
import type { ReactNode } from 'react';
import { getCsrfToken } from './api';
import { PageControls, useInventoryPage } from './CatalogInventory';
import { ROOTS_URL, seriesReaderHref } from './library';
import { useToast } from './Toast';
import { chapterReferenceKey } from './seriesChapterMap';
import type { MangaDexChapter } from './seriesChapterMap';
import { ActionLink, Button, Modal, ModalFooter, SearchField } from './ui';

type Chapter = {
  id: string; label: string; volume: string | null; edition: string | null; canonicalId: string;
  canonicalLabel: string; canonicalVolume: string | null; canonicalEdition: string | null;
  releases: number; completed: boolean | null; preferredContentId: string | null; resolution: string;
  completionConflict: boolean; preferenceConflict: boolean;
};
type Mapping = { referenceId: string; expectedId: string; canonicalId: string | null };
type Impact = { revision: string; releases: number; completionRecords: number; preferenceRecords: number };
type Props = { rootId: string; seriesKey: string; published?: boolean; version: string; onSignedOut: () => void; onChange?: () => void };

function label(chapter: Pick<Chapter, 'label' | 'volume' | 'edition'>) {
  return [chapter.edition ?? 'Chapter', chapter.volume && `Vol. ${chapter.volume}`, chapter.label].filter(Boolean).join(' · ');
}

export function ChapterIdentityReview({ rootId, seriesKey, published, version, onSignedOut, onChange, references }: Props & {
  references: MangaDexChapter[];
}) {
  const [revision, setRevision] = useState(0);
  const byChapter = useMemo(() => {
    const result = new Map<string, MangaDexChapter[]>();
    for (const reference of references) {
      if (!reference.chapter) continue;
      const key = chapterReferenceKey(reference.chapter);
      const entries = result.get(key) ?? [];
      entries.push(reference);
      result.set(key, entries);
    }
    return result;
  }, [references]);
  const [reference, setReference] = useState<Chapter | null>(null);
  const [releases, setReleases] = useState<Chapter | null>(null);
  const [busy, setBusy] = useState(false);
  const [review, setReview] = useState<{ source: Chapter; target: Chapter | null; impact: Impact } | null>(null);
  const notify = useToast();
  const seriesUrl = `${ROOTS_URL}/${rootId}/series/${seriesKey}`;
  const path = seriesUrl + '/chapter-model';
  const query = { published: String(!!published) };
  const currentVersion = `${version}:${revision}`;

  async function send(endpoint: string, method: 'POST' | 'PUT', change: object) {
    const response = await fetch(endpoint + '?' + new URLSearchParams(query), { method, headers: {
      'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken(),
    }, body: JSON.stringify(change) });
    if (response.status === 401) {
      onSignedOut();
      return null;
    }
    if (!response.ok) {
      const error = await response.json().catch(() => null) as { message?: string } | null;
      throw new Error(error?.message ?? 'Could not update the chapter mapping.');
    }
    return response;
  }

  const mapping = (source: Chapter, target: Chapter | null): Mapping =>
    ({ referenceId: source.id, expectedId: source.canonicalId, canonicalId: target?.id ?? null });

  async function preview(source: Chapter, target: Chapter | null) {
    setBusy(true);
    try {
      const response = await send(path + '/preview', 'POST', mapping(source, target));
      if (response) setReview({ source, target, impact: await response.json() as Impact });
    } catch (failure) {
      notify('error', failure instanceof Error ? failure.message : 'Could not review the chapter mapping.');
    } finally {
      setBusy(false);
    }
  }

  async function save() {
    if (!review) return;
    setBusy(true);
    try {
      const response = await send(path, 'PUT', { ...mapping(review.source, review.target), revision: review.impact.revision });
      if (!response) return;
      setReview(null);
      setReference(null);
      setRevision(value => value + 1);
      onChange?.();
      notify('success', review.target ? 'Chapter mapping saved.' : 'Chapter mapping removed.');
    } catch (failure) {
      setReview(null);
      notify('error', failure instanceof Error ? failure.message : 'Could not save the chapter mapping.');
    } finally {
      setBusy(false);
    }
  }

  const providerEvidence = (chapter: Chapter) => byChapter.get(chapterReferenceKey(chapter.label)) ?? [];

  return <>
    <section aria-label="Review chapter identities" className="grid gap-3">
      <p className="m-0 text-sm text-muted">Link labels that identify the same chapter across editions. Review the affected files, read status, and preferred releases before saving.</p>
      {reference ? <div className="grid items-start gap-3 md:grid-cols-2">
        <section aria-label="Source chapter" className="grid gap-2 rounded-lg border border-line p-3">
          <h3 className="m-0 text-sm font-semibold">Source chapter</h3>
          <ChapterDetails chapter={reference} references={providerEvidence(reference)} />
          <div className="action-row">
            {reference.releases > 0 && <Button variant="ghost" size="compact" onClick={() => setReleases(reference)}>View releases</Button>}
            <Button variant="secondary" size="compact" disabled={busy} onClick={() => setReference(null)}>Choose another source</Button>
          </div>
        </section>
        <section aria-label="Target chapter" className="grid gap-2">
          <h3 className="m-0 text-sm font-semibold">Choose the matching chapter</h3>
          <ChapterList path={path} published={published} version={currentVersion} onSignedOut={onSignedOut}
            referencesFor={providerEvidence} render={chapter => chapter.id !== reference.id && chapter.id === chapter.canonicalId &&
              <Button variant="secondary" size="compact" disabled={busy} onClick={() => void preview(reference, chapter)}>Review mapping</Button>} />
        </section>
      </div> : <ChapterList path={path} published={published} version={currentVersion} onSignedOut={onSignedOut}
        referencesFor={providerEvidence} render={chapter => <div className="action-row justify-end">
          {(chapter.releases > 0 || chapter.completionConflict || chapter.preferenceConflict) &&
            <Button variant="ghost" size="compact" onClick={() => setReleases(chapter)}>
              {chapter.releases > 0 ? 'View releases' : 'Review saved status'}
            </Button>}
          <Button variant="secondary" size="compact" disabled={busy} onClick={() => setReference(chapter)}>Map chapter</Button>
          {chapter.canonicalId !== chapter.id && <Button variant="ghost" size="compact" disabled={busy}
            onClick={() => void preview(chapter, null)}>Remove mapping</Button>}
        </div>} />}
    </section>
    {review && <Modal title={review.target ? 'Review chapter mapping' : 'Review mapping removal'} onClose={() => { if (!busy) setReview(null); }}>
      <p>{review.target ? `Link ${label(review.source)} to ${label(review.target)}.` : `Separate ${label(review.source)}.`}</p>
      <ul className="grid gap-2 pl-5 text-sm">
        <li>{review.impact.releases} linked files</li>
        <li>{review.impact.completionRecords} saved reading marks</li>
        <li>{review.impact.preferenceRecords} saved release preferences</li>
      </ul>
      <p className="text-sm text-muted">File positions stay with their files. Conflicting saved marks or preferences remain available for review.</p>
      <ModalFooter>
        <Button variant="secondary" disabled={busy} onClick={() => setReview(null)}>Cancel</Button>
        <Button disabled={busy} onClick={() => void save()}>{review.target ? 'Confirm mapping' : 'Remove mapping'}</Button>
      </ModalFooter>
    </Modal>}
    {releases && <MappedReleases url={`${path}/${releases.id}/releases?published=${!!published}`} chapter={releases}
      rootId={rootId} seriesKey={seriesKey} preview={published === false} onSignedOut={onSignedOut} onClose={() => setReleases(null)}
      onUpdate={async (field, value) => {
        const result = await send(path + `/${releases.id}/${field}`, 'PUT', value);
        if (result) {
          setReleases(null);
          setRevision(current => current + 1);
          onChange?.();
        }
      }} />}
  </>;
}

function ChapterDetails({ chapter, references }: { chapter: Chapter; references: MangaDexChapter[] }) {
  const byVolume = new Map<string | null, MangaDexChapter[]>();
  for (const reference of references) {
    const entries = byVolume.get(reference.volume) ?? [];
    entries.push(reference);
    byVolume.set(reference.volume, entries);
  }
  return <div className="min-w-0 text-sm wrap-anywhere">
    <strong>{label(chapter)}</strong>
    <p className="m-0 text-xs text-muted">
      {chapter.canonicalId !== chapter.id
        ? `Mapped to ${label({ label: chapter.canonicalLabel, volume: chapter.canonicalVolume, edition: chapter.canonicalEdition })}`
        : chapter.releases ? `${chapter.releases} linked ${chapter.releases === 1 ? 'release' : 'releases'}` : 'No linked chapter release'}
      {chapter.completed === true && ' · Read'}
      {chapter.resolution === 'unresolved' && ' · Numbering needs review'}
    </p>
    {chapter.completionConflict && <p className="m-0 text-sm">Conflicting reading marks</p>}
    {chapter.preferenceConflict && <p className="m-0 text-sm">Conflicting release preferences</p>}
    {Array.from(byVolume, ([volume, entries]) => {
      const languages = [...new Set(entries.flatMap(entry => entry.language ? [entry.language] : []))].sort();
      const pages = [...new Set(entries.flatMap(entry => entry.pageCount ? [entry.pageCount] : []))].sort((left, right) => left - right);
      return <p key={volume} className="m-0 text-xs text-muted">
        {['MangaDex', volume ? `Vol. ${volume}` : 'Volume unassigned', languages.join(', '),
          pages.length ? `${pages.join(' or ')} pages` : ''].filter(Boolean).join(' · ')}
      </p>;
    })}
  </div>;
}

function ChapterList({ path, published, version, onSignedOut, referencesFor, render }: {
  path: string; published?: boolean; version: string; onSignedOut: () => void;
  referencesFor: (chapter: Chapter) => MangaDexChapter[]; render: (chapter: Chapter) => ReactNode;
}) {
  const [search, setSearch] = useState('');
  const inventory = useInventoryPage<Chapter>(path, version, onSignedOut, { published: String(!!published), search, currentOnly: 'true' });
  return <div className="grid gap-2">
    <SearchField aria-label="Find a chapter label" placeholder="Find a chapter label or edition" value={search} maxLength={80}
      onChange={event => { setSearch(event.target.value); inventory.setOffset(0); }} />
    {inventory.error && <p role="alert">Could not load chapter labels.</p>}
    {!inventory.page && !inventory.error && <p role="status">Loading chapter labels…</p>}
    {inventory.page?.total === 0 && <p className="m-0 text-sm text-muted">No chapter labels match.</p>}
    {inventory.page && <>
      <ul role="list" aria-label="Chapter labels" className="m-0 grid list-none gap-2 p-0">
        {inventory.page.items.map(chapter => <li key={chapter.id} className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-line p-2">
          <ChapterDetails chapter={chapter} references={referencesFor(chapter)} />
          {render(chapter)}
        </li>)}
      </ul>
      <PageControls label="Chapter label pages" offset={inventory.offset} count={inventory.page.items.length}
        total={inventory.page.total} onChange={inventory.setOffset} />
    </>}
  </div>;
}

function MappedReleases({ url, chapter, rootId, seriesKey, preview, onSignedOut, onClose, onUpdate }: {
  url: string; chapter: Chapter; rootId: string; seriesKey: string; preview: boolean; onSignedOut: () => void; onClose: () => void;
  onUpdate: (field: 'preference' | 'progress', value: object) => Promise<void>;
}) {
  const [saving, setSaving] = useState(false);
  const notify = useToast();
  async function update(field: 'preference' | 'progress', value: object) {
    setSaving(true);
    try {
      await onUpdate(field, value);
    } catch (failure) {
      notify('error', failure instanceof Error ? failure.message : 'Could not save the chapter state.');
    } finally {
      setSaving(false);
    }
  }

  // This endpoint shares the regular chapter release contract.
  const [files, setFiles] = useState<{ contentId: string; relativePath: string; preferred: boolean }[] | null>(null);
  const [error, setError] = useState(false);
  useEffect(() => {
    const request = new AbortController();
    void fetch(url, { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const result = await response.json();
      if (!request.signal.aborted) setFiles(result);
    }).catch(() => { if (!request.signal.aborted) setError(true); });
    return () => request.abort();
  }, [onSignedOut, url]);
  return <Modal title={`Releases for ${chapter.label}`} onClose={onClose}>
    {!files && !error && <p role="status">Loading chapter releases…</p>}
    {error && <p role="alert">Could not load chapter releases.</p>}
    {chapter.completionConflict && <p>Choose the reading status to resolve conflicting saved marks.</p>}
    {chapter.preferenceConflict && <p>Choose a preferred release or clear the preference to resolve the conflict.</p>}
    {!preview && <div className="action-row">
      {chapter.completed !== true && <Button variant="secondary" disabled={saving} onClick={() => void update('progress', { completed: true })}>Mark read</Button>}
      {chapter.completed === true || chapter.completionConflict ? <Button variant="secondary" disabled={saving}
        onClick={() => void update('progress', { completed: false })}>Mark unread</Button> : null}
      {(chapter.preferredContentId || chapter.preferenceConflict) && <Button variant="secondary" disabled={saving}
        onClick={() => void update('preference', { contentId: null })}>Clear preferred release</Button>}
    </div>}
    {files?.length === 0 && <p>No readable files are linked to this chapter.</p>}
    <ul role="list" className="m-0 grid list-none gap-2 p-0">
      {files?.map(file => <li key={file.contentId} className="flex flex-wrap items-center justify-between gap-2 wrap-anywhere">
        <span>{file.relativePath}{file.preferred && ' · Preferred'}</span>
        <ActionLink variant="secondary" href={seriesReaderHref(file.contentId, rootId, seriesKey, preview)}>Read file</ActionLink>
        {!preview && !file.preferred && <Button variant="secondary" disabled={saving}
          onClick={() => void update('preference', { contentId: file.contentId })}>Set as preferred</Button>}
      </li>)}
    </ul>
  </Modal>;
}
