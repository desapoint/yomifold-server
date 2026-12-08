import { getCsrfToken, metadataProviderRoutes } from './api';
import { Search } from 'lucide-react';
import { useEffect, useState } from 'react';
import type { FormEvent, ReactNode } from 'react';
import { Select } from './Select';
import { ProviderCoverPreview } from './SeriesCover';
import type { Metadata, ReviewOrigins } from './SeriesInfo';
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
export const providerNames: Record<string, string> = {
  anilist: 'AniList', mangaupdates: 'MangaUpdates', mangabaka: 'MangaBaka', mangadex: 'MangaDex',
  comicinfo: 'ComicInfo', myanimelist: 'MyAnimeList', kitsu: 'Kitsu', animeplanet: 'Anime-Planet',
  bookwalker: 'BookWalker', shikimori: 'Shikimori', manual: 'Manual', combined: 'Combined metadata',
};

export function ProviderSearchForm({ query, setQuery, busy, onSubmit, onSignedOut, excluded = '', fixedProvider, searchLabel }: {
  query: string; setQuery: (query: string) => void; busy: boolean; onSubmit: (provider: string, exact: boolean) => void;
  onSignedOut: () => void; excluded?: string; fixedProvider?: string; searchLabel?: string;
}) {
  const [options, setOptions] = useState<{ value: string; label: string }[]>([]);
  const [provider, setProvider] = useState('all');
  const [exact, setExact] = useState(false);
  useEffect(() => {
    if (fixedProvider) return;
    const request = new AbortController();
    void fetch(metadataProviderRoutes.settings, { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) return;
      const settings = await response.json() as { providers: { id: string; enabled: boolean; label: string; linkOnly: boolean }[] };
      if (!request.signal.aborted) setOptions(settings.providers.filter(item => item.enabled && !item.linkOnly &&
        !excluded.split(',').includes(item.id)).map(item => ({ value: item.id, label: item.label })));
    }).catch(() => {});
    return () => request.abort();
  }, [excluded, fixedProvider, onSignedOut]);

  const selected = fixedProvider ?? (options.some(option => option.value === provider) ? provider : 'all');
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!busy && query.trim()) onSubmit(selected === 'all' ? '' : selected, exact);
  }
  return <form className={`grid min-w-0 items-end gap-2 ${fixedProvider
    ? 'sm:grid-cols-[minmax(0,1fr)_auto]' : 'sm:grid-cols-[minmax(0,1fr)_13rem_auto]'}`} onSubmit={submit}>
    <SearchField aria-label="Metadata title or provider ID" placeholder="Title or provider ID" value={query} maxLength={300}
      onChange={event => setQuery(event.target.value)} />
    {!fixedProvider && <Select label="Metadata provider" hideLabel value={selected} onChange={setProvider} disabled={busy}
        options={[{ value: 'all', label: 'All available providers' }, ...options]} />}
    <Button icon={Search} type="submit" disabled={busy || !query.trim()}>{busy ? 'Searching…' : searchLabel ?? (fixedProvider ? 'Search' : 'Search providers')}</Button>
    <label className="flex items-center gap-2 text-sm text-muted sm:col-span-full">
      <input type="checkbox" checked={exact} disabled={busy} onChange={event => setExact(event.target.checked)} />
      Look up an exact ID
    </label>
  </form>;
}

export async function searchProviders(query: string, provider: string, scope: Record<string, string>, onSignedOut: () => void, exact = false, onProgress?: (result: MetadataSearchResults, pending: string[]) => void, signal?: AbortSignal) {
  const value = query.trim();
  const params = new URLSearchParams({ ...scope, title: value });
  if (provider) params.set('provider', provider);
  if (exact && !value.includes(':')) params.set('id', value);
  if (onProgress) params.set('stream', 'true');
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
        const snapshot = JSON.parse(line) as { result: MetadataSearchResults; pending: string[] };
        latest = snapshot.result;
        complete = snapshot.pending.length === 0;
        onProgress?.(latest, snapshot.pending);
      }
      if (done) break;
    }
    if (!latest || !complete || buffer.trim()) throw new Error('Metadata search ended before all providers finished. Partial results remain available.');
    return latest;
  } finally { await reader.cancel().catch(() => {}); reader.releaseLock(); }
}

export function providerSearchStatus(result: MetadataSearchResults, pending: string[]) {
  const name = (id: string) => providerNames[id] ?? id;
  return [
    pending.length ? 'Searching: ' + pending.map(name).join(', ') : '',
    ...result.failures.map(item => name(item.provider) + ': ' +
      (item.kind === 'rate-limited' ? 'rate limited' : item.kind === 'authentication' ? 'authentication failed' :
        item.kind === 'queue-timeout' || item.deferred ? 'busy' :
        item.kind?.includes('timeout') ? 'timed out' : 'unavailable') +
      (item.retryAt ? ' (retry after ' + new Date(item.retryAt).toLocaleTimeString() + ')' : '')),
  ].filter(Boolean).join(' · ');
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
  mode: 'single' | 'combined', combineLists: boolean, onSignedOut: () => void, ordered = false, cached?: CachedSuggestion, display = false, signal?: AbortSignal) {
  const references = candidates.map(({ provider, id }) => ({ provider, id }));
  const lead = references[0];
  if (!lead) throw new Error('Choose a metadata source.');
  const response = await fetch(url + '/metadata/compose?published=' + published + (display ? '&display=true' : ''), {
    method: 'POST', signal, headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
    body: JSON.stringify({ lead, candidates: references, mode, combineLists, ordered,
      suggestionRevision: cached?.revision, automaticOnly: cached?.automaticOnly }),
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
