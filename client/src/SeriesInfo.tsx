import { Bookmark, Check, ExternalLink, Eye, EyeOff, Link2, Pencil, Search, Save, Undo2, Unlink2 } from 'lucide-react';
import { useEffect, useId, useRef, useState } from 'react';
import type { FormEvent, ReactNode } from 'react';
import { AniListCandidateReview } from './AniListCandidateReview';
import type { CandidateReview } from './AniListCandidateReview';
import { ChapterMappingEditor } from './ChapterMappingEditor';
import type { ComparisonFile } from './AniListComparison';
import { getCsrfToken } from './api';
import { linkedSeriesAction, publicationStatuses, ROOTS_URL } from './library';
import { MultiValueField } from './MultiValueField';
import { Select } from './Select';
import { CoverPreview, ProviderCoverPreview } from './SeriesCover';
import { SeriesCoverEditor } from './SeriesCoverEditor';
import { ChooseSeriesCover, coverForMatch, seriesCoverUrl } from './SeriesCoverPicker';
import type { CoverChoice, CoverDraftProps, RemoteCoverOption } from './SeriesCoverPicker';
import { SeriesStaffFields } from './SeriesStaffFields';
import type { StaffCredit, StaffDraft } from './SeriesStaffFields';
import { draftForTags, SeriesTagFields, tagsFromDraft } from './SeriesTags';
import type { SeriesTag, TagDraft } from './SeriesTags';
import { SummaryEditor, summaryStyle } from './SummaryEditor';
import { formatSummary } from './summaryMarkup';
import { useToast } from './Toast';
import { ActionLink, Button, Modal, ModalFooter, SearchField, SectionHeader } from './ui';

type BookKind = 'manga' | 'doujin';
export type ReviewedFile = { fileId: string; contentId: string };
export type Metadata = {
  sourceLabel?: string; sourceKey?: string; coverSource?: string; remoteCovers?: RemoteCoverOption[];
  title: string;
  kind: BookKind;
  alternateTitle: string | null;
  alternateTitles: string[];
  summary: string | null;
  summaryMarkup?: string | null;
  staff?: StaffCredit[];
  author?: string | null;
  artist?: string | null;
  status: string | null;
  totalChapters: number | null;
  totalVolumes: number | null;
  providerId: number | null;
  providerUrl: string | null;
  providerDetails: AniListDetails | null;
  tags: SeriesTag[];
  hasManualTags?: boolean;
};
type AniListDetails = {
  coverUrl: string | null;
  coverLargeUrl?: string | null;
  format: string | null;
  countryOfOrigin: string | null;
  startYear: number | null;
  endYear: number | null;
  genres: string[];
  tags: SeriesTag[];
  credits: { name: string; role: string | null }[];
};

export type Details = {
  defaultInventoryView?: 'chapters' | 'volumes' | 'files';
  metadata: Metadata | null;
  availableChapters: number;
  readChapters: number;
  readCatalogChapters: number;
  volumes: string[];
  indexedVolumes: number;
  volumeTitles: Record<string, string>;
  volumeStatus: Record<string, boolean>;
  readableVolumes: string[];
  ownedVolumes: string[];
  volumeReading: { volume: string; contentId: string; releaseCount: number; pageCount?: number; pagesRead?: number; completed?: boolean }[];
  volumeCoverage: Record<string, { chapterCount: number; pageCount?: number; owned: boolean; completed: boolean }>;
  chapters: { volume: string | null; chapter: string; contentId: string | null; readableFiles: number; completed: boolean;
    preferredContentId?: string; missing?: boolean; title?: string; mapped?: boolean; pageCount?: number; pagesRead?: number;
    fromVolumeArchive?: boolean; volumeLinked?: boolean; chapterId?: string }[];
  reading: { contentId: string; relativePath: string; pageIndex: number | null; pageCount: number | null; hasFinishedFile: boolean;
    fileId?: string; seriesKey?: string; atEnding?: boolean } | null;
};

const kinds = [{ value: 'manga', label: 'Manga' }, { value: 'doujin', label: 'Doujin' }] as const;
const unsetStatus = '__unset';
const metadataStatuses = [
  { value: unsetStatus, label: 'Unknown' },
  ...publicationStatuses,
];

function alternateTitles(metadata: Metadata | null) {
  return metadata?.alternateTitles ?? (metadata?.alternateTitle ? [metadata.alternateTitle] : []);
}

function publicationYears({ startYear, endYear }: AniListDetails) {
  if (startYear && endYear && startYear !== endYear) return `${startYear}–${endYear}`;
  return startYear ?? endYear;
}

function MetadataTags({ names, spoilers = [], revealed = false }: { names: string[]; spoilers?: string[]; revealed?: boolean }) {
  const tags = [...names.map(name => ({ name, concealed: false })), ...spoilers.map(name => ({ name, concealed: !revealed }))];
  return <ul className="m-0 flex list-none flex-wrap gap-1.5 p-0" role="list">
    {tags.map(({ name, concealed }) => <li key={name} aria-hidden={concealed || undefined}
      className={`rounded-md border px-2 py-1 text-xs wrap-anywhere ${concealed ? 'border-control/40 bg-control/30 select-none' : 'border-line'}`}>
      <span className={concealed ? 'invisible' : undefined}>{name}</span>
    </li>)}
  </ul>;
}

function publicationFormat(format: string | null | undefined) {
  switch (format?.toUpperCase()) {
    case 'NOVEL': return 'Light novel';
    case 'MANGA': return 'Manga';
    case 'ONE_SHOT': return 'One-shot';
    default: return format?.toLowerCase().replaceAll('_', ' ');
  }
}

export function publicationType(metadata: Metadata) {
  const format = publicationFormat(metadata.providerDetails?.format);
  return format === 'Light novel' ? format : metadata.kind === 'doujin' ? 'Doujin' : format ?? 'Manga';
}

function ProviderFacts({ metadata, tiles = false }: { metadata: Metadata; tiles?: boolean }) {
  const details = metadata.providerDetails;
  const years = details ? publicationYears(details) : undefined;
  const genres = details?.genres ?? [];
  const facts = [
    { label: 'Format', value: publicationFormat(details?.format) },
    { label: 'Publication years', value: years },
    { label: 'Country of origin', value: details?.countryOfOrigin },
    { label: 'Credits', value: staffCredits(metadata).map(credit => credit.role ? `${credit.name} (${credit.role})` : credit.name).join(' · ') },
  ].filter(fact => fact.value);
  if (!facts.length && !genres.length) return null;
  return (
    <dl className={`m-0 grid gap-2 border-t border-line pt-3 text-sm wrap-anywhere ${tiles ? 'grid-cols-2' : ''}`}>
      {facts.map(({ label, value }) => <div key={label}
        className={tiles ? 'min-w-0 rounded-lg border border-line bg-inset px-3 py-2' : undefined}>
        <dt className={`font-semibold ${tiles ? '' : 'inline'}`}>{label}</dt>{' '}
        <dd className={`text-muted ${tiles ? '' : 'inline'}`}>{value}</dd>
      </div>)}
      {genres.length > 0 && <div className="col-span-full">
        <dt className="mb-1 font-semibold">Genres</dt><dd><MetadataTags names={genres} /></dd>
      </div>}
    </dl>
  );
}

