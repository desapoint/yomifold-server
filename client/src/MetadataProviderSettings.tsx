import { ArrowDown, ArrowUp, GripVertical, Save, Trash2 } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import type { FormEvent, PointerEvent } from 'react';
import { getCsrfToken, metadataProviderRoutes } from './api';
import { GalleryMetadataDialog } from './ProviderReferenceDialogs';
import { Button, SectionHeader } from './ui';
import { Select } from './Select';
import type { TitleOption } from './MetadataTitles';

type ProviderUsage = 'automatic' | 'manual' | 'disabled';
type Provider = { id: string; label: string; usage: ProviderUsage; website: string; terms: string | null; linkOnly: boolean; links: string[] };
type Mode = "single" | "combined";
type Settings = { providers: Provider[]; mode: Mode; combineLists: boolean; titleOrder: string[]; titleOptions: TitleOption[] };
const labelFor: Record<string, string> = { anilist: "AniList", mangaupdates: "MangaUpdates", mangabaka: "MangaBaka", mangadex: "MangaDex", myanimelist: "MyAnimeList", kitsu: "Kitsu", animeplanet: "Anime-Planet", shikimori: "Shikimori", bookwalker: "BookWalker" };
const usageOptions = [
  { value: 'automatic', label: 'Automatic' },
  { value: 'manual', label: 'Manual' },
  { value: 'disabled', label: 'Disabled' },
];
const endpoint = metadataProviderRoutes.settings;

