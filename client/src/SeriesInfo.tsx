import { Bookmark, Check, ExternalLink, Eye, EyeOff, Link2, Pencil, Search, Save, Trash2 } from 'lucide-react';
import { useCallback, useEffect, useEffectEvent, useId, useRef, useState } from 'react';
import type { FormEvent, ReactNode } from 'react';
import { SeriesChapterMapDialog } from './SeriesChapterMapDialog';
import { IntakeReleaseButton } from './IntakeReleaseAssignments';
import type { ComparisonFile } from './MetadataComparison';
import { csrfFetch, metadataProviderRoutes } from './api';
import { attachExistingSeries, SavedSeriesRows, searchSavedSeries } from './LibraryAssociation';
import type { SavedSeriesMatch, SavedSeriesPage } from './LibraryAssociation';
import { usePageSize } from './PageSize';
import type { SeriesFilesSnapshot } from './CatalogInventory';
import { linkedSeriesAction, publicationStatuses, ROOTS_URL } from './library';
import { cachedGroupMetadata, metadataSourceKey, MetadataResultCard, ProviderSearchForm, prepareProviderReview, providerNames, ProviderSearchProgress, readCachedProviderValues, readProviderValues, reviewProviderLinks, searchProviders, useProviderArtwork, useProviderSearchSession } from './MetadataSearch';
import type { CachedSuggestion, MetadataCandidate, MetadataGroupPreview, MetadataSearchSettings, ProviderIdentity, ProviderLinkEdit, ProviderReference, ProviderReview } from './MetadataSearch';
import { useExtensionMetadata } from './ExtensionMetadata';
import { ProviderLinkSearch } from './ProviderLinkSearch';
import { listingUrl, SeriesProviderLinks } from './SeriesProviderLinks';
import { MultiValueField } from './MultiValueField';
import { AlternateTitleBadges, AlternateTitleEditor, setTitleVariant, TitleLanguageSelect, titleVariant, variantChoice } from './MetadataTitles';
import type { TitleOption, TitleVariant } from './MetadataTitles';
import { Select } from './Select';
import { CoverPreview, ProviderCoverPreview } from './SeriesCover';
import { SeriesCoverEditor } from './SeriesCoverEditor';
import { ChooseSeriesCover, coverForMetadata, seriesCoverUrl } from './SeriesCoverPicker';
import type { CoverChoice, CoverDraftProps, RemoteCoverOption } from './SeriesCoverPicker';
import { invalidStaffCredit, SeriesStaffFields } from './SeriesStaffFields';
import { isStaffOnlyMetadataSave } from './metadataRefreshScope';
import type { StaffValidationTarget } from './SeriesStaffFields';
import type { StaffCredit, StaffDraft } from './SeriesStaffFields';
import { draftForTags, SeriesTagFields, tagsFromDraft } from './SeriesTags';
import type { SeriesTag, TagDraft } from './SeriesTags';
import { SummaryEditor, summaryStyle } from './SummaryEditor';
import { formatSummary } from './summaryMarkup';
import { useToast } from './Toast';
import { ActionLink, Button, Modal, ModalFooter, SectionHeader } from './ui';

type BookKind = 'manga' | 'doujin';
export type ReviewedFile = { fileId: string; contentId: string };
export type Metadata = {
  sourceLabel?: string; sourceKey?: string; references?: ProviderReference[]; providerLinks?: ProviderIdentity[]; coverSource?: string; remoteCovers?: RemoteCoverOption[];
  cachedSuggestion?: CachedSuggestion;
  title: string;
  kind: BookKind;
  alternateTitle: string | null;
  alternateTitles: string[];
  titleVariants?: TitleVariant[];
  summary: string | null;
  summaryMarkup?: string | null;
  staff?: StaffCredit[];
  author?: string | null;
  artist?: string | null;
  status: string | null;
  totalChapters: number | null;
  totalVolumes: number | null;
  providerUrl?: string | null;
  providerDetails: MetadataDetails | null;
  tags: SeriesTag[];
  hasManualTags?: boolean;
};
type MetadataDetails = {
  coverUrl: string | null;
  coverLargeUrl?: string | null;
  format: string | null;
  countryOfOrigin: string | null;
  startYear: number | null;
  endYear: number | null;
  finalVolumeLabel?: string | null;
  genres: string[];
  tags: SeriesTag[];
  credits: { name: string; role: string | null }[];
};

export type Details = {
  workId?: string;
  hasLinkedSources?: boolean;
  defaultInventoryView?: 'chapters' | 'volumes' | 'files';
  initialFiles?: SeriesFilesSnapshot;
  metadata: Metadata | null;
  providerLinks?: ProviderIdentity[];
  canRefreshPublicationProgress?: boolean;
  availableChapters: number;
  readChapters: number;
  readCatalogChapters: number;
  chapterSummary?: { identifiedChapterCount: number; ownedChapterCount: number; readableChapterCount: number;
    knownMissingChapterCount: number; unavailableChapterCount: number; unresolvedChapterCount: number;
    readChapterCount: number; approximateReadChapterCount?: number; ownedReadChapterCount: number; historicalReadCount: number; declaredChapterCount: number;
    reportedChapterCount: number | null; reportedChapterSource?: string; highestObservedChapterLabel: string | null; countScope: string;
    reportedCountScope: string; catalogCompleteness: string; verifiedFinalChapterLabel: string | null; coverageEvidence: string };
  volumes: string[];
  indexedVolumes: number;
  volumeTitles: Record<string, string>;
  volumeStatus: Record<string, boolean>;
  readableVolumes: string[];
  ownedVolumes: string[];
  volumeReading: { volume: string; contentId: string; releaseCount: number; pageCount?: number; pagesRead?: number; completed?: boolean;
    openWholeFile?: boolean }[];
  volumeCoverage: Record<string, { chapterCount: number; pageCount?: number; owned: boolean; completed: boolean }>;
  chapters: { volume: string | null; chapter: string; contentId: string | null; readableFiles: number; completed: boolean;
    preferredContentId?: string; missing?: boolean; title?: string; mapped?: boolean; pageCount?: number; pagesRead?: number;
    fromVolumeArchive?: boolean; volumeLinked?: boolean; chapterId?: string; provisional?: boolean; provisionalSlot?: number;
    absoluteChapter?: string; volumeChapter?: string }[];
  reading: { contentId: string; relativePath: string; pageIndex: number | null; pageCount: number | null; hasFinishedFile: boolean;
    fileId?: string; seriesKey?: string; atEnding?: boolean } | null;
};

const kinds = [{ value: 'manga', label: 'Manga' }, { value: 'doujin', label: 'Doujin' }] as const;
const unsetStatus = '__unset';
const metadataStatuses = [
  { value: unsetStatus, label: 'Unknown' },
  ...publicationStatuses,
];

function alternateTitles(metadata: Partial<Pick<Metadata, 'title' | 'alternateTitles' | 'alternateTitle'>> | null) {
  return distinctAlternateTitles(metadata?.title ?? '', metadata?.alternateTitles ?? (metadata?.alternateTitle ? [metadata.alternateTitle] : []));
}

