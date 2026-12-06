import { ExternalLink, Link2, Search } from 'lucide-react';
import { useEffect, useState } from 'react';
import type { FormEvent } from 'react';
import { getCsrfToken } from './api';
import { ROOTS_URL } from './library';
import { Button, Modal, SearchField } from './ui';

type Identity = { provider: string; id: string };
type Candidate = Identity & { metadata: { title: string }; url: string | null };
type LinkResult = { links: Identity[]; conflicts: Identity[] };
const names: Record<string, string> = {
  anilist: 'AniList', mangaupdates: 'MangaUpdates', mangabaka: 'MangaBaka', mangadex: 'MangaDex',
  myanimelist: 'MyAnimeList', kitsu: 'Kitsu', shikimori: 'Shikimori', animeplanet: 'Anime-Planet', bookwalker: 'BookWalker', novelupdates: 'Novel Updates', officialraw: 'Official original',
  officialenglish: 'Official English', amazon: 'Amazon', ebookjapan: 'eBookJapan', cdjapan: 'CDJapan',
};
const displayName = (id: string) => names[id] ?? id;

function listingUrl({ provider, id }: Identity) {
  if (URL.canParse(id)) {
    const destination = new URL(id);
    return destination.protocol === 'https:' && !destination.username && !destination.password ? destination.href : undefined;
  }
  const key = encodeURIComponent(id);
  switch (provider) {
    case 'anilist': return `https://anilist.co/manga/${key}`;
    case 'mangabaka': return `https://mangabaka.org/manga/${key}`;
    case 'mangadex': return `https://mangadex.org/title/${key}`;
    case 'mangaupdates': return `https://www.mangaupdates.com/series.html?id=${key}`;
    case 'myanimelist': return `https://myanimelist.net/manga/${key}`;
    case 'kitsu': return `https://kitsu.app/manga/${key}`;
    case 'animeplanet': return `https://www.anime-planet.com/manga/${key}`;
    case 'bookwalker': return id.startsWith('de') ? `https://bookwalker.jp/${key}/` : `https://bookwalker.jp/series/${key}/`;
    case 'novelupdates': return `https://www.novelupdates.com/series/${key}/`;
    case 'shikimori': return `https://shikimori.one/mangas/${key}`;
  }
}

export function SeriesProviderLinks({ rootId, seriesKey, title, onSignedOut, onClose, onChange }: {
  rootId: string; seriesKey: string; title: string; onSignedOut: () => void; onClose: () => void; onChange: () => void;
}) {
  const [links, setLinks] = useState<Identity[]>();
  const [query, setQuery] = useState(title);
  const [candidates, setCandidates] = useState<Candidate[]>();
  const [error, setError] = useState('');
  const [message, setMessage] = useState('');
  const [busy, setBusy] = useState(false);
  const url = `${ROOTS_URL}/${rootId}/series/${seriesKey}/provider-links`;

  useEffect(() => {
    const request = new AbortController();
    void fetch(url, { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error('Save series metadata before adding provider links.');
      const data = await response.json() as Identity[];
      if (!request.signal.aborted) setLinks(data);
    }).catch(error => { if (!request.signal.aborted) setError(String(error.message)); });
    return () => request.abort();
  }, [url, onSignedOut]);

  async function search(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy || !query.trim()) return;
    setBusy(true);
    setError('');
    setMessage('');
    setCandidates(undefined);
    try {
      const skipped = links?.map(link => link.provider).filter(provider => Object.hasOwn(names, provider)).join(',') ?? '';
      const response = await fetch('/api/metadata/providers/search?' + new URLSearchParams({ title: query.trim(), exclude: skipped }));
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error('Could not search metadata providers.');
      const result = await response.json() as { matches: (Omit<Candidate, 'id'> & { id: string | null })[]; failures: { provider: string }[] };
      setCandidates(result.matches.filter((match): match is Candidate => !!match.id));
      if (result.failures.length) setMessage('Unavailable providers · ' + result.failures.map(failure => displayName(failure.provider)).join(', '));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not search metadata providers.');
    } finally {
      setBusy(false);
    }
  }

  async function link(candidate: Candidate) {
    if (busy) return;
    setBusy(true);
    setError('');
    setMessage('');
    try {
      const response = await fetch(url, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ provider: candidate.provider, id: candidate.id }),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const detail = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(detail?.message ?? 'Could not save the provider link.');
      }
      const result = await response.json() as LinkResult;
      setLinks(result.links);
      setMessage(result.conflicts.length ? 'Other IDs were already assigned · ' +
        result.conflicts.map(conflict => `${displayName(conflict.provider)} ${conflict.id}`).join(', ') : 'Provider links saved.');
      onChange();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not save the provider link.');
    } finally {
      setBusy(false);
    }
  }

  const available = candidates?.filter(candidate => !links?.some(link => link.provider === candidate.provider));
  return <Modal title="Provider links" wide onClose={onClose}>
    {error && <p role="alert">{error}</p>}
    {message && <p role="status">{message}</p>}
    {!links && !error && <p role="status">Loading provider links…</p>}
    {links && <div className="grid gap-3">
      {links.length > 0 ? <ul aria-label="Linked provider IDs" className="m-0 grid list-none gap-2 p-0 sm:grid-cols-2">
        {links.map(linked => {
          const href = listingUrl(linked);
          const label = <span className="min-w-0 wrap-anywhere">
            <strong>{displayName(linked.provider)}</strong><span className="ms-2 text-xs text-muted">{linked.id}</span>
          </span>;
          const pill = 'flex min-h-11 min-w-0 items-center justify-between gap-2 rounded-full border border-line bg-inset px-4 py-2 text-sm';
          return <li key={linked.provider}>{href ? <a href={href} target="_blank" rel="noreferrer"
            className={pill + ' text-ink no-underline hover:border-accent hover:text-accent-readable'}>
            {label}<ExternalLink className="size-4 shrink-0" aria-hidden="true" />
          </a> : <span className={pill}>{label}</span>}</li>;
        })}
      </ul> : <p className="m-0 text-sm text-muted">This series has no provider links yet.</p>}
      <form onSubmit={event => void search(event)} className="flex flex-wrap items-end gap-2">
        <SearchField aria-label="Search provider titles" value={query} maxLength={300} className="min-w-48 flex-1"
          onChange={event => { setQuery(event.target.value); setCandidates(undefined); }} />
        <Button type="submit" icon={Search} disabled={busy || !query.trim()}>Search providers</Button>
      </form>
      {available && (available.length > 0 ? <ul aria-label="Provider candidates" className="m-0 grid list-none gap-2 p-0">
        {available.map(candidate => <li key={`${candidate.provider}/${candidate.id}`}
          className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-line p-2">
          <div className="min-w-0 wrap-anywhere"><strong>{candidate.metadata.title}</strong>
            <p className="m-0 text-sm text-muted">{displayName(candidate.provider)} · {candidate.id}</p>
          </div>
          <Button type="button" icon={Link2} disabled={busy} onClick={() => void link(candidate)}>Link this entry</Button>
        </li>)}
      </ul> : <p className="m-0 text-sm text-muted">No matches from unlinked providers.</p>)}
    </div>}
  </Modal>;
}
