import { ArrowDown, ArrowUp, Save } from 'lucide-react';
import { useEffect, useState } from 'react';
import type { FormEvent } from 'react';
import { getCsrfToken } from './api';
import { GalleryMetadataDialog } from './ProviderReferenceDialogs';
import { Button, SectionHeader } from './ui';
import { Select } from './Select';

type Provider = { id: string; label: string; enabled: boolean; website: string; terms: string | null; linkOnly: boolean; links: string[] };
type Mode = "single" | "combined";
type Settings = { providers: Provider[]; mode: Mode; combineLists: boolean };
const labelFor: Record<string, string> = { anilist: "AniList", mangaupdates: "MangaUpdates", mangabaka: "MangaBaka", mangadex: "MangaDex", myanimelist: "MyAnimeList", kitsu: "Kitsu", animeplanet: "Anime-Planet", shikimori: "Shikimori", bookwalker: "BookWalker" };
const endpoint = '/api/metadata/providers';

export function MetadataProviderSettings({ onSignedOut }: { onSignedOut: () => void }) {
  const [providers, setProviders] = useState<Provider[]>();
  const [busy, setBusy] = useState(false);
  const [mode, setMode] = useState<Mode>('combined');
  const [combineLists, setCombineLists] = useState(false);
  const [dirty, setDirty] = useState(false);
  const [error, setError] = useState('');
  const [saved, setSaved] = useState(false);
  const [galleryOpen, setGalleryOpen] = useState(false);

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      const response = await fetch(endpoint, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const settings = await response.json() as Settings;
      if (!request.signal.aborted) {
        setProviders(settings.providers);
        setMode(settings.mode);
        setCombineLists(settings.combineLists);
      }
    }
    void load().catch(() => { if (!request.signal.aborted) setError('Could not load metadata providers.'); });
    return () => request.abort();
  }, [onSignedOut]);

  function update(next: Provider[]) {
    setProviders(next);
    setDirty(true);
    setSaved(false);
  }

  function reorder(index: number, nextIndex: number) {
    const provider = providers?.[index];
    const neighbor = providers?.[nextIndex];
    if (!providers || !provider || !neighbor) return;
    const next = [...providers];
    next[index] = neighbor;
    next[nextIndex] = provider;
    update(next);
  }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!providers || busy || !dirty) return;
    setBusy(true);
    setError('');
    setSaved(false);
    try {
      const response = await fetch(endpoint, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ providers: providers.map(({ id, enabled }) => ({ id, enabled })), mode, combineLists }),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const settings = await response.json() as Settings;
      setProviders(settings.providers);
      setMode(settings.mode);
      setCombineLists(settings.combineLists);
      setDirty(false);
      setSaved(true);
    } catch {
      setError('Could not save metadata providers.');
    } finally {
      setBusy(false);
    }
  }

  const main = providers?.find(provider => provider.enabled && !provider.linkOnly);
  return (
    <section className="surface grid content-start gap-4 p-4 sm:p-5" aria-labelledby="metadata-providers-heading">
      <SectionHeader id="metadata-providers-heading" title="Metadata Providers" />
      <p className="m-0 text-sm text-muted">The first enabled provider in the search order has priority.</p>
      {error && <p className="m-0 text-sm" role="alert">{error}</p>}
      {!providers && !error && <p className="m-0 text-sm text-muted" role="status">Loading metadata providers…</p>}
      {providers && <form className="grid gap-3" onSubmit={event => void save(event)}>
        <Select label="Default metadata mode" value={mode} disabled={busy}
          options={[{ value: 'combined', label: 'Combined' }, { value: 'single', label: 'Single source' }]}
          onChange={value => { setMode(value as Mode); update(providers); }} />
        <label className="flex min-h-12 cursor-pointer items-center gap-3 rounded-lg border border-line bg-inset px-3 py-2 hover:border-control">
          <input type="checkbox" className="size-4 shrink-0 accent-accent" checked={combineLists} disabled={busy} onChange={event => {
            setCombineLists(event.target.checked);
            update(providers);
          }} />
          <span>Combine tags, alternate titles, genres, and credits from matched sources</span>
        </label>
        <ol className="m-0 grid list-none gap-2 p-0 md:grid-cols-2" aria-label="Provider priority">
          {providers.map((provider, index) => (
            <li key={provider.id} className="flex min-w-0 flex-col items-start justify-between gap-3 rounded-xl border border-line bg-inset p-3">
              <div className="grid min-w-0 gap-1">
                <label className="flex min-h-8 items-center gap-2">
                  <input type="checkbox" className="size-4 shrink-0 accent-accent" checked={provider.enabled} disabled={busy} onChange={event =>
                    update(providers.map(value => value.id === provider.id ? { ...value, enabled: event.target.checked } : value))} />
                  <span>{provider.label}</span>
                </label>
                {main?.id === provider.id && <small className="text-muted">Main provider</small>}
                {provider.linkOnly && <small className="text-muted">Gallery URL lookup</small>}
                {provider.links.length > 0 && <small className="text-muted">Can link to {provider.links.map(id =>
                  labelFor[id] + (providers.some(option => option.id === id && option.enabled) ? '' : ' (ID only)')).join(', ')}</small>}
                <div className="flex flex-wrap gap-x-3 text-xs">
                  <a className="underline" href={provider.website} target="_blank" rel="noreferrer">{provider.label} website</a>
                  {provider.terms && <a className="underline" href={provider.terms} target="_blank" rel="noreferrer"
                    aria-label={`${provider.label} terms`}>Terms</a>}
                </div>
              </div>
              <div className="flex flex-wrap justify-end gap-1 self-end">
                {provider.id === 'e-hentai' && <Button variant="secondary" type="button"
                  disabled={busy || dirty || !provider.enabled} onClick={() => setGalleryOpen(true)}>Look up gallery</Button>}
                <Button variant="secondary" size="icon" type="button" icon={ArrowUp}
                  aria-label={`Move ${provider.label} up`} disabled={busy || index === 0} onClick={() => reorder(index, index - 1)} />
                <Button variant="secondary" size="icon" type="button" icon={ArrowDown}
                  aria-label={`Move ${provider.label} down`} disabled={busy || index === providers.length - 1} onClick={() => reorder(index, index + 1)} />
              </div>
            </li>
          ))}
        </ol>
        <div className="flex flex-wrap items-center gap-3">
          <Button type="submit" icon={Save} disabled={busy || !dirty}>{busy ? 'Saving…' : 'Save provider settings'}</Button>
          {saved && <span role="status" className="text-sm text-muted">Provider settings saved.</span>}
        </div>
      </form>}
      {galleryOpen && <GalleryMetadataDialog onClose={() => setGalleryOpen(false)} onSignedOut={onSignedOut} />}
    </section>
  );
}
