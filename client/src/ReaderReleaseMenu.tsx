import { Check, Layers } from 'lucide-react';
import { useEffect, useId, useLayoutEffect, useRef, useState } from 'react';
import { pageCountLabel, seriesReaderHref } from './library';
import type { ReaderReleaseContext } from './library';
import { releaseTagLabels } from './ReleaseTagsEditor';
import type { ReleaseTags } from './ReleaseTagsEditor';
import { FileCover } from './SeriesCover';
import { Button } from './ui';
import { currentWebLocation, navigate } from './navigation';

type Release = { contentId: string; fileId: string; relativePath: string; format: string; pageCount: number | null;
  hasCover: boolean; coverSeriesKey: string | null; tags: ReleaseTags };
type ReleaseList = { rootId: string; seriesKey: string; chapter: string | null; volume: string | null; items: Release[];
  layouts?: { id: string; name: string; pages: number }[] };

export function ReaderReleaseMenu({ url, source, contentId, manifest, preview, doNotTrack, context, page, positionUrl, revision, className, onSignedOut }: {
  url: string; source: string; contentId: string; preview: boolean; doNotTrack: boolean; context: ReaderReleaseContext; page: number; revision: number;
  manifest?: string; positionUrl?: string; className: string; onSignedOut: () => void;
}) {
  const query = new URLSearchParams(source);
  query.set('preview', String(preview));
  if (context.volume) query.set('volume', context.volume);
  if (context.chapter) query.set('chapter', context.chapter);
  const releasesUrl = url + '?' + query.toString();
  const [list, setList] = useState<ReleaseList>();
  const [open, setOpen] = useState(false);
  const [openingFile, setOpeningFile] = useState(false);
  const [error, setError] = useState('');
  const trigger = useRef<HTMLButtonElement>(null);
  const panel = useRef<HTMLDivElement>(null);
  const hoverOnly = useRef(false);
  const closeTimer = useRef<number>(undefined);
  const id = useId();

  useEffect(() => {
    const request = new AbortController();
    void (async () => {
      const response = await fetch(releasesUrl, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) return;
      const result = await response.json() as ReleaseList;
      if (!request.signal.aborted) setList(result);
    })().catch(() => {});
    return () => request.abort();
  }, [releasesUrl, revision, onSignedOut]);

  useEffect(() => () => window.clearTimeout(closeTimer.current), []);

  useLayoutEffect(() => {
    if (!open) return;
    function position() {
      const popup = panel.current;
      const anchor = trigger.current?.getBoundingClientRect();
      if (!popup || !anchor) return;
      const margin = 12;
      const width = Math.min(window.innerWidth - margin * 2, 384);
      popup.style.width = `${width}px`;
      popup.style.left = `${Math.max(margin, Math.min(anchor.right - width, window.innerWidth - width - margin))}px`;
      popup.style.top = `${anchor.bottom}px`;
      popup.style.maxHeight = `${window.innerHeight - anchor.bottom - margin}px`;
    }
    position();
    window.addEventListener('resize', position);
    return () => window.removeEventListener('resize', position);
  }, [open]);

  function dismissAfterHover() {
    window.clearTimeout(closeTimer.current);
    if (hoverOnly.current && !openingFile) {
      closeTimer.current = window.setTimeout(() => panel.current?.hidePopover(), 180);
    }
  }

  async function read(release: Release | null, layout?: string) {
    if (!list || openingFile || release?.contentId === contentId && !context.release) return;
    setOpeningFile(true);
    setError('');
    const activeLocation = currentWebLocation();
    const targetContent = release?.contentId ?? contentId;
    const target = new URLSearchParams({ root: list.rootId, series: list.seriesKey });
    const fileId = release?.fileId ?? new URLSearchParams(source).get('file') ?? undefined;
    if (fileId) target.set('file', fileId);
    try {
      const response = await fetch('/api/reader/' + targetContent + '?' + target);
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const book = await response.json() as { file: { id: string } };
      if (fileId && book.file.id !== fileId) throw new Error();
      let position = positionUrl ? undefined : { contentId, manifest, index: page };
      if (positionUrl && !doNotTrack && !preview) {
        const resolved = await fetch(positionUrl);
        if (resolved.status === 401) return onSignedOut();
        if (resolved.ok) position = await resolved.json() as NonNullable<typeof position>;
      }
      if (currentWebLocation() !== activeLocation) return;
      navigate(seriesReaderHref(targetContent, list.rootId, list.seriesKey, preview,
        { chapter: layout ? undefined : list.chapter ?? undefined, volume: layout ? undefined : list.volume, fileId, doNotTrack, release: layout,
          switchFrom: doNotTrack || preview ? undefined : position?.contentId, switchPage: position?.index, switchManifest: position?.manifest }));
    } catch {
      setError('This release could not be opened. The current file is still available.');
    } finally {
      setOpeningFile(false);
    }
  }

  if (!list || list.items.length < 2 && !list.layouts?.length) return null;

  return <>
    <Button icon={Layers} variant="ghost" className={className} ref={trigger} popoverTarget={id}
      aria-label="Switch release" title="Switch release" aria-expanded={open} aria-controls={id}
      onPointerEnter={event => {
        if (event.pointerType !== 'mouse') return;
        window.clearTimeout(closeTimer.current);
        if (panel.current?.matches(':popover-open')) return;
        hoverOnly.current = true;
        panel.current?.showPopover();
      }}
      onPointerLeave={dismissAfterHover}
      onClick={event => {
        if (!hoverOnly.current || !panel.current?.matches(':popover-open')) return;
        event.preventDefault();
        hoverOnly.current = false;
        window.clearTimeout(closeTimer.current);
        panel.current.querySelector<HTMLElement>('button:not(:disabled)')?.focus({ preventScroll: true });
      }} />
    <div ref={panel} id={id} popover="auto" role="group" aria-label="Available releases"
      onToggle={event => {
        setOpen(event.newState === 'open');
        if (event.newState === 'closed') hoverOnly.current = false;
      }}
      onPointerEnter={() => window.clearTimeout(closeTimer.current)} onPointerLeave={dismissAfterHover}
      className="fixed inset-auto m-0 overflow-auto overscroll-contain rounded-xl border border-control bg-elevated p-1.5 text-ink shadow-lg">
      {error && <p role="alert" className="m-0 p-2 text-sm text-danger">{error}</p>}
      <ul className="m-0 grid list-none gap-1 p-0" role="list">
        {list.layouts?.map(layout => <li key={layout.id}>
          <Button variant="ghost" align="start" className="w-full p-2 text-start" aria-current={layout.id === context.release ? 'true' : undefined}
            disabled={openingFile || layout.id === context.release} onClick={() => void read(null, layout.id)}>
            <span className="min-w-0 flex-1"><strong className="block truncate">{layout.name}</strong>
              <span className="block text-xs text-muted">Saved reading order · {pageCountLabel(layout.pages)}</span></span>
          </Button>
        </li>)}
        {list.items.map(release => {
          const current = release.contentId === contentId && !context.release;
          const filename = release.relativePath.split('/').at(-1) ?? release.relativePath;
          const details = [release.format.toUpperCase(), release.pageCount && pageCountLabel(release.pageCount)].filter(Boolean);
          const tags = releaseTagLabels(release.tags);
          return <li key={release.contentId} className={current ? 'rounded-md bg-nav-active' : undefined}>
            <Button variant="ghost" align="start" className="w-full min-w-0 gap-2 p-1.5 text-start text-ink"
              aria-current={current ? 'true' : undefined} title={filename} disabled={openingFile || current}
              onClick={() => void read(release)}>
              <FileCover rootId={list.rootId} fileId={release.fileId} available={release.hasCover} seriesCoverKey={release.coverSeriesKey}
                revision={release.contentId + ':' + revision} className="h-14 w-9 shrink-0 rounded" />
              <span className="min-w-0 flex-1">
                <strong className="block truncate">{filename}</strong>
                <span className="block truncate text-xs text-muted" title={tags.join(' · ')}>{[...details, ...tags].join(' · ')}</span>
              </span>
              {current && <Check className="size-4 shrink-0 text-accent-readable" aria-hidden="true" />}
            </Button>
          </li>;
        })}
      </ul>
    </div>
  </>;
}
