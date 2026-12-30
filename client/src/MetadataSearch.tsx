import { csrfFetch, metadataProviderRoutes } from './api';
import { Search } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import type { FormEvent, ReactNode } from 'react';
import { Select } from './Select';
import { ProviderCoverPreview } from './SeriesCover';
import type { Metadata, ReviewOrigins } from './SeriesInfo';
import type { TitleOption } from './MetadataTitles';
import { Button, SearchField } from './ui';

export type ProviderReference = { provider: string; id: string | null };
export type MetadataCandidate = ProviderReference & {
  metadata: Metadata; url?: string | null; upstream?: Record<string, { id: string; url?: string | null }>;
};
export type CachedSuggestion = { revision: string; mode: 'single' | 'combined'; combineLists: boolean; automaticOnly: boolean };
export type MetadataGroupPreview = {
  metadata: Metadata; links: ProviderIdentity[]; covers: NonNullable<Metadata['remoteCovers']>;
  coverSource?: string | null; mode: 'single' | 'combined'; combineLists: boolean; automaticOnly: boolean;
};
export type MetadataSearchResults = {
  matches: MetadataCandidate[]; groups: { members: MetadataCandidate[] }[]; failures: { provider: string; retryAt?: string | null; kind?: string; deferred?: boolean }[];
};
type SearchProvider = { id: string; enabled: boolean; label: string; linkOnly: boolean };
export type MetadataSearchSettings = {
  mode: 'single' | 'combined'; combineLists: boolean; providers: SearchProvider[];
  titleOrder?: string[]; titleOptions?: TitleOption[];
};
import { providerNames } from './providerPresentation';
export { providerNames } from './providerPresentation';

export function ProviderSearchForm({ query, setQuery, busy, searching = false, onCancel, onSubmit, onSignedOut, excluded = '', fixedProvider,
  searchLabel, providers, onProvider, extensionControls, manualOnly }: {
  manualOnly?: boolean;
  onProvider?: (value: string) => void; extensionControls?: ReactNode;
  query: string; setQuery: (query: string) => void; busy: boolean; onSubmit: (provider: string, exact: boolean) => void;
  onSignedOut: () => void; excluded?: string; fixedProvider?: string; searchLabel?: string;
  providers?: SearchProvider[] | null;
  searching?: boolean; onCancel?: () => void;
}) {
  const [loadedProviders, setLoadedProviders] = useState<SearchProvider[]>([]);
  const [provider, setProvider] = useState('all');
  const [exact, setExact] = useState(false);
  const loadProviders = !fixedProvider && providers === undefined;
  useEffect(() => {
    if (!loadProviders) return;
    const request = new AbortController();
    void fetch(metadataProviderRoutes.settings, { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) return;
      const settings = await response.json() as MetadataSearchSettings;
      if (!request.signal.aborted) setLoadedProviders(settings.providers);
    }).catch(() => {});
    return () => request.abort();
  }, [loadProviders, onSignedOut]);

  const excludedProviders = excluded.split(',');
  const options = (loadProviders ? loadedProviders : providers ?? []).filter(item => item.enabled && !item.linkOnly &&
    !excludedProviders.includes(item.id)).map(item => ({ value: item.id, label: item.label }));
  const selected = fixedProvider ?? (options.some(option => option.value === provider) ? provider : 'all');
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!busy && (!manualOnly || extensionControls) && query.trim()) onSubmit(selected === 'all' ? '' : selected, extensionControls ? false : exact);
  }
  return <form className={`grid min-w-0 items-end gap-2 ${fixedProvider
    ? 'sm:grid-cols-[minmax(0,1fr)_auto]' : 'sm:grid-cols-[minmax(0,1fr)_13rem_auto]'}`} onSubmit={submit}>
    <SearchField aria-label="Metadata title or provider ID" placeholder="Title or provider ID" value={query} maxLength={300}
      onChange={event => setQuery(event.target.value)} />
    {!fixedProvider && <Select label="Metadata provider" hideLabel value={selected} onChange={value => { setProvider(value); onProvider?.(value); }} disabled={busy}
        options={[{ value: 'all', label: manualOnly ? 'Choose extension' : 'All available providers' }, ...options]} />}
    <div className="flex flex-wrap gap-2">
      <Button icon={Search} type="submit" disabled={busy || !query.trim() || (manualOnly && !extensionControls)}>{searching ? 'Search again' : searchLabel ?? (fixedProvider ? 'Search' : 'Search providers')}</Button>
      {searching && onCancel && <Button type="button" variant="secondary" onClick={onCancel}>Stop search</Button>}
    </div>
    {extensionControls ?? (!manualOnly && <label className="flex items-center gap-2 text-sm text-muted sm:col-span-full">
      <input type="checkbox" checked={exact} disabled={busy} onChange={event => setExact(event.target.checked)} />
      Look up an exact ID
    </label>)}
  </form>;
}

