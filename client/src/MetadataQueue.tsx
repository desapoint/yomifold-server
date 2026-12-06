import { Check, ExternalLink, Eye, RefreshCw } from 'lucide-react';
import { useToast } from './Toast';
import { useEffect, useState } from 'react';
import type { FormEvent } from 'react';
import { AniListCandidateReview } from './AniListCandidateReview';
import type { CandidateReview } from './AniListCandidateReview';
import { coverForMatch } from './SeriesCoverPicker';
import type { CoverChoice } from './SeriesCoverPicker';
import { getCsrfToken } from './api';
import { FileInventory, PageControls, useInventoryPage } from './CatalogInventory';
import type { LibraryRoot } from './library';
import { Select } from './Select';
import { ProviderCoverPreview, SeriesCoverPreview } from './SeriesCover';
import { AniListSearchAction, MetadataDialogAction, MetadataStatus } from './SeriesInfo';
import type { Metadata, RankedGroup, ReviewedFile } from './SeriesInfo';
import { ActionLink, Button, Modal, SearchField, SegmentedControl } from './ui';

const endpoint = '/api/metadata-suggestions';
const associationViews = [{ value: 'metadata', label: 'Series metadata' }, { value: 'files', label: 'File associations' }] as const;
type ToolProps = { roots: LibraryRoot[] | null; version: string; onSignedOut: () => void; onChanged: () => void };