function SeriesTagDetails({ tags }: { tags: SeriesTag[] }) {
  const [revealed, setRevealed] = useState(false);
  const regular = tags.filter(tag => !tag.spoiler).map(tag => tag.name);
  const spoilers = tags.filter(tag => tag.spoiler).map(tag => tag.name);
  if (tags.length === 0) return null;

  return <section aria-label="Tags" className="grid gap-1.5 border-t border-line pt-3">
    <div className="flex items-center gap-1.5">
      <h3 className="m-0 text-sm font-semibold">Tags</h3>
      {spoilers.length > 0 && <Button variant="ghost" size="compact" icon={revealed ? EyeOff : Eye}
        aria-label="Show spoiler tags" aria-pressed={revealed} title={revealed ? 'Hide spoiler tags' : 'Show spoiler tags'}
        onClick={() => setRevealed(value => !value)} />}
    </div>
    <MetadataTags names={regular} spoilers={spoilers} revealed={revealed} />
  </section>;
}

function metadataFields(metadata: Metadata | null, title: string) {
  const kind: BookKind = metadata?.kind ?? 'manga';
  return {
    title: metadata?.title ?? title,
    kind,
    alternateTitles: alternateTitles(metadata),
    totalChapters: metadata?.totalChapters?.toString() ?? '',
    totalVolumes: metadata?.totalVolumes?.toString() ?? '',
    status: metadata?.status ?? '',
    summary: metadata?.summary ?? '',
    summaryMarkup: metadata?.summaryMarkup ?? '',
  };
}

function staffCredits(metadata: Metadata | null): StaffCredit[] {
  return metadata?.staff ?? (metadata?.providerDetails?.credits ?? []).map(credit => ({
    ...credit, origin: { source: metadata?.providerId ? 'anilist' : 'legacy' },
  }));
}

type EditorSnapshot = {
  fields: ReturnType<typeof metadataFields>; staff: StaffDraft[]; staffEdited: boolean; hasKind: boolean;
  tagDraft: TagDraft; tagMode: 'preserve' | 'manual' | 'provider'; draftLink?: Metadata; removeMatch: boolean;
};

export type IntakeMetadataDraft = {
  candidate?: Metadata; suggestionRevision?: string; snapshot?: EditorSnapshot; values?: object;
  cover?: CoverChoice; reviewFiles?: ReviewedFile[]; providerReview?: string; reviewOrigins?: ReviewOrigins;
};
export type IntakeDraftProps = {
  importRevision?: number; draftRevision?: string; intakeDraft?: IntakeMetadataDraft;
  onIntakeDraft?: (draft: IntakeMetadataDraft) => void | Promise<boolean>;
  readIntakeDraft?: (candidateId: number | string | null) => IntakeMetadataDraft | undefined;
};

const metadataFieldNames: Record<string, string> = {
  title: 'Title', alternateTitles: 'Alternate titles', kind: 'Publication type', summary: 'Synopsis', status: 'Status',
  chapters: 'Chapters', volumes: 'Volumes', author: 'Writing credits', artist: 'Art credits', credits: 'Other credits',
  format: 'Format', country: 'Country of origin', startYear: 'Start year', endYear: 'End year',
  genres: 'Genres', tags: 'Tags', cover: 'Cover',
};
type ReviewOrigins = Record<string, { source: string }>;

function AniListFieldReview({ saved, candidate, fields, origins }: {
  saved: Metadata | null; candidate: Metadata; fields: ReturnType<typeof metadataFields>; origins?: ReviewOrigins;
}) {
  const baseline = saved ? metadataFields(saved, '') : undefined;
  const proposed = metadataFields(candidate, '');
  const entries = [
    ['title', 'Title', 'title'], ['kind', 'Type', 'kind'], ['alternateTitles', 'Alternate titles', 'alternateTitles'],
    ['summary', 'Synopsis', 'summary'], ['status', 'Status', 'status'], ['totalChapters', 'Chapters', 'chapters'],
    ['totalVolumes', 'Volumes', 'volumes'],
  ] as const;
  const display = (value: string | string[] | undefined) => (Array.isArray(value) ? value.join(', ') : value) || '—';
  return <details className="rounded-lg border border-line p-3">
    <summary className="cursor-pointer font-semibold">{saved ? 'Compare saved metadata with AniList' : 'Review metadata sources'}</summary>
    <div className="overflow-x-auto">
      <table className="mt-2 w-full text-start text-sm">
        <thead><tr><th className="text-start">Field</th>{saved && <th className="text-start">Saved value</th>}
          <th className="text-start">AniList value</th><th className="text-start">Draft source</th></tr></thead>
        <tbody>{entries.map(([key, label, origin]) => {
          const chosen = display(fields[key]);
          const existing = display(baseline?.[key]);
          const upstream = display(proposed[key]);
          const source = chosen === '—' ? '—' : saved && chosen === existing ?
            origins?.[origin]?.source === 'anilist' ? 'AniList' : origins?.[origin]?.source === 'manual' ? 'Manual' : 'Saved' :
            chosen === upstream ? 'AniList' : 'Manual';
          return <tr key={key} className="border-t border-line align-top"><th scope="row" className="pe-3 text-start">{label}</th>
            {saved && <td className="max-w-56 whitespace-pre-wrap pe-3">{existing}</td>}
            <td className="max-w-56 whitespace-pre-wrap pe-3">{upstream}</td><td>{source}</td></tr>;
        })}</tbody>
      </table>
    </div>
  </details>;
}

