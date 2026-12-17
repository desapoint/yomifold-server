import { Check, RefreshCw } from 'lucide-react';
import { useToast } from './Toast';
import { useEffect, useEffectEvent, useState } from 'react';
import type { FormEvent } from 'react';
import { cachedGroupMetadata } from './MetadataSearch';
import { coverForMetadata } from './SeriesCoverPicker';
import type { CoverChoice } from './SeriesCoverPicker';
import { getCsrfToken } from './api';
import { attachExistingSeries, SavedSeriesRows, type SavedSeriesMatch } from './LibraryAssociation';
import { FileInventory, PageControls, useInventoryPage } from './CatalogInventory';
import type { LibraryRoot } from './library';
import { Select } from './Select';
import { ProviderCoverPreview, SeriesCoverPreview } from './SeriesCover';
import { RankedMetadataSearchDialog, MetadataDialogAction, MetadataStatus } from './SeriesInfo';
import type { Metadata, RankedGroup, ReviewedFile } from './SeriesInfo';
import { Button, SearchField, SegmentedControl } from './ui';

const endpoint = '/api/metadata-suggestions';
const associationViews = [{ value: 'metadata', label: 'Series metadata' }, { value: 'files', label: 'File associations' }] as const;
type ToolProps = { roots: LibraryRoot[] | null; version: string; onSignedOut: () => void; onChanged: () => void };

type QueueRow = {
  rootId: string; seriesKey: string; title: string; hasCover: boolean; queued: boolean; revision: string | null;
  metadataSuggestions?: RankedGroup[]; lookupTitle?: string; lookupComplete: boolean; message: string | null; conflictingMetadata: boolean; pagePriority: boolean; reviewFiles: ReviewedFile[];
  libraryMatches?: SavedSeriesMatch[]; importRevision?: number; draftRevision?: string;
};

export function MetadataQueue(props: ToolProps) {
  const [view, setView] = useState<typeof associationViews[number]['value']>('metadata');
  return <>
    <SegmentedControl label="Association views" options={associationViews} value={view} onChange={setView} />
    {view === 'metadata' ? <SeriesQueue {...props} /> : <FileAssociationQueue {...props} />}
  </>;
}

function FileAssociationQueue({ roots, version, onSignedOut, onChanged }: ToolProps) {
  const [root, setRoot] = useState('');
  const [search, setSearch] = useState('');
  const folder = roots?.find(item => item.id === root) ?? roots?.[0];

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setSearch(String(new FormData(event.currentTarget).get('search') ?? '').trim());
  }

  if (!roots) return <p role="status">Loading folders…</p>;
  if (!folder) return <p>Configure and scan a folder to review file associations.</p>;
  return <section aria-label="Files awaiting association" className="grid gap-3">
    <form className="surface flex flex-wrap items-end gap-3 p-4" onSubmit={submit}>
      <Select label="Folder" value={folder.id} options={roots.map(item => ({ value: item.id, label: item.name || item.path }))}
        onChange={setRoot} />
      <SearchField aria-label="Find files needing association" name="search" placeholder="Search filename or series"
        className="min-w-0 flex-1" maxLength={160} />
      <Button variant="secondary" type="submit">Search</Button>
    </form>
    <FileInventory key={folder.id + search} rootId={folder.id} version={version} onSignedOut={onSignedOut} search={search}
      catalogView="unassociated" onAssociationChanged={onChanged} />
  </section>;
}

function SeriesQueue({ roots, version, onSignedOut, onChanged }: ToolProps) {
  const [root, setRoot] = useState('');
  const [search, setSearch] = useState('');
  return <>
    <div className="surface flex flex-wrap items-end gap-3 p-4">
      <SearchField aria-label="Find series missing metadata" placeholder="Search by series title" value={search} maxLength={160}
        onChange={event => setSearch(event.target.value)} className="min-w-0 flex-1" />
      <Select label="Folder" value={root} options={[{ value: '', label: 'All folders' }, ...(roots ?? []).map(folder => ({
        value: folder.id, label: folder.name || folder.path,
      }))]} onChange={setRoot} />
    </div>
    <SuggestionPage key={JSON.stringify([root, search])} root={root} search={search.trim()} version={version}
      roots={roots} onSignedOut={onSignedOut} onChanged={onChanged} />
  </>;
}