export function MetadataProviderSettings({ onSignedOut }: { onSignedOut: () => void }) {
  const [providers, setProviders] = useState<Provider[]>();
  const [busy, setBusy] = useState(false);
  const [mode, setMode] = useState<Mode>('combined');
  const [combineLists, setCombineLists] = useState(false);
  const [titleOrder, setTitleOrder] = useState<string[]>([]);
  const [titleOptions, setTitleOptions] = useState<TitleOption[]>([]);
  const [dirty, setDirty] = useState(false);
  const [error, setError] = useState('');
  const [saved, setSaved] = useState(false);
  const [galleryOpen, setGalleryOpen] = useState(false);
  const priorities = useRef<HTMLOListElement>(null);
  const [drag, setDrag] = useState<{ index: number; pointer: number; slot: number | null }>();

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
        setTitleOrder(settings.titleOrder);
        setTitleOptions(settings.titleOptions);
      }
    }
    void load().catch(() => { if (!request.signal.aborted) setError('Could not load metadata providers.'); });
    return () => request.abort();
  }, [onSignedOut]);

  function update(next: Provider[]) {
    setProviders(next);
    markDirty();
  }

  function markDirty() {
    setDirty(true);
    setSaved(false);
  }

  function reorder(index: number, nextIndex: number) {
    const provider = providers?.[index];
    if (!providers || !provider || !providers[nextIndex] || index === nextIndex) return;
    const next = [...providers];
    next.splice(index, 1);
    next.splice(nextIndex, 0, provider);
    update(next);
  }

  function dropSlot({ clientX, clientY }: PointerEvent<HTMLButtonElement>) {
    const list = priorities.current;
    if (!list) return null;
    const { top, bottom, left, right } = list.getBoundingClientRect();
    if (clientX < left || clientX > right || clientY < top || clientY > bottom) return null;
    const rows = Array.from(list.children);
    const next = rows.findIndex(row => {
      const bounds = row.getBoundingClientRect();
      return clientY < bounds.top + bounds.height / 2;
    });
    return next < 0 ? rows.length : next;
  }

  function trackDrag(event: PointerEvent<HTMLButtonElement>) {
    if (drag?.pointer !== event.pointerId) return;
    const slot = dropSlot(event);
    if (drag.slot !== slot) setDrag({ ...drag, slot });
  }

  function completeDrag(event: PointerEvent<HTMLButtonElement>) {
    if (drag?.pointer !== event.pointerId) return;
    const slot = dropSlot(event);
    if (slot !== null) reorder(drag.index, slot > drag.index ? slot - 1 : slot);
    setDrag(undefined);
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
        body: JSON.stringify({ providers: providers.map(({ id, usage }) => ({ id, usage })), mode, combineLists, titleOrder }),
      });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const settings = await response.json() as Settings;
      setProviders(settings.providers);
      setMode(settings.mode);
      setCombineLists(settings.combineLists);
      setTitleOrder(settings.titleOrder);
      setTitleOptions(settings.titleOptions);
      setDirty(false);
      setSaved(true);
    } catch {
      setError('Could not save metadata providers.');
    } finally {
      setBusy(false);
    }
  }

  const placeholder = drag && drag.slot !== drag.index && drag.slot !== drag.index + 1 ? drag.slot : null;
  const main = providers?.find(provider => provider.usage !== 'disabled' && !provider.linkOnly);
  return (
    <section className="surface grid content-start gap-4 p-4 sm:p-5" aria-labelledby="metadata-providers-heading">
      <SectionHeader id="metadata-providers-heading" title="Metadata Providers" />
      <p className="m-0 text-sm text-muted">Providers run in the order shown. Automatic also allows background Import lookups. Manual runs when you search or refresh. Disabled keeps saved metadata and links.</p>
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
          <span>Automatically combine tags, alternate titles, genres, and credits from matched sources</span>
        </label>
        <fieldset className="m-0 grid min-w-0 gap-2 rounded-xl border border-line p-3">
          <legend className="px-1 text-sm font-semibold">Title preferences</legend>
          <p className="m-0 text-sm text-muted">Use the first available preference for the main title.</p>
          <ol aria-label="Title priority" className="m-0 grid list-decimal gap-1.5 ps-5">
            {titleOrder.map((value, index) => {
              const label = titleOptions.find(option => option.value === value)?.label ?? value;
              function move(offset: number) {
                const ordered = [...titleOrder];
                ordered.splice(index, 1);
                ordered.splice(index + offset, 0, value);
                setTitleOrder(ordered);
                markDirty();
              }
              return <li key={value} className="rounded-md border border-line bg-inset px-2.5 py-1.5">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <span>{label}</span>
                  <div className="flex gap-1.5">
                    <Button variant="secondary" size="icon" type="button" icon={ArrowUp} aria-label={`Move ${label} up`}
                      disabled={busy || index === 0} onClick={() => move(-1)} />
                    <Button variant="secondary" size="icon" type="button" icon={ArrowDown} aria-label={`Move ${label} down`}
                      disabled={busy || index === titleOrder.length - 1} onClick={() => move(1)} />
                    <Button variant="ghost" size="icon" type="button" icon={Trash2} aria-label={`Remove ${label} preference`}
                      disabled={busy || titleOrder.length <= 1} onClick={() => { setTitleOrder(titleOrder.filter(item => item !== value)); markDirty(); }} />
                  </div>
                </div>
              </li>;
            })}
          </ol>
          {titleOrder.length < titleOptions.length && <Select label="Add title preference" value="" placeholder="Add a language or title type" disabled={busy}
            options={titleOptions.filter(option => !titleOrder.includes(option.value))}
            onChange={value => { setTitleOrder([...titleOrder, value]); markDirty(); }} />}
        </fieldset>
        <ol ref={priorities} className="m-0 grid list-none gap-2 p-0" aria-label="Provider priority">
          {providers.map((provider, index) => (
            <li key={provider.id} className="relative grid min-w-0 grid-cols-[auto_minmax(0,1fr)] items-center gap-2 rounded-xl border border-line bg-inset p-3">
              <Button variant="ghost" size="icon" className="size-11 touch-none select-none enabled:cursor-grab enabled:active:cursor-grabbing"
                icon={GripVertical} tabIndex={-1} aria-label={`Drag ${provider.label} to reorder`} disabled={busy}
                title={`Drag ${provider.label} to reorder`}
                onPointerDown={event => {
                  if (busy || !event.isPrimary || event.button !== 0) return;
                  event.currentTarget.focus({ preventScroll: true });
                  event.currentTarget.setPointerCapture(event.pointerId);
                  setDrag({ index, pointer: event.pointerId, slot: null });
                }}
                onPointerMove={trackDrag} onPointerUp={completeDrag} onLostPointerCapture={() => setDrag(undefined)}
                onKeyDown={event => {
                  if (event.key !== 'Escape' || !drag) return;
                  if (event.currentTarget.hasPointerCapture(drag.pointer))
                    event.currentTarget.releasePointerCapture(drag.pointer);
                  setDrag(undefined);
                }} />
              {(placeholder === index || placeholder === providers.length && index === providers.length - 1) &&
                <span aria-hidden="true" data-drop-placeholder
                  className={`pointer-events-none absolute inset-x-2 z-10 flex items-center gap-2 text-xs font-semibold text-accent-readable
                    before:h-1 before:flex-1 before:rounded-full before:bg-accent after:h-1 after:flex-1 after:rounded-full after:bg-accent
                    ${placeholder === index ? '-top-1 -translate-y-1/2' : '-bottom-1 translate-y-1/2'}`}>
                  <span className="rounded-md border border-accent bg-elevated px-2 py-0.5">Drop here</span>
                </span>}
              <div className={`flex min-w-0 flex-wrap items-center justify-between gap-3 ${drag?.index === index ? 'opacity-55' : ''}`}>
                <div className="grid min-w-0 gap-1">
                  <h3 className="m-0 text-sm font-semibold">{provider.label}</h3>
                  {main?.id === provider.id && <small className="text-muted">Main provider</small>}
                  {provider.linkOnly && <small className="text-muted">Gallery URL lookup</small>}
                  {provider.links.length > 0 && <small className="text-muted">Can link to {provider.links.map(id =>
                    labelFor[id] + (providers.some(option => option.id === id && option.usage !== 'disabled') ? '' : ' (ID only)')).join(', ')}</small>}
                  <div className="flex flex-wrap gap-x-3 text-xs">
                    <a className="underline" href={provider.website} target="_blank" rel="noreferrer">{provider.label} website</a>
                    {provider.terms && <a className="underline" href={provider.terms} target="_blank" rel="noreferrer"
                      aria-label={`${provider.label} terms`}>Terms</a>}
                  </div>
                </div>
                <div className="flex flex-wrap items-center gap-2">
                  <div className="w-36">
                    <Select label={provider.label + ' usage'} hideLabel value={provider.usage} disabled={busy} options={usageOptions}
                      onChange={usage => update(providers.map(value => value.id === provider.id
                        ? { ...value, usage: usage as ProviderUsage } : value))} />
                  </div>
                  {provider.id === 'e-hentai' && <Button variant="secondary" type="button"
                    disabled={busy || dirty || provider.usage === 'disabled'} onClick={() => setGalleryOpen(true)}>Look up gallery</Button>}
                  <Button variant="secondary" size="icon" className="size-11" type="button" icon={ArrowUp}
                    aria-label={`Move ${provider.label} up`} disabled={busy || index === 0} onClick={() => reorder(index, index - 1)} />
                  <Button variant="secondary" size="icon" className="size-11" type="button" icon={ArrowDown}
                    aria-label={`Move ${provider.label} down`} disabled={busy || index === providers.length - 1} onClick={() => reorder(index, index + 1)} />
                </div>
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
