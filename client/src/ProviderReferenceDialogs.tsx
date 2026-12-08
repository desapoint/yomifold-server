import { Search } from 'lucide-react';
import { useState } from 'react';
import type { FormEvent } from 'react';
import { getCsrfToken, metadataProviderRoutes } from './api';
import { Button, Modal, SearchField } from './ui';

type DialogProps = { provider: { id: string; label: string }; onSignedOut: () => void; onClose: () => void };
type Gallery = { title: string; alternateTitle: string | null; category: string | null; tags: string[] };

export function GalleryMetadataDialog({ provider, onSignedOut, onClose }: DialogProps) {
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
      const response = await fetch(metadataProviderRoutes.gallery(provider.id), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ url: url.trim() }),
      });
      if (response.status === 401) return onSignedOut();
      if (response.status === 404) throw new Error(`The gallery is unavailable or ${provider.label} is disabled.`);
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

  return <Modal title={provider.label + ' gallery lookup'} onClose={onClose}>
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