function SuggestionPage({ root, search, version, roots, onSignedOut, onChanged }: ToolProps & { root: string; search: string }) {
  const [revision, setRevision] = useState(0);
  const [busy, setBusy] = useState(false);
  const notify = useToast();
  const { page, error, loading, offset, setOffset, retry } = useInventoryPage<QueueRow>(endpoint, `${version}:${revision}`,
    onSignedOut, root ? { root, search } : { search }, { revalidate: true });
  const queued = !!page?.items.some(item => item.queued && !item.conflictingMetadata);
  const refreshable = page?.items.filter(item => !item.conflictingMetadata && !item.pagePriority) ?? [];
  const reload = () => setRevision(value => value + 1);
  const poll = useEffectEvent(() => { if (!loading) reload(); });
  useEffect(() => {
    if (!queued) return;
    const timer = window.setInterval(poll, 3000);
    return () => window.clearInterval(timer);
  }, [queued]);

  async function refreshPage() {
    setBusy(true);
    try {
      const result = await post<{ queued: number }>(endpoint + '/refresh',
        { items: refreshable.map(({ rootId, seriesKey, queued }) => ({ rootId, seriesKey, alreadyQueued: queued })) }, onSignedOut);
      if (result) {
        notify('info', result.queued === 0 ? 'This page is already up to date or queued.' : `Queued ${result.queued} series for lookup.`);
        reload();
      }
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not queue this page.');
    } finally {
      setBusy(false);
    }
  }

  return <section aria-label="Metadata suggestions" className="grid min-w-0 gap-3">
    <div className="action-row">
      <Button variant="secondary" icon={RefreshCw} disabled={busy || refreshable.length === 0} onClick={() => void refreshPage()}>
        Rescan this page
      </Button>
    </div>
    {error && <div className="action-row"><span role="alert" className="text-danger">Could not load metadata suggestions.</span>
      <Button variant="secondary" onClick={retry}>Retry</Button></div>}
    {!page && !error && <p role="status">Loading metadata suggestions…</p>}
    {page?.total === 0 && <p>No unresolved series match these filters.</p>}
    {page && page.total > 0 && <>
      <ul aria-label="Series awaiting metadata" className="m-0 grid list-none gap-2 p-0" role="list">
        {page.items.map(item => <SuggestionRow key={item.rootId + item.seriesKey} item={item} version={version}
          folder={roots?.find(folder => folder.id === item.rootId)} onSignedOut={onSignedOut} onSaved={onChanged} />)}
      </ul>
      <PageControls label="Metadata suggestion pages" offset={offset} count={page.items.length} total={page.total} onChange={setOffset} />
    </>}
  </section>;
}