function SeriesMetadataForm({ context, metadata, suggestion, linkSuggestion, loadProvider, save }: {
  context: AniListSearchProps; metadata: Metadata | null; suggestion?: Metadata; linkSuggestion?: boolean;
  loadProvider: (id: number) => Promise<Metadata>;
  save: (values: object) => Promise<void>;
}) {
  const { title } = context;
  const titleId = useId();
  const formId = useId();
  const snapshot = context.intakeDraft?.snapshot;
  const initial = metadata ?? (linkSuggestion ? suggestion ?? null : null);
  const [fields, setFields] = useState(() => snapshot?.fields ?? metadataFields(initial, title));
  const nextStaffId = useRef(Math.min(0, ...(snapshot?.staff ?? []).map(row => row.id)));
  const [staff, setStaff] = useState<StaffDraft[]>(() => snapshot?.staff ?? staffCredits(metadata ?? (linkSuggestion ? suggestion ?? null : null))
    .map((credit, id) => ({ ...credit, id, fromAniList: !metadata && credit.origin.source === 'anilist' })));
  const [staffEdited, setStaffEdited] = useState(snapshot?.staffEdited ?? false);
  const [hasKind, setHasKind] = useState(snapshot?.hasKind ?? (initial !== null));
  const [draftLink, setDraftLink] = useState<Metadata | undefined>(() => snapshot ? snapshot.draftLink : linkSuggestion ? suggestion : undefined);
  const [removeMatch, setRemoveMatch] = useState(snapshot?.removeMatch ?? false);
  const [searchTitle, setSearchTitle] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [coversOpen, setCoversOpen] = useState(false);
  const notify = useToast();
  const [tagDraft, setTagDraft] = useState(() => snapshot?.tagDraft ?? draftForTags(initial?.tags ?? []));
  const [tagMode, setTagMode] = useState<'preserve' | 'manual' | 'provider'>(snapshot?.tagMode ?? (!metadata && linkSuggestion && suggestion ? 'provider' : 'preserve'));

  const linked = metadata?.providerId ? metadata : undefined;
  const match = removeMatch ? undefined : draftLink ?? linked ?? suggestion;
  const providerReview = context.providerReview ?? context.intakeDraft?.providerReview;
  const sourceId = match?.providerId;
  const novelLink = !removeMatch && publicationFormat((draftLink ?? linked)?.providerDetails?.format) === 'Light novel';
  const linkStatus = providerReview && match?.sourceLabel ? `From ${match.sourceLabel}` : removeMatch && linked ? 'AniList link will be removed on save' :
    draftLink && !removeMatch && draftLink.providerId !== linked?.providerId ? 'AniList link will be saved' :
    linked && !removeMatch ? 'Linked to AniList' :
    suggestion && !removeMatch ? 'Suggested AniList match · Unlinked' : 'Unlinked from AniList';
  const statuses = fields.status && !metadataStatuses.some(option => option.value === fields.status)
    ? [...metadataStatuses, { value: fields.status, label: fields.status }] : metadataStatuses;
  const visibleStaff = removeMatch ? staff.filter(row => row.origin.source !== 'anilist') : staff;

  function addStaffIds(credits: StaffCredit[]): StaffDraft[] {
    return credits.map(credit => ({ ...credit, id: --nextStaffId.current, fromAniList: credit.origin.source === 'anilist' }));
  }

  function openSearch() {
    const unchanged = fields.title === (metadata?.title ?? title);
    setSearchTitle((unchanged && !metadata ? context.lookupTitle ?? fields.title : fields.title).trim());
  }

  function update<K extends keyof typeof fields>(field: K, value: (typeof fields)[K]) {
    setFields(current => ({ ...current, [field]: value }));
  }

  function useLinkedTags(tags: SeriesTag[]) {
    setTagDraft(draftForTags(tags));
    setTagMode('provider');
  }

  function updateTags(draft: TagDraft) {
    setTagDraft(draft);
    setTagMode('manual');
  }

  function stageMatch(candidate: Metadata) {
    setSearchTitle(null);
    setRemoveMatch(false);
    setDraftLink(candidate);
    if (staff.some(row => row.fromAniList) || staff.length === 0 && !staffEdited && !linked) {
      const local = staff.filter(row => !row.fromAniList);
      const proposed = staffCredits(candidate).filter(credit => !local.some(row => row.name === credit.name && row.role === credit.role));
      setStaff([...local, ...addStaffIds(proposed)].slice(0, 200));
      setStaffEdited(true);
    }
    if (candidate.providerId !== match?.providerId && tagsFromDraft(tagDraft).length > 0) setTagMode('manual');
  }

  async function applyProvider(action: 'fill' | 'replace' | 'tags') {
    if (!sourceId) return;
    setBusy(true);
    try {
      const staged = draftLink ?? suggestion;
      const source = staged?.providerId === sourceId ? staged : await loadProvider(sourceId);
      const incoming = metadataFields(source, title);
      if (action !== 'tags') setFields(current => {
        if (action === 'replace') return incoming;
        const existingTitles = new Set(current.alternateTitles.map(value => value.toLowerCase()));
        const hasSummary = current.summary.trim() || current.summaryMarkup.trim();
        return {
          title: current.title.trim() ? current.title : incoming.title,
          kind: hasKind ? current.kind : incoming.kind,
          alternateTitles: [...current.alternateTitles, ...incoming.alternateTitles
            .filter(value => !existingTitles.has(value.toLowerCase()))].slice(0, 32),
          totalChapters: current.totalChapters || incoming.totalChapters,
          totalVolumes: current.totalVolumes || incoming.totalVolumes,
          status: current.status.trim() ? current.status : incoming.status,
          summary: hasSummary ? current.summary : incoming.summary,
          summaryMarkup: hasSummary ? current.summaryMarkup : incoming.summaryMarkup,
        };
      });
      if (action !== 'tags') {
        const credits = addStaffIds(staffCredits(source));
        setStaff(current => action === 'replace' ? credits : [...current, ...credits.filter(credit =>
          !current.some(saved => saved.name === credit.name && saved.role === credit.role))].slice(0, 200));
        setStaffEdited(true);
      }
      const sourceTags = source.providerDetails?.tags ?? [];
      const currentTags = tagsFromDraft(tagDraft);
      if (action !== 'fill' || currentTags.length === 0) {
        useLinkedTags(sourceTags);
      } else if (JSON.stringify(currentTags) !== JSON.stringify(tagsFromDraft(draftForTags(sourceTags)))) {
        setTagMode('manual');
      }
      if (action !== 'tags') setHasKind(true);
      setDraftLink(source);
      notify('success', 'Draft updated. Review the fields and save to apply them.');
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not load AniList metadata.');
    } finally {
      setBusy(false);
    }
  }

  const candidate = removeMatch ? undefined : draftLink ?? linked;

  function reviewedValues() {
    return {
      ...fields,
      staff: staffEdited ? visibleStaff.map(({ name, role, fromAniList }) => ({ name, role, fromAniList: !providerReview && fromAniList })) : undefined,
      totalChapters: Number(fields.totalChapters) || null,
      totalVolumes: Number(fields.totalVolumes) || null,
      providerId: providerReview || removeMatch ? null : draftLink?.providerId ?? null,
      providerReview,
      useEditedFields: !removeMatch && !!draftLink?.providerId,
      tags: tagMode === 'manual' || (removeMatch && tagMode === 'provider') ? tagsFromDraft(tagDraft) : undefined,
      useProviderTags: tagMode === 'provider' && !removeMatch,
      removeAniListLink: removeMatch,
      expectedAniListId: removeMatch ? linked?.providerId ?? null : undefined,
      cover: coverForMatch(context.coverDraft, candidate?.providerId ?? null, candidate?.sourceKey),
    };
  }

  async function handleSave(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setBusy(true);
    try {
      await save(reviewedValues());
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not save series metadata.');
    } finally {
      setBusy(false);
    }
  }

  return <>
    <form id={formId} onSubmit={handleSave} className="grid gap-3">
      <div className="grid gap-1">
        <label htmlFor={titleId}>Series title</label>
        <div className="flex min-w-0 gap-1.5">
          <input id={titleId} name="title" required maxLength={300} value={fields.title} className="flex-1"
            onChange={event => update('title', event.target.value)}
            onKeyDown={event => {
              if (event.key !== 'Enter' || event.nativeEvent.isComposing) return;
              event.preventDefault();
              if (!providerReview) openSearch();
            }} />
          {!providerReview && (removeMatch ? <Button variant="secondary" icon={Undo2} aria-label="Undo removal" title="Undo removal"
            disabled={busy} onClick={() => setRemoveMatch(false)} /> :
            draftLink || linked ? <Button variant="secondary" icon={Unlink2} aria-label="Remove match" title="Remove AniList link"
              disabled={busy} onClick={() => setRemoveMatch(true)} /> :
            <Button variant="secondary" icon={Link2} aria-label={suggestion ? 'Link on save' : 'Choose an AniList link'}
              title={suggestion ? 'Select suggested AniList match' : 'Choose an AniList link'} disabled={busy}
              onClick={() => { if (suggestion) stageMatch(suggestion); else openSearch(); }} />)}
          {!providerReview && <Button variant="secondary" icon={Search} aria-label="Find metadata" title="Find metadata" disabled={busy} onClick={openSearch} />}
        </div>
        <section aria-label="AniList match" className="flex flex-wrap items-baseline gap-x-2 text-sm wrap-anywhere">
          <strong className="text-muted" role="status">{linkStatus}</strong>
          {match?.providerUrl && <a className="inline-flex items-center gap-1 text-accent-readable" href={match.providerUrl}
            target="_blank" rel="noreferrer">{match.title} · {publicationType(match)}<ExternalLink className="size-3 shrink-0" aria-hidden="true" /></a>}
          {removeMatch && linked && <span className="text-muted">This applies to the shared series and all its files.</span>}
        </section>
      </div>
      <MultiValueField label="Alternate titles" itemLabel="alternate title" values={fields.alternateTitles} limit={32} maxLength={300}
        onChange={value => update('alternateTitles', value)} disabled={busy} />
      <SeriesStaffFields rows={visibleStaff} disabled={busy}
        onChange={row => { setStaffEdited(true); setStaff(current => current.map(item => item.id === row.id ? row : item)); }}
        onAdd={() => {
          const row: StaffDraft = { id: --nextStaffId.current, name: '', role: null, origin: { source: 'manual' } };
          setStaffEdited(true);
          setStaff(current => [...current, row]);
        }}
        onRemove={id => { setStaffEdited(true); setStaff(current => current.filter(row => row.id !== id)); }} />
      <div className="grid items-end gap-3 sm:grid-cols-3">
        {novelLink ? <div className="grid gap-1">
          <span>Publication type</span><span className="rounded-lg border border-line bg-inset p-3 text-sm">Light novel</span>
        </div> : <Select label="Publication type" value={fields.kind}
          onChange={value => { update('kind', value); setHasKind(true); }} options={kinds} />}
        <label className="grid gap-1">Total chapters<input name="totalChapters" type="number" min={1} max={100000}
          value={fields.totalChapters} onChange={event => update('totalChapters', event.target.value)} /></label>
        <label className="grid gap-1">Total volumes<input name="totalVolumes" type="number" min={1} max={100000}
          value={fields.totalVolumes} onChange={event => update('totalVolumes', event.target.value)} /></label>
      </div>
      <Select label="Publication status" value={fields.status || unsetStatus} options={statuses}
        onChange={value => update('status', value === unsetStatus ? '' : value)} />
      {providerReview && context.reviewOrigins && <details className="rounded-lg border border-line p-3">
        <summary className="cursor-pointer font-semibold">Metadata sources</summary>
        <dl className="m-0 mt-3 grid grid-cols-2 gap-2 md:grid-cols-3 xl:grid-cols-4">
          {Object.entries(context.reviewOrigins).map(([field, origin]) => <div key={field}
            className="min-w-0 rounded-lg border border-line bg-inset px-3 py-2">
            <dt className="text-xs font-medium text-muted">{metadataFieldNames[field] ?? field}</dt>
            <dd className="m-0 mt-0.5 wrap-anywhere text-sm font-medium">{sourceNames[origin.source] ?? origin.source}</dd>
          </div>)}
        </dl>
      </details>}
      {!providerReview && linkSuggestion && suggestion && <AniListFieldReview saved={metadata} candidate={suggestion}
        fields={fields} origins={context.reviewOrigins} />}
      <SummaryEditor summary={fields.summary} markup={fields.summaryMarkup} disabled={busy}
        onChange={(summary, summaryMarkup) => setFields(current => ({ ...current, summary, summaryMarkup }))} />
      <SeriesTagFields draft={tagDraft} onChange={updateTags} disabled={busy} />
      <details className="border-t border-line" onToggle={event => setCoversOpen(event.currentTarget.open)}>
        <summary className="min-h-11 cursor-pointer py-3 font-semibold">Series cover</summary>
        {coversOpen && <SeriesCoverEditor key={match?.providerId ?? 'local'} {...context} url={metadataUrl(context)}
          title={fields.title} candidate={match} stage={!!context.intake || removeMatch || !metadata} hideProvider={removeMatch}
          allowUpload={!context.intake && !!metadata && !removeMatch && (!match || match.providerId === linked?.providerId)}
          onSaved={context.onCoverSaved ?? context.onChange} />}
      </details>
      <ModalFooter>
        {sourceId && <>
          <Button variant="secondary" disabled={busy} onClick={() => void applyProvider('tags')}>Use AniList tags</Button>
          <Button variant="secondary" disabled={busy} onClick={() => void applyProvider('fill')}>Fill missing from AniList</Button>
          <Button variant="secondary" disabled={busy} onClick={() => void applyProvider('replace')}>Replace from AniList</Button>
        </>}
        {context.onIntakeDraft && <Button variant="secondary" icon={Bookmark} disabled={busy} onClick={async () => {
          setBusy(true);
          try { await context.onIntakeDraft?.({ candidate, providerReview, reviewOrigins: context.reviewOrigins, values: reviewedValues(), reviewFiles: context.intakeDraft?.reviewFiles ?? context.reviewFiles,
            cover: coverForMatch(context.coverDraft, candidate?.providerId ?? null, candidate?.sourceKey),
            snapshot: { fields, staff, staffEdited, hasKind, tagDraft, tagMode, draftLink, removeMatch } }); } finally { setBusy(false); }
        }}>
          Select for later
        </Button>}
        <Button type="submit" form={formId} icon={context.intake ? Check : Save} disabled={busy || !fields.title.trim()}>
          {context.intake ? 'Confirm match' : 'Save details'}
        </Button>
      </ModalFooter>
    </form>
    {searchTitle !== null && <RankedMetadataSearchDialog {...context} lookupTitle={searchTitle} onClose={() => setSearchTitle(null)} />}

  </>;
}