export async function searchProviders(query: string, provider: string, scope: Record<string, string>, onSignedOut: () => void, exact = false, onProgress?: (result: MetadataSearchResults, pending: string[], continuation?: string) => void, signal?: AbortSignal, resume?: string) {
  const value = query.trim();
  const params = new URLSearchParams({ ...scope, title: value });
  if (provider) params.set('provider', provider);
  if (exact && !value.includes(':')) params.set('id', value);
  if (onProgress) params.set('stream', 'true');
  if (resume) params.set('resume', resume);
  const response = await fetch(metadataProviderRoutes.search + '?' + params, { signal });
  if (response.status === 401) { onSignedOut(); return null; }
  if (!response.ok) {
    const issue = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(issue?.message ?? 'Could not search metadata providers.');
  }
  if (!response.headers.get('content-type')?.includes('application/x-ndjson')) {
    const result = await response.json() as MetadataSearchResults;
    onProgress?.(result, []);
    return result;
  }
  if (!response.body) throw new Error('No metadata response stream.');
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = '';
  let latest: MetadataSearchResults | undefined;
  let complete = false;
  try {
    while (true) {
      const { value, done } = await reader.read();
      buffer += decoder.decode(value, { stream: !done });
      const lines = buffer.split('\n');
      buffer = lines.pop() ?? '';
      for (const line of lines) {
        if (!line.trim()) continue;
        const snapshot = JSON.parse(line) as { result: MetadataSearchResults; pending: string[]; continuation?: string };
        latest = snapshot.result;
        complete = snapshot.pending.length === 0;
        onProgress?.(latest, snapshot.pending, snapshot.continuation);
      }
      if (done) break;
    }
    if (!latest || !complete || buffer.trim()) throw new Error('Metadata search ended before all providers finished. Partial results remain available.');
    return latest;
  } finally { await reader.cancel().catch(() => {}); reader.releaseLock(); }
}

type ProviderFailure = MetadataSearchResults['failures'][number];
export type ProviderSearchState = {
  provider: string; state: 'searching' | 'complete' | 'failed' | 'cancelled' | 'interrupted';
  count: number; failure?: ProviderFailure;
};

