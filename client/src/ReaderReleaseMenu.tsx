import { Check, Layers } from 'lucide-react';
import { useEffect, useId, useLayoutEffect, useRef, useState } from 'react';
import { pageCountLabel, ROOTS_URL, seriesReaderHref } from './library';
import { csrfFetch } from './api';
import type { ReaderReleaseContext } from './library';
import { releaseTagLabels } from './ReleaseTagsEditor';
import type { ReleaseTags } from './ReleaseTagsEditor';
import { FileCover } from './SeriesCover';
import { Button, SegmentedControl } from './ui';
import { currentWebLocation, navigate } from './navigation';

type Release = { contentId: string; fileId: string; relativePath: string; format: string; pageCount: number | null;
  hasCover: boolean; coverSeriesKey: string | null; tags: ReleaseTags };
type ReleaseList = { rootId: string; seriesKey: string; chapter: string | null; volume: string | null; items: Release[];
  layouts?: { id: string; name: string; pages: number }[]; policy?: ReleasePolicy };
type FallbackMode = 'strict' | 'verified' | 'priority';
type ReleasePolicy = { releaseId: string | null; fallback?: FallbackMode; priority?: string[] };
type Position = { contentId: string; manifest: string; index: number };
type PendingSwitch = { id: string; name: string; status: 'exact' | 'equivalent' | 'unmatched'; label: string;
  node: string; position?: Position | null; canResume: boolean };
type SwitchScope = 'chapter' | 'session' | 'series';