function SuggestionRow({ item, version, folder, onSignedOut, onSaved }: {
  item: QueueRow; version: string; folder?: LibraryRoot; onSignedOut: () => void; onSaved: () => void;
}) {
  const [busy, setBusy] = useState(false);
  const [review, setReview] = useState(false);
  const [coverDraft, setCoverDraft] = useState<CoverChoice>();
  const draft = { coverDraft, onCoverDraftChange: setCoverDraft };
  const [error, setError] = useState('');
  const groups = item.metadataSuggestions ?? [];
  const library = item.libraryMatches?.find(match => match.preferred);
  const suggestion = !item.libraryMatches?.length && !item.queued && groups[0]?.close ? cachedGroupMetadata(groups[0], item.revision) : undefined;
  const context = { rootId: item.rootId, seriesKey: item.seriesKey, title: item.title, lookupTitle: item.lookupTitle,
    reviewFiles: item.reviewFiles, importRevision: item.importRevision, draftRevision: item.draftRevision,
    onSignedOut, onChange: onSaved };

  async function confirmLibrary(match: SavedSeriesMatch) {
    setBusy(true); setError('');
    try {
      if (await attachExistingSeries(context, { metadataId: match.id, reviewFiles: item.reviewFiles,
        importRevision: item.importRevision, draftRevision: item.draftRevision, selectLibraryWork: true })) onSaved();
    } catch (reason) { setError(reason instanceof Error ? reason.message : 'Could not attach reviewed files.'); }
    finally { setBusy(false); }
  }

  async function confirm(candidate: Metadata) {
    const references = candidate.references ?? [];
    const cached = candidate.cachedSuggestion;
    if (!cached || !references.length) return;
    setBusy(true);
    setError('');
    try {
      const saved = await post<Metadata>(`${endpoint}/${item.rootId}/${item.seriesKey}`, {
        revision: cached.revision, lead: references[0], candidates: references,
        mode: cached.mode, combineLists: cached.combineLists, automaticOnly: cached.automaticOnly,
        reviewFiles: item.reviewFiles, importRevision: item.importRevision, draftRevision: item.draftRevision,
        cover: coverForMetadata(coverDraft, candidate),
      }, onSignedOut);
      if (saved) { setCoverDraft(undefined); onSaved(); }
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not save this match.');
    } finally { setBusy(false); }
  }

  const display = item.conflictingMetadata ? 'Existing metadata assignments conflict. Review them manually.' :
    library ? 'Matching existing Library series' : item.libraryMatches?.length ? 'Review existing Library matches' :
    item.message ?? (item.queued ? item.pagePriority ? 'Metadata lookup prioritized from this page.' : 'Metadata lookup queued.' :
      suggestion ? 'One close metadata match' : groups.length ? 'Provider matches ready to review.' :
      !item.lookupComplete ? 'No metadata lookup yet.' : 'No metadata matches found.');

  return <li className="surface grid min-w-0 gap-3 p-3 sm:grid-cols-[minmax(0,1fr)_minmax(0,1.35fr)] sm:items-center sm:p-4">
    <div className="flex min-w-0 items-center gap-3">
      <SeriesCoverPreview title={item.title} rootId={item.rootId} seriesKey={item.seriesKey} available={item.hasCover} revision={version}
        className="h-16 w-11 shrink-0 rounded-md" />
      <div className="min-w-0">
        <strong className="block">{item.title}</strong>
        {folder && <p className="m-0 text-sm text-muted">{folder.name || folder.path}</p>}
        <p className="m-0 text-sm text-muted">{display}</p>
      </div>
    </div>
    <div className="grid min-w-0 gap-2">
      {error && <p role="alert" className="m-0 text-danger">{error}</p>}
      {!item.conflictingMetadata && library && <SavedSeriesRows matches={[library]} actions={match =>
        <Button icon={Check} disabled={busy} onClick={() => void confirmLibrary(match)}>Confirm files and attach</Button>} />}
      {!item.conflictingMetadata && suggestion && <div className="justify-self-end flex min-w-0 items-center gap-3">
        <ProviderCoverPreview title={suggestion.title} source={suggestion.remoteCovers?.[0]?.label ?? suggestion.sourceLabel}
          src={suggestion.remoteCovers?.[0]?.thumbnail ?? suggestion.providerDetails?.coverUrl ?? undefined}
          largeSrc={suggestion.remoteCovers?.[0]?.large ?? suggestion.providerDetails?.coverLargeUrl ?? undefined} className="h-16 w-11 shrink-0 rounded-md" />
        <div className="min-w-0">
          <strong className="block">{suggestion.title}</strong><MetadataStatus metadata={suggestion} />
          <span className="text-xs text-muted">{suggestion.sourceLabel}</span>
        </div>
      </div>}
      <div className="action-row justify-end">
        {!item.conflictingMetadata && suggestion && <Button variant="primary" icon={Check} disabled={busy}
          onClick={() => void confirm(suggestion)}>Confirm match</Button>}
        <Button variant="secondary" disabled={busy} onClick={() => setReview(true)}>
          {groups.length || item.libraryMatches?.length ? `Review matches (${groups.length + (item.libraryMatches?.length ?? 0)})` : 'Find metadata'}
        </Button>
        <MetadataDialogAction {...draft} {...context} metadata={null} actionLabel="Assign manually" />
      </div>
    </div>
    {review && <RankedMetadataSearchDialog {...context} {...draft} intake={!item.conflictingMetadata}
      allowLibraryMatch={!item.conflictingMetadata} initialLibraryMatches={item.libraryMatches} initialGroups={groups.length ? groups : undefined}
      suggestionRevision={item.revision} onClose={() => setReview(false)} />}
  </li>;
}

async function post<T>(url: string, body: object, onSignedOut: () => void) {
  const response = await fetch(url, { method: 'POST', headers: {
    'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken(),
  }, body: JSON.stringify(body) });
  if (response.status === 401) {
    onSignedOut();
    return null;
  }
  if (!response.ok) {
    const failure = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(failure?.message ?? 'Could not save the metadata queue change.');
  }
  return await response.json() as T;
}