type SeriesContext = { rootId: string; seriesKey: string; title: string; version: string; onSignedOut: () => void };

export function useSeriesDetails({ rootId, seriesKey, version, onSignedOut, published }: Omit<SeriesContext, 'title'> & { published?: boolean }) {
  const url = ROOTS_URL + '/' + rootId + '/series/' + seriesKey + '/details' + (published ? '?published=true' : '');
  const [details, setDetails] = useState<Details | null>(null);
  const [error, setError] = useState('');
  const [loading, setLoading] = useState(true);
  useEffect(() => {
    const request = new AbortController();
    setLoading(true);
    async function readDetails() {
      const response = await fetch(url, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (published && response.status === 404) {
        if (!request.signal.aborted) { setDetails(null); setError(''); }
        return;
      }
      if (!response.ok) throw new Error();
      const details = await response.json() as Details;
      if (!request.signal.aborted) { setDetails(details); setError(''); }
    }
    void readDetails()
      .catch(() => { if (!request.signal.aborted) setError('Could not load series details.'); })
      .finally(() => { if (!request.signal.aborted) setLoading(false); });
    return () => request.abort();
  }, [url, version, onSignedOut, published]);

  return { details, error, loading };
}

type EditorProps = Omit<SeriesContext, 'version'> & CoverDraftProps & IntakeDraftProps & {
  reviewOrigins?: ReviewOrigins; providerReview?: string;
  metadata: Metadata | null; onChange: () => void; published?: boolean; reviewFiles?: ReviewedFile[]; lookupTitle?: string;
  localFile?: ComparisonFile; intake?: boolean; onCoverSaved?: () => void;
};

function useCoverReview({ coverDraft, onCoverDraftChange }: CoverDraftProps) {
  const [draft, setDraft] = useState<CoverChoice>();
  return onCoverDraftChange ? { coverDraft, onCoverDraftChange } : { coverDraft: draft, onCoverDraftChange: setDraft };
}

export function MetadataDialogAction({ actionLabel = 'Edit metadata', iconOnly, ...props }: EditorProps & {
  actionLabel?: string; suggestion?: Metadata; linkSuggestion?: boolean; iconOnly?: boolean;
}) {
  const [draft, setDraft] = useState<typeof props | null>(null);
  const cover = useCoverReview(props);
  return <>
    <Button variant={iconOnly ? 'ghost' : 'secondary'} icon={iconOnly ? Pencil : undefined} size={iconOnly ? 'icon' : 'regular'}
      aria-label={iconOnly ? actionLabel : undefined} title={iconOnly ? actionLabel : undefined}
      className="justify-self-start" onClick={() => { if (!props.onCoverDraftChange) cover.onCoverDraftChange(undefined); setDraft(props); }}>
      {!iconOnly && actionLabel}
    </Button>
    {draft && <MetadataDraftDialog {...draft} {...cover} draftRevision={props.draftRevision} onIntakeDraft={props.onIntakeDraft} onClose={() => setDraft(null)} />}
  </>;
}

export function MetadataDraftDialog({ onClose, suggestion, linkSuggestion, ...props }: EditorProps & {
  onClose: () => void; suggestion?: Metadata; linkSuggestion?: boolean;
}) {
  const notify = useToast();
  const cover = useCoverReview(props);
  async function loadProvider(id: number) {
    const response = await fetch(metadataUrl(props) + '/metadata/anilist/' + id);
    return metadataResponse(response, props.onSignedOut, 'Could not load AniList metadata.');
  }

  return <Modal title="Edit series metadata" wide onClose={onClose}>
    <SeriesMetadataForm context={{ ...props, ...cover, onIntakeDraft: props.onIntakeDraft && (async draft => {
      const saved = await props.onIntakeDraft?.(draft);
      if (saved !== false) onClose();
      return saved !== false;
    }) }} metadata={props.metadata} suggestion={suggestion} linkSuggestion={linkSuggestion} loadProvider={loadProvider}
      save={async values => {
        const saved = await saveMetadata({ ...props, reviewFiles: props.intakeDraft?.reviewFiles ?? props.reviewFiles }, values);
        const linked = saved.providerId && saved.providerId !== props.metadata?.providerId;
        notify('success', linked ? `Linked ${saved.title} to AniList.` : 'Series metadata saved.',
          props.intake ? linkedSeriesAction(props.rootId, props.seriesKey) : undefined);
        if (!props.onCoverDraftChange) cover.onCoverDraftChange(undefined);
        onClose();
        props.onChange();
      }} />
  </Modal>;
}

type AniListSearchProps = Omit<EditorProps, 'metadata'> & { initialGroups?: RankedGroup[] };

export function AniListSearchAction({ iconOnly, compact, disabled, ...props }: AniListSearchProps & {
  iconOnly?: boolean; compact?: boolean; disabled?: boolean; onAssigningChange?: (assigning: boolean) => void;
}) {
  const [search, setSearch] = useState<AniListSearchProps | null>(null);
  return <>
    <Button variant="ghost" icon={Search} aria-label="Find metadata" title="Find metadata" disabled={disabled}
      size={compact ? 'icon' : 'regular'} className={iconOnly && !compact ? 'size-11 px-0 py-0' : undefined}
      onClick={() => setSearch(props)}>{!iconOnly && 'Find metadata'}</Button>
    {search && <RankedMetadataSearchDialog {...search} coverDraft={props.coverDraft} onCoverDraftChange={props.onCoverDraftChange}
      draftRevision={props.draftRevision} onIntakeDraft={props.onIntakeDraft} readIntakeDraft={props.readIntakeDraft}
      onClose={() => setSearch(null)} />}
  </>;
}

export function AniListMatchEditor({ candidate, onClose, ...props }: AniListSearchProps & { candidate: Metadata; onClose: () => void }) {
  const url = metadataUrl(props);
  const [baseline, setBaseline] = useState<{ metadata: Metadata | null; origins?: ReviewOrigins }>();
  const [error, setError] = useState('');
  useEffect(() => {
    const request = new AbortController();
    async function load() {
      const saved = await fetch(`${url}/metadata/anilist/${candidate.providerId}/saved`, { signal: request.signal });
      if (saved.status === 401) return props.onSignedOut();
      if (saved.status !== 204) {
        if (!saved.ok) throw new Error('Could not load the saved AniList series.');
        setBaseline(await saved.json());
        return;
      }
      const details = await fetch(url + '/details', { signal: request.signal });
      if (details.status === 401) return props.onSignedOut();
      if (!details.ok) throw new Error('Could not load the current series details.');
      const current = await details.json() as Details;
      setBaseline({ metadata: current.metadata });
    }
    void load().catch(reason => { if (!request.signal.aborted) setError(String(reason.message)); });
    return () => request.abort();
  }, [url, candidate.providerId, props.onSignedOut]);

  if (!baseline) return <Modal title="Review AniList match" onClose={onClose}>
    {error ? <p role="alert">{error}</p> : <p role="status">Loading metadata…</p>}
  </Modal>;
  const draft = props.readIntakeDraft?.(candidate.providerId);
  return <MetadataDraftDialog {...props} metadata={baseline.metadata} reviewOrigins={baseline.origins} intakeDraft={draft}
    suggestion={candidate} linkSuggestion coverDraft={draft?.cover ?? props.coverDraft} onClose={onClose} />;
}

export function AniListSearchDialog({ onClose, onAssigningChange, ...props }: AniListSearchProps & {
  onClose: () => void; onAssigningChange?: (assigning: boolean) => void;
}) {
  const cover = useCoverReview(props);
  const [assigning, setAssigning] = useState(false);
  const [draft, setDraft] = useState<{ metadata: Metadata | null; suggestion?: Metadata } | null>(null);

  if (draft) {
    if (props.intake && draft.suggestion) return <AniListMatchEditor {...props} {...cover} candidate={draft.suggestion} onClose={onClose} />;
    const savedDraft = props.readIntakeDraft?.(draft.suggestion?.providerId ?? null);
    return <MetadataDraftDialog {...props} {...draft} {...cover} intakeDraft={savedDraft}
      coverDraft={savedDraft?.cover ?? cover.coverDraft} linkSuggestion onClose={onClose} />;
  }
  return <Modal title="Find on AniList" wide onClose={() => { if (!assigning) onClose(); }}>
    <AniListSearch {...props} {...cover} onCoverSaved={props.onChange} onChange={() => { onClose(); props.onChange(); }}
      onAssigningChange={value => { setAssigning(value); onAssigningChange?.(value); }}
      onReview={(metadata, suggestion) => setDraft({ metadata, suggestion })}
      onIntakeDraft={props.onIntakeDraft && (async draft => { const saved = await props.onIntakeDraft?.(draft); if (saved !== false) onClose(); return saved !== false; })} />
  </Modal>;
}

function metadataUrl({ rootId, seriesKey }: Pick<EditorProps, 'rootId' | 'seriesKey'>) {
  return ROOTS_URL + '/' + rootId + '/series/' + seriesKey;
}


type RankedCandidate = { provider: string; id: string | null; metadata: Metadata };
export type RankedGroup = { members: RankedCandidate[] };
type ProviderReview = { metadata: Metadata; origins: ReviewOrigins; reference: string; coverSource?: string; covers?: RemoteCoverOption[] };
const sourceNames: Record<string, string> = {
  anilist: 'AniList', mangaupdates: 'MangaUpdates', mangabaka: 'MangaBaka', mangadex: 'MangaDex', comicinfo: 'ComicInfo',
  combined: 'Combined metadata', manual: 'Manual',
};

export function RankedMetadataSearchDialog({ onClose, ...props }: AniListSearchProps & { onClose: () => void }) {
  const [query, setQuery] = useState(props.lookupTitle ?? props.title);
  const [groups, setGroups] = useState<RankedGroup[] | undefined>(props.initialGroups);
  const [selected, setSelected] = useState<RankedGroup>();
  const [lead, setLead] = useState(0);
  const [mode, setMode] = useState<'single' | 'combined'>('combined');
  const [combineLists, setCombineLists] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [warning, setWarning] = useState('');
  const [review, setReview] = useState<ProviderReview>();
  const [local, setLocal] = useState(false);

  useEffect(() => {
    const request = new AbortController();
    void fetch('/api/metadata/providers', { signal: request.signal }).then(async response => {
      if (response.status === 401) return props.onSignedOut();
      if (!response.ok) return;
      const preferences = await response.json() as { mode: 'single' | 'combined'; combineLists: boolean };
      if (!request.signal.aborted) {
        setMode(preferences.mode);
        setCombineLists(preferences.combineLists);
      }
    }).catch(() => {});
    return () => request.abort();
  }, [props.onSignedOut]);

  async function search(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy || !query.trim()) return;
    setBusy(true);
    setError('');
    setWarning('');
    setGroups(undefined);
    try {
      const params = { title: query.trim(), root: props.rootId, seriesKey: props.seriesKey, published: String(!!props.published) };
      const response = await fetch('/api/metadata/providers/search?' + new URLSearchParams(params));
      if (response.status === 401) return props.onSignedOut();
      if (!response.ok) throw new Error('Could not search metadata providers.');
      const result = await response.json() as { groups: RankedGroup[]; failures: { provider: string }[] };
      setGroups(result.groups);
      if (result.failures.length) setWarning('Unavailable providers · ' + result.failures.map(item => sourceNames[item.provider] ?? item.provider).join(', '));
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not search metadata providers.');
    } finally { setBusy(false); }
  }

  async function compose() {
    const primary = selected?.members[lead];
    if (!selected || !primary || busy) return;
    setError('');
    setBusy(true);
    try {
      const sourceKey = [primary.provider, primary.id ?? 'local', mode, String(mode === 'combined' && combineLists)].join('/');
      const saved = props.readIntakeDraft?.(sourceKey);
      if (saved?.candidate && saved.providerReview && saved.reviewOrigins) {
        setReview({ metadata: saved.candidate, reference: saved.providerReview, origins: saved.reviewOrigins,
          coverSource: saved.candidate.coverSource });
        return;
      }
      const references = selected.members.map(({ provider, id }) => ({ provider, id }));
      const response = await fetch(metadataUrl(props) + '/metadata/compose?published=' + String(!!props.published), {
        method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ lead: { provider: primary.provider, id: primary.id }, candidates: references, mode, combineLists }),
      });
      if (response.status === 401) return props.onSignedOut();
      if (!response.ok) {
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(failure?.message ?? 'Could not prepare the metadata review.');
      }
      const result = await response.json() as ProviderReview;
      setReview({ ...result, metadata: { ...result.metadata, sourceLabel: sourceNames[primary.provider] ?? primary.provider,
        sourceKey, coverSource: result.coverSource, remoteCovers: result.covers } });
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not prepare the metadata review.');
    } finally { setBusy(false); }
  }

  if (review) return <MetadataDraftDialog {...props} metadata={null} suggestion={review.metadata} linkSuggestion
    providerReview={review.reference} reviewOrigins={review.origins}
    intakeDraft={review.metadata.sourceKey ? props.readIntakeDraft?.(review.metadata.sourceKey) : undefined} onClose={onClose} />;
  if (local) return <MetadataDraftDialog {...props} metadata={null} intakeDraft={props.readIntakeDraft?.(null)} onClose={onClose} />;

  return <Modal title={selected ? 'Choose metadata sources' : 'Find metadata'} wide
    onClose={selected && !busy ? () => { setSelected(undefined); setError(''); } : onClose}>
    {error && <p role="alert">{error}</p>}
    {selected ? <div className="grid gap-4">
      <Select label="Lead provider" value={String(lead)} disabled={busy}
        options={selected.members.map((item, index) => ({ value: String(index), label: sourceNames[item.provider] ?? item.provider }))}
        onChange={value => setLead(Number(value))} />
      <Select label="Metadata mode" value={mode} disabled={busy}
          options={[{ value: 'combined', label: 'Combined metadata' }, { value: 'single', label: 'Single source' }]}
          onChange={value => setMode(value as 'combined' | 'single')} />
        {mode === 'combined' && <label className="flex min-h-12 items-center gap-3 rounded-lg border border-line bg-inset px-3 py-2">
          <input type="checkbox" className="size-4 shrink-0 accent-accent" checked={combineLists} disabled={busy} onChange={event => setCombineLists(event.target.checked)} />
          Combine tags, alternate titles, genres, and credits
        </label>}
      <Button disabled={busy} onClick={() => void compose()}>{busy ? 'Preparing…' : 'Review in editor'}</Button>
    </div> : <>
      <form className="action-row mb-3" onSubmit={event => void search(event)}>
        <SearchField aria-label="Metadata title" value={query} maxLength={300} className="min-w-48 flex-1"
          onChange={event => setQuery(event.target.value)} />
        <Button icon={Search} type="submit" disabled={busy || !query.trim()}>{busy ? 'Searching…' : 'Search providers'}</Button>
      </form>
      {warning && <p role="status">{warning}</p>}
      {groups?.length === 0 && <p>No matching metadata found.</p>}
      {props.intake && groups?.length === 0 && <Button variant="secondary" onClick={() => setLocal(true)}>Assign manual metadata</Button>}
      {!!groups?.length && <ul className="m-0 grid list-none gap-2 p-0" aria-label="Metadata results">
        {groups.map((group, index) => {
          const first = group.members[0];
          if (!first) return null;
          return <li key={`${first.provider}/${first.id ?? index}`} className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-line p-3">
            <div className="flex min-w-0 items-center gap-3">
              <ProviderCoverPreview title={first.metadata.title} src={first.metadata.providerDetails?.coverUrl ?? undefined}
                largeSrc={first.metadata.providerDetails?.coverLargeUrl ?? undefined} className="h-21 w-14 shrink-0 rounded-md" />
              <div className="min-w-0 wrap-anywhere">
                <strong>{first.metadata.title}</strong>
                <p className="m-0 text-sm text-muted">{group.members.map(item => sourceNames[item.provider] ?? item.provider).join(' · ')}</p>
              </div>
            </div>
            <Button variant="secondary" onClick={() => { setLead(0); setSelected(group); setError(''); }}>Review sources</Button>
          </li>;
        })}
      </ul>}
    </>}
  </Modal>;
}
export function AniListMatchSearchDialog({ onClose, onPick, ...props }:
  Pick<EditorProps, 'rootId' | 'seriesKey' | 'title' | 'onSignedOut'> & {
    onClose: () => void; onPick: (candidate: Metadata) => void;
  }) {
  return <Modal title="Find AniList match" wide onClose={onClose}>
    <AniListSearch {...props} published autoSearch onChange={onClose} onPick={onPick} />
  </Modal>;
}