export function ReaderReleaseMenu({ url, source, contentId, fileId, manifest, preview, doNotTrack, context, page, positionUrl, releaseReviewUrl, revision, className, onSignedOut }: {
  url: string; source: string; contentId: string; fileId: string; preview: boolean; doNotTrack: boolean; context: ReaderReleaseContext; page: number; revision: number;
  manifest?: string; positionUrl?: string; releaseReviewUrl?: string; className: string; onSignedOut: () => void;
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
  const [pending, setPending] = useState<PendingSwitch>();
  const [scope, setScope] = useState<SwitchScope>('session');
  const [fallback, setFallback] = useState<{ mode: FallbackMode; priority: string[] }>();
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

  async function read(release: Release) {
    if (!list || openingFile || release.contentId === contentId && !context.release) return;
    setOpeningFile(true);
    setError('');
    const activeLocation = currentWebLocation();
    const targetContent = release.contentId;
    const target = new URLSearchParams({ root: list.rootId, series: list.seriesKey });
    target.set('file', release.fileId);
    try {
      const response = await fetch('/api/reader/' + targetContent + '?' + target);
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const book = await response.json() as { file: { id: string } };
      if (book.file.id !== release.fileId) throw new Error();
      let position = positionUrl ? undefined : { contentId, manifest, index: page };
      if (positionUrl && !doNotTrack && !preview) {
        const resolved = await fetch(positionUrl);
        if (resolved.status === 401) return onSignedOut();
        if (resolved.ok) position = await resolved.json() as NonNullable<typeof position>;
      }
      if (currentWebLocation() !== activeLocation) return;
      navigate(seriesReaderHref(targetContent, list.rootId, list.seriesKey, preview,
        { chapter: list.chapter ?? undefined, volume: list.volume, fileId: release.fileId, doNotTrack, ignoreReleasePolicy: true,
          switchFrom: doNotTrack || preview ? undefined : position?.contentId, switchPage: position?.index, switchManifest: position?.manifest }));
    } catch {
      setError('This release could not be opened. The current file is still available.');
    } finally {
      setOpeningFile(false);
    }
  }

  async function reviewSwitch(id: string, name: string) {
    if (!list || openingFile) return;
    setPending(undefined);
    setError('');
    setOpeningFile(true);
    hoverOnly.current = false;
    try {
      let reviewUrl: URL;
      if (releaseReviewUrl) {
        reviewUrl = new URL(releaseReviewUrl, window.location.origin);
        reviewUrl.searchParams.set('target', id);
      } else {
        if (!manifest) throw new Error('Could not verify the current page.');
        const query = new URLSearchParams({ root: list.rootId, series: list.seriesKey, file: fileId, target: id,
          fromContent: contentId, fromManifest: manifest, fromPage: String(page) });
        if (context.release) query.set('release', context.release);
        if (context.node) query.set('node', context.node);
        if (context.chapter) query.set('chapter', context.chapter);
        if (context.volume) query.set('volume', context.volume);
        reviewUrl = new URL(`/api/reader/${contentId}/release-switch?${query}`, window.location.origin);
      }
      const response = await fetch(reviewUrl);
      if (response.status === 401) return onSignedOut();
      if (releaseReviewUrl && response.status === 404) throw new Error('Could not verify the current page.');
      if (releaseReviewUrl && response.status === 409) {
        const failure = await response.json().catch(() => null) as { mappingChanged?: boolean } | null;
        if (failure?.mappingChanged) throw new Error('The page mapping changed. Reopen the chapter and try again.');
      }
      if (!response.ok) throw new Error('The selected release is unavailable.');
      const details = await response.json() as Omit<PendingSwitch, 'id' | 'name'>;
      if (!panel.current?.matches(':popover-open')) return;
      setScope('session');
      setPending({ ...details, id, name });
    } catch (failure) { setError(failure instanceof Error ? failure.message : 'Could not check the selected release.'); }
    finally { setOpeningFile(false); }
  }

  async function savePreference(policy: ReleasePolicy) {
    if (!list) return false;
    const response = await csrfFetch(`${ROOTS_URL}/${list.rootId}/series/${list.seriesKey}/release-policy`, {
      method: 'PUT', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(policy),
    });
    if (response.status === 401) { onSignedOut(); return false; }
    if (!response.ok) throw new Error('Could not save the preferred release.');
    setList({ ...list, policy: { ...list.policy, ...policy } });
    return true;
  }

  async function changeRelease(mode: 'continue' | 'resume' | 'chapter' | 'beginning') {
    if (!list || !pending || openingFile) return;
    setOpeningFile(true);
    setError('');
    const current = currentWebLocation();
    try {
      if (scope === 'series' && !await savePreference({ releaseId: pending.id })) return;
      if (current !== currentWebLocation()) return;
      const position = mode === 'continue' ? pending.position : undefined;
      navigate(seriesReaderHref(contentId, list.rootId, list.seriesKey, false, {
        fileId, doNotTrack, release: pending.id, node: mode === 'beginning' ? undefined : pending.node,
        returnRelease: scope === 'chapter' && context.release && mode !== 'beginning' ? context.returnRelease ?? context.release : undefined,
        startRelease: mode === 'chapter' || mode === 'beginning',
        switchFrom: position?.contentId, switchManifest: position?.manifest, switchPage: position?.index,
      }));
      setPending(undefined);
    } catch (failure) { setError(failure instanceof Error ? failure.message : 'Could not switch releases.'); }
    finally { setOpeningFile(false); }
  }

  async function clearPreference() {
    setOpeningFile(true);
    setError('');
    try { await savePreference({ releaseId: null }); }
    catch (failure) { setError(failure instanceof Error ? failure.message : 'Could not clear the preferred release.'); }
    finally { setOpeningFile(false); }
  }

  async function applyFallback() {
    if (!fallback || !list?.policy?.releaseId) return;
    setOpeningFile(true);
    setError('');
    try {
      if (await savePreference({ releaseId: list.policy.releaseId, fallback: fallback.mode, priority: fallback.priority }))
        setFallback(undefined);
    } catch (failure) { setError(failure instanceof Error ? failure.message : 'Could not save the fallback policy.'); }
    finally { setOpeningFile(false); }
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
        if (event.newState === 'closed') { hoverOnly.current = false; setPending(undefined); setFallback(undefined); }
      }}
      onPointerEnter={() => window.clearTimeout(closeTimer.current)} onPointerLeave={dismissAfterHover}
      className="fixed inset-auto m-0 overflow-auto overscroll-contain rounded-xl border border-control bg-elevated p-1.5 text-ink shadow-lg">
      {error && <p role="alert" className="m-0 p-2 text-sm text-danger">{error}</p>}
      {pending && <section className="grid gap-2 p-2" aria-label="Review release switch">
        <strong>{pending.name}</strong>
        <p className="m-0 text-sm text-muted">{pending.status === 'exact' ? `Verified position in ${pending.label}.` :
          pending.status === 'equivalent' ? `Chapter match in ${pending.label}. Choose where to begin.` :
          'No verified match for this position. You can start the selected release from its beginning.'}</p>
        <SegmentedControl label="Use release for" value={scope} options={[
          { value: 'chapter', label: 'Current chapter', disabled: !context.release || !context.chapter || pending.status !== 'exact' },
          { value: 'session', label: 'This reading session' },
          { value: 'series', label: 'Preferred release for this series', disabled: doNotTrack },
        ]} onChange={setScope} disabled={openingFile} />
        <div className="action-row">
          {pending.position && <Button size="compact" disabled={openingFile} onClick={() => void changeRelease('continue')}>Continue at matched page</Button>}
          {pending.canResume && <Button variant="secondary" size="compact" disabled={openingFile} onClick={() => void changeRelease('resume')}>Saved position</Button>}
          {pending.status !== 'unmatched' && <Button variant="secondary" size="compact" disabled={openingFile} onClick={() => void changeRelease('chapter')}>Start matched chapter</Button>}
          {scope !== 'chapter' && <Button variant="secondary" size="compact" disabled={openingFile} onClick={() => void changeRelease('beginning')}>Start release from beginning</Button>}
          <Button variant="ghost" size="compact" disabled={openingFile} onClick={() => setPending(undefined)}>Cancel</Button>
        </div>
      </section>}
      <ul className="m-0 grid list-none gap-1 p-0" role="list">
        {list.layouts?.map(layout => <li key={layout.id}>
          <Button variant="ghost" align="start" className="w-full p-2 text-start" aria-current={layout.id === context.release ? 'true' : undefined}
            disabled={openingFile} onClick={() => void reviewSwitch(layout.id, layout.name)}>
            <span className="min-w-0 flex-1"><strong className="block truncate">{layout.name}</strong>
              <span className="block text-xs text-muted">Saved reading order · {pageCountLabel(layout.pages)}
                {list.policy?.releaseId === layout.id && ' · Preferred'}</span></span>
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
      {list.policy?.releaseId && !preview && !doNotTrack && <div className="grid gap-2 border-t border-line p-2">
        <div className="action-row">
          <Button variant="ghost" size="compact" disabled={openingFile} onClick={() => setFallback({ mode: list.policy?.fallback ?? 'strict',
            priority: (list.policy?.priority ?? []).filter(id => id !== list.policy?.releaseId && list.layouts?.some(layout => layout.id === id)) })}>
            Chapter fallback</Button>
          <Button variant="ghost" size="compact" disabled={openingFile} onClick={() => void clearPreference()}>Clear preferred release</Button>
        </div>
        {fallback && <section className="grid gap-2" aria-label="Chapter fallback">
          <SegmentedControl label="Fallback policy" value={fallback.mode} onChange={mode => setFallback({ ...fallback, mode })}
            options={[{ value: 'strict', label: 'Strict' }, { value: 'verified', label: 'Verified equivalent' },
              { value: 'priority', label: 'Release priority' }]} disabled={openingFile} />
          <p className="m-0 text-xs text-muted">Fallback requires a complete verified match for the chapter you open.</p>
          {fallback.mode === 'priority' && <>
            <ol className="m-0 grid gap-1 ps-5 text-sm">
              {fallback.priority.map((id, index) => <li key={id}>
                <div className="action-row"><span>{list.layouts?.find(layout => layout.id === id)?.name}</span>
                  <Button variant="ghost" size="compact" disabled={openingFile} onClick={() => setFallback({ ...fallback,
                    priority: fallback.priority.filter(value => value !== id) })}>Remove</Button></div>
                <span className="sr-only">Priority {index + 1}</span>
              </li>)}
            </ol>
            <div className="action-row">
              {list.layouts?.filter(layout => layout.id !== list.policy?.releaseId && !fallback.priority.includes(layout.id))
                .map(layout => <Button variant="secondary" size="compact" key={layout.id} disabled={openingFile || fallback.priority.length >= 20}
                  onClick={() => setFallback({ ...fallback, priority: [...fallback.priority, layout.id] })}>Add {layout.name}</Button>)}
            </div>
          </>}
          <div className="action-row">
            <Button size="compact" disabled={openingFile} onClick={() => void applyFallback()}>Save fallback</Button>
            <Button variant="ghost" size="compact" disabled={openingFile} onClick={() => setFallback(undefined)}>Cancel</Button>
          </div>
        </section>}
      </div>}
    </div>
  </>;
}