function publicationYears({ startYear, endYear }: MetadataDetails) {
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
    { label: 'Total chapters', value: metadata.totalChapters?.toLocaleString() },
    { label: 'Total volumes', value: metadata.totalVolumes?.toLocaleString() },
    { label: 'Reported final volume label', value: details?.finalVolumeLabel },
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

function metadataFields(metadata: Partial<Metadata> | null, title: string) {
  const kind: BookKind = metadata?.kind ?? 'manga';
  return {
    title: metadata?.title ?? title,
    kind,
    alternateTitles: alternateTitles(metadata),
    titleVariants: metadata?.titleVariants ?? [],
    totalChapters: metadata?.totalChapters?.toString() ?? '',
    totalVolumes: metadata?.totalVolumes?.toString() ?? '',
    status: metadata?.status ?? '',
    summary: metadata?.summary ?? '',
    summaryMarkup: metadata?.summaryMarkup ?? '',
    genres: metadata?.providerDetails?.genres ?? [],
    format: metadata?.providerDetails?.format ?? '',
    country: metadata?.providerDetails?.countryOfOrigin ?? '',
    startYear: metadata?.providerDetails?.startYear?.toString() ?? '',
    endYear: metadata?.providerDetails?.endYear?.toString() ?? '',
  };
}

function staffCredits(metadata: Metadata | null): StaffCredit[] {
  return metadata?.staff ?? (metadata?.providerDetails?.credits ?? []).map(credit => ({
    ...credit, origin: { source: 'legacy' },
  }));
}

type EditorSnapshot = {
  fields: ReturnType<typeof metadataFields>; staff: StaffDraft[]; staffEdited: boolean; hasKind: boolean;
  tagDraft: TagDraft; tagMode: 'preserve' | 'manual' | 'provider'; draftLink?: Metadata;
  linkEdits?: ProviderLinkEdit[]; fieldReviews?: Record<string, string[]>; clearMetadata?: boolean;
  genreEdited?: boolean;
  publicationEdited?: boolean;

};

export type IntakeMetadataDraft = {
  candidate?: Metadata; libraryMatch?: SavedSeriesMatch; snapshot?: EditorSnapshot; values?: object & { coverReview?: string };
  cover?: CoverChoice; reviewFiles?: ReviewedFile[]; providerReview?: string; reviewOrigins?: ReviewOrigins; pendingProvider?: ProviderIdentity;
};
export type IntakeDraftProps = {
  importRevision?: number; draftRevision?: string; intakeDraft?: IntakeMetadataDraft;
  readDraftRevision?: () => string | undefined;
  onIntakeDraft?: (draft: IntakeMetadataDraft) => void | Promise<boolean>;
  selectionCleared?: boolean;
  onClearIntakeSelection?: () => void | Promise<boolean>;
  readIntakeDraft?: (candidateId: number | string | null) => IntakeMetadataDraft | undefined;
};

const metadataFieldNames: Record<string, string> = {
  title: 'Title', alternateTitles: 'Alternate titles', kind: 'Publication type', summary: 'Synopsis', status: 'Status',
  chapters: 'Chapters', volumes: 'Volumes', author: 'Writing credits', artist: 'Art credits', credits: 'Other credits',
  format: 'Format', country: 'Country of origin', startYear: 'Start year', endYear: 'End year',
  genres: 'Genres', tags: 'Tags', cover: 'Cover',
};
export type ReviewOrigins = Record<string, import('./SeriesStaffFields').CreditOrigin>;

type ProviderApplyMode = 'fill' | 'combine' | 'replace';
const defaultEditorTitleOptions: TitleOption[] = [
  { value: 'en', label: 'English' }, { value: 'romanized', label: 'Romanized' }, { value: 'original', label: 'Original language' },
];

function metadataValueKey(value: string) {
  return value.normalize().trim().replace(/\s+/g, ' ').toLowerCase();
}

function distinctAlternateTitles(title: string, alternates: string[]) {
  const primary = metadataValueKey(title);
  return uniqueValues(alternates.filter(value => metadataValueKey(value) !== primary), value => value, 32);
}

function uniqueValues<T>(values: T[], key: (item: T) => string, limit: number) {
  const seen = new Set<string>();
  return values.filter(item => {
    const value = metadataValueKey(key(item));
    if (seen.has(value)) return false;
    seen.add(value);
    return true;
  }).slice(0, limit);
}

function SeriesMetadataForm({ context, metadata, suggestion, linkSuggestion, save }: {
  context: MetadataSearchProps; metadata: Metadata | null; suggestion?: Metadata; linkSuggestion?: boolean;
  save: (values: object) => Promise<void>;
}) {
  const { title } = context;
  const titleId = useId();
  const formId = useId();
  const snapshot = context.intakeDraft?.snapshot;
  const initial = metadata ?? (linkSuggestion ? suggestion ?? null : null);
  const stored = context.intakeDraft?.values as Partial<Metadata> | undefined;
  const [pendingProvider, setPendingProvider] = useState(context.intakeDraft?.pendingProvider);
  const [fields, setFields] = useState(() => ({
    ...metadataFields(stored ? { ...initial, ...stored } : initial, title),
    ...snapshot?.fields,
  }));
  const nextStaffId = useRef(Math.min(0, ...(snapshot?.staff ?? []).map(row => row.id)));
  const [staff, setStaff] = useState<StaffDraft[]>(() => snapshot?.staff ??
    (stored?.staff?.map(credit => ({ ...credit, origin: { source: 'manual' } })) ?? staffCredits(initial)).map((credit, id) => ({ ...credit, id })));
  const [staffEdited, setStaffEdited] = useState(snapshot?.staffEdited ?? !!stored?.staff);
  const [staffValidation, setStaffValidation] = useState<StaffValidationTarget>();
  const changeStaffCredit = useCallback((row: StaffDraft) => {
    setStaffEdited(true);
    setStaff(current => current.map(item => item.id === row.id ? row : item));
  }, []);
  const addStaffCredit = useCallback(() => {
    const row: StaffDraft = { id: --nextStaffId.current, name: '', role: null, origin: { source: 'manual' } };
    setStaffEdited(true);
    setStaff(current => [...current, row]);
  }, []);
  const removeStaffCredit = useCallback((id: number) => {
    setStaffEdited(true);
    setStaff(current => current.filter(row => row.id !== id));
  }, []);
  const [hasKind, setHasKind] = useState(snapshot?.hasKind ?? (initial !== null));
  const [searchOpen, setSearchOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [coversOpen, setCoversOpen] = useState(false);
  const [clearMetadata, setClearMetadata] = useState(snapshot?.clearMetadata ?? false);
  const [publicationEdited, setPublicationEdited] = useState(snapshot?.publicationEdited ?? false);
  const [genreEdited, setGenreEdited] = useState(snapshot?.genreEdited ?? false);
  const [localTitle, setLocalTitle] = useState<string>();
  const [localTitleError, setLocalTitleError] = useState(false);
  const [linksReady, setLinksReady] = useState(false);
  const [linksError, setLinksError] = useState(false);
  const [committed, setCommitted] = useState<ProviderIdentity[]>([]);
  const [linkEdits, setLinkEdits] = useState<ProviderLinkEdit[] | undefined>(snapshot?.linkEdits);
  const [fieldReviews, setFieldReviews] = useState(snapshot?.fieldReviews ?? {});
  const [sourceValues, setSourceValues] = useState<Record<string, ProviderReview | null>>({});
  const refreshVersions = useRef(new Map<string, number>());
  const providerRefresh = useRef<AbortController>(null);
  const { searchSettings, onSignedOut, intake } = context;
  const [loadedSettings, setLoadedSettings] = useState<MetadataSearchSettings>();
  const settings = searchSettings ?? loadedSettings;
  const titleOptions = settings?.titleOptions ?? defaultEditorTitleOptions;
  const defaultTitleLanguage = settings?.titleOrder?.[0] ?? 'en';
  const enabled = settings?.providers.filter(item => item.enabled && !item.linkOnly).map(item => item.id) ?? [];
  const [operation, setOperation] = useState<{ link: ProviderIdentity; field: string }>();
  const notify = useToast();
  const [tagDraft, setTagDraft] = useState(() => snapshot?.tagDraft ?? draftForTags(stored?.tags ?? initial?.tags ?? []));
  const [tagMode, setTagMode] = useState<'preserve' | 'manual' | 'provider'>(snapshot?.tagMode ?? (stored?.tags ? 'manual' : !metadata && linkSuggestion && suggestion ? 'provider' : 'preserve'));
  const providerReview = context.providerReview ?? context.intakeDraft?.providerReview;
  const original = snapshot?.draftLink ?? suggestion ?? metadata ?? undefined;
  const fileBacked = !context.remote && context.rootId !== '00000000-0000-0000-0000-000000000000';
  const url = metadataUrl(context);
  const published = !!context.published;

  useEffect(() => {
    if (!fileBacked) { setLinksReady(true); return; }
    const request = new AbortController();
    void fetch(url + '/provider-links?published=' + published, { signal: request.signal }).then(async response => {
      if (response.status === 401) return context.onSignedOut();
      if (response.ok) {
        const links = await response.json() as ProviderIdentity[];
        if (!request.signal.aborted) { setCommitted(links); setLinksReady(true); }
      } else if (response.status === 404 && !published && !request.signal.aborted) setLinksReady(true);
      else if (!request.signal.aborted) setLinksError(true);
    }).catch(() => { if (!request.signal.aborted) setLinksError(true); });
    void fetch(url + '/metadata/local-title?published=' + published, { signal: request.signal }).then(async response => {
      if (response.status === 401) return context.onSignedOut();
      if (!response.ok) throw new Error();
      const result = await response.json() as { title: string };
      if (!result.title) throw new Error();
      if (!request.signal.aborted) setLocalTitle(result.title);
    }).catch(() => { if (!request.signal.aborted) setLocalTitleError(true); });
    if (!searchSettings) {
      void fetch(metadataProviderRoutes.settings, { signal: request.signal }).then(async response => {
        if (response.status === 401) return onSignedOut();
        if (!response.ok) return;
        const result = await response.json() as MetadataSearchSettings;
        if (!request.signal.aborted) setLoadedSettings(result);
      }).catch(() => {});
    }
    return () => request.abort();
  }, [url, published, onSignedOut, searchSettings]);

  const proposed = suggestion?.providerLinks ?? [];
  const proposedEdits: ProviderLinkEdit[] = providerReview ? proposed
    .filter(link => !committed.some(old => old.provider === link.provider && old.id === link.id))
    .map(link => ({ ...link, expected: committed.find(old => old.provider === link.provider)?.id ?? null, review: providerReview })) : [];
  const edits = linkEdits ?? proposedEdits;
  const active = new Map(committed.map(link => [link.provider, link]));
  for (const edit of edits) {
    if (edit.id === null) active.delete(edit.provider);
    else active.set(edit.provider, { provider: edit.provider, id: edit.id });
  }
  const choices = [...active.values()].filter(link => enabled.includes(link.provider));
  const artwork = useProviderArtwork(url, published, choices,
    [...Object.values(sourceValues).flatMap(review => review?.covers ?? []), ...(original?.remoteCovers ?? [])],
    context.onSignedOut, false);
  const links = [...active.values()];
  const validationKey = JSON.stringify(links.map(({ provider, id }) => ({ provider, id })));
  const [linkValidation, setLinkValidation] = useState<{ key: string; statuses?: { provider: string; id: string; status: string; message: string }[]; error?: boolean }>();
  const onValidationSignedOut = context.onSignedOut;
  useEffect(() => {
    if (!fileBacked || !linksReady) return;
    const request = new AbortController();
    const validate = async () => {
      try {
        const response = await csrfFetch(url + '/provider-links/validate?published=' + published, {
          method: 'POST', headers: { 'Content-Type': 'application/json' },
          body: validationKey, signal: request.signal,
        });
        if (response.status === 401) { onValidationSignedOut(); return; }
        if (!response.ok) throw new Error();
        const statuses = await response.json();
        if (!request.signal.aborted) setLinkValidation({ key: validationKey, statuses });
      } catch { if (!request.signal.aborted) setLinkValidation({ key: validationKey, error: true }); }
    };
    void validate();
    return () => request.abort();
  }, [url, published, linksReady, validationKey, onValidationSignedOut]);
  const linkedProviders = links.filter(link => providerNames[link.provider] && link.provider !== 'manual');
  const stageCover = !!context.intake || !!providerReview || !!linkEdits?.length || !metadata;
  const candidate: Metadata | undefined = links.length ? {
    ...(original ?? { title: fields.title, kind: fields.kind, alternateTitle: null, alternateTitles: fields.alternateTitles,
      summary: fields.summary, status: fields.status, totalChapters: null, totalVolumes: null,
      providerUrl: null, providerDetails: null, tags: tagsFromDraft(tagDraft) }),
    sourceKey: original?.sourceKey ?? (stageCover ? 'links/' + context.seriesKey : undefined),
    providerLinks: links,
    sourceLabel: linkedProviders.length > 1 ? 'Linked providers' : providerNames[linkedProviders[0]?.provider ?? ''] ?? original?.sourceLabel,
    remoteCovers: artwork.covers,
  } : original;
  useEffect(() => () => providerRefresh.current?.abort(), [url, published]);

  const providerKeys = JSON.stringify(choices);
  useEffect(() => {
    const links = JSON.parse(providerKeys) as ProviderIdentity[];
    const request = new AbortController();
    if (intake && links.length > 1) {
      const versions = links.map(({provider, id}) => {
        const key = `${provider}/${id}`;
        return { key, version: refreshVersions.current.get(key) };
      });
      void readCachedProviderValues(url, published, links, onSignedOut, request.signal).catch(() => null).then(reviews => {
        if (request.signal.aborted) return;
        setSourceValues(values => {
          const next = { ...values };
          for (const { key, version } of versions)
            if (refreshVersions.current.get(key) === version) next[key] = reviews?.[key] ?? null;
          return next;
        });
      });
    } else {
      for (const link of links) {
        const key = `${link.provider}/${link.id}`;
        const version = refreshVersions.current.get(key);
        void readProviderValues(url, published, link, onSignedOut, false, request.signal).catch(() => null).then(review => {
          if (!request.signal.aborted && refreshVersions.current.get(key) === version)
            setSourceValues(values => ({ ...values, [key]: review }));
        });
      }
    }
    return () => request.abort();
  }, [providerKeys, url, published, onSignedOut, intake]);

  async function refreshProviderValues(link: ProviderIdentity) {
    const key = `${link.provider}/${link.id}`;
    const request = new AbortController();
    providerRefresh.current = request;
    setBusy(true);
    try {
      const review = await readProviderValues(url, published, link, onSignedOut, true, request.signal);
      if (!review || request.signal.aborted) return;
      refreshVersions.current.set(key, (refreshVersions.current.get(key) ?? 0) + 1);
      setSourceValues(values => ({ ...values, [key]: review }));
      notify('success', `Refreshed ${providerNames[link.provider] ?? link.provider} metadata.`);
    } catch (error) {
      if (!request.signal.aborted) notify('error', error instanceof Error ? error.message : 'Could not refresh provider metadata.');
    } finally {
      if (!request.signal.aborted) setBusy(false);
      if (providerRefresh.current === request) providerRefresh.current = null;
    }
  }

  const statuses = fields.status && !metadataStatuses.some(option => option.value === fields.status)
    ? [...metadataStatuses, { value: fields.status, label: fields.status }] : metadataStatuses;

  function update<K extends keyof typeof fields>(field: K, value: (typeof fields)[K]) {
    setFields(current => ({ ...current, [field]: value }));
  }

  function setActiveLinks(links: ProviderIdentity[], proof: string) {
    setLinkEdits(current => {
      const result = new Map((current ?? proposedEdits).map(edit => [edit.provider, edit]));
      for (const link of links) {
        const expected = committed.find(item => item.provider === link.provider)?.id ?? null;
        if (expected === link.id) result.delete(link.provider);
        else result.set(link.provider, { ...link, expected, review: proof });
      }
      return [...result.values()];
    });
  }

  function removeLink(link: ProviderIdentity) {
    const expected = committed.find(item => item.provider === link.provider)?.id ?? null;
    setLinkEdits(current => [...(current ?? proposedEdits).filter(edit => edit.provider !== link.provider),
      ...(expected ? [{ provider: link.provider, expected, id: null }] : [])]);
  }

  function remember(field: string, reference: string, mode: ProviderApplyMode) {
    setFieldReviews(current => ({ ...current, [field]: mode === 'replace' ? [reference] :
      [...new Set([...(current[field] ?? []), reference])].slice(-6) }));
  }

  function applyField(link: ProviderIdentity, field: string, mode: ProviderApplyMode) {
    setBusy(true);
    try {
      const review = sourceValues[`${link.provider}/${link.id}`];
      if (!review) return;
      const incoming = metadataFields(review.metadata, '');
      const fieldsForAction = field === 'metadata'
        ? ['title', 'kind', 'alternateTitles', 'chapters', 'volumes', 'status', 'summary', 'format', 'country', 'startYear', 'endYear', 'genres', 'staff', 'tags']
        : [field];
      const values: Record<string, keyof typeof fields> = {
        title: 'title', kind: 'kind', alternateTitles: 'alternateTitles', chapters: 'totalChapters',
        volumes: 'totalVolumes', status: 'status', summary: 'summary', genres: 'genres',
        format: 'format', country: 'country', startYear: 'startYear', endYear: 'endYear',
      };
      const next = { ...fields };
      for (const key of fieldsForAction) {
        if (key === 'staff') {
          const found = staffCredits(review.metadata);
          if (!found.length || mode === 'fill' && staff.length) continue;
          const supplied = found.map(credit => ({ ...credit, id: --nextStaffId.current }));
          setStaff(uniqueValues(mode === 'combine' ? [...staff, ...supplied] : supplied,
            credit => credit.name + '\u001f' + (credit.role ?? ''), 200));
          setStaffEdited(true);
          for (const role of ['author', 'artist', 'credits']) remember(role, review.reference, mode);
        } else if (key === 'tags') {
          const current = tagsFromDraft(tagDraft);
          const supplied = review.metadata.tags ?? [];
          if (!supplied.length || mode === 'fill' && current.length) continue;
          setTagDraft(draftForTags(uniqueValues(mode === 'combine' ? [...current, ...supplied] : supplied, tag => tag.name, 100)));
          setTagMode('manual');
          remember('tags', review.reference, mode);
        } else {
          const name = values[key];
          if (!name || name === 'titleVariants') continue;
          if (name === 'genres' || name === 'alternateTitles') {
            if (!incoming[name].length || mode === 'fill' && fields[name].length) continue;
            next[name] = uniqueValues(mode === 'combine' ? [...fields[name], ...incoming[name]] : incoming[name],
              item => item, name === 'genres' ? 100 : 32);
            if (name === 'genres') setGenreEdited(true);
            if (name === 'alternateTitles') {
              const labels = incoming.titleVariants.filter(item => next.alternateTitles.some(title => metadataValueKey(title) === metadataValueKey(item.title)));
              next.titleVariants = [...next.titleVariants, ...labels];
            }
          } else {
            const fresh = incoming[name];
            const hasValue = name === 'kind' ? hasKind : !!fields[name];
            if (!fresh || name === 'kind' && !review.origins.kind || mode !== 'replace' && hasValue) continue;
            if (name === 'kind') { next.kind = incoming.kind; setHasKind(true); }
            else next[name] = fresh;
            if (name === 'title') {
              const labels = incoming.titleVariants.filter(item => metadataValueKey(item.title) === metadataValueKey(incoming.title));
              next.titleVariants = [...labels, ...next.titleVariants];
            }
            if (name === 'summary') next.summaryMarkup = incoming.summaryMarkup;
            if (name === 'format' || name === 'country' || name === 'startYear' || name === 'endYear') setPublicationEdited(true);
          }
          remember(key, review.reference, mode);
        }
      }
      setFields({ ...next, alternateTitles: distinctAlternateTitles(next.title, next.alternateTitles) });
      setOperation(undefined);
    } catch (reason) { notify('error', reason instanceof Error ? reason.message : 'Could not load provider metadata.'); }
    finally { setBusy(false); }
  }

  function fieldPicker(field: string, label: string) {
    if (!fileBacked && !context.remote) return null;
    const loading = choices.some(link => !(link.provider + '/' + link.id in sourceValues));
    return <Select label={`Choose provider for ${label}`} iconOnly showOptionCount value="" disabled={busy}
      emptyLabel={loading ? 'Loading available choices…' : 'No available choices'}
      options={choices.flatMap(link => {
        const review = sourceValues[link.provider + '/' + link.id];
        const value = review?.metadata;
        const description = value && ({
          title: value.title, kind: review?.origins.kind ? kinds.find(kind => kind.value === value.kind)?.label : undefined,
          alternateTitles: distinctAlternateTitles(fields.title, alternateTitles(value)).join(' · '),
          chapters: value.totalChapters?.toString(), volumes: value.totalVolumes?.toString(), status: value.status ?? '',
          summary: value.summary ?? '', genres: value.providerDetails?.genres.join(' · '),
          format: publicationFormat(value.providerDetails?.format), country: value.providerDetails?.countryOfOrigin ?? '',
          startYear: value.providerDetails?.startYear?.toString(), endYear: value.providerDetails?.endYear?.toString(),
          tags: value.tags.map(tag => tag.name).join(' · '), staff: staffCredits(value).map(credit => credit.name).join(' · '),
        } as Record<string, string | undefined>)[field];
        return description?.trim() ? [{ value: link.provider, label: providerNames[link.provider] ?? link.provider, description }] : [];
      })}
      onChange={provider => {
        const link = choices.find(choice => choice.provider === provider);
        if (!link) return;
        if (['staff', 'tags', 'genres', 'alternateTitles'].includes(field)) setOperation({ link, field });
        else applyField(link, field, 'replace');
      }} />;
  }

  function changeMainTitle(title: string) {
    setFields(current => {
      const previous = titleVariant(current.title, current.titleVariants);
      const sameAsAlternate = current.alternateTitles.some(item => metadataValueKey(item) === metadataValueKey(title));
      const choice = previous ? variantChoice(previous) : defaultTitleLanguage;
      return { ...current, title, titleVariants: sameAsAlternate ? current.titleVariants :
        setTitleVariant(current.titleVariants.filter(item => metadataValueKey(item.title) !== metadataValueKey(current.title)), title, choice) };
    });
  }

  function saveAlternateTitle(previous: string | undefined, title: string, language: string) {
    if (metadataValueKey(title) === metadataValueKey(fields.title)) {
      notify('error', 'This is already the main title.');
      return;
    }
    setFields(current => ({
      ...current,
      alternateTitles: distinctAlternateTitles(current.title, previous
        ? current.alternateTitles.map(item => item === previous ? title : item) : [...current.alternateTitles, title]),
      titleVariants: setTitleVariant(current.titleVariants, title, language),
    }));
  }

  function promoteAlternateTitle(title: string) {
    setFields(current => {
      const alternatives = current.alternateTitles.map(item => item === title ? current.title.trim() : item).filter(Boolean);
      return { ...current, title, alternateTitles: distinctAlternateTitles(title, alternatives) };
    });
  }

  function resetMetadata() {
    if (!localTitle) return;
    setFields(metadataFields(null, localTitle));
    setStaff([]);
    setStaffEdited(true);
    setHasKind(false);
    setTagDraft(draftForTags([]));
    setTagMode('manual');
    setGenreEdited(true);
    setFieldReviews({});
    setClearMetadata(true);
  }

  function reviewedCover() {
    const cover = coverForMetadata(context.coverDraft, candidate);
    if (cover?.kind === 'provider' && cover.id && active.get(cover.source ?? '')?.id !== cover.id) return undefined;
    return cover;
  }

  function reviewedValues() {
    const cover = reviewedCover();
    const cachedReview = cover?.kind === 'provider' && cover.source && cover.id
      ? sourceValues[`${cover.source}/${cover.id}`] : null;
    const coverReview = cover?.kind === 'provider' && cachedReview?.covers?.some(option => option.thumbnail === cover.preview?.thumbnail &&
      option.provider === cover.source && option.id === cover.id)
      ? cachedReview.reference : storedCoverReview(cover);
    return {
      ...fields,
      alternateTitles: distinctAlternateTitles(fields.title, fields.alternateTitles),
      titleVariants: fields.titleVariants.filter(item => [fields.title, ...fields.alternateTitles]
        .some(title => metadataValueKey(title) === metadataValueKey(item.title))).slice(0, 64),
      genres: genreEdited || context.remote ? fields.genres : undefined,
      publicationFacts: publicationEdited || context.remote ? { format: fields.format, country: fields.country,
        startYear: Number(fields.startYear) || null, endYear: Number(fields.endYear) || null } : undefined,
      staff: staffEdited || context.remote ? uniqueValues(staff, credit => credit.name + '\u001f' + (credit.role ?? ''), 200)
        .map(({ name, role }) => ({ name, role })) : undefined,
      totalChapters: Number(fields.totalChapters) || null,
      totalVolumes: Number(fields.totalVolumes) || null,
      providerReview,
      providerLinks: providerReview || linkEdits !== undefined ? edits : undefined,
      fieldReviews: fileBacked ? fieldReviews : undefined,
      clearMetadata,
      tags: tagMode === 'manual' ? tagsFromDraft(tagDraft) : undefined,
      useProviderTags: tagMode === 'provider',
      cover,
      coverReview,
    };
  }

  function storedCoverReview(cover: CoverChoice | undefined) {
    const prior = context.intakeDraft?.cover;
    const reference = context.intakeDraft?.values?.coverReview;
    return cover?.kind === 'provider' && prior?.kind === 'provider' && cover.source === prior.source && cover.id === prior.id &&
      cover.preview?.thumbnail === prior.preview?.thumbnail && typeof reference === 'string' ? reference : undefined;
  }

  async function handleSave(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!linksReady || pendingProvider) return;
    const invalid = staff.find(invalidStaffCredit);
    if (invalid) {
      setStaffValidation(current => ({ id: invalid.id, request: (current?.request ?? 0) + 1 }));
      notify('error', 'Complete the name and custom job for each staff credit before saving.');
      return;
    }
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
      {fileBacked && <section className="grid gap-2 rounded-xl border border-line p-3" aria-label="Provider links">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <h3 className="m-0 text-sm font-semibold">Provider links</h3>
          <Button type="button" variant="secondary" icon={Search} disabled={busy || !linksReady} onClick={() => setSearchOpen(true)}>Find provider links</Button>
        </div>
        {pendingProvider && <div className="flex flex-wrap items-center gap-2 rounded-lg border border-line bg-inset px-3 py-2">
          <p className="m-0 flex-1 text-sm" role="status">
            Review the saved {providerNames[pendingProvider.provider] ?? pendingProvider.provider} link ({pendingProvider.id}) before confirming.
          </p>
          <Button type="button" variant="secondary" size="compact" disabled={busy || !linksReady}
            onClick={() => setSearchOpen(true)}>Review link</Button>
          <Button type="button" variant="ghost" size="compact" disabled={busy}
            onClick={() => setPendingProvider(undefined)}>Discard pending link</Button>
        </div>}
        {linksError ? <p role="alert" className="m-0 text-sm text-warning">Could not load provider links. Reopen the editor to retry.</p> :
          !active.size && <p className="m-0 text-sm text-muted">{linksReady ? 'No provider links' : 'Loading provider links…'}</p>}
        {[...active.values()].map(link => {
          const changed = edits.some(edit => edit.provider === link.provider);
          const status = linkValidation?.key === validationKey ? linkValidation.statuses?.find(item => item.provider === link.provider && item.id === link.id) : undefined;
          const supported = enabled.includes(link.provider);
          const external = listingUrl(link);
          const cover = artwork.covers.find(item => item.provider === link.provider && item.id === link.id);
          return <div key={link.provider} className={`flex flex-wrap items-center gap-2 rounded-lg border border-line px-3 py-2 ${supported ? 'bg-inset' : 'text-muted'}`}>
            {cover && <ProviderCoverPreview title={fields.title || title} source={cover.label} src={cover.thumbnail}
              largeSrc={cover.large ?? undefined} className="h-12 w-8 shrink-0 rounded" />}
            <div className="min-w-0 flex-1 wrap-anywhere text-sm">
              {external ? <a href={external} target="_blank" rel="noreferrer"
                className="font-semibold text-accent-readable">{providerNames[link.provider] ?? link.provider}</a> :
                <strong>{providerNames[link.provider] ?? link.provider}</strong>}
              <span className="ms-2 text-xs text-muted">{link.id}</span>
              {changed && <span className="ms-2 text-xs text-warning">Pending</span>}
              {!supported && <span className="ms-2 text-xs">ID only</span>}
              <p className={`m-0 mt-1 text-xs ${status?.status === 'ownedElsewhere' ? 'text-danger' : status?.status === 'replacement' ? 'text-warning' : 'text-muted'}`} role="status">
                {status?.message ?? (linkValidation?.key === validationKey && linkValidation.error ? 'Unable to validate ownership. Save will check again.' : 'Checking ownership…')}
              </p>
            </div>
            {supported && <>
              {sourceValues[`${link.provider}/${link.id}`] === null && <span className="text-xs text-muted">No cached values</span>}
              <Button type="button" variant="ghost" size="compact" disabled={busy}
                aria-label={`Refresh ${providerNames[link.provider] ?? link.provider} cached metadata`}
                onClick={() => void refreshProviderValues(link)}>Refresh cached metadata</Button>
              <Button type="button" variant="secondary" size="compact" disabled={busy || !sourceValues[`${link.provider}/${link.id}`]}
                onClick={() => setOperation({ link, field: 'metadata' })}>Set metadata</Button>
              <Button type="button" variant="secondary" size="compact" disabled={busy || !sourceValues[`${link.provider}/${link.id}`]}
                onClick={() => setOperation({ link, field: 'tags' })}>Set tags</Button>
            </>}
            <Button type="button" variant="ghost" size="icon" icon={Trash2} disabled={busy}
              aria-label={`Remove ${providerNames[link.provider] ?? link.provider} link`} onClick={() => removeLink(link)} />
          </div>;
        })}
        {edits.filter(edit => edit.id === null).map(edit => <p key={edit.provider} className="m-0 text-xs text-warning">
          {providerNames[edit.provider] ?? edit.provider} · Removal pending
        </p>)}
      </section>}
      <div className="grid gap-1">
        <label htmlFor={titleId}>Series title</label>
        <div className="flex min-w-0 flex-wrap items-center gap-2">
          <input id={titleId} name="title" required maxLength={300} value={fields.title} className="min-w-0 flex-1"
            onChange={event => changeMainTitle(event.target.value)} />
          <TitleLanguageSelect label="Main title language" value={variantChoice(titleVariant(fields.title, fields.titleVariants))}
            options={titleOptions} disabled={busy} onChange={choice => update('titleVariants', setTitleVariant(fields.titleVariants, fields.title, choice))} />
          {fieldPicker('title', 'Title')}
        </div>
      </div>
      <AlternateTitleEditor values={distinctAlternateTitles(fields.title, fields.alternateTitles)} variants={fields.titleVariants}
        defaultLanguage={defaultTitleLanguage} options={titleOptions} onSave={saveAlternateTitle} onPromote={promoteAlternateTitle}
        onRemove={title => setFields(current => ({ ...current, alternateTitles: current.alternateTitles.filter(item => item !== title),
          titleVariants: current.titleVariants.filter(item => metadataValueKey(item.title) !== metadataValueKey(title)) }))}
        disabled={busy} fieldAction={fieldPicker('alternateTitles', 'Alternate titles')} />
      <div className="flex items-start gap-2"><div className="min-w-0 flex-1">
      <SeriesStaffFields rows={staff} disabled={busy} editOnDemand={context.intake} validationTarget={staffValidation}
        onChange={changeStaffCredit} onAdd={addStaffCredit} onRemove={removeStaffCredit} />
      </div><div className="mt-3">{fieldPicker('staff', 'Staff credits')}</div></div>
      <div className="grid items-end gap-3 sm:grid-cols-3">
        <div className="flex items-end gap-2"><div className="min-w-0 flex-1"><Select label="Publication type" value={fields.kind}
          onChange={value => { update('kind', value); setHasKind(true); }} options={kinds} /></div>{fieldPicker('kind', 'Publication type')}</div>
        <div className="flex items-end gap-2"><label className="grid min-w-0 flex-1 gap-1">Total chapters
          <input name="totalChapters" type="number" min={1} max={100000} value={fields.totalChapters}
            onChange={event => update('totalChapters', event.target.value)} /></label>{fieldPicker('chapters', 'Total chapters')}</div>
        <div className="flex items-end gap-2"><label className="grid min-w-0 flex-1 gap-1">Total volumes
          <input name="totalVolumes" type="number" min={1} max={100000} value={fields.totalVolumes}
            onChange={event => update('totalVolumes', event.target.value)} /></label>{fieldPicker('volumes', 'Total volumes')}</div>
      </div>
      <div className="flex items-end gap-2"><div className="min-w-0 flex-1"><Select label="Publication status" value={fields.status || unsetStatus} options={statuses}
        onChange={value => update('status', value === unsetStatus ? '' : value)} /></div>{fieldPicker('status', 'Publication status')}</div>
      <details className="rounded-lg border border-line p-3">
        <summary className="cursor-pointer font-semibold">Publication details</summary>
        <div className="mt-3 grid gap-3 sm:grid-cols-2">
          {([
            ['format', 'Format'], ['country', 'Country of origin'],
            ['startYear', 'Start year'], ['endYear', 'End year'],
          ] as const).map(([field, label]) => <div key={field} className="flex min-w-0 items-end gap-2">
            <label className="grid min-w-0 flex-1 gap-1">{label}
              <input type={field.endsWith('Year') ? 'number' : 'text'} min={1} max={9999}
                maxLength={field === 'country' ? 20 : 64} value={fields[field]}
                onChange={event => { update(field, event.target.value); setPublicationEdited(true); }} />
            </label>
            {fieldPicker(field, label)}
          </div>)}
        </div>
      </details>
      {context.reviewOrigins && !clearMetadata && <details className="rounded-lg border border-line p-3">
        <summary className="cursor-pointer font-semibold">Review metadata sources</summary>
        <dl className="m-0 mt-3 grid grid-cols-2 gap-2 md:grid-cols-3">
          {Object.entries(context.reviewOrigins).map(([field, origin]) => <div key={field} className="rounded-lg border border-line bg-inset p-2">
            <dt className="text-xs text-muted">{metadataFieldNames[field] ?? field}</dt>
            <dd className="m-0 text-sm">{providerNames[origin.source] ?? origin.source}</dd>
          </div>)}
        </dl>
      </details>}
      <SummaryEditor summary={fields.summary} markup={fields.summaryMarkup} disabled={busy}
        onChange={(summary, summaryMarkup) => setFields(current => ({ ...current, summary, summaryMarkup }))}
        fieldAction={fieldPicker('summary', 'Synopsis')} />
      <MultiValueField label="Genres" itemLabel="genre" values={fields.genres} limit={100} maxLength={100}
        onChange={value => { update('genres', value); setGenreEdited(true); }} disabled={busy}
        fieldAction={fieldPicker('genres', 'Genres')} />
      <SeriesTagFields draft={tagDraft} disabled={busy} onChange={value => { setTagDraft(value); setTagMode('manual'); }}
        fieldAction={fieldPicker('tags', 'Tags')} />
      {fileBacked && <details className="border-t border-line" onToggle={event => setCoversOpen(event.currentTarget.open)}>
        <summary className="min-h-11 cursor-pointer py-3 font-semibold">Series cover</summary>
        {coversOpen && <SeriesCoverEditor {...context} url={url} title={fields.title || title} candidate={candidate} cachedProviderValues
          stage={stageCover} allowUpload={!context.intake && !!metadata}
          onSaved={context.onCoverSaved ?? context.onChange} />}
      </details>}
      <ModalFooter>
        {localTitleError && <span className="text-xs text-warning" role="status">Could not load the original title. Reopen the editor to retry.</span>}
        {fileBacked && <Button type="button" variant="ghost" icon={Trash2} className="me-auto" disabled={busy || !localTitle}
          onClick={resetMetadata}>Clear metadata</Button>}
        {context.onIntakeDraft && <Button type="button" variant="secondary" icon={Bookmark} disabled={busy || !linksReady || !fields.title.trim()} onClick={async () => {
          setBusy(true);
          try { await context.onIntakeDraft?.({ candidate: candidate ?? context.intakeDraft?.candidate ?? suggestion, providerReview, pendingProvider,
            reviewOrigins: context.reviewOrigins, values: reviewedValues(), reviewFiles: context.intakeDraft?.reviewFiles ?? context.reviewFiles,
            cover: reviewedCover(),
            snapshot: { fields, staff, staffEdited, hasKind, tagDraft, tagMode, draftLink: candidate,
              linkEdits: providerReview || linkEdits !== undefined ? edits : undefined, fieldReviews, clearMetadata, genreEdited, publicationEdited } }); } finally { setBusy(false); }
        }}>
          Select for later
        </Button>}
        <Button type="submit" form={formId} icon={context.intake ? Check : Save} disabled={busy || !linksReady || !!pendingProvider || !fields.title.trim()}>
          {context.remote ? 'Confirm new series' : context.intake ? 'Confirm match' : 'Save details'}
        </Button>
      </ModalFooter>
    </form>
    {searchOpen && <ProviderLinkSearch title={pendingProvider ? `${pendingProvider.provider}:${pendingProvider.id}` : fields.title || title} links={[...active.values()]} onSignedOut={context.onSignedOut}
      onClose={() => setSearchOpen(false)}
      prepare={(item, selected) => reviewProviderLinks(url, published, item, selected, context.onSignedOut)}
      onPick={(_, reviewed, selected) => {
        setActiveLinks(selected, reviewed.reference);
        setPendingProvider(undefined);
      }} />}
    {operation && <Modal title={operation.field === 'metadata' ? 'Set metadata' : `Set ${metadataFieldNames[operation.field]?.toLowerCase() ?? operation.field}`}
      onClose={() => { if (!busy) setOperation(undefined); }}>
      <p className="mt-0 text-sm text-muted">{providerNames[operation.link.provider] ?? operation.link.provider}</p>
      <ModalFooter>
        {operation.field === 'metadata' && <Button variant="secondary" disabled={busy} onClick={() => applyField(operation.link, operation.field, 'fill')}>Fill missing</Button>}
        <Button variant="secondary" disabled={busy} onClick={() => applyField(operation.link, operation.field, 'replace')}>Replace</Button>
        <Button disabled={busy} onClick={() => applyField(operation.link, operation.field, 'combine')}>Combine</Button>
      </ModalFooter>
    </Modal>}
  </>;

}

type SeriesContext = { rootId: string; seriesKey: string; title: string; version: string; onSignedOut: () => void };

export function useSeriesDetails({ rootId, seriesKey, version, onSignedOut, published, filesPageSize, openFiles }:
  Omit<SeriesContext, 'title'> & { published?: boolean; filesPageSize?: number; openFiles?: boolean }) {
  const baseUrl = ROOTS_URL + '/' + rootId + '/series/' + seriesKey + '/details' + (published ? '?published=true' : '');
  const url = published && filesPageSize
    ? baseUrl + '&' + new URLSearchParams({ filesPageSize: String(filesPageSize), ...(openFiles ? { openFiles: 'true' } : {}) })
    : baseUrl;
  const [loaded, setLoaded] = useState<{ details: Details; url: string; baseUrl: string } | null>(null);
  const [error, setError] = useState('');
  const [loading, setLoading] = useState(true);
  const [attempt, setAttempt] = useState(0);
  const activeRequest = useRef<AbortController | null>(null);
  // A successful mutation is authoritative immediately. Abort any prior read
  // before applying it; the version change then refreshes the rest of details.
  const applyMetadata = useCallback((metadata: Metadata) => {
    activeRequest.current?.abort();
    setLoaded(current => current?.baseUrl === baseUrl ? { ...current, details: { ...current.details, metadata } } : current);
  }, [baseUrl]);
  useEffect(() => {
    const request = new AbortController();
    activeRequest.current = request;
    setLoading(true);
    async function readDetails() {
      let response = await fetch(url, { signal: request.signal });
      if (!response.ok && response.status !== 401 && response.status !== 404 && url !== baseUrl)
        response = await fetch(baseUrl, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (published && response.status === 404) {
        if (!request.signal.aborted) { setLoaded(null); setError(''); }
        return;
      }
      if (!response.ok) throw new Error();
      const details = await response.json() as Details;
      if (!request.signal.aborted) { setLoaded({ details, url, baseUrl }); setError(''); }
    }
    void readDetails()
      .catch(() => { if (!request.signal.aborted) setError('Could not load series details.'); })
      .finally(() => { if (!request.signal.aborted) setLoading(false); });
    return () => request.abort();
  }, [baseUrl, url, version, onSignedOut, published, attempt]);

  const initialFiles = loaded?.url === url && !error ? loaded.details.initialFiles : undefined;
  return { details: loaded?.baseUrl === baseUrl ? loaded.details : null, initialFiles, error, loading, applyMetadata, retry: () => setAttempt(value => value + 1) };
}

type EditorProps = Omit<SeriesContext, 'version'> & CoverDraftProps & IntakeDraftProps & {
  remote?: {
    search: (text: string, signal: AbortSignal) => Promise<SavedSeriesPage>;
    select: (match: SavedSeriesMatch) => void;
    edit: (metadata: Metadata) => void;
    save: (values: object) => Promise<void>;
  };
  reviewOrigins?: ReviewOrigins; providerReview?: string; searchSettings?: MetadataSearchSettings;
  metadata: Metadata | null; onChange: () => void; onMetadataSaved?: (metadata: Metadata, staffOnly?: boolean) => boolean | void; published?: boolean; reviewFiles?: ReviewedFile[]; lookupTitle?: string;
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
    {draft && <MetadataDraftDialog {...draft} {...(draft.intake ? {} : cover)} onClose={() => setDraft(null)} />}
  </>;
}

export function MetadataDraftDialog({ onClose, suggestion, linkSuggestion, ...props }: EditorProps & {
  onClose: () => void; suggestion?: Metadata; linkSuggestion?: boolean;
}) {
  const notify = useToast();
  const [opened] = useState(() => props);
  const [intakeCover, setIntakeCover] = useState(opened.coverDraft);
  const edit = props.intake ? opened : props;
  const defaultCover = useCoverReview(edit);
  const cover = edit.intake && edit.onCoverDraftChange ? {
    coverDraft: intakeCover,
    onCoverDraftChange: async (choice: CoverChoice | undefined) => {
      if (await edit.onCoverDraftChange?.(choice) === false) return false;
      setIntakeCover(choice);
      return true;
    },
  } : defaultCover;
  return <Modal title="Edit series metadata" wide onClose={onClose}>
    <SeriesMetadataForm context={{ ...edit, ...cover, onIntakeDraft: edit.onIntakeDraft && (async draft => {
      const saved = await edit.onIntakeDraft?.(draft);
      if (saved !== false) onClose();
      return saved !== false;
    }) }} metadata={edit.metadata} suggestion={suggestion} linkSuggestion={linkSuggestion}
      save={async values => {
        if (edit.remote) return edit.remote.save(values);
        const draftRevision = edit.intake && edit.readDraftRevision ? edit.readDraftRevision() ?? '' : edit.draftRevision;
        const saved = await saveMetadata({ ...edit, draftRevision, reviewFiles: edit.intakeDraft?.reviewFiles ?? edit.reviewFiles }, values);
        notify('success', edit.intake ? `Confirmed metadata for ${saved.title}.` : 'Series metadata saved.',
          edit.intake ? linkedSeriesAction(edit.rootId, edit.seriesKey) : undefined);
        if (!edit.onCoverDraftChange) cover.onCoverDraftChange(undefined);
        const staffOnly = !!edit.published && !edit.intake && !suggestion && !linkSuggestion &&
          !edit.reviewFiles?.length && !edit.intakeDraft &&
          isStaffOnlyMetadataSave(edit.metadata, saved, values);
        const scoped = props.onMetadataSaved?.(saved, staffOnly);
        onClose();
        if (!scoped) props.onChange();
      }} />
  </Modal>;
}

type MetadataSearchProps = Omit<EditorProps, 'metadata'> & {
  workId?: string; extensionsOnly?: boolean;
  initialGroups?: RankedGroup[]; suggestionRevision?: string | null;
  initialLibraryMatches?: SavedSeriesMatch[]; allowLibraryMatch?: boolean;
};

export function MetadataSearchAction({ iconOnly, compact, disabled, ...props }: MetadataSearchProps & {
  iconOnly?: boolean; compact?: boolean; disabled?: boolean; onAssigningChange?: (assigning: boolean) => void;
}) {
  const [search, setSearch] = useState<MetadataSearchProps | null>(null);
  return <>
    <Button variant="ghost" icon={Search} aria-label="Find metadata" title="Find metadata" disabled={disabled}
      size={compact ? 'icon' : 'regular'} className={iconOnly && !compact ? 'size-11 px-0 py-0' : undefined}
      onClick={() => setSearch(props)}>{!iconOnly && 'Find metadata'}</Button>
    {search && <RankedMetadataSearchDialog {...search} coverDraft={props.coverDraft} onCoverDraftChange={props.onCoverDraftChange}
      draftRevision={props.draftRevision} onIntakeDraft={props.onIntakeDraft} readIntakeDraft={props.readIntakeDraft}
      onClose={() => setSearch(null)} />}
  </>;
}

function metadataUrl({ rootId, seriesKey }: Pick<EditorProps, 'rootId' | 'seriesKey'>) {
  return ROOTS_URL + '/' + rootId + '/series/' + seriesKey;
}


type RankedCandidate = MetadataCandidate;
export type RankedGroup = { members: RankedCandidate[]; preview?: MetadataGroupPreview; close?: boolean };

export function RankedMetadataSearchDialog({ onClose, ...props }: MetadataSearchProps & { onClose: () => void }) {
  const [query, setQuery] = useState(props.lookupTitle ?? props.title);
  const [libraryPage, setLibraryPage] = useState<SavedSeriesPage>();
  const [libraryQuery, setLibraryQuery] = useState<{ query: string; provider: string; exact: boolean }>();
  const [libraryOffset, setLibraryOffset] = useState(0);
  const [libraryTarget, setLibraryTarget] = useState<SavedSeriesMatch>();
  const pageSize = usePageSize();
  const libraryAllowed = !!props.remote || !!props.allowLibraryMatch && !!props.reviewFiles?.length && !props.published;
  const [groups, setGroups] = useState<RankedGroup[] | undefined>(props.initialGroups);
  const searchSession = useProviderSearchSession();
  const lastSearch = useRef<{ query: string; provider: string; exact: boolean } | null>(null);
  const [cachedRevision, setCachedRevision] = useState(props.suggestionRevision);
  const [preferences, setPreferences] = useState<MetadataSearchSettings>();
  const extensions = useExtensionMetadata(props.workId, props.title, query, () => {
    props.onChange();
    onClose();
  });
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [review, setReview] = useState<ProviderReview>();
  const [local, setLocal] = useState(false);
  const notify = useToast();
  const signOut = useEffectEvent(() => props.onSignedOut());

  useEffect(() => {
    const request = new AbortController();
    void fetch(metadataProviderRoutes.settings, { signal: request.signal, cache: 'no-store' }).then(async response => {
      if (response.status === 401) {
        if (!request.signal.aborted) signOut();
        return;
      }
      if (!response.ok) throw new Error();
      const settings = await response.json() as MetadataSearchSettings;
      if (!request.signal.aborted) setPreferences(settings);
    }).catch(() => { if (!request.signal.aborted) setError('Could not load the saved metadata mode. Reopen the search to retry.'); });
    return () => request.abort();
  }, []);

  async function search(provider: string, exact: boolean, providersOnly = false, searchQuery = query, retry = false) {
    if (busy) return;
    const { controller, resume } = searchSession.begin(retry ? provider : undefined);
    setError('');
    if (!retry) {
      setGroups(undefined);
      setCachedRevision(undefined);
      setLibraryTarget(undefined);
    }
    if (!providersOnly) { setLibraryPage(undefined); setLibraryQuery(undefined); }
    const request = { query: searchQuery, provider, exact };
    lastSearch.current = request;
    let interrupted = false;
    try {
      if (libraryAllowed && !providersOnly) {
        const page = props.remote ? await props.remote.search(searchQuery, controller.signal)
          : await searchSavedSeries(searchQuery, provider, exact, 0, pageSize, props.onSignedOut, controller.signal);
        if (!page || !searchSession.current(controller)) return;
        setLibraryPage(page); setLibraryOffset(0); setLibraryQuery(request);
        if (page.total > 0) return;
      }
      const result = await searchProviders(searchQuery, provider,
        props.remote ? {} : { root: props.rootId, seriesKey: props.seriesKey, published: String(!!props.published) }, props.onSignedOut, exact,
        (snapshot, pending, token) => {
          if (searchSession.accept(controller, snapshot, pending, provider, token)) setGroups(snapshot.groups);
        }, controller.signal, resume);
      if (result && searchSession.accept(controller, result, [], provider)) setGroups(result.groups);
    } catch (reason) {
      interrupted = true;
      if (searchSession.current(controller)) setError(reason instanceof Error ? reason.message : 'Could not search metadata.');
    } finally { searchSession.finish(controller, interrupted); }
  }

  async function libraryPageAt(offset: number) {
    if (!libraryQuery || busy || searchSession.searching) return;
    const { controller } = searchSession.begin();
    setError(''); setLibraryTarget(undefined);
    try {
      const page = await searchSavedSeries(libraryQuery.query, libraryQuery.provider, libraryQuery.exact, offset, pageSize, props.onSignedOut, controller.signal);
      if (page && searchSession.current(controller)) { setLibraryPage(page); setLibraryOffset(offset); }
    } catch (reason) {
      if (searchSession.current(controller)) setError(reason instanceof Error ? reason.message : 'Could not load Library results.');
    } finally { searchSession.finish(controller); }
  }

  async function chooseLibrary(match: SavedSeriesMatch, defer = false) {
    if (busy || !libraryAllowed) return;
    if (props.remote) {
      props.remote.select(match);
      onClose();
      return;
    }
    if (!props.reviewFiles?.length) return;
    searchSession.cancel();
    setBusy(true); setError('');
    try {
      if (defer) {
        if (await props.onIntakeDraft?.({ libraryMatch: match, reviewFiles: props.reviewFiles }) !== false) onClose();
        return;
      }
      if (!await attachExistingSeries(props, { metadataId: match.id, reviewFiles: props.reviewFiles,
        importRevision: props.importRevision, draftRevision: props.draftRevision, selectLibraryWork: true })) return;
      notify('success', `Confirmed files for ${match.title}. Existing metadata preserved.`, linkedSeriesAction(props.rootId, props.seriesKey));
      onClose(); props.onChange();
    } catch (reason) { setError(reason instanceof Error ? reason.message : 'Could not attach the reviewed files.'); }
    finally { setBusy(false); }
  }

  async function choose(group: RankedGroup, primary: RankedCandidate | undefined, action: 'review' | 'defer' | 'confirm') {
    if (busy || !primary || !preferences) return;
    if (props.remote) {
      props.remote.edit(primary.metadata);
      onClose();
      return;
    }
    const { mode, combineLists } = group.preview ?? preferences;
    setError('');
    setBusy(true);
    const sourceMode = mode;
    try {
      // Capture the selected identities now; later cumulative snapshots may
      // regroup the result cards but cannot change this review or save.
      const references = [primary, ...group.members.filter(item => item !== primary)]
        .map(({ provider, id }) => ({ provider, id }));
      const sourceKey = metadataSourceKey(references, sourceMode, combineLists);
      const cached = cachedRevision && group.preview ? { revision: cachedRevision, mode: sourceMode, combineLists, automaticOnly: group.preview.automaticOnly } : undefined;
      const saved = props.readIntakeDraft?.(sourceKey);
      const prepared = saved?.candidate && saved.providerReview && saved.reviewOrigins
        ? { metadata: saved.candidate, reference: saved.providerReview, origins: saved.reviewOrigins }
        : await prepareProviderReview(metadataUrl(props), !!props.published, references, sourceMode, combineLists, props.onSignedOut, false, cached);
      if (!prepared) return;
      searchSession.cancel();
      const metadata = { ...prepared.metadata, sourceKey, references, providerUrl: primary.url ?? primary.metadata.providerUrl };
      if (action === 'review') {
        setReview({ ...prepared, links: prepared.metadata.providerLinks ?? [], metadata });
        return;
      }
      const cover = coverForMetadata(props.coverDraft, metadata) ?? coverForMetadata(saved?.cover, metadata);
      const values = { ...(saved?.values ?? {
        title: metadata.title, kind: metadata.kind, alternateTitles: metadata.alternateTitles, titleVariants: metadata.titleVariants,
        summary: metadata.summary, summaryMarkup: metadata.summaryMarkup, status: metadata.status,
        totalChapters: metadata.totalChapters, totalVolumes: metadata.totalVolumes,
        providerReview: prepared.reference, confirmSuggestion: !!cached,
      }), cover };
      const reviewFiles = saved?.reviewFiles ?? props.reviewFiles;
      if (action === 'defer') {
        if (await props.onIntakeDraft?.({ ...saved, candidate: metadata, providerReview: prepared.reference,
          reviewOrigins: prepared.origins, values, cover, reviewFiles }) !== false) onClose();
        return;
      }
      const result = await saveMetadata({ ...props, reviewFiles }, values);
      notify('success', `Confirmed metadata for ${result.title}.`, linkedSeriesAction(props.rootId, props.seriesKey));
      props.onMetadataSaved?.(result);
      onClose();
      props.onChange();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not save the metadata selection.');
    } finally { setBusy(false); }
  }

  if (review) return <MetadataDraftDialog {...props} coverDraft={coverForMetadata(props.coverDraft, review.metadata)} metadata={null} suggestion={review.metadata} linkSuggestion
    providerReview={review.reference} reviewOrigins={review.origins} searchSettings={props.intake ? preferences : undefined}
    intakeDraft={review.metadata.sourceKey ? props.readIntakeDraft?.(review.metadata.sourceKey) : undefined} onClose={onClose} />;
  if (local) return <MetadataDraftDialog {...props} metadata={null} searchSettings={props.intake ? preferences : undefined}
    intakeDraft={props.readIntakeDraft?.(null)} onClose={onClose} />;

  return <Modal title="Find metadata" wide onClose={() => { if (!busy && !extensions.saving) { searchSession.cancel(); onClose(); } }}>
    {error && <p role="alert">{error}</p>}
      <div className="mb-3"><ProviderSearchForm manualOnly={props.extensionsOnly} query={query} setQuery={setQuery} busy={busy || extensions.saving}
        searching={extensions.active ? extensions.loading : searchSession.searching}
        onCancel={extensions.active ? extensions.cancel : searchSession.cancel}
        searchLabel={extensions.active ? 'Search extension' : libraryAllowed ? 'Find matches' : undefined}
        providers={props.extensionsOnly ? extensions.providers : preferences ? [...preferences.providers, ...extensions.providers] : null}
        onProvider={value => { searchSession.cancel(); extensions.select(value); setError(''); }}
        extensionControls={extensions.controls}
        onSubmit={(provider, exact) => extensions.active ? extensions.search() : !props.extensionsOnly && void search(provider, exact)}
        onSignedOut={props.onSignedOut} /></div>
      {extensions.active ? extensions.results : props.extensionsOnly ? <p>{extensions.providers.length ? 'Choose an installed extension.' : 'No eligible extension metadata providers available.'}</p> : <>
      {libraryAllowed && <section aria-label="Existing Library series" className="grid gap-2">
        <h3 className="m-0 text-sm font-semibold">Existing Library series</h3>
        <p className="m-0 text-sm text-muted">{props.remote ? 'Link this source' : 'Attach reviewed files'} without replacing the saved series metadata, links or artwork.</p>
        <SavedSeriesRows label="Existing Library matches" matches={libraryPage?.items ?? (searchSession.searching ? [] : props.initialLibraryMatches ?? [])}
          actions={match => <Button variant="secondary" disabled={busy} onClick={() => setLibraryTarget(match)}>
            {libraryTarget?.id === match.id ? 'Selected for review' : 'Review attachment'}</Button>} />
        {libraryPage?.total === 0 && <p className="m-0 text-sm text-muted">No matching existing Library series.</p>}
        {!props.remote && libraryPage && libraryPage.total > pageSize && <div className="action-row">
          <Button variant="secondary" disabled={busy || searchSession.searching || libraryOffset === 0} onClick={() => void libraryPageAt(Math.max(0, libraryOffset - pageSize))}>Previous</Button>
          <span className="text-sm">{libraryOffset + 1}–{libraryOffset + libraryPage.items.length} of {libraryPage.total}</span>
          <Button variant="secondary" disabled={busy || searchSession.searching || libraryOffset + libraryPage.items.length >= libraryPage.total} onClick={() => void libraryPageAt(libraryOffset + pageSize)}>Next</Button>
        </div>}
        {libraryTarget && <div className="grid gap-2 rounded-lg border border-line p-3">
          <strong>{props.remote ? 'Link this source' : 'Attach ' + (props.reviewFiles?.length ?? 0) + ' reviewed files'} to {libraryTarget.title}?</strong>
          <p className="m-0 text-sm text-muted">{props.remote ? 'Existing metadata and reading positions stay unchanged.' :
            'The destination work remains unchanged. Only the reviewed files and their import decisions are confirmed.'}</p>
          <div className="action-row">
            {!!props.reviewFiles?.length && <IntakeReleaseButton rootId={props.rootId} seriesKey={props.seriesKey}
              sources={props.reviewFiles} metadataId={libraryTarget.id} onSignedOut={props.onSignedOut} />}
            {props.onIntakeDraft && <Button variant="secondary" disabled={busy} onClick={() => void chooseLibrary(libraryTarget, true)}>Select for later</Button>}
            <Button disabled={busy} icon={Check} onClick={() => void chooseLibrary(libraryTarget)}>{props.remote ? 'Select series' : 'Confirm files and attach'}</Button>
          </div>
        </div>}
        {!!libraryPage?.total && libraryQuery && !groups && <Button variant="secondary" disabled={busy || searchSession.searching || query !== libraryQuery.query}
          onClick={() => void search(libraryQuery.provider, libraryQuery.exact, true)}>Search external providers anyway</Button>}
      </section>}
      <ProviderSearchProgress statuses={searchSession.statuses} searching={searchSession.searching} locked={busy}
        onRetry={searchSession.canRetry ? provider => { if (lastSearch.current) void search(provider, lastSearch.current.exact, true, lastSearch.current.query, true); } : undefined} />
      {!searchSession.searching && groups?.length === 0 && searchSession.statuses.every(item => item.state === 'complete') && <p>No matching metadata found.</p>}
      {props.intake && (libraryAllowed || groups?.length === 0) && <Button variant="secondary" disabled={busy} onClick={() => { searchSession.cancel(); setLocal(true); }}>Assign manual metadata</Button>}
      {!!groups?.length && <ul className="m-0 grid list-none gap-2 p-0" aria-label="Metadata results">
        {groups.map((group, index) => {
          const first = group.members[0];
          if (!first) return null;
          const preview = group.preview ? cachedGroupMetadata(group, cachedRevision) : undefined;
          return <MetadataResultCard key={`${first.provider}/${first.id ?? index}`} candidate={preview ? { ...first, metadata: preview } : first}
            providers={group.members.map(item => item.provider)} actions={<>
              <Button variant="secondary" disabled={busy || !preferences} onClick={() => void choose(group, first, 'review')}>
                {!props.remote && group.members.length > 1 ? 'Review sources' : 'Review in editor'}
              </Button>
              {props.intake && props.onIntakeDraft && <Button variant="secondary" icon={Bookmark} disabled={busy || !preferences}
                onClick={() => void choose(group, first, 'defer')}>Select for later</Button>}
              {props.intake && <Button icon={Check} disabled={busy || !preferences} onClick={() => void choose(group, first, 'confirm')}>Confirm match</Button>}
            </>} />;

        })}
      </ul>}
      </>}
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

export async function saveMetadata(props: Pick<EditorProps, 'rootId' | 'seriesKey' | 'onSignedOut' | 'published' | 'reviewFiles' | 'importRevision' | 'draftRevision'> & {
  releaseBatch?: string;
}, body: object) {
  const response = await csrfFetch(metadataUrl(props) + '/metadata' + (props.published ? '?published=true' : ''), {
    method: 'PUT', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ ...body, reviewFiles: props.reviewFiles, importRevision: props.importRevision, draftRevision: props.draftRevision,
      releaseBatch: props.releaseBatch }),
  });
  return metadataResponse(response, props.onSignedOut, 'Could not save series metadata.');
}

export function publicationSummary(metadata: Metadata) {
  return [publicationType(metadata), metadata.providerDetails && publicationYears(metadata.providerDetails),
    metadata.status?.toLowerCase().replaceAll('_', ' ')].filter(Boolean).join(' · ');
}

export function MetadataStatus({ metadata, showProviderLink = false }: { metadata: Metadata; showProviderLink?: boolean }) {
  return <p className="m-0 text-sm text-muted">{publicationType(metadata)}
    {metadata.status && ' · ' + metadata.status.toLowerCase().replaceAll('_', ' ')}
    {showProviderLink && metadata.providerUrl && <> · <a className="text-accent-readable" href={metadata.providerUrl}
      target="_blank" rel="noreferrer">Open externally</a></>}
  </p>;
}

export function MetadataDescription({ metadata, layout = 'standard', expandAlternateTitles = false }: {
  metadata: Metadata; layout?: 'standard' | 'preview'; expandAlternateTitles?: boolean;
}) {
  const preview = layout === 'preview';
  const titles = alternateTitles(metadata);
  const summary = formatSummary(metadata.summary ?? '', metadata.summaryMarkup);
  return <div className="grid min-w-0 gap-4 wrap-anywhere">
    {titles.length > 0 && <section aria-label="Alternate titles" className="grid gap-1 text-sm">
      <h3 className="m-0 font-semibold text-ink">Alternate titles</h3>
      {preview && !expandAlternateTitles && titles.length > 4 ? <details>
        <summary className="cursor-pointer text-muted">Show all {titles.length} alternate titles</summary>
        <div className="mt-2"><AlternateTitleBadges titles={titles} variants={metadata.titleVariants ?? []} /></div>
      </details> : <AlternateTitleBadges titles={titles} variants={metadata.titleVariants ?? []} />}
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

export function SeriesMetadataDialog({ metadata, fallbackTitle = 'Series metadata', cover, providerLinkScope, reviewActions, onClose }: {
  metadata: Metadata | null; fallbackTitle?: string; cover?: { src: string; largeSrc?: string; source?: string };
  providerLinkScope?: { rootId: string; seriesKey: string; onSignedOut: () => void };
  reviewActions?: ReactNode; onClose: () => void;
}) {
  const title = metadata?.title ?? fallbackTitle;
  const [linksOpen, setLinksOpen] = useState(false);
  return <Modal title={title} wide onClose={onClose}
    headerClassName="border-b border-line pb-3 sm:pb-4 [&_h2]:wrap-anywhere [&_h2]:text-xl sm:[&_h2]:text-2xl">
    <div className="grid gap-5 sm:grid-cols-[9rem_minmax(0,1fr)] sm:gap-6">
      <aside aria-label="Cover and publication status" className="grid min-w-0 justify-items-start self-start gap-2.5">
        <CoverPreview title={title} src={cover?.src ?? metadata?.providerDetails?.coverUrl ?? undefined}
          largeSrc={cover ? cover.largeSrc : metadata?.providerDetails?.coverLargeUrl ?? undefined} source={cover ? cover.source ?? 'Local file' : metadata?.sourceLabel}
          className="h-36 max-h-[45dvh] w-24 rounded-lg sm:h-54 sm:w-36 [&_img]:object-top" />
        {providerLinkScope && metadata ? <Button variant="secondary" icon={ExternalLink} onClick={() => setLinksOpen(true)}>
          Open externally
        </Button> : metadata?.providerUrl && <ActionLink variant="secondary" icon={ExternalLink} href={metadata.providerUrl}
          target="_blank" rel="noreferrer">Open externally</ActionLink>}
        {metadata && <MetadataStatus metadata={metadata} showProviderLink={false} />}
      </aside>
      {metadata ? <MetadataDescription key={metadata.sourceKey ?? metadata.title} metadata={metadata} layout="preview" expandAlternateTitles /> :
        <p className="m-0 text-sm text-muted">No series metadata has been assigned.</p>}
    </div>
    {reviewActions && <ModalFooter>{reviewActions}</ModalFooter>}
    {linksOpen && providerLinkScope && <SeriesProviderLinks {...providerLinkScope} title={title} readOnly
      onClose={() => setLinksOpen(false)} />}
  </Modal>;
}

export function SeriesInfo({ onChange, suggestion, actions, reviewFiles, lookupTitle, coverDraft, onCoverDraftChange, attachingExisting = false, ...context }: SeriesContext & CoverDraftProps & IntakeDraftProps & {
  onChange: () => void; suggestion?: Metadata; actions?: ReactNode; reviewFiles?: ReviewedFile[]; lookupTitle?: string; attachingExisting?: boolean;
}) {
  const [chapterVolumeMap, setChapterVolumeMap] = useState(false);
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
      {details && !attachingExisting && <MetadataDialogAction {...context} intake metadata={metadata} suggestion={suggestion} linkSuggestion={!!context.intakeDraft?.candidate} reviewFiles={reviewFiles}
        coverDraft={coverDraft} onCoverDraftChange={onCoverDraftChange} lookupTitle={lookupTitle} onChange={onChange} />}
      {!attachingExisting && <ChooseSeriesCover url={seriesCoverUrl(context.rootId, context.seriesKey)} title={context.title} candidate={suggestion ?? metadata ?? undefined}
        stage={!!suggestion} coverDraft={coverDraft} onCoverDraftChange={onCoverDraftChange}
        onSignedOut={context.onSignedOut} onSaved={onChange} />}
      {attachingExisting && <p className="m-0 text-sm text-muted">The selected existing series keeps its saved metadata and cover.</p>}
      {actions}
      <Button variant="secondary" onClick={() => setChapterVolumeMap(true)}>Chapter and volume map</Button>
      {chapterVolumeMap && <SeriesChapterMapDialog rootId={context.rootId} seriesKey={context.seriesKey} version={context.version} details={details}
        onSignedOut={context.onSignedOut} onChange={onChange} onClose={() => setChapterVolumeMap(false)} />}
    </div>
  </section>;
}