async function metadataResponse(response: Response, onSignedOut: () => void, fallback: string): Promise<Metadata> {
  if (response.status === 401) onSignedOut();
  if (!response.ok) {
    const failure = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(failure?.message ?? fallback);
  }
  return response.json();
}

export async function saveMetadata(props: Pick<EditorProps, 'rootId' | 'seriesKey' | 'onSignedOut' | 'published' | 'reviewFiles' | 'importRevision' | 'draftRevision'>, body: object) {
  const response = await fetch(metadataUrl(props) + '/metadata' + (props.published ? '?published=true' : ''), {
    method: 'PUT', headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
    body: JSON.stringify({ ...body, reviewFiles: props.reviewFiles, importRevision: props.importRevision, draftRevision: props.draftRevision }),
  });
  return metadataResponse(response, props.onSignedOut, 'Could not save series metadata.');
}

function AniListSearch({ onPick, onReview, onAssigningChange, lookupTitle, autoSearch, ...props }: AniListSearchProps & {
  onPick?: (suggestion: Metadata) => void;
  onReview?: (metadata: Metadata | null, suggestion?: Metadata) => void;
  onAssigningChange?: (assigning: boolean) => void;
  autoSearch?: boolean;
}) {
  const { title, onSignedOut, onChange } = props;
  const url = metadataUrl(props);
  const [query, setQuery] = useState(lookupTitle ?? title);
  const [submitted, setSubmitted] = useState(() => autoSearch && query.trim() ? { title: query.trim() } : null);
  const [matches, setMatches] = useState<Metadata[] | null>(null);
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState<{ id: number; action: 'choose' | 'review' } | null>(null);
  const [candidateReview, setCandidateReview] = useState<CandidateReview | null>(null);
  const notify = useToast();

  useEffect(() => {
    if (!submitted) return;
    const request = new AbortController();
    setLoading(true);
    setMatches(null);
    void (async () => {
      try {
        const response = await fetch(url + '/metadata/search?' + new URLSearchParams(submitted), { signal: request.signal });
        if (response.status === 401) return onSignedOut();
        if (!response.ok) {
          const failure = await response.json().catch(() => null) as { message?: string } | null;
          throw new Error(failure?.message ?? 'Metadata lookup failed.');
        }
        const results = await response.json() as Metadata[];
        if (!request.signal.aborted) setMatches(results);
      } catch (reason) {
        if (!request.signal.aborted) notify('error', reason instanceof Error ? reason.message : 'Metadata lookup failed.');
      } finally {
        if (!request.signal.aborted) setLoading(false);
      }
    })();
    return () => request.abort();
  }, [submitted, url, onSignedOut, notify]);

  async function choose(candidate: Metadata, cover = props.coverDraft) {
    if (candidate.providerId === null || saving) return;
    setSaving({ id: candidate.providerId, action: 'choose' });
    onAssigningChange?.(true);
    try {
      const draft = props.readIntakeDraft?.(candidate.providerId);
      const saved = await saveMetadata({ ...props, reviewFiles: draft?.reviewFiles ?? props.reviewFiles }, { ...(draft?.values ?? { providerId: candidate.providerId, kind: candidate.kind }),
        cover: coverForMatch(cover, candidate.providerId) ?? draft?.cover });
      notify('success', `Linked ${saved.title} to AniList.`,
        props.intake ? linkedSeriesAction(props.rootId, props.seriesKey) : undefined);
      onChange();
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not save series metadata.');
    } finally {
      setSaving(null);
      onAssigningChange?.(false);
    }
  }

  async function defer(candidate: Metadata, cover = props.coverDraft) {
    const saved = props.readIntakeDraft?.(candidate.providerId);
    const applied = await props.onIntakeDraft?.({ ...saved, candidate, suggestionRevision: undefined, reviewFiles: saved?.reviewFiles ?? props.reviewFiles,
      cover: coverForMatch(cover, candidate.providerId) ?? saved?.cover });
    if (applied !== false) notify('success', `Selected ${candidate.title} for later confirmation.`);
  }

  async function review(candidate?: Metadata) {
    if (!onReview || saving) return;
    if (props.intake && candidate) {
      onReview(null, candidate);
      return;
    }
    setSaving({ id: candidate?.providerId ?? 0, action: 'review' });
    try {
      const response = await fetch(url + '/details' + (props.published ? '?published=true' : ''));
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error('Could not load the current series details.');
      const details = await response.json() as Details;
      onReview(details.metadata, candidate);
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not open the metadata editor.');
    } finally {
      setSaving(null);
    }
  }

  return (
    <div className="grid min-w-0 gap-4">
      <form onSubmit={event => { event.preventDefault(); setSubmitted({ title: query.trim() }); }} className="action-row">
        <SearchField aria-label="Metadata title" value={query} onChange={event => setQuery(event.target.value)} required maxLength={300}
          className="flex-[1_1_12rem]" />
        <Button type="submit" variant="secondary" icon={Search} disabled={loading || !!saving || !query.trim()}>
          {loading ? 'Looking up…' : 'Search AniList'}
        </Button>
      </form>
      {matches?.length === 0 && <div className="action-row">
        <p className="m-0 text-sm text-muted">No matching metadata found.</p>
        {props.intake && onReview && <Button variant="secondary" disabled={saving !== null}
          onClick={() => void review()}>Assign manual metadata</Button>}
      </div>}
      {!!matches?.length && <ul className="m-0 grid list-none gap-2 p-0" role="list" aria-label="Metadata results">
        {matches.map((candidate, index) => <li key={candidate.providerId} className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-line p-3">
          <div className="flex min-w-0 flex-[1_1_14rem] items-center gap-3">
            <div className="shrink-0">
              <ProviderCoverPreview src={candidate.providerDetails?.coverUrl ?? undefined} title={candidate.title}
                largeSrc={candidate.providerDetails?.coverLargeUrl ?? undefined}
                className="h-21 w-14 rounded-md" />
            </div>
            <div className="grid min-w-0 gap-1 wrap-anywhere">
              <strong>{candidate.title}</strong>
              {alternateTitles(candidate).length > 0 && <span className="line-clamp-2 text-sm text-muted">
                {alternateTitles(candidate).slice(0, 2).join(' · ')}
                {alternateTitles(candidate).length > 2 && ` · +${alternateTitles(candidate).length - 2} more`}
              </span>}
              <span className="text-sm text-muted">{publicationSummary(candidate)}</span>
            </div>
          </div>
          <div className="action-row">
            <Button variant="secondary" icon={Eye} className="size-11 px-0 py-0"
              aria-label={`View details for ${candidate.title}`} title="View AniList details"
              disabled={saving !== null} onClick={() => setCandidateReview({ index, view: 'details' })} />
            <Button variant="secondary" disabled={saving !== null} onClick={() => setCandidateReview({ index, view: 'compare' })}>Compare</Button>
            {!props.intake && candidate.providerUrl && <ActionLink variant="ghost" icon={ExternalLink} href={candidate.providerUrl} target="_blank" rel="noreferrer">
              Open in AniList
            </ActionLink>}
            {onPick ? <Button variant="secondary" onClick={() => onPick(candidate)}>Select match</Button> : <>
              <Button variant="secondary" disabled={saving !== null} onClick={() => void review(candidate)}>Review in editor</Button>
              {props.onIntakeDraft && <Button variant="secondary" icon={Bookmark} disabled={saving !== null}
                onClick={() => defer(candidate)}>Select for later</Button>}
              <Button variant={props.intake ? 'primary' : 'secondary'} icon={props.intake ? Check : undefined}
                disabled={saving !== null} onClick={() => void choose(candidate)}>
                {saving?.action === 'choose' && saving.id === candidate.providerId ? 'Confirming…' : props.intake ? 'Confirm match' : 'Use this match'}
              </Button>
            </>}
          </div>
        </li>)}
      </ul>}
      {candidateReview && matches && <AniListCandidateReview {...props} stage={!!onPick || !!props.intake}
        onSelectForLater={!onPick && props.onIntakeDraft ? defer : undefined}
        onChange={props.onCoverSaved ?? onChange} matches={matches} review={candidateReview} onClose={() => setCandidateReview(null)}
        confirmLabel={onPick ? 'Select match' : 'Confirm match'}
        onConfirm={(candidate, cover) => {
          if (!onPick) return choose(candidate, cover);
          if (cover) props.onCoverDraftChange?.(cover);
          onPick(candidate);
          setCandidateReview(null);
        }} />}
    </div>
  );
}