// Each search has an independent controller and generation. Late snapshots,
// JSON fallbacks and finally handlers cannot overwrite a replacement search.
export function useProviderSearchSession() {
  const request = useRef<AbortController | null>(null);
  const continuation = useRef<string | undefined>(undefined);
  const attempted = useRef(new Set<string>());
  const [searching, setSearching] = useState(false);
  const [statuses, setStatuses] = useState<ProviderSearchState[]>([]);
  useEffect(() => () => { request.current?.abort(); request.current = null; }, []);

  function current(controller: AbortController) {
    return request.current === controller && !controller.signal.aborted;
  }
  function begin(retryProvider?: string) {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    const resume = retryProvider ? continuation.current : undefined;
    attempted.current = new Set(retryProvider ? [retryProvider] : []);
    if (!retryProvider) {
      continuation.current = undefined;
      setStatuses([]);
    } else {
      setStatuses(previous => previous.map(item => item.provider === retryProvider
        ? { ...item, state: 'searching', failure: undefined } : item));
    }
    setSearching(true);
    return { controller, resume };
  }
  function accept(controller: AbortController, result: MetadataSearchResults, pending: string[], selected?: string, token?: string) {
    if (!current(controller)) return false;
    if (token) continuation.current = token;
    for (const id of pending) attempted.current.add(id);
    if (selected) attempted.current.add(selected);
    const active = new Set(attempted.current);
    setStatuses(previous => {
      const ids = [...new Set([...previous.map(item => item.provider), ...active,
        ...result.matches.map(item => item.provider), ...result.failures.map(item => item.provider)])];
      return ids.map((provider): ProviderSearchState => {
        const failure = result.failures.find(item => item.provider === provider);
        const count = result.matches.filter(item => item.provider === provider).length;
        if (pending.includes(provider)) return { provider, count, state: 'searching' };
        if (failure) return { provider, count, state: 'failed', failure };
        if (active.has(provider) || count) return { provider, count, state: 'complete' };
        return previous.find(item => item.provider === provider) ?? { provider, count, state: 'complete' };
      });
    });
    return true;
  }
  function finish(controller: AbortController, interrupted = false) {
    if (!current(controller)) return;
    request.current = null;
    setSearching(false);
    if (interrupted) setStatuses(previous => previous.map(item =>
      item.state === 'searching' ? { ...item, state: 'interrupted' } : item));
  }
  function cancel() {
    request.current?.abort();
    request.current = null;
    setSearching(false);
    setStatuses(previous => previous.map(item => item.state === 'searching' ? { ...item, state: 'cancelled' } : item));
  }
  return { searching, statuses, current, begin, accept, finish, cancel, canRetry: !!continuation.current };
}

function providerStateLabel(item: ProviderSearchState) {
  if (item.state === 'searching') return 'Searching…';
  if (item.state === 'complete') return item.count ? item.count + (item.count === 1 ? ' result' : ' results') : 'Complete · no matches';
  if (item.state === 'cancelled') return 'Cancelled';
  if (item.state === 'interrupted') return 'Connection interrupted';
  const failure = item.failure;
  return failure?.kind === 'rate-limited' ? 'Rate limited' : failure?.kind === 'authentication' ? 'Authentication failed' :
    failure?.kind === 'queue-timeout' || failure?.deferred ? 'Busy' :
    failure?.kind === 'execution-timeout' ? 'Request timed out' :
    failure?.kind === 'overall-timeout' ? 'Operation timed out' : 'Unavailable';
}

export function ProviderSearchProgress({ statuses, searching, onRetry, locked = false }: {
  statuses: ProviderSearchState[]; searching: boolean; onRetry?: (provider: string) => void; locked?: boolean;
}) {
  if (!statuses.length) return searching ? <p role="status" className="text-sm text-muted">Starting search…</p> : null;
  return <section aria-label="Provider search progress" className="my-3 grid gap-1 rounded-lg border border-line p-3">
    <p role="status" className="m-0 text-sm font-medium">{statuses.filter(item => item.state !== 'searching').length} of {statuses.length} providers finished</p>
    <ul className="m-0 grid list-none gap-1 p-0">
      {statuses.map(item => <li key={item.provider} className="flex flex-wrap items-center justify-between gap-2 text-sm">
        <span>{providerNames[item.provider] ?? item.provider}</span>
        <span className={item.state === 'failed' || item.state === 'interrupted' ? 'text-warning' : 'text-muted'}>
          {providerStateLabel(item)}
          {item.failure?.retryAt && ' · Retry after ' + new Date(item.failure.retryAt).toLocaleTimeString()}
        </span>
        {onRetry && ['failed', 'cancelled', 'interrupted'].includes(item.state) &&
          <Button type="button" variant="secondary" disabled={locked || searching} onClick={() => onRetry(item.provider)}
            title="Retry this provider and keep the other results">Retry provider</Button>}
      </li>)}
    </ul>
    {searching && <p className="m-0 text-xs text-muted">Available results can be reviewed while other providers finish.</p>}
    {!searching && onRetry && statuses.some(item => ['failed', 'cancelled', 'interrupted'].includes(item.state)) &&
      <p className="m-0 text-xs text-muted">Retrying a provider keeps other results and updates their grouping.</p>}
  </section>;
}

