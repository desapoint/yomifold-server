import { Search } from 'lucide-react';
import { useEffect, useState } from 'react';
import type { FormEvent } from 'react';
import { getCsrfToken } from './api';
import { Button, Modal, SearchField } from './ui';

type DialogProps = { onSignedOut: () => void; onClose: () => void };
type Gallery = { title: string; alternateTitle: string | null; category: string | null; tags: string[] };
export type MangaDexChapter = {
  id: string; volume: string | null; chapter: string | null; title: string | null; language: string | null; groups: string[]; pageCount: number | null;
};
export type MangaDexPage = { offset: number; limit: number; total: number; items: MangaDexChapter[] };
const providers = '/api/metadata/providers';

export function GalleryMetadataDialog({ onSignedOut, onClose }: DialogProps) {
  const [url, setUrl] = useState('');
  const [gallery, setGallery] = useState<Gallery>();
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);

  async function lookup(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy || !url.trim()) return;
    setBusy(true);
    setError('');
    setGallery(undefined);
    try {
      const response = await fetch(providers + '/e-hentai/gallery', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ url: url.trim() }),
      });
      if (response.status === 401) return onSignedOut();
      if (response.status === 404) throw new Error('The gallery is unavailable or E-Hentai is disabled.');
      if (!response.ok) {
        const responseError = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(responseError?.message ?? 'Could not look up the gallery.');
      }
      setGallery(await response.json() as Gallery);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not look up the gallery.');
    } finally {
      setBusy(false);
    }
  }

  return <Modal title="E-Hentai gallery lookup" onClose={onClose}>
    <form className="grid gap-3" onSubmit={event => void lookup(event)}>
      <label className="grid gap-1">
        <span>Public gallery URL</span>
        <input type="url" value={url} maxLength={240} required disabled={busy}
          onChange={event => { setUrl(event.target.value); setGallery(undefined); setError(''); }} />
      </label>
      <Button type="submit" icon={Search} disabled={busy || !url.trim()}>{busy ? 'Looking up…' : 'Look up gallery'}</Button>
    </form>
    {error && <p role="alert">{error}</p>}
    {gallery && <section className="mt-4 grid gap-2" aria-label="Gallery metadata">
      <strong className="wrap-anywhere">{gallery.title}</strong>
      {gallery.alternateTitle && <p className="m-0 text-sm text-muted">{gallery.alternateTitle}</p>}
      {gallery.category && <p className="m-0 text-sm text-muted">{gallery.category}</p>}
      {gallery.tags.length > 0 ? <label className="grid gap-1">
        <span>Gallery tags</span>
        <textarea className="min-h-28 w-full resize-y rounded-lg border border-control bg-inset px-3 py-2 font-mono text-sm leading-relaxed text-ink shadow-inner focus:border-accent focus:outline-none focus:ring-2 focus:ring-accent/30" rows={Math.max(3, Math.min(10, gallery.tags.length))} value={gallery.tags.join('\n')} readOnly
          onFocus={event => event.target.select()} />
        <small className="text-muted">Copy tags to the series metadata editor to review and save them.</small>
      </label> : <p className="m-0 text-sm text-muted">The gallery returned no tags.</p>}
    </section>}
  </Modal>;
}

function mangaDexId(input: string) {
  const uuid = /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i;
  const value = input.trim();
  if (uuid.test(value)) return value;
  try {
    const url = new URL(value);
    if (url.protocol !== 'https:' || !['mangadex.org', 'www.mangadex.org'].includes(url.hostname)) return null;
    const [, kind, id] = url.pathname.split('/');
    return kind === 'title' && id && uuid.test(id) ? id : null;
  } catch {
    return null;
  }
}

export function MangaDexReferenceDialog({ onSignedOut, onClose, linksUrl }: DialogProps & { linksUrl: string }) {
  const [title, setTitle] = useState('');
  const [language, setLanguage] = useState('');
  const [page, setPage] = useState<MangaDexPage>();
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    const request = new AbortController();
    void fetch(linksUrl, { signal: request.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) return;
      const links = await response.json() as { provider: string; id: string }[];
      const linked = links.find(link => link.provider === 'mangadex');
      if (linked && !request.signal.aborted) setTitle(value => value || linked.id);
    }).catch(() => {});
    return () => request.abort();
  }, [linksUrl, onSignedOut]);

  async function load(offset: number) {
    if (busy) return;
    const id = mangaDexId(title);
    if (!id) {
      setError('Enter a MangaDex title URL or title ID.');
      return;
    }
    setBusy(true);
    setError('');
    try {
      const query = new URLSearchParams({ offset: String(offset) });
      if (language.trim()) query.set('language', language.trim().toLowerCase());
      const response = await fetch(`${providers}/mangadex/${id}/chapters?${query}`);
      if (response.status === 401) return onSignedOut();
      if (response.status === 404) throw new Error('MangaDex did not find this title.');
      if (!response.ok) {
        const responseError = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(responseError?.message ?? 'Could not load chapters from MangaDex.');
      }
      setPage(await response.json() as MangaDexPage);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not load chapters from MangaDex.');
    } finally {
      setBusy(false);
    }
  }

  const next = page ? page.offset + page.limit : 0;
  return <Modal title="MangaDex chapter reference" wide onClose={onClose}>
    <p className="mt-0 text-sm text-muted">Use these listings to compare chapter and volume labels with your files.</p>
    <form className="grid gap-3" onSubmit={event => { event.preventDefault(); void load(0); }}>
      <SearchField aria-label="MangaDex title URL or ID" placeholder="MangaDex title URL or ID" value={title} maxLength={300}
        disabled={busy} onChange={event => { setTitle(event.target.value); setPage(undefined); setError(''); }} />
      <label className="grid gap-1">
        <span>Translation language</span>
        <input value={language} maxLength={12} pattern="[a-zA-Z-]{2,12}" placeholder="All languages or a code such as en"
          disabled={busy} onChange={event => { setLanguage(event.target.value); setPage(undefined); setError(''); }} />
      </label>
      <Button type="submit" icon={Search} disabled={busy || !title.trim()}>{busy ? 'Loading…' : 'Load chapters'}</Button>
    </form>
    {error && <p role="alert">{error}</p>}
    {page && <div className="mt-4 grid gap-3">
      {page.items.length ? <ul className="m-0 grid list-none gap-2 p-0" aria-label="MangaDex chapters">
        {page.items.map(chapter => <li key={chapter.id} className="rounded-lg border border-line p-2 text-sm wrap-anywhere">
          <strong>{[chapter.volume && `Vol. ${chapter.volume}`, chapter.chapter && `Ch. ${chapter.chapter}`].filter(Boolean).join(' · ')
            || 'Unnumbered chapter'}</strong>
          {chapter.title && <span> · {chapter.title}</span>}
          {(chapter.pageCount || [chapter.language, ...chapter.groups].some(Boolean)) &&
            <p className="m-0 text-xs text-muted">{[chapter.pageCount && `${chapter.pageCount} pages`, chapter.language, ...chapter.groups].filter(Boolean).join(' · ')}</p>}
        </li>)}
      </ul> : <p className="m-0 text-sm text-muted">MangaDex returned no chapters for this selection.</p>}
      <div className="flex flex-wrap items-center gap-2">
        <Button variant="secondary" disabled={busy || page.offset === 0}
          onClick={() => void load(Math.max(0, page.offset - page.limit))}>Previous page</Button>
        <Button variant="secondary" disabled={busy || next >= page.total || next + page.limit > 10000}
          onClick={() => void load(next)}>Next page</Button>
      </div>
    </div>}
  </Modal>;
}