export function publicationSummary(metadata: Metadata) {
  return [publicationType(metadata), metadata.providerDetails && publicationYears(metadata.providerDetails),
    metadata.status?.toLowerCase().replaceAll('_', ' ')].filter(Boolean).join(' · ');
}

export function MetadataStatus({ metadata, showProviderLink = false }: { metadata: Metadata; showProviderLink?: boolean }) {
  return <p className="m-0 text-sm text-muted">{publicationType(metadata)}
    {metadata.status && ' · ' + metadata.status.toLowerCase().replaceAll('_', ' ')}
    {showProviderLink && metadata.providerUrl && <> · <a className="text-accent-readable" href={metadata.providerUrl}
      target="_blank" rel="noreferrer">Open in AniList</a></>}
  </p>;
}

export function MetadataDescription({ metadata, layout = 'standard' }: { metadata: Metadata; layout?: 'standard' | 'preview' }) {
  const preview = layout === 'preview';
  const titles = alternateTitles(metadata);
  const summary = formatSummary(metadata.summary ?? '', metadata.summaryMarkup);
  return <div className="grid min-w-0 gap-4 wrap-anywhere">
    {titles.length > 0 && <section aria-label="Alternate titles" className="grid gap-1 text-sm">
      <h3 className="m-0 font-semibold text-ink">Alternate titles</h3>
      {preview && titles.length > 4 ? <details>
        <summary className="cursor-pointer text-muted">Show all {titles.length} alternate titles</summary>
        <div className="mt-2"><MetadataTags names={titles} /></div>
      </details> : <MetadataTags names={titles} />}
    </section>}
    {!preview && <MetadataStatus metadata={metadata} showProviderLink />}
    {summary && <section aria-label="Synopsis" className={`grid max-w-prose gap-2 text-sm leading-relaxed text-detail
      ${!preview || titles.length > 0 ? 'border-t border-line pt-3' : ''}`}>
      <h3 className="m-0 font-semibold text-ink">Synopsis</h3>
      <div className={summaryStyle} dangerouslySetInnerHTML={{ __html: summary }} />
    </section>}
    <ProviderFacts metadata={metadata} tiles={preview} />
    <SeriesTagDetails tags={metadata.tags} />
  </div>;
}