export function MetadataResultCard({ candidate, providers = [candidate.provider], actions }: {
  candidate: MetadataCandidate; providers?: string[]; actions: ReactNode;
}) {
  const { metadata } = candidate;
  const details = metadata.providerDetails;
  const artwork = metadata.remoteCovers?.[0];
  const year = details?.startYear && details.endYear && details.startYear !== details.endYear
    ? `${details.startYear}–${details.endYear}` : details?.startYear ?? details?.endYear;
  const facts = [details?.format?.replaceAll('_', ' ').toLowerCase() ?? metadata.kind, year,
    metadata.status?.replaceAll('_', ' ').toLowerCase()].filter(Boolean).join(' · ');
  const aliases = metadata.alternateTitles?.filter(title => title !== metadata.title) ?? [];
  return <li className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-line p-3">
    <div className="flex min-w-0 flex-1 items-center gap-3">
      <ProviderCoverPreview source={artwork?.label ?? providerNames[candidate.provider] ?? candidate.provider} title={metadata.title} src={artwork?.thumbnail ?? details?.coverUrl ?? undefined} largeSrc={artwork?.large ?? details?.coverLargeUrl ?? undefined}
        className="h-21 w-14 shrink-0 rounded-md" />
      <div className="min-w-0 wrap-anywhere">
        <strong>{metadata.title}</strong>
        {!!aliases.length && <p className="m-0 line-clamp-2 text-sm text-muted">{aliases.join(' · ')}</p>}
        <p className="m-0 text-sm text-muted capitalize">{facts}</p>
        <p className="m-0 text-xs text-accent-readable">{providers.map(id => providerNames[id] ?? id).join(' · ')}</p>
      </div>
    </div>
    <div className="flex flex-wrap gap-2">{actions}</div>
  </li>;
}

export type ProviderIdentity = { provider: string; id: string };
export type ProviderLinkEdit = { provider: string; expected: string | null; id: string | null; review?: string };
export type ProviderReview = {
  metadata: Metadata; origins: ReviewOrigins; reference: string; coverSource?: string;
  covers?: Metadata['remoteCovers']; links: ProviderIdentity[];
};

export function metadataSourceKey(candidates: ProviderReference[], mode: 'single' | 'combined', combineLists: boolean) {
  return candidates.map(item => item.provider + '/' + (item.id ?? 'local')).join('+') +
    '/' + mode + '/' + String(mode === 'combined' && combineLists);
}

export function cachedGroupMetadata(group: { members: MetadataCandidate[]; preview?: MetadataGroupPreview }, revision?: string | null): Metadata | undefined {
  const lead = group.members[0];
  if (!lead) return undefined;
  const references = group.members.map(({ provider, id }) => ({ provider, id }));
  const mode = group.preview?.mode ?? 'single';
  const combineLists = group.preview?.combineLists ?? false;
  const preview = group.preview;
  return { ...(preview?.metadata ?? lead.metadata), providerUrl: lead.url ?? lead.metadata.providerUrl,
    sourceKey: metadataSourceKey(references, mode, combineLists), references,
    providerLinks: preview?.links ?? references.flatMap(item => item.id === null ? [] : [{ provider: item.provider, id: item.id }]),
    remoteCovers: preview?.covers, coverSource: preview?.coverSource ?? undefined,
    sourceLabel: mode === 'combined' && references.length > 1 ? 'Combined metadata' : providerNames[lead.provider] ?? lead.provider,
    cachedSuggestion: revision ? { revision, mode, combineLists, automaticOnly: preview?.automaticOnly ?? false } : undefined };
}

export async function prepareProviderReview(url: string, published: boolean, candidates: ProviderReference[],
  mode: 'single' | 'combined', combineLists: boolean, onSignedOut: () => void, ordered = false, cached?: CachedSuggestion, display = false, signal?: AbortSignal,
  extension?: { refreshCandidates: ProviderReference[]; priorReview?: string }) {
  const references = candidates.map(({ provider, id }) => ({ provider, id }));
  const lead = references[0];
  if (!lead) throw new Error('Choose a metadata source.');
  const response = await csrfFetch(url + '/metadata/compose?published=' + published + (display ? '&display=true' : ''), {
    method: 'POST', signal, headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ lead, candidates: references, mode, combineLists, ordered,
      suggestionRevision: cached?.revision, automaticOnly: cached?.automaticOnly, ...extension }),
  });
  if (response.status === 401) { onSignedOut(); return null; }
  if (!response.ok) {
    const error = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(error?.message ?? 'Could not prepare the metadata review.');
  }
  const result = await response.json() as ProviderReview;
  const sourceKey = metadataSourceKey(references, mode, combineLists);
  return { ...result, metadata: { ...result.metadata, sourceKey, coverSource: result.coverSource,
    remoteCovers: result.covers, references, providerLinks: result.links, cachedSuggestion: cached,
    sourceLabel: mode === 'combined' && candidates.length > 1 ? 'Combined metadata' : providerNames[lead.provider] ?? lead.provider } };
}