type Proposal = { match: Metadata & { providerId: number }; matchingTitle: string | null };
type QueueRow = {
  rootId: string; seriesKey: string; title: string; hasCover: boolean; queued: boolean; revision: string | null;
  metadataSuggestions?: RankedGroup[]; lookupTitle?: string; candidates: Proposal[] | null; message: string | null; conflictingMetadata: boolean; pagePriority: boolean; reviewFiles: ReviewedFile[];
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
  const { page, error, offset, setOffset, retry } = useInventoryPage<QueueRow>(endpoint, `${version}:${revision}`,
    onSignedOut, root ? { root, search } : { search });
  const queued = !!page?.items.some(item => item.queued && !item.conflictingMetadata);
  const refreshable = page?.items.filter(item => !item.conflictingMetadata && !item.pagePriority) ?? [];
  const reload = () => setRevision(value => value + 1);
  useEffect(() => {
    if (!queued) return;
    const timer = window.setInterval(() => setRevision(value => value + 1), 3000);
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
  const [review, setReview] = useState<QueueRow | null>(null);
  const [candidateReview, setCandidateReview] = useState<CandidateReview | null>(null);
  const [coverDraft, setCoverDraft] = useState<CoverChoice>();
  const draft = { coverDraft, onCoverDraftChange: setCoverDraft };
  const [error, setError] = useState('');
  const exact = item.candidates?.filter(candidate => candidate.matchingTitle !== null) ?? [];
  const suggestion = exact.length === 1 ? exact[0] : undefined;

  async function confirm(candidate: Metadata, snapshot: QueueRow = item, cover = coverDraft) {
    setBusy(true);
    setError('');
    try {
      const saved = await post<Metadata>(`${endpoint}/${snapshot.rootId}/${snapshot.seriesKey}`,
        { revision: snapshot.revision, providerId: candidate.providerId, reviewFiles: snapshot.reviewFiles,
          cover: coverForMatch(cover, candidate.providerId) }, onSignedOut);
      if (saved) {
        setReview(null);
        setCandidateReview(null);
        setCoverDraft(undefined);
        onSaved();
      }
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not save this match.');
    } finally {
      setBusy(false);
    }
  }

  const display = item.conflictingMetadata ? 'Existing metadata assignments conflict. Review them manually.' :
    item.message ?? (item.queued ? item.pagePriority ? 'Metadata lookup prioritized from this page.' : 'Metadata lookup queued.' :
      item.metadataSuggestions?.length ? 'Provider matches ready to review.' :
      item.candidates?.length === 0 ? 'No metadata matches found.' :
      item.candidates ? suggestion ? 'One exact title match' : 'Choose a candidate or search manually.' : 'No metadata lookup yet.');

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
      {!item.conflictingMetadata && suggestion && <div className="justify-self-end"><ProposalSummary proposal={suggestion} /></div>}
      <div className="action-row justify-end">
        {!item.conflictingMetadata && suggestion && <Button variant="primary" icon={Check} disabled={busy}
          onClick={() => void confirm(suggestion.match)}>Confirm match</Button>}
        {!item.conflictingMetadata && !!item.candidates?.length && (item.candidates.length > 1 || !suggestion) &&
          <Button variant="secondary" disabled={busy} onClick={() => setReview(item)}>Review matches ({item.candidates.length})</Button>}
        <AniListSearchAction {...draft} initialGroups={item.metadataSuggestions} rootId={item.rootId} seriesKey={item.seriesKey} title={item.title} lookupTitle={item.lookupTitle} reviewFiles={item.reviewFiles}
          onSignedOut={onSignedOut} onChange={onSaved} />
        <MetadataDialogAction {...draft} rootId={item.rootId} seriesKey={item.seriesKey} title={item.title} lookupTitle={item.lookupTitle} metadata={null} reviewFiles={item.reviewFiles}
          onSignedOut={onSignedOut} onChange={onSaved} actionLabel="Assign manually" />
      </div>
    </div>
    {review && <Modal title={`AniList matches for ${review.title}`} wide onClose={() => { if (!busy) setReview(null); }}>
      {error && <p role="alert" className="text-danger">{error}</p>}
      <ul className="m-0 list-none divide-y divide-line p-0" role="list">
        {review.candidates?.map((proposal, index) => <li key={proposal.match.providerId} className="flex flex-wrap items-center justify-between gap-2 py-3">
          <ProposalSummary proposal={proposal} />
          <div className="action-row ml-auto justify-end">
            <Button variant="secondary" icon={Eye} className="size-11 px-0 py-0"
              aria-label={`View details for ${proposal.match.title}`} title="View AniList details"
              disabled={busy} onClick={() => setCandidateReview({ index, view: 'details' })} />
            <Button variant="secondary" disabled={busy} onClick={() => setCandidateReview({ index, view: 'compare' })}>Compare</Button>
            <Button variant="secondary" icon={Check} disabled={busy} onClick={() => void confirm(proposal.match, review)}>Choose match</Button>
          </div>
        </li>)}
      </ul>
    </Modal>}
    {review?.candidates && candidateReview && <AniListCandidateReview {...draft} stage onChange={onSaved}
      rootId={review.rootId} seriesKey={review.seriesKey} title={review.title}
      matches={review.candidates.map(proposal => proposal.match)} review={candidateReview} onSignedOut={onSignedOut}
      onClose={() => setCandidateReview(null)} onConfirm={(candidate, cover) => confirm(candidate, review, cover)} />}
  </li>;
}

function ProposalSummary({ proposal: { match, matchingTitle } }: { proposal: Proposal }) {
  return <div className="flex min-w-0 items-center gap-3">
    <ProviderCoverPreview title={match.title} src={match.providerDetails?.coverUrl ?? undefined}
      largeSrc={match.providerDetails?.coverLargeUrl ?? undefined} className="h-16 w-11 shrink-0 rounded-md" />
    <div className="min-w-0">
      <strong className="block">{match.title}</strong>
      <MetadataStatus metadata={match} />
      {matchingTitle && matchingTitle !== match.title && <p className="m-0 text-sm text-muted">Matched title {matchingTitle}</p>}
      {match.providerUrl && <ActionLink variant="ghost" icon={ExternalLink} href={match.providerUrl} target="_blank" rel="noreferrer">Open AniList</ActionLink>}
    </div>
  </div>;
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