export function SeriesMetadataDialog({ metadata, fallbackTitle = 'Series metadata', cover, reviewActions, onClose }: {
  metadata: Metadata | null; fallbackTitle?: string; cover?: { src: string; largeSrc?: string };
  reviewActions?: ReactNode; onClose: () => void;
}) {
  const title = metadata?.title ?? fallbackTitle;
  return <Modal title={title} wide onClose={onClose}
    headerClassName="border-b border-line pb-3 sm:pb-4 [&_h2]:wrap-anywhere [&_h2]:text-xl sm:[&_h2]:text-2xl">
    <div className="grid gap-5 sm:grid-cols-[9rem_minmax(0,1fr)] sm:gap-6">
      <aside aria-label="Cover and publication status" className="grid min-w-0 justify-items-start self-start gap-2.5">
        <CoverPreview title={title} src={cover?.src ?? metadata?.providerDetails?.coverUrl ?? undefined}
          largeSrc={cover ? cover.largeSrc : metadata?.providerDetails?.coverLargeUrl ?? undefined} source={cover ? undefined : 'AniList'}
          className="h-36 max-h-[45dvh] w-24 rounded-lg sm:h-54 sm:w-36 [&_img]:object-top" />
        {reviewActions && metadata?.providerUrl && <ActionLink variant="secondary" icon={ExternalLink} href={metadata.providerUrl}
          target="_blank" rel="noreferrer">Open AniList</ActionLink>}
        {metadata && <MetadataStatus metadata={metadata} showProviderLink={!reviewActions} />}
      </aside>
      {metadata ? <MetadataDescription key={metadata.providerId} metadata={metadata} layout="preview" /> :
        <p className="m-0 text-sm text-muted">No series metadata has been assigned.</p>}
    </div>
    {reviewActions && <ModalFooter>{reviewActions}</ModalFooter>}
  </Modal>;
}