export async function readProviderValues(url: string, published: boolean, link: ProviderIdentity, onSignedOut: () => void,
  refresh = false, signal?: AbortSignal): Promise<ProviderReview | null> {
  const listing = `${url}/metadata/provider-values/${encodeURIComponent(link.provider)}/${encodeURIComponent(link.id)}`;
  const response = refresh
    ? await csrfFetch(`${listing}/refresh?published=${published}`, { method: 'POST', signal })
    : await fetch(`${listing}?published=${published}`, { signal });
  if (response.status === 401) { onSignedOut(); return null; }
  if (response.status === 204) return null;
  if (!response.ok) {
    const error = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(error?.message ?? (refresh ? 'Could not refresh provider metadata.' : 'Could not load cached provider metadata.'));
  }
  return await response.json() as ProviderReview;
}

export async function readCachedProviderValues(url: string, published: boolean, links: ProviderIdentity[],
  onSignedOut: () => void, signal: AbortSignal): Promise<Record<string, ProviderReview>> {
  const query = new URLSearchParams({ published: String(published) });
  for (const { provider, id } of links) query.append('link', `${provider}/${id}`);
  const response = await fetch(`${url}/metadata/provider-values?${query}`, { signal });
  if (response.status === 401) onSignedOut();
  return response.ok ? await response.json() : {};
}

export async function reviewProviderLinks(url: string, published: boolean, lead: MetadataCandidate, candidates: ProviderIdentity[], onSignedOut: () => void) {
  const response = await csrfFetch(`${url}/metadata/review-provider-links?published=${published}`, {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ lead: { provider: lead.provider, id: lead.id }, candidates }),
  });
  if (response.status === 401) { onSignedOut(); return null; }
  if (!response.ok) {
    const error = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(error?.message ?? 'Could not review the selected provider links.');
  }
  return await response.json() as ProviderReview;
}

export function useProviderArtwork(url: string, published: boolean, links: ProviderIdentity[],
  known: Metadata['remoteCovers'], onSignedOut: () => void, enabled: boolean) {
  const unresolved = JSON.stringify(enabled ? links.filter(link =>
    !known?.some(cover => cover.provider === link.provider && cover.id === link.id)) : []);
  const [loaded, setLoaded] = useState<{ key: string; covers: NonNullable<Metadata['remoteCovers']>; failed: boolean }>();
  useEffect(() => {
    const targets = JSON.parse(unresolved) as ProviderIdentity[];
    if (!targets.length) return;
    let disposed = false;
    const controller = new AbortController();
    void Promise.allSettled(targets.map(link => prepareProviderReview(url, published, [link], 'single', false, onSignedOut, false, undefined, true, controller.signal)))
      .then(results => {
        if (disposed) return;
        const covers = results.flatMap(result => result.status === 'fulfilled' ? result.value?.covers ?? [] : []);
        setLoaded({ key: unresolved, covers, failed: results.some(result => result.status === 'rejected') });
      });
    return () => { disposed = true; controller.abort(); };
  }, [url, published, unresolved, onSignedOut]);

  const result = loaded?.key === unresolved ? loaded : undefined;
  const covers = links.flatMap(link => {
    const cover = known?.find(cover => cover.provider === link.provider && cover.id === link.id) ??
      result?.covers.find(cover => cover.provider === link.provider && cover.id === link.id);
    return cover ? [cover] : [];
  });
  return { covers, loading: unresolved !== '[]' && !result, failed: !!result?.failed };
}
