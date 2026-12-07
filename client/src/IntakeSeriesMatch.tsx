import { Check, ImageIcon, Link2, ListChecks, Pencil } from 'lucide-react';
import { useState } from 'react';
import { MetadataCandidateReview } from './MetadataCandidateReview';
import type { CandidateReview } from './MetadataCandidateReview';
import { MetadataSuggestionMenu } from './MetadataSuggestionMenu';
import { getCsrfToken } from './api';
import type { Series } from './CatalogInventory';
import { cachedGroupMetadata, prepareProviderReview, providerNames } from './MetadataSearch';
import type { ProviderReference } from './MetadataSearch';
import { linkedSeriesAction } from './library';
import { ProviderCoverPreview, SeriesCoverPreview } from './SeriesCover';
import { coverForMetadata, saveSeriesCoverPreference, seriesCoverUrl } from './SeriesCoverPicker';
import type { CoverChoice, CoverDraftProps, RemoteCoverOption } from './SeriesCoverPicker';
import { MetadataSearchAction, MetadataDraftDialog, RankedMetadataSearchDialog, SeriesMetadataDialog, publicationType, saveMetadata, useSeriesDetails } from './SeriesInfo';
import type { IntakeDraftProps, IntakeMetadataDraft, Metadata } from './SeriesInfo';
import { draftForTags, tagsFromDraft } from './SeriesTags';
import { useToast } from './Toast';
import { Button, Modal } from './ui';

type Props = { series: Series; onSignedOut: () => void; onSaved: () => void };

export function hasIntakeSuggestion(series: Series) {
  return !!series.existingMatchId || !!(series.metadataSuggestionRevision && series.automaticSuggestion?.members.length);
}

export function intakeSuggestion(series: Series) {
  return series.automaticSuggestion && cachedGroupMetadata(series.automaticSuggestion, series.metadataSuggestionRevision);
}

function metadataReferences(item: Metadata): ProviderReference[] {
  return item.references ?? item.providerLinks ?? [];
}

export function resolveIntakeMatch(series: Series, review: IntakeDraftProps = {}): Metadata | undefined {
  if (review.intakeDraft) {
    return intakeDraftMatch(review.intakeDraft, series);
  }
  if (review.selectionCleared) return undefined;
  if (series.hasMetadata || series.existingMatchId) return series.savedMetadata ? { ...series.savedMetadata, providerLinks: series.savedProviderLinks,
    sourceKey: series.existingMatchId ? `library/${series.existingMatchId}` : undefined,
    sourceLabel: series.existingMatchId ? 'Existing Library / saved series' : 'Saved metadata' } : undefined;
  if ((series.libraryMatches?.length ?? 0) > 1) return undefined;
  return intakeSuggestion(series);
}

export function preferredMatchArtwork(metadata?: Metadata) {
  const links = metadata?.providerLinks ?? metadata?.references;
  return metadata?.remoteCovers?.find(cover => !links || links.some(link => link.provider === cover.provider && link.id === cover.id));
}

export function intakeDraftMatch(draft: IntakeMetadataDraft | undefined, series: Series): Metadata | undefined {
  const metadata = draft?.candidate;
  if (metadata?.providerLinks !== undefined || !draft?.snapshot) return metadata;
  const { fields, linkEdits } = draft.snapshot;
  const links = linkEdits?.flatMap(link => link.id ? [{ provider: link.provider, id: link.id }] : []) ?? [];
  if (!links.length) return metadata;
  return { ...(metadata ?? { title: fields.title || series.title, kind: fields.kind, alternateTitle: null, alternateTitles: fields.alternateTitles,
    summary: fields.summary, status: fields.status, totalChapters: null, totalVolumes: null, providerUrl: null,
    providerDetails: null, tags: tagsFromDraft(draft.snapshot.tagDraft) }),
    sourceKey: metadata?.sourceKey ?? 'links/' + series.key, providerLinks: links };
}

function savedMatch(series: Series, review: IntakeDraftProps = {}) {
  return !review.intakeDraft && !review.selectionCleared && series.existingMatchId && series.pendingMatchFiles?.length
    ? { metadataId: series.existingMatchId, reviewFiles: series.pendingMatchFiles, importRevision: review.importRevision,
        draftRevision: review.draftRevision, selectLibraryWork: !series.hasMetadata } : undefined;
}

