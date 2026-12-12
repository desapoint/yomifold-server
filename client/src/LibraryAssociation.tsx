import type { ReactNode } from 'react';
import { getCsrfToken } from './api';
import { ROOTS_URL } from './library';
import { providerNames, type ProviderIdentity } from './MetadataSearch';
import { SeriesCover } from './SeriesCover';
import type { Metadata, ReviewedFile } from './SeriesInfo';

export type SavedSeriesMatch = {
  id: string; title: string; kind: 'manga' | 'doujin'; alternateTitles: string[]; providerLinks: ProviderIdentity[];
  rootId?: string; seriesKey?: string; hasCover?: boolean; evidence?: string; preferred?: boolean;
};
export type SavedSeriesPage = { total: number; items: SavedSeriesMatch[] };
export type ExistingSeriesConfirmation = {
  metadataId: string; reviewFiles: ReviewedFile[]; importRevision?: number; draftRevision?: string | null; selectLibraryWork: boolean;
  releaseBatch?: string;
};
export function librarySourceKey(match: SavedSeriesMatch) { return 'library/' + match.id; }
export function libraryMetadata(match: SavedSeriesMatch, saved?: Metadata): Metadata {
  return { ...(saved ?? { title: match.title, kind: match.kind, alternateTitle: null, alternateTitles: match.alternateTitles,
    summary: null, status: null, totalChapters: null, totalVolumes: null, providerDetails: null, tags: [] }),
    sourceKey: librarySourceKey(match), sourceLabel: 'Existing Library series', providerLinks: match.providerLinks,
    remoteCovers: [], cachedSuggestion: undefined };
}
export function libraryCover(match?: SavedSeriesMatch) {
  return match?.rootId && match.seriesKey && match.hasCover ? ROOTS_URL + '/' + match.rootId + '/series/' + match.seriesKey + '/cover' : undefined;
}

export async function attachExistingSeries(scope: { rootId: string; seriesKey: string; onSignedOut: () => void },
  confirmation: ExistingSeriesConfirmation) {
  const response = await fetch(ROOTS_URL + '/' + scope.rootId + '/series/' + scope.seriesKey + '/association/confirm-match', {
    method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
    body: JSON.stringify(confirmation),
  });
  if (response.status === 401) { scope.onSignedOut(); return false; }
  if (!response.ok) {
    const failure = await response.json().catch(() => null) as { message?: string } | null;
    throw new Error(failure?.message ?? 'Could not confirm the existing series match.');
  }
  return true;
}

export async function searchSavedSeries(search: string, provider: string, exact: boolean, offset: number, limit: number, onSignedOut: () => void, signal?: AbortSignal) {
  const params = new URLSearchParams({ publishedOnly: 'true', search: search.trim(), offset: String(offset), limit: String(limit), exact: String(exact) });
  if (provider) params.set('provider', provider);
  const response = await fetch('/api/file-associations/series?' + params, { signal });
  if (response.status === 401) { onSignedOut(); return null; }
  if (!response.ok) throw new Error('Could not search existing Library series. Try again before choosing external metadata.');
  return await response.json() as SavedSeriesPage;
}

// Shared result presentation for the file-association picker and metadata search.
export function SavedSeriesRows({ matches, actions, label = 'Saved series' }: {
  matches: SavedSeriesMatch[]; actions: (match: SavedSeriesMatch) => ReactNode; label?: string;
}) {
  return <ul aria-label={label} className="m-0 grid list-none gap-2 p-0" role="list">
    {matches.map(match => <li key={match.id} className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-line p-3">
      <div className="flex min-w-0 flex-1 items-center gap-3">
        {match.rootId && match.seriesKey && <SeriesCover rootId={match.rootId} seriesKey={match.seriesKey} available={!!match.hasCover}
          revision={match.id} className="h-16 w-11 shrink-0 rounded-md" />}
        <div className="min-w-0 wrap-anywhere">
          <strong className="block">{match.title}</strong>
          {!!match.alternateTitles.length && <p className="m-0 text-sm text-muted">{match.alternateTitles.join(' · ')}</p>}
          <p className="m-0 text-xs text-muted">{match.kind === 'doujin' ? 'Doujin' : 'Manga'} · {match.providerLinks.length
            ? match.providerLinks.map(link => (providerNames[link.provider] ?? link.provider) + ': ' + link.id).join(' · ') : 'Local metadata'}</p>
          {match.evidence && <p className="m-0 text-xs text-accent-readable">{match.preferred ? 'Suggested existing series · ' : ''}{match.evidence}</p>}
        </div>
      </div>
      <div className="flex flex-wrap gap-2">{actions(match)}</div>
    </li>)}
  </ul>;
}
