import { ExternalLink, Search, Trash2 } from 'lucide-react';
import { useEffect, useState } from 'react';
import { getCsrfToken } from './api';
import { ROOTS_URL } from './library';
import { ProviderLinkSearch } from './ProviderLinkSearch';
import { prepareProviderReview } from './MetadataSearch';
import type { ProviderLinkEdit } from './MetadataSearch';
import { Button, Modal } from './ui';

type Identity = { provider: string; id: string };
const names: Record<string, string> = {
  anilist: 'AniList', mangaupdates: 'MangaUpdates', mangabaka: 'MangaBaka', mangadex: 'MangaDex',
  myanimelist: 'MyAnimeList', kitsu: 'Kitsu', shikimori: 'Shikimori', animeplanet: 'Anime-Planet', bookwalker: 'BookWalker', novelupdates: 'Novel Updates', officialraw: 'Official original',
  officialenglish: 'Official English', amazon: 'Amazon', ebookjapan: 'eBookJapan', cdjapan: 'CDJapan',
};
const displayName = (id: string) => names[id] ?? id;

export function listingUrl({ provider, id }: Identity) {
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

export function SeriesProviderLinks({ rootId, seriesKey, title, onSignedOut, onClose, onChange, readOnly = false }: {
  rootId: string; seriesKey: string; title: string; onSignedOut: () => void; onClose: () => void; onChange?: () => void; readOnly?: boolean;
}) {
  const [links, setLinks] = useState<Identity[]>();
  const [searchOpen, setSearchOpen] = useState(false);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const url = `${ROOTS_URL}/${rootId}/series/${seriesKey}/provider-links`;

  useEffect(() => {
    const request = new AbortController();
    void fetch(url, { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error(readOnly ? 'Could not load provider links.' : 'Save series metadata before adding provider links.');
      const data = await response.json() as Identity[];
      if (!request.signal.aborted) setLinks(data);
    }).catch(error => { if (!request.signal.aborted) setError(String(error.message)); });
    return () => request.abort();
  }, [url, onSignedOut, readOnly]);

  async function applyEdits(edits: ProviderLinkEdit[]) {
    const response = await fetch(url, {
      method: 'PATCH', headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
      body: JSON.stringify({ edits }),
    });
    if (response.status === 401) return onSignedOut();
    if (!response.ok) {
      const detail = await response.json().catch(() => null) as { message?: string } | null;
      throw new Error(detail?.message ?? 'Could not save provider links.');
    }
    setLinks(await response.json() as Identity[]);
    onChange?.();
  }

  async function remove(link: Identity) {
    setBusy(true);
    setError('');
    try { await applyEdits([{ provider: link.provider, expected: link.id, id: null }]); }
    catch (reason) { setError(reason instanceof Error ? reason.message : 'Could not remove this provider link.'); }
    finally { setBusy(false); }
  }

  return <Modal title="Provider links" wide onClose={onClose}>
    {error && <p role="alert">{error}</p>}
    {!links && !error && <p role="status">Loading provider links…</p>}
    {links && <div className="grid gap-3">
      {links.length > 0 ? <ul aria-label="Linked provider IDs" className="m-0 grid list-none gap-2 p-0 sm:grid-cols-2">
        {links.map(linked => {
          const href = listingUrl(linked);
          const label = <span className="min-w-0 wrap-anywhere">
            <strong>{displayName(linked.provider)}</strong><span className="ms-2 text-xs text-muted">{linked.id}</span>
          </span>;
          const pill = 'flex min-h-11 min-w-0 items-center justify-between gap-2 rounded-full border border-line bg-inset px-4 py-2 text-sm';
          return <li key={linked.provider} className="flex min-w-0 items-center gap-1">{href ? <a href={href} target="_blank" rel="noreferrer"
            className={pill + ' flex-1 text-ink no-underline hover:border-accent hover:text-accent-readable'}>
            {label}<ExternalLink className="size-4 shrink-0" aria-hidden="true" />
          </a> : <span className={pill + ' flex-1'}>{label}</span>}
          {!readOnly && <Button variant="ghost" size="icon" icon={Trash2} disabled={busy}
            aria-label={`Remove ${displayName(linked.provider)} link`} onClick={() => void remove(linked)} />}
          </li>;
        })}
      </ul> : <p className="m-0 text-sm text-muted">This series has no provider links yet.</p>}
      {!readOnly && <Button variant="secondary" icon={Search} className="justify-self-start" onClick={() => setSearchOpen(true)}>Search providers</Button>}
      {!readOnly && searchOpen && <ProviderLinkSearch title={title} links={links} onSignedOut={onSignedOut} onClose={() => setSearchOpen(false)}
        prepare={candidate => prepareProviderReview(url.slice(0, -'/provider-links'.length), true,
          [candidate], 'single', false, onSignedOut)}
        onPick={async (_, review, selected) => {
          await applyEdits(selected.map(link => ({ ...link, expected: links.find(old => old.provider === link.provider)?.id ?? null, review: review.reference })));
        }} />}
    </div>}
  </Modal>;
}