async function attachSavedMatch(series: Series, match: NonNullable<ReturnType<typeof savedMatch>>, onSignedOut: () => void) {
  const response = await fetch(`${seriesCoverUrl(series.rootId, series.key)}/association/confirm-match`, {
    method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
    body: JSON.stringify(match),
  });
  if (response.status === 401) { onSignedOut(); return false; }
  if (!response.ok) {
    const error = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(error?.message ?? 'Could not confirm this existing series match.');
  }
  return true;
}

async function confirmMatch(series: Series, candidate: Metadata | undefined, onSignedOut: () => void,
  reviewed?: IntakeMetadataDraft, cover?: CoverChoice, importRevision?: number, draftRevision?: string) {
  const reviewFiles = reviewed?.reviewFiles ?? series.reviewFiles;
  if (reviewed?.pendingProvider) throw new Error('Review the pending provider link before confirming.');
  const choice = coverForMetadata(cover ?? reviewed?.cover, candidate);
  const context = { rootId: series.rootId, seriesKey: series.key, onSignedOut, reviewFiles, importRevision, draftRevision };
  if (reviewed?.values) return saveMetadata(context, { ...reviewed.values, cover: choice });

  if (!candidate) throw new Error('Review the metadata before confirming.');
  const references = metadataReferences(candidate);
  if (!references.length) throw new Error('Review the metadata before confirming.');
  const cached = candidate.cachedSuggestion;
  const mode = cached?.mode ?? 'single';
  const combineLists = cached?.combineLists ?? false;
  const prepared = await prepareProviderReview(seriesCoverUrl(series.rootId, series.key), false, references,
    mode, combineLists, onSignedOut, false, cached);
  if (!prepared) return null;
  const metadata = prepared.metadata;
  const reviewedCover = coverForMetadata(choice, metadata);
  return saveMetadata(context, { title: metadata.title, kind: metadata.kind, alternateTitles: metadata.alternateTitles,
    summary: metadata.summary, summaryMarkup: metadata.summaryMarkup, status: metadata.status,
    totalChapters: metadata.totalChapters, totalVolumes: metadata.totalVolumes, providerReview: prepared.reference,
    confirmSuggestion: !!cached, cover: reviewedCover });
}

function LocalIntakeEditor({ version, ...editor }: React.ComponentProps<typeof MetadataDraftDialog> & { version: string }) {
  const { details, error } = useSeriesDetails({ ...editor, version });
  if (!details) return <Modal title="Edit series metadata" onClose={editor.onClose}>
    {error ? <p role="alert">{error}</p> : <p role="status">Loading series details…</p>}
  </Modal>;
  return <MetadataDraftDialog {...editor} metadata={details.metadata} />;
}