export function SeriesInfo({ onChange, suggestion, actions, reviewFiles, lookupTitle, coverDraft, onCoverDraftChange, ...context }: SeriesContext & CoverDraftProps & IntakeDraftProps & {
  onChange: () => void; suggestion?: Metadata; actions?: ReactNode; reviewFiles?: ReviewedFile[]; lookupTitle?: string;
}) {
  const { details, error } = useSeriesDetails(context);
  const metadata = details?.metadata ?? null;
  return <section className="grid min-w-0 gap-4 border-t border-line p-4" aria-label="Series details">
    {!details && !error && <p role="status" className="m-0 text-sm text-muted">Loading series details…</p>}
    {error && <p role="alert" className="m-0 text-sm text-danger">{error}</p>}
    {metadata && <><SectionHeader title={metadata.title} /><MetadataDescription metadata={metadata} /></>}
    {details && <>
      <p className="m-0 text-sm text-muted">{details.availableChapters.toLocaleString()} indexed chapters
        {metadata?.totalChapters && ` of ${metadata.totalChapters.toLocaleString()} released`}
        {' · '}{details.readChapters.toLocaleString()} read</p>
      {(details.volumes.length > 0 || details.chapters.length > 0) && <details>
        <summary className="min-h-11 cursor-pointer py-2 text-sm font-semibold">Volumes and chapters</summary>
        <MetadataTags names={[...details.volumes.map(volume => `Vol. ${volume}`),
          ...details.chapters.map(({ volume, chapter }) => `${volume ? `Vol. ${volume} · ` : ''}Ch. ${chapter}`)]} />
      </details>}
    </>}
    <div className="action-row">
      {details && <MetadataDialogAction {...context} intake metadata={metadata} suggestion={suggestion} linkSuggestion={!!context.intakeDraft?.candidate} reviewFiles={reviewFiles}
        coverDraft={coverDraft} onCoverDraftChange={onCoverDraftChange} lookupTitle={lookupTitle} onChange={onChange} />}
      <ChooseSeriesCover url={seriesCoverUrl(context.rootId, context.seriesKey)} title={context.title} candidate={suggestion ?? metadata ?? undefined}
        stage={!!suggestion && !metadata?.providerId} coverDraft={coverDraft} onCoverDraftChange={onCoverDraftChange}
        onSignedOut={context.onSignedOut} onSaved={onChange} />
      {actions}
      <ChapterMappingEditor rootId={context.rootId} seriesKey={context.seriesKey}
        version={context.version} onSignedOut={context.onSignedOut} onChange={onChange} />
    </div>
  </section>;
}
