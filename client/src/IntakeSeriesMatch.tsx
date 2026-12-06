import { Check, ImageIcon, Link2, Pencil } from 'lucide-react';
import { useState } from 'react';
import { AniListCandidateReview } from './AniListCandidateReview';
import type { CandidateReview } from './AniListCandidateReview';
import { AniListSuggestionMenu } from './AniListSuggestionMenu';
import { getCsrfToken } from './api';
import type { Series } from './CatalogInventory';
import { linkedSeriesAction } from './library';
import { ProviderCoverPreview, SeriesCoverPreview } from './SeriesCover';
import { coverForMatch, saveSeriesCoverPreference, seriesCoverUrl } from './SeriesCoverPicker';
import type { CoverChoice, CoverDraftProps } from './SeriesCoverPicker';
import { AniListMatchEditor, AniListSearchAction, MetadataDraftDialog, RankedMetadataSearchDialog, publicationType, saveMetadata, useSeriesDetails } from './SeriesInfo';
import type { IntakeDraftProps, IntakeMetadataDraft, Metadata } from './SeriesInfo';
import { useToast } from './Toast';
import { Button, Modal } from './ui';

export type IntakeAniListMatch = { metadata: Metadata; revision: string | null; close: boolean; alternatives?: Metadata[] };
type Props = { series: Series; onSignedOut: () => void; onSaved: () => void };

export function hasIntakeSuggestion(series: Series) {
  return !!(series.aniList?.revision && series.aniList.metadata.providerId);
}

async function confirmMatch(series: Series, candidate: Metadata, onSignedOut: () => void,
  reviewed?: IntakeMetadataDraft, cover?: CoverChoice, importRevision?: number, draftRevision?: string) {
  const match = series.aniList;
  const reviewFiles = reviewed?.reviewFiles ?? series.reviewFiles;
  const choice = coverForMatch(cover, candidate.providerId, candidate.sourceKey) ?? reviewed?.cover;
  const revision = reviewed ? reviewed.suggestionRevision : match?.revision;
  if (revision && !reviewed?.values && revision !== match?.revision)
    throw new Error('This AniList suggestion changed. Review the current suggestion or search again before confirming.');
  if (!revision || candidate.providerId === null || reviewed?.values) {
    return saveMetadata({ rootId: series.rootId, seriesKey: series.key, onSignedOut, reviewFiles, importRevision, draftRevision }, {
      ...(reviewed?.values ?? { providerId: candidate.providerId, kind: candidate.kind }), cover: choice,
    });
  }
  const token = await getCsrfToken();
  const response = await fetch(`/api/metadata-suggestions/${series.rootId}/${series.key}`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': token },
    body: JSON.stringify({ revision, importRevision, draftRevision, providerId: candidate.providerId, reviewFiles, cover: choice }),
  });
  if (response.status === 401) {
    onSignedOut();
    return null;
  }
  if (!response.ok) {
    const problem = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(problem?.message ?? 'Could not confirm this match.');
  }
  return await response.json() as Metadata;
}

function LocalIntakeEditor({ version, ...editor }: React.ComponentProps<typeof MetadataDraftDialog> & { version: string }) {
  const { details, error } = useSeriesDetails({ ...editor, version });
  if (!details) return <Modal title="Edit series metadata" onClose={editor.onClose}>
    {error ? <p role="alert">{error}</p> : <p role="status">Loading series details…</p>}
  </Modal>;
  return <MetadataDraftDialog {...editor} metadata={details.metadata} />;
}