export function IntakeSeriesMatch({ series, metadata, importRevision, draftRevision, intakeDraft, onIntakeDraft, readIntakeDraft, onClearIntakeSelection, selectionCleared,
  onSignedOut, onSaved, disabled = false, coverVersion, ...draft }: Props & CoverDraftProps & IntakeDraftProps & {
  metadata?: Metadata; disabled?: boolean; coverVersion: string;
}) {
  const ranked = series.metadataSuggestions;
  const visible = resolveIntakeMatch(series, { intakeDraft, selectionCleared });
  const provider = intakeDraft || series.hasMetadata ? visible ?? metadata : undefined;
  const suggestion = !intakeDraft && !series.hasMetadata ? visible : undefined;
  const candidates = (ranked ?? []).map(group => cachedGroupMetadata(group, series.metadataSuggestionRevision))
    .filter((item): item is Metadata => !!item);
  const leading = provider ?? suggestion;
  const existingMatch = savedMatch(series, { intakeDraft, selectionCleared, importRevision, draftRevision });
  const canConfirm = !intakeDraft?.pendingProvider && !!(suggestion || provider || intakeDraft?.values);
  const matches = leading ? [leading, ...candidates.filter(item => item.sourceKey !== leading.sourceKey)] : candidates;
  const localTitle = readIntakeDraft?.(null)?.snapshot?.fields.title.trim() || series.title;
  const local: Metadata = { title: localTitle, kind: 'manga', alternateTitle: null, alternateTitles: [],
    summary: null, status: null, totalChapters: null, totalVolumes: null,
    providerUrl: null, providerDetails: null, tags: [] };
  const options = [...matches, local];
  const storedFields = intakeDraft?.values as Partial<Metadata> | undefined;
  const draftTitle = intakeDraft?.snapshot?.fields.title || storedFields?.title;

  const sourceLabel = existingMatch ? 'Existing saved series · metadata preserved' : visible?.providerLinks?.length ? visible.providerLinks.map(link => providerNames[link.provider] ?? link.provider).join(' · ') :
    visible?.sourceLabel ?? (visible ? 'Metadata match' : 'Local metadata');
  const [rankedOpen, setRankedOpen] = useState(false);
  const [preview, setPreview] = useState<CandidateReview | null>(null);
  const [readOnly, setReadOnly] = useState<Metadata | null>(null);
  const [candidateEditor, setCandidateEditor] = useState<Metadata | null>(null);
  const [composed, setComposed] = useState<IntakeMetadataDraft>();
  const [editorOpen, setEditorOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [libraryOpen, setLibraryOpen] = useState(false);
  const [librarySearch, setLibrarySearch] = useState(series.lookupTitle ?? series.title);
  const [libraryResults, setLibraryResults] = useState<NonNullable<Series['libraryMatches']>>(series.libraryMatches ?? []);
  const [libraryError, setLibraryError] = useState('');
  const [libraryTarget, setLibraryTarget] = useState<NonNullable<Series['libraryMatches']>[number] | null>(null);
  const [assigning, setAssigning] = useState(false);
  const notify = useToast();
  const saving = busy || assigning;
  const referenceArtwork = preferredMatchArtwork(visible);
  const context = { rootId: series.rootId, seriesKey: series.key, title: series.title, lookupTitle: series.lookupTitle, intake: true,
    importRevision, draftRevision, reviewFiles: series.reviewFiles, onSignedOut, onChange: onSaved };

  async function reviewProvider(item: Metadata, add = false, cover?: CoverChoice) {
    setBusy(true);
    try {
      const selected = add && provider ? metadataReferences(provider) : [];
      const incoming = metadataReferences(item);
      const references = [...selected, ...incoming.filter(entry => !selected.some(old => old.provider === entry.provider))];
      if (!references.length || add && references.length === selected.length) return;
      const response = await fetch('/api/metadata/providers');
      if (response.status === 401) { onSignedOut(); return; }
      if (!response.ok) throw new Error('Could not load metadata provider settings.');
      const settings = await response.json() as { mode: 'single' | 'combined'; combineLists: boolean };
      const mode = add ? 'combined' : item.cachedSuggestion?.mode ?? settings.mode;
      const combineLists = add ? settings.combineLists : item.cachedSuggestion?.combineLists ?? settings.combineLists;
      const review = await prepareProviderReview(seriesCoverUrl(series.rootId, series.key), false, references,
        mode, combineLists, onSignedOut, add, add ? undefined : item.cachedSuggestion);
      if (!review) return;
      const previous = add ? intakeDraft?.snapshot : undefined;
      const fields = previous?.fields;
      const supplied = review.metadata;
      const selectedCover = coverForMetadata(cover ?? draft.coverDraft ?? intakeDraft?.cover, supplied);
      const joined = <T,>(a: T[], b: T[], key: (entry: T) => string) => {
        const entries = new Map<string, T>();
        for (const entry of [...a, ...b]) {
          const index = key(entry).trim().normalize().toLowerCase();
          if (!entries.has(index)) entries.set(index, entry);
        }
        return [...entries.values()];
      };
      const preserved = previous && fields ? { ...previous,
        fields: { ...fields, title: fields.title || supplied.title, status: fields.status || supplied.status || '',
          totalChapters: fields.totalChapters || String(supplied.totalChapters ?? ''),
          totalVolumes: fields.totalVolumes || String(supplied.totalVolumes ?? ''),
          summary: fields.summary || supplied.summary || '', summaryMarkup: fields.summaryMarkup || supplied.summaryMarkup || '',
          format: fields.format || supplied.providerDetails?.format || '',
          country: fields.country || supplied.providerDetails?.countryOfOrigin || '',
          startYear: fields.startYear || String(supplied.providerDetails?.startYear ?? ''),
          endYear: fields.endYear || String(supplied.providerDetails?.endYear ?? ''),
          alternateTitles: joined(fields.alternateTitles, supplied.alternateTitles, value => value).slice(0, 32),
          genres: joined(fields.genres ?? [], supplied.providerDetails?.genres ?? [], value => value).slice(0, 100) },
        tagDraft: draftForTags(joined(tagsFromDraft(previous.tagDraft), supplied.tags, tag => tag.name).slice(0, 100)), tagMode: 'manual' as const,
        staff: joined(previous.staff, (supplied.staff ?? []).map((credit, index) => ({ ...credit, id: -1000 - index })),
          credit => credit.name + '\u001f' + (credit.role ?? '')).slice(0, 200), staffEdited: true,
        fieldReviews: { ...previous.fieldReviews, tags: [review.reference], alternateTitles: [review.reference], genres: [review.reference],
          author: [review.reference], artist: [review.reference], credits: [review.reference] },
        genreEdited: true, publicationEdited: true, draftLink: supplied, linkEdits: undefined } : undefined;
      setComposed({ candidate: supplied, providerReview: review.reference, reviewOrigins: review.origins, snapshot: preserved,
        cover: selectedCover, reviewFiles: intakeDraft?.reviewFiles ?? series.reviewFiles });
    } catch (error) { notify('error', error instanceof Error ? error.message : 'Could not prepare this match.'); }
    finally { setBusy(false); }
  }

  function viewDraft(candidate: Metadata) {
    const snapshot = intakeDraft?.snapshot;
    if (!snapshot) {
      if (!storedFields || candidate !== leading && candidate !== local) {
        setReadOnly(candidate);
        return;
      }
      const { title, kind, alternateTitles, summary, summaryMarkup, totalChapters, totalVolumes, status } = { ...candidate, ...storedFields };
      setReadOnly({ ...candidate, title, kind, alternateTitles, summary, summaryMarkup, totalChapters, totalVolumes, status });
      return;
    }
    const { fields } = snapshot;
    setReadOnly({ ...candidate, title: fields.title, kind: fields.kind, alternateTitles: fields.alternateTitles,
      summary: fields.summary, summaryMarkup: fields.summaryMarkup, totalChapters: Number(fields.totalChapters) || null,
      totalVolumes: Number(fields.totalVolumes) || null, status: fields.status, staff: snapshot.staff, tags: tagsFromDraft(snapshot.tagDraft),
      providerDetails: candidate.providerDetails ? { ...candidate.providerDetails, genres: fields.genres ?? [] } : null });
  }

  async function confirmSavedMatch() {
    if (!existingMatch) return;
    setBusy(true);
    try {
      if (!await attachSavedMatch(series, existingMatch, onSignedOut)) return;
      notify('success', `Confirmed files for ${series.title}.`, linkedSeriesAction(series.rootId, series.key));
      onSaved();
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not confirm this match.');
    } finally { setBusy(false); }
  }

  async function searchLibrary() {
    setBusy(true); setLibraryError(''); setLibraryTarget(null);
    try {
      const response = await fetch('/api/file-associations/series?publishedOnly=true&limit=50&search=' + encodeURIComponent(librarySearch.trim()));
      if (response.status === 401) { onSignedOut(); return; }
      if (!response.ok) throw new Error('Could not search existing Library series.');
      const result = await response.json() as { items: NonNullable<Series['libraryMatches']> };
      setLibraryResults(result.items);
    } catch (reason) { setLibraryError(reason instanceof Error ? reason.message : 'Library search failed.'); }
    finally { setBusy(false); }
  }

  async function attachLibraryTarget() {
    if (!libraryTarget || !series.reviewFiles?.length) return;
    setBusy(true); setLibraryError('');
    try {
      if (!await attachSavedMatch(series, { metadataId: libraryTarget.id, reviewFiles: series.reviewFiles,
        importRevision, draftRevision, selectLibraryWork: true }, onSignedOut)) return;
      notify('success', `Confirmed files for ${libraryTarget.title}. Existing metadata preserved.`);
      setLibraryOpen(false); onSaved();
    } catch (reason) { setLibraryError(reason instanceof Error ? reason.message : 'Could not attach files.'); }
    finally { setBusy(false); }
  }

  async function apply(candidate: Metadata = provider ?? suggestion ?? local, cover = draft.coverDraft) {
    setBusy(true);
    try {
      const selectedDraft = candidate === provider || !provider && intakeDraft
        ? intakeDraft : readIntakeDraft?.(candidate.sourceKey ?? null);
      const saved = await confirmMatch(series, candidate, onSignedOut, selectedDraft, cover, importRevision, draftRevision);
      if (saved) {
        setPreview(null);
        notify('success', `Confirmed metadata for ${saved.title}.`,
          linkedSeriesAction(series.rootId, series.key));
        onSaved();
      }
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not confirm this match.');
    } finally {
      setBusy(false);
    }
  }

  return <>
    <div className="intake-series-match flex min-w-0 items-center">
      <div className="flex min-w-0 w-full items-center gap-2 px-1">
        {(visible || intakeDraft) ? <>
          <div className="flex min-w-0 flex-1 items-center gap-2 px-1 py-1">
            {visible ? <ProviderCoverPreview title={visible.title}
              source={referenceArtwork?.label ?? visible.sourceLabel ?? 'Metadata provider'} src={referenceArtwork?.thumbnail ?? visible.providerDetails?.coverUrl ?? undefined}
              largeSrc={referenceArtwork?.large ?? visible.providerDetails?.coverLargeUrl ?? undefined} className="intake-series-thumbnail shrink-0" /> :
              <SeriesCoverPreview rootId={series.rootId} seriesKey={series.key} title={localTitle} revision={coverVersion} localOnly
                available={!!series.hasLocalCover} className="intake-series-thumbnail shrink-0" />}
            <button type="button" onClick={() => viewDraft(visible ?? local)}
              aria-label={`Metadata details for ${draftTitle || visible?.title || localTitle}`} disabled={saving || disabled}
              className="block min-w-0 flex-1 cursor-pointer rounded-lg border-0 bg-transparent px-1 py-1 text-start text-ink enabled:hover:bg-nav-hover disabled:cursor-default">
              <strong className="block truncate text-sm">{draftTitle || visible?.title || localTitle}</strong>
              <span className="block truncate text-xs text-muted">{intakeDraft?.pendingProvider ? 'Provider link needs review' : intakeDraft ? 'Selected for later' :
                existingMatch ? 'Existing series match' : suggestion ? 'Suggested match' : 'Metadata provider match'}</span>
              <span className="block truncate text-xs text-accent-readable">{sourceLabel}</span>
            </button>
          </div>
          {!series.hasMetadata && !existingMatch && <Button variant="ghost" icon={Pencil} size="icon" className="shrink-0"
            title="Edit metadata" aria-label="Edit metadata" disabled={saving || disabled}
            onClick={() => provider ? setCandidateEditor(provider) : suggestion ? void reviewProvider(suggestion) : setEditorOpen(true)} />}
        </> : <span className="min-w-0 flex-1 truncate text-xs text-muted">
          {(series.libraryMatches?.length ?? 0) > 1 ? 'Multiple Library matches — choose existing series' : 'No selection'}
        </span>}
        {!series.hasMetadata && <MetadataSuggestionMenu matches={options}
          selected={visible ? 0 : intakeDraft ? matches.length : -1} defaultLabel={candidates[0]?.title}
          disabled={saving || disabled} localCover={series.hasLocalCover ? `${seriesCoverUrl(series.rootId, series.key)}/cover?localOnly=true` : undefined}
          onClear={() => { void onClearIntakeSelection?.(); }}
          onSelect={item => {
            if (existingMatch && item === leading) viewDraft(item);
            else if (item.sourceKey && item === provider) setCandidateEditor(item);
            else if (item.sourceKey) void reviewProvider(item);
            else setEditorOpen(true);
          }}
          onAdd={provider && !existingMatch ? item => void reviewProvider(item, true) : undefined}
          onReview={view => {
            const item = matches[view.index];
            if (!item) return;
            if (existingMatch && item === leading) viewDraft(item);
            else if (view.view === 'compare') setPreview(view);
            else if (item === provider) viewDraft(item);
            else setReadOnly(item);
          }} />}
      </div>
    </div>
    <div className="intake-series-confirm flex min-w-0 flex-wrap items-center justify-end gap-1">
      {(!series.hasMetadata || existingMatch) && <Button icon={Check} variant="ghost" size="icon" aria-label="Confirm match" title="Confirm match"
        disabled={saving || disabled || (!existingMatch && !canConfirm)}
        onClick={() => void (existingMatch ? confirmSavedMatch() : apply())} />}
      <Button variant="ghost" icon={ListChecks} size="icon" aria-label="Review metadata" title="Review metadata"
        disabled={saving || disabled} onClick={() => {
          if (existingMatch && leading) viewDraft(leading);
          else if (leading) setPreview({ index: 0, view: 'compare' });
          else if (intakeDraft) setEditorOpen(true);
          else if (ranked?.length) setRankedOpen(true);
          else setEditorOpen(true);
        }} />
    </div>
    <div className="intake-series-search">
      {!series.hasMetadata && <Button variant="ghost" icon={Link2} size="icon" title="Choose existing Library series"
        aria-label="Choose existing Library series" disabled={saving || disabled} onClick={() => {
          setLibraryOpen(true); setLibraryTarget(null); setLibraryError('');
          if (!libraryResults.length) void searchLibrary();
        }} />}
      <MetadataSearchAction {...context} {...draft} initialGroups={ranked} suggestionRevision={series.metadataSuggestionRevision} onIntakeDraft={onIntakeDraft} readIntakeDraft={readIntakeDraft} iconOnly
        disabled={saving || disabled} onAssigningChange={setAssigning} />
    </div>
    {libraryOpen && <Modal title="Choose existing Library series" onClose={() => { if (!busy) setLibraryOpen(false); }}>
      <p className="m-0 text-sm text-muted">Attach reviewed files without changing the destination series metadata, artwork or provider links.</p>
      {libraryError && <p role="alert" className="text-danger">{libraryError}</p>}
      <form className="flex gap-2" onSubmit={event => { event.preventDefault(); void searchLibrary(); }}>
        <input aria-label="Search Library series" value={librarySearch} onChange={event => setLibrarySearch(event.target.value)} maxLength={160} />
        <Button disabled={busy} type="submit">Search</Button>
      </form>
      {libraryResults.map(match => <div key={match.id} className="flex items-center justify-between gap-2">
        <div><strong>{match.title}</strong><p className="m-0 text-xs text-muted">{match.alternateTitles.join(' · ')} {match.providerLinks.map(link => (providerNames[link.provider] ?? link.provider) + ': ' + link.id).join(' · ')}</p></div>
        <Button variant="secondary" disabled={busy} onClick={() => setLibraryTarget(match)}>{libraryTarget?.id === match.id ? 'Selected' : 'Review'}</Button>
      </div>)}
      {!libraryResults.length && !busy && <p>No matching Library series.</p>}
      {libraryTarget && <p className="text-sm">Attach {series.reviewFiles?.length ?? 0} reviewed files to {libraryTarget.title}?</p>}
      <Button disabled={busy || !libraryTarget || !series.reviewFiles?.length} onClick={() => void attachLibraryTarget()}>Confirm files and attach</Button>
    </Modal>}
    {rankedOpen && <RankedMetadataSearchDialog {...context} {...draft} initialGroups={ranked} suggestionRevision={series.metadataSuggestionRevision}
      onIntakeDraft={onIntakeDraft} readIntakeDraft={readIntakeDraft} onClose={() => setRankedOpen(false)} />}
    {readOnly && <SeriesMetadataDialog metadata={readOnly} cover={!readOnly.sourceKey && series.hasLocalCover
      ? { src: `${seriesCoverUrl(series.rootId, series.key)}/cover?localOnly=true` } : undefined} onClose={() => setReadOnly(null)} />}
    {composed?.candidate && <MetadataDraftDialog {...context} {...draft} coverDraft={composed.cover} metadata={null} suggestion={composed.candidate} linkSuggestion
      intakeDraft={composed} providerReview={composed.providerReview} reviewOrigins={composed.reviewOrigins}
      onCoverDraftChange={choice => setComposed(current => current ? { ...current, cover: choice } : current)}
      onIntakeDraft={onIntakeDraft} onClose={() => setComposed(undefined)} />}
    {candidateEditor?.sourceKey && intakeDraft && <MetadataDraftDialog {...context} {...draft}
      metadata={null} suggestion={candidateEditor} linkSuggestion intakeDraft={intakeDraft} providerReview={intakeDraft.providerReview}
      reviewOrigins={intakeDraft.reviewOrigins} onIntakeDraft={onIntakeDraft} onClose={() => setCandidateEditor(null)} />}
    {editorOpen && <LocalIntakeEditor {...context} {...draft} version={coverVersion} metadata={null} intakeDraft={intakeDraft?.pendingProvider ? intakeDraft : readIntakeDraft?.(null)}
      onIntakeDraft={onIntakeDraft} onClose={() => setEditorOpen(false)} />}
    {preview && <MetadataCandidateReview {...context} {...draft} review={preview} matches={matches}
      stage={!series.hasMetadata} reviewedFileCount={!series.hasMetadata ? series.reviewFiles?.length : undefined}
      onClose={() => setPreview(null)}
      canConfirm={candidate => candidate === leading && canConfirm && !series.hasMetadata}
      onConfirm={existingMatch ? () => confirmSavedMatch() : apply}
      onSelectForLater={!series.hasMetadata && !existingMatch ? async (candidate, cover) => {
        await reviewProvider(candidate, false, cover);
      } : undefined} />}
  </>;
}

export function LinkIntakeMatches({
  series, onSignedOut, onSaved, onFinished, reviewFor, onConfirmed, busy, disabled, onBusyChange,
}: Omit<Props, 'series'> & {
  series: Series[]; onFinished: () => void;
  reviewFor?: (key: string) => IntakeDraftProps & CoverDraftProps;
  onConfirmed: (seriesKey: string) => void;
  busy: boolean; disabled: boolean; onBusyChange: (busy: boolean) => void;
}) {
  const notify = useToast();
  const matches = series.flatMap(item => {
    const review = reviewFor?.(item.key);
    const draft = review?.intakeDraft;
    const candidate = resolveIntakeMatch(item, review);
    const existing = savedMatch(item, review);
    return existing || !item.hasMetadata && !draft?.pendingProvider && (candidate || draft?.values) ? [{ item, candidate, review, existing }] : [];
  });
  const skipped = series.length - matches.length;

  async function apply() {
    onBusyChange(true);
    const errors: string[] = [];
    const saved: Series[] = [];
    try {
      for (const { item, candidate, review, existing } of matches) {
        try {
          const metadata = existing ? await attachSavedMatch(item, existing, onSignedOut) ? { title: item.savedMetadata?.title ?? item.title } : null
            : await confirmMatch(item, candidate, onSignedOut, review?.intakeDraft, review?.coverDraft, review?.importRevision, review?.draftRevision);
          if (!metadata) break;
          saved.push({ ...item, title: metadata.title });
          onConfirmed(item.key);
        } catch (reason) {
          const message = reason instanceof Error ? reason.message : 'Could not confirm match.';
          errors.push(`${item.title} · ${message}`);
        }
      }
      if (saved.length) {
        const skippedMessage = skipped ? ` Skipped ${skipped} without a selected metadata match.` : '';
        const [first] = saved;
        if (saved.length === 1 && first) {
          notify('success', `Confirmed metadata for ${first.title}.${skippedMessage}`, linkedSeriesAction(first.rootId, first.key));
        } else {
          notify('success', `Confirmed metadata for ${saved.length} series.${skippedMessage}`,
            saved.map(item => linkedSeriesAction(item.rootId, item.key, `Open ${item.title}`)));
        }
        onSaved();
      }
    } catch {
      errors.push('Could not start confirmation. Refresh and try again.');
    } finally {
      const [firstError] = errors;
      if (firstError) notify('error', errors.length === 1 ? firstError : `${errors.length} matches could not be confirmed. ${firstError}`);
      onFinished();
      onBusyChange(false);
    }
  }

  return <Button variant="secondary" icon={Link2} disabled={disabled || !matches.length} aria-busy={busy}
    title={series.length && !matches.length ? 'The selected series have no metadata matches' : undefined}
    onClick={() => void apply()}>{busy ? 'Confirming…' : 'Confirm selected matches'}</Button>;
}

export type IntakeCoverSource = 'remote' | 'local';

export function IntakeCoverActions({ series, reviewFor, onSignedOut, onSaved, onCoverDraftChange, active, disabled, onChangeActive }: Omit<Props, 'series'> & {
  series: Series[]; reviewFor?: (key: string) => IntakeDraftProps; onCoverDraftChange: (seriesKey: string, choice: CoverChoice | undefined) => void | Promise<boolean>;
  active: IntakeCoverSource | null; disabled: boolean; onChangeActive: (source: IntakeCoverSource | null) => void;
}) {
  const notify = useToast();
  const eligibleRemote = series.filter(item => item.hasMetadata || !!resolveIntakeMatch(item, reviewFor?.(item.key)));
  async function remoteCover(item: Series, priority: string[]): Promise<CoverChoice | undefined> {
    const metadata = resolveIntakeMatch(item, reviewFor?.(item.key));
    const url = seriesCoverUrl(item.rootId, item.key);
    if (item.hasMetadata) {
      const response = await fetch(url + '/provider-covers');
      if (response.status === 401) { onSignedOut(); return; }
      if (response.status === 404) return;
      if (!response.ok) throw new Error('Could not load linked provider artwork.');
      const covers = await response.json() as RemoteCoverOption[];
      const cover = priority.flatMap(provider => covers.filter(item => item.provider === provider))[0];
      return cover && { kind: 'remote', source: cover.provider, id: cover.id };
    }
    if (!metadata?.sourceKey) return;
    const links = metadata.providerLinks ?? metadataReferences(metadata).flatMap(link => link.id === null ? [] : [{ provider: link.provider, id: link.id }]);
    // Use the same verified reference artwork displayed in the row. The server orders it by
    // provider priority. Look up linked identities only when the preview has no usable artwork.
    const preview = priority.flatMap(provider => (metadata.remoteCovers ?? []).filter(cover =>
      cover.provider === provider && links.some(link => link.provider === cover.provider && link.id === cover.id)))[0];
    if (preview) return { kind: 'provider', sourceKey: metadata.sourceKey, source: preview.provider, id: preview.id, preview };
    for (const provider of priority) {
      const link = links.find(item => item.provider === provider);
      if (!link) continue;
      const reviewed = await prepareProviderReview(url, false, [link], 'single', false, onSignedOut).catch(() => null);
      const artwork = reviewed?.covers?.find(cover => cover.provider === link.provider && cover.id === link.id);
      if (artwork) return { kind: 'provider', sourceKey: metadata.sourceKey, source: artwork.provider, id: artwork.id, preview: artwork };
    }
  }

  const localCovers = series.flatMap(item => item.localCoverCandidateId
    ? [{ item, choice: { kind: 'local', candidateId: item.localCoverCandidateId } as const }]
    : []);

  async function apply(source: IntakeCoverSource) {
    onChangeActive(source);
    let token: string | undefined;
    let applied = 0;
    let saved = 0;
    const errors: string[] = [];
    try {
      let priority: string[] = [];
      if (source === 'remote') {
        const response = await fetch('/api/metadata/providers');
        if (response.status === 401) { onSignedOut(); return; }
        if (!response.ok) throw new Error('Could not load metadata provider settings.');
        const settings = await response.json() as { providers: { id: string; usage: string; linkOnly?: boolean }[] };
        priority = settings.providers.filter(provider => provider.usage !== 'disabled' && !provider.linkOnly).map(provider => provider.id);
      }
      const work = source === 'remote' ? eligibleRemote.map(item => ({ item, choice: undefined })) : localCovers;
      for (const { item, choice: localChoice } of work) {
        try {
          const choice = source === 'remote' ? await remoteCover(item, priority) : localChoice;
          if (!choice) continue;
          if (!item.hasMetadata) {
            if (await onCoverDraftChange(item.key, choice) !== false) applied++;
            continue;
          }
          token ??= await getCsrfToken();
          const response = await saveSeriesCoverPreference(seriesCoverUrl(item.rootId, item.key), choice, token, true);
          if (response.status === 401) { onSignedOut(); break; }
          if (!response.ok) {
            const failure = await response.json().catch(() => null) as { message?: string } | null;
            throw new Error(failure?.message ?? 'Could not save the cover.');
          }
          onCoverDraftChange(item.key, undefined);
          applied++;
          saved++;
        } catch (reason) {
          errors.push(`${item.title} · ${reason instanceof Error ? reason.message : 'Could not save the cover.'}`);
        }
      }
      if (saved) onSaved();
      const skipped = series.length - applied - errors.length;
      if (applied) {
        const skippedMessage = skipped > 0 ? ` Skipped ${skipped} without that cover source.` : '';
        notify('success', `${source === 'remote' ? 'Remote' : 'Local'} cover selected for ${applied} series.${skippedMessage}`);
      } else if (!errors.length) notify('info', 'The selected series have no available cover from that source.');
      if (errors[0]) notify('error', errors.length === 1 ? errors[0] : `${errors.length} covers could not be saved. ${errors[0]}`);
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not load cover choices.');
    } finally {
      onChangeActive(null);
    }
  }

  return <>
    <Button variant="secondary" icon={ImageIcon} disabled={disabled || !eligibleRemote.length} aria-busy={active === 'remote'}
      title="Use the highest-priority available cover from each selected series’s match" onClick={() => void apply('remote')}>{active === 'remote' ? 'Applying…' : 'Use remote cover'}</Button>
    <Button variant="secondary" icon={ImageIcon} disabled={disabled || !localCovers.length} aria-busy={active === 'local'}
      title="Use the local thumbnail beside each selected series"
      onClick={() => void apply('local')}>{active === 'local' ? 'Applying…' : 'Use local cover'}</Button>
  </>;
}