export function IntakeSeriesMatch({ series, metadata, importRevision, draftRevision, intakeDraft, onIntakeDraft, readIntakeDraft,
  onSignedOut, onSaved, disabled = false, coverVersion, ...draft }: Props & CoverDraftProps & IntakeDraftProps & {
  metadata?: Metadata; disabled?: boolean; coverVersion: string;
}) {
  const match = series.aniList;
  const ranked = series.metadataSuggestions;
  const rankedCandidate = !intakeDraft && ranked?.[0]?.members[0]?.metadata;
  const provider = intakeDraft ? intakeDraft.candidate : metadata;
  const suggested = match ? [match.metadata, ...(match.alternatives ?? [])] : [];
  const matches = provider ? [provider, ...suggested.filter(item => item.providerId !== provider.providerId)] : suggested;
  const localTitle = readIntakeDraft?.(null)?.snapshot?.fields.title.trim() || series.title;
  const local: Metadata = { title: localTitle, kind: 'manga', alternateTitle: null, alternateTitles: [],
    summary: null, status: null, totalChapters: null, totalVolumes: null, providerId: null,
    providerUrl: null, providerDetails: null, tags: [] };
  const options = [...matches, local];
  const [rankedOpen, setRankedOpen] = useState(false);
  const [preview, setPreview] = useState<CandidateReview | null>(null);
  const [candidateEditor, setCandidateEditor] = useState<Metadata | null>(null);
  const [editorOpen, setEditorOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [assigning, setAssigning] = useState(false);
  const notify = useToast();
  const saving = busy || assigning;
  const coverCandidateId = draft.coverDraft?.kind === 'local' ? draft.coverDraft.candidateId : undefined;
  const context = { rootId: series.rootId, seriesKey: series.key, title: series.title, lookupTitle: series.lookupTitle, intake: true,
    importRevision, draftRevision, reviewFiles: series.reviewFiles, onSignedOut, onChange: onSaved };

  async function select(candidate: Metadata, cover?: CoverChoice) {
    const saved = readIntakeDraft?.(candidate.sourceKey ?? candidate.providerId);
    return onIntakeDraft?.({ ...saved, candidate: candidate.providerId === null && !candidate.sourceKey ? undefined : candidate,
      suggestionRevision: suggested.includes(candidate) ? match?.revision ?? undefined : saved?.suggestionRevision,
      reviewFiles: saved?.reviewFiles ?? series.reviewFiles,
      cover: coverForMatch(cover, candidate.providerId, candidate.sourceKey) ?? saved?.cover ?? coverForMatch(draft.coverDraft, candidate.providerId) });
  }

  async function apply(candidate: Metadata = provider ?? local, cover = draft.coverDraft) {
    setBusy(true);
    try {
      const saved = await confirmMatch(series, candidate, onSignedOut, candidate === provider ? intakeDraft ?? readIntakeDraft?.(candidate.providerId) : readIntakeDraft?.(candidate.providerId), cover, importRevision, draftRevision);
      if (saved) {
        setPreview(null);
        notify('success', candidate.sourceKey ? `Confirmed metadata for ${saved.title}.` : saved.providerId ? `Linked ${saved.title} to AniList.` : `Confirmed ${saved.title} with local metadata.`,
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
        {provider ? <ProviderCoverPreview title={provider.title} src={provider.providerDetails?.coverUrl ?? undefined}
          largeSrc={provider.providerDetails?.coverLargeUrl ?? undefined} className="intake-series-thumbnail shrink-0" /> :
          <SeriesCoverPreview rootId={series.rootId} seriesKey={series.key} title={localTitle} revision={coverVersion} localOnly
            available={!!series.hasLocalCover || !!coverCandidateId} candidateId={coverCandidateId} className="intake-series-thumbnail shrink-0" />}
        <button type="button" onClick={() => provider?.sourceKey ? setCandidateEditor(provider) : provider ? setPreview({ index: 0, view: 'details' }) : setEditorOpen(true)}
          aria-label={provider ? `Metadata details for ${provider.title}` : `Edit local metadata for ${localTitle}`}
          title={provider?.title ?? localTitle} disabled={saving || disabled}
          className="flex flex-1 min-w-0 cursor-pointer items-center gap-2 rounded-lg border-0 bg-transparent px-1 py-1 text-start text-ink
            enabled:hover:bg-nav-hover disabled:cursor-default">
          <span className="min-w-0">
            <strong className="block truncate text-sm">{intakeDraft?.snapshot?.fields.title.trim() || provider?.title || localTitle}</strong>
            <span className="block truncate text-xs text-muted">{!provider ? 'Local metadata' : intakeDraft ? 'Selected for later' :
              match?.revision ? match.close ? 'Close AniList match' : 'AniList suggestion' : 'Linked to AniList'}
              {provider?.providerDetails?.format?.toUpperCase() === 'NOVEL' && ` · ${publicationType(provider)}`}</span>
          </span>
        </button>
        {provider && !series.hasMetadata && <Button variant="ghost" icon={Pencil} size="icon" className="shrink-0"
          title="Review in editor" aria-label="Review in editor" disabled={saving || disabled}
          onClick={() => setCandidateEditor(provider)} />}
        {!!matches.length && !series.hasMetadata && <AniListSuggestionMenu matches={options} selected={provider ? 0 : matches.length}
          disabled={saving || disabled} localCover={series.hasLocalCover ? `${seriesCoverUrl(series.rootId, series.key)}/cover?localOnly=true` : undefined}
          onSelect={select} onReview={view => {
            const reviewed = matches[view.index];
            if (reviewed?.sourceKey) setCandidateEditor(reviewed);
            else setPreview(view);
          }} />}
      </div>
    </div>
    <div className="intake-series-confirm grid min-w-0 justify-items-end">
      {rankedCandidate && !provider && <Button variant="ghost" size="compact" className="min-w-0 max-w-44"
        title={rankedCandidate.title} onClick={() => setRankedOpen(true)}>Review provider matches</Button>}
      {(!series.hasMetadata || match?.revision || saving) && (provider || !series.hasMetadata || saving) &&
        <Button icon={Check} variant="secondary" className="w-full max-w-39 px-2"
          disabled={saving || disabled} aria-busy={saving}
          onClick={() => { if (provider || intakeDraft?.values && intakeDraft.snapshot?.fields.title.trim()) void apply(); else setEditorOpen(true); }}>
          <span className="truncate">{saving ? 'Confirming…' : provider || intakeDraft?.values ? 'Confirm match' : 'Review metadata'}</span>
        </Button>}
    </div>
    <div className="intake-series-search">
      <AniListSearchAction {...context} {...draft} initialGroups={ranked} onIntakeDraft={onIntakeDraft} readIntakeDraft={readIntakeDraft} iconOnly
        disabled={saving || disabled} onAssigningChange={setAssigning} />
    </div>
    {rankedOpen && <RankedMetadataSearchDialog {...context} {...draft} initialGroups={ranked}
      onIntakeDraft={onIntakeDraft} readIntakeDraft={readIntakeDraft} onClose={() => setRankedOpen(false)} />}
    {candidateEditor?.sourceKey && intakeDraft?.providerReview && <MetadataDraftDialog {...context} {...draft}
      metadata={null} suggestion={candidateEditor} linkSuggestion intakeDraft={intakeDraft} providerReview={intakeDraft.providerReview}
      reviewOrigins={intakeDraft.reviewOrigins} onIntakeDraft={onIntakeDraft} onClose={() => setCandidateEditor(null)} />}
    {candidateEditor && !candidateEditor.sourceKey && <AniListMatchEditor {...context} {...draft} candidate={candidateEditor}
      onIntakeDraft={onIntakeDraft} readIntakeDraft={readIntakeDraft} onClose={() => setCandidateEditor(null)} />}
    {editorOpen && <LocalIntakeEditor {...context} {...draft} version={coverVersion} metadata={null} intakeDraft={readIntakeDraft?.(null)}
      onIntakeDraft={onIntakeDraft} onClose={() => setEditorOpen(false)} />}
    {preview && <AniListCandidateReview {...context} {...draft} review={preview} matches={matches}
      stage={!series.hasMetadata} reviewedFileCount={!series.hasMetadata ? series.reviewFiles?.length : undefined}
      onClose={() => setPreview(null)}
      onSelectForLater={!series.hasMetadata ? async (candidate, cover) => {
        if (await select(candidate, cover) !== false) notify('success', `Selected ${candidate.title} for later confirmation.`);
      } : undefined}
      onConfirm={!series.hasMetadata || match?.revision ? apply : undefined} />}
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
    const candidate = review?.intakeDraft ? review.intakeDraft.candidate :
      hasIntakeSuggestion(item) ? item.aniList?.metadata : undefined;
    return candidate && (candidate.providerId || review?.intakeDraft?.values) ? [{ item, candidate, review }] : [];
  });
  const skipped = series.length - matches.length;

  async function apply() {
    onBusyChange(true);
    const errors: string[] = [];
    const saved: Series[] = [];
    try {
      for (const { item, candidate, review } of matches) {
        try {
          const metadata = await confirmMatch(item, candidate, onSignedOut, review?.intakeDraft, review?.coverDraft, review?.importRevision, review?.draftRevision);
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

export type IntakeCoverSource = 'anilist' | 'local';

export function IntakeCoverActions({ series, onSignedOut, onSaved, onCoverDraftChange, active, disabled, onChangeActive }: Omit<Props, 'series'> & {
  series: Series[]; onCoverDraftChange: (seriesKey: string, choice: CoverChoice | undefined) => void | Promise<boolean>;
  active: IntakeCoverSource | null; disabled: boolean; onChangeActive: (source: IntakeCoverSource | null) => void;
}) {
  const notify = useToast();
  const providerCovers = series.flatMap(item => {
    const metadata = item.aniList?.metadata;
    return metadata?.providerId && metadata.providerDetails?.coverUrl
      ? [{ item, choice: { kind: 'anilist', providerId: metadata.providerId } as const }]
      : [];
  });
  const localCovers = series.flatMap(item => item.localCoverCandidateId
    ? [{ item, choice: { kind: 'local', candidateId: item.localCoverCandidateId } as const }]
    : []);

  async function apply(source: IntakeCoverSource) {
    onChangeActive(source);
    const covers = source === 'anilist' ? providerCovers : localCovers;
    let token: string | undefined;
    let applied = 0;
    let saved = 0;
    const errors: string[] = [];
    try {
      for (const { item, choice } of covers) {
        if (!item.hasMetadata || item.aniList?.revision) {
          if (await onCoverDraftChange(item.key, choice) !== false) applied++;
          continue;
        }
        try {
          token ??= await getCsrfToken();
          const response = await saveSeriesCoverPreference(seriesCoverUrl(item.rootId, item.key), choice, token);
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
      if (applied) {
        const skipped = series.length - covers.length;
        const skippedMessage = skipped ? ` Skipped ${skipped} without that cover source.` : '';
        notify('success', `${source === 'anilist' ? 'AniList' : 'Local'} cover selected for ${applied} series.${skippedMessage}`);
      }
      if (errors[0]) notify('error', errors.length === 1 ? errors[0] : `${errors.length} covers could not be saved. ${errors[0]}`);
    } finally {
      onChangeActive(null);
    }
  }

  return <>
    <Button variant="secondary" icon={ImageIcon} disabled={disabled || !providerCovers.length} aria-busy={active === 'anilist'}
      onClick={() => void apply('anilist')}>{active === 'anilist' ? 'Applying…' : 'Use AniList cover'}</Button>
    <Button variant="secondary" icon={ImageIcon} disabled={disabled || !localCovers.length} aria-busy={active === 'local'}
      title="Use the local thumbnail beside each selected series"
      onClick={() => void apply('local')}>{active === 'local' ? 'Applying…' : 'Use local cover'}</Button>
  </>;
}
