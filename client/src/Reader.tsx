import { ArrowLeft, BookOpen, Eye, EyeOff, Info, Settings2 } from 'lucide-react';
import { useCallback, useEffect, useEffectEvent, useLayoutEffect, useReducer, useRef, useState } from 'react';
import { csrfFetch } from './api';
import { formatSize, pageCountLabel, ROOTS_URL, seriesReaderHref } from './library';
import type { ReaderReleaseContext } from './library';
import { ReaderCanvas } from './ReaderCanvas';
import { ReaderScroll } from './ReaderScroll';
import type { ReaderPageSize, ScrollPosition, ScrollRelease, ScrollTarget } from './ReaderScroll';
import { putReaderPreferences, readBrowserReaderSettings, ReaderPreferenceFields, readerProfileChoices, readerProfileUrl,
  resolveReaderPreferences, useReaderSettingsWrites } from './ReaderPreferences';
import type { ProfileConfiguration, ReaderPreferences, ReaderProfileChoice, ReaderSettings } from './ReaderPreferences';
import { ReaderReleaseMenu } from './ReaderReleaseMenu';
import { EditReleaseTags } from './ReleaseTagsEditor';
import { ReaderPagination } from './ReaderPagination';
import { ReaderFinishFrame, ReaderFinishTile, ReaderLoadingCard } from './ReaderFinishTile';
import type { Continuation, ReaderEnding } from './ReaderFinishTile';
import { SeriesMetadataDialog } from './SeriesInfo';
import { Select } from './Select';
import { useToast } from './Toast';
import type { Metadata } from './SeriesInfo';
import { ActionLink, Button, Modal } from './ui';
import { useReaderGestures } from './useReaderGestures';
import { currentWebLocation, navigate, replaceReaderLocation } from './navigation';

type ReadingPosition = { pageIndex: number; scrollOffset?: number };
type Progress = ReadingPosition & { revision: number; completed: boolean };
type Mapping = { id: string; revision: string; label: string; endpoint: string; query: string; chapter?: string | null;
  volume?: string | null; release?: string | null; node?: string | null; canFinishFromResume?: boolean; reviewedWhole?: boolean };
type Book = { title: string; pageCount: number; pageRevision: number; progress: Progress;
  initialPage?: { index: number; mediaType: string; bytes: string } | null;
  mapping?: Mapping | null; mappingFallback?: boolean; preferredReleaseUnavailable?: boolean;
  fallbackRelease?: string | null; fallbackReturnRelease?: string | null;
  manifestFingerprint?: string;
  pageSizes: ReaderPageSize[];
  continuity?: { resume: ReadingPosition | null; chapterEntryPage?: number; discoveryPending?: boolean;
    chapters: { chapter: string; volume: string; firstPage: number; lastPage: number }[] } | null;
  canSaveProfile: boolean;
  preferences: ReaderPreferences;
  series: { title: string | null; releaseTitle: string | null; volume: string | null; chapters: string[]; metadata: Metadata | null; volumeArchive: boolean } | null;
  file: { id: string; rootId: string; seriesKey: string; relativePath: string; rootPath: string; format: string; size: number; modifiedAt: string; sha256: string };
};
type Update = ReadingPosition & { updateId: string; baseRevision: number; completed?: boolean; finishBoundary?: boolean };
type ReaderRelease = {
  id: string; contentId: string; book: Book; query: string; context: ReaderReleaseContext; href: string;
  ending: ReaderEnding | null; endingFailed: boolean; followingFailed: boolean;
  endingPrefetchFinished?: boolean;
  chapterEntryPage?: number;
  progress: Progress; qualified: ReadingPosition | null; conflict: Progress | null; retry: Update | null;
  saving: boolean; finishing: boolean; finishWanted: boolean; serial: Promise<void>;
};

function readerRelease(contentId: string, book: Book, query: URLSearchParams, context: ReaderReleaseContext, href: string): ReaderRelease {
  const mapping = book.mapping;
  return {
    id: mapping?.id ?? contentId, contentId, book, query: query.toString(), href,
    context: mapping?.reviewedWhole ? { ...context, whole: true } : mapping ? { chapter: mapping.chapter ?? undefined, volume: mapping.volume, release: mapping.release, node: mapping.node,
      returnRelease: context.returnRelease ?? book.fallbackReturnRelease ?? undefined, ignoreReleasePolicy: context.ignoreReleasePolicy }
      : book.mappingFallback ? { whole: true } : context,
    ending: null, endingFailed: false, followingFailed: false,
    progress: book.progress, qualified: null, conflict: null, retry: null,
    saving: false, finishing: false, finishWanted: false, serial: Promise.resolve(),
  };
}

function releaseHeading(book: Book) {
  const { series } = book;
  if (book.mapping && !book.mapping.reviewedWhole) return [series?.title, book.mapping.label].filter(Boolean).join(' · ');
  const title = series?.releaseTitle ?? series?.title ?? book.title;
  const chapters = series && chapterLabel(series.chapters);
  return [title, series?.volume && `Vol. ${series.volume}`, chapters && `Ch. ${chapters}`].filter(Boolean).join(' · ');
}

function applyMappingQuery(query: URLSearchParams, context: ReaderReleaseContext) {
  if (context.whole) {
    if (context.fallbackWindow) query.set('fallbackWindow', context.fallbackWindow);
    return;
  }
  if (context.chapter) {
    query.set('bounded', 'true');
    query.set('chapter', context.chapter);
  }
  if (context.volume) query.set('volume', context.volume);
  if (context.release) query.set('release', context.release);
  if (context.node) query.set('node', context.node);
  if (context.startRelease) query.set('startRelease', 'true');
}

function continuationContext(next: Continuation, doNotTrack: boolean, ignoreReleasePolicy?: boolean) {
  return { fileId: next.fileId || undefined, volume: next.volume, chapter: next.chapter ?? undefined,
    release: next.release, node: next.node, doNotTrack, ignoreReleasePolicy,
    switchFrom: next.position?.contentId, switchManifest: next.position?.manifest, switchPage: next.position?.index };
}

function sameContinuation(current: ReaderRelease, next: Continuation) {
  return current.contentId === next.contentId && (current.context.release ?? null) === (next.release ?? null) &&
    (current.context.node ?? null) === (next.node ?? null) && (current.context.chapter ?? null) === next.chapter;
}

function readerEndpoint(current: ReaderRelease, path: string) {
  const mapping = current.book.mapping;
  const query = mapping?.query ?? (current.query ? '?' + current.query : '');
  return (mapping?.endpoint ?? '/api/reader/' + current.contentId) + '/' + path + query +
    (mapping && path === 'ending' && current.context.returnRelease ? '&returnRelease=' + encodeURIComponent(current.context.returnRelease) : '');
}

function readerPageUrl(current: ReaderRelease, page: number) {
  return current.book.mapping ? readerEndpoint(current, 'pages/' + page)
    : `/api/reader/${current.contentId}/pages/${page}?revision=${current.book.pageRevision}`;
}

const headerButton = 'size-11 shrink-0 px-0 py-0';
const endingPrefetchDelayMs = 100;

function chosenProfile(preferences: ReaderPreferences): ReaderProfileChoice {
  return preferences.series ? 'custom' : preferences.profile ?? 'automatic';
}

function pageRange(page: number, count: number, layout: ReaderSettings['layout']) {
  if (layout === 'single' || page === 0) return [page, page] as const;
  const first = page - (page + 1) % 2;
  return [first, Math.min(first + 1, count - 1)] as const;
}

function chapterLabel(chapters: string[]) {
  if (chapters.length < 2) return chapters[0];
  const first = Number(chapters[0]);
  if (Number.isInteger(first) && chapters.every((chapter, index) => chapter === String(first + index))) {
    return chapters[0] + '–' + chapters.at(-1);
  }
  return chapters.slice(0, 3).join(', ') + (chapters.length > 3 ? ` (+${chapters.length - 3})` : '');
}

function updateId() {
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  bytes[6] = (bytes[6]! & 15) | 64;
  bytes[8] = (bytes[8]! & 63) | 128;
  const hex = Array.from(bytes, byte => byte.toString(16).padStart(2, '0')).join('');
  return [hex.slice(0, 8), hex.slice(8, 12), hex.slice(12, 16), hex.slice(16, 20), hex.slice(20)].join('-');
}

export function Reader({ contentId, back, backLabel, onSignedOut, fileId, rootId, seriesKey, intake, doNotTrack, resumeEnding, releaseContext, switchFrom, switchPage, switchManifest }: {
  contentId: string; back: string; backLabel: string; onSignedOut: () => void; fileId?: string; rootId?: string; seriesKey?: string;
  intake: boolean; doNotTrack: boolean; resumeEnding: boolean; releaseContext: ReaderReleaseContext; switchFrom?: string; switchPage?: string; switchManifest?: string;
}) {
  const initialUrl = '/api/reader/' + contentId;
  const source = new URLSearchParams();
  if (!doNotTrack && !intake && !resumeEnding) source.set('includeInitialPage', 'true');
  if (fileId) source.set('file', fileId);
  if (rootId) source.set('root', rootId);
  if (seriesKey) source.set('series', seriesKey);
  if (intake) source.set('preview', 'true');
  else applyMappingQuery(source, releaseContext);
  if (rootId && seriesKey && !intake && !doNotTrack && !releaseContext.whole && !releaseContext.ignoreReleasePolicy)
    source.set('useReleasePreference', 'true');
  if (!doNotTrack && !intake && !releaseContext.whole) {
    source.set('continuity', 'true');
    source.set('deferDiscovery', 'true');
    if (switchFrom && /^[a-f0-9]{32}$/i.test(switchFrom) && switchPage && /^\d{1,4}$/.test(switchPage)) {
      source.set('fromContent', switchFrom);
      source.set('fromPage', switchPage);
      if (switchManifest && /^[a-f0-9]{64}$/i.test(switchManifest)) source.set('fromManifest', switchManifest);
    }
  }
  const bookUrl = source.size ? initialUrl + '?' + source.toString() : initialUrl;
  const [releaseRevision, setReleaseRevision] = useState(0);
  const [releases, setReleases] = useState<ReaderRelease[]>([]);
  const [visibleRelease, setVisibleRelease] = useState(contentId);
  const [initialImage, setInitialImage] = useState<{ release: string; index: number; url: string } | null>(null);
  const [, redraw] = useReducer(value => value + 1, 0);
  const release = releases.find(item => item.id === visibleRelease);
  const book = release?.book;
  const url = '/api/reader/' + (release?.contentId ?? contentId);
  const requests = useRef(new Map<string, AbortController>());
  const fallingBack = useRef(false);
  const initialHref = useRef(currentWebLocation());
  const [{ page, forward }, setNavigation] = useState({ page: 0, forward: false });
  const [scrollTarget, setScrollTarget] = useState<ScrollTarget>({ page: 0, offset: 0 });
  const scrollPosition = useRef<ScrollPosition>({ page: 0, offset: 0 });
  const [settled, setSettled] = useState<{ view: string | null; readable: boolean } | null>(null);
  const [atEnding, setAtEnding] = useState(false);
  const [autoContinue, setAutoContinue] = useState(false);
  const ending = release?.ending ?? null;
  const endingFailed = release?.endingFailed ?? false;
  const [showControls, setShowControls] = useState(true);
  const [dialog, setDialog] = useState<'settings' | 'series' | 'file' | null>(null);
  const [readerSettings, setReaderSettings] = useState(readBrowserReaderSettings);
  const [profileChoice, setProfileChoice] = useState<ReaderProfileChoice>('automatic');
  const [selectingProfile, setSelectingProfile] = useState(false);
  const { writing: writingSettings, enqueue } = useReaderSettingsWrites();
  const notify = useToast();
  const { fit, layout, direction, zoneWidth, mode } = readerSettings;
  const paged = mode === 'paged';
  const continuous = !paged && !!readerSettings.continuousReleases;
  const [first, last] = pageRange(page, book?.pageCount ?? 1, paged ? layout : 'single');
  const view = book ? paged ? atEnding ? 'ending' : `${first}:${last}` : continuous ? `infinite-${mode}` : mode : null;
  const pageStatus = settled && settled.view === view ? settled.readable ? 'ready' : 'error' : 'loading';
  const { viewport, canvas, zoom, changeZoom, resetZoom, mouseDrag, suppressClick } = useReaderGestures(
    view, mode === 'horizontal', direction === 'rtl', !atEnding, continuous);
  const previousPage = useRef<{ page: number; view: string } | null>(null);
  const [bookError, setBookError] = useState('');
  const progress = release?.progress ?? { pageIndex: 0, revision: 0, completed: false };
  const conflict = release?.conflict ?? null;
  const failed = !!release?.retry;
  const saving = !!release?.saving;
  const active = useRef(true);
  const visibilityButton = useRef<HTMLButtonElement>(null);
  const restoreControlsFocus = useRef(false);
  const series = book?.series;
  const activeChapter = book?.continuity?.chapters.find(chapter => page >= chapter.firstPage && page <= chapter.lastPage);
  const activeReleaseContext = activeChapter ? { volume: activeChapter.volume, chapter: activeChapter.chapter }
    : release?.context ?? releaseContext;
  const seriesCover = book && `${ROOTS_URL}/${book.file.rootId}/series/${book.file.seriesKey}/cover`;
  const heading = book ? releaseHeading(book) : 'Reader';
  const controlDirection = mode === 'vertical' ? 'ltr' : direction;
  const forwardOnLeft = controlDirection === 'rtl';
  const atEnd = !!book && last + 1 === book.pageCount;
  const endingPrefetchFinished = release?.endingPrefetchFinished ?? false;
  const nearStandaloneEnding = !!book && !intake && !continuous && !book.mapping && !book.mappingFallback &&
    series?.chapters.length === 1 && !series.volumeArchive && pageStatus === 'ready' && last + 2 === book.pageCount;
  const continuation = ending?.next;
  const nextLabel = atEnding && continuation
    ? ending?.gap ? 'Skip gap' : continuation.volumeArchive ? 'Next volume'
      : continuation.release && !continuation.chapter ? 'Next section' : 'Next chapter'
    : atEnd ? 'Finish release' : 'Next page';
  const nextHref = continuation && seriesReaderHref(continuation.contentId, continuation.rootId, continuation.seriesKey, intake,
    continuationContext(continuation, doNotTrack, release?.context.ignoreReleasePolicy));
  const nextBlocked = !!release?.finishing || saving && atEnding || !!conflict || failed;
  const skipTile = !continuous && atEnding && readerSettings.hideFinishTile && autoContinue && nextHref && !ending?.gap && !failed && !conflict;

  useEffect(() => {
    if (skipTile && nextHref && (progress.completed || doNotTrack) && !nextBlocked && !dialog) navigate(nextHref);
  }, [dialog, doNotTrack, nextBlocked, nextHref, progress.completed, skipTile]);

  useLayoutEffect(() => setSettled(null), [view]);
  useLayoutEffect(() => {
    if (atEnding && !continuous) viewport.current?.querySelector<HTMLElement>('[aria-label="End of release"]')?.focus({ preventScroll: true });
  }, [atEnding, continuous, viewport]);
  useLayoutEffect(() => {
    const previous = previousPage.current;
    previousPage.current = view === null ? null : { page, view };
    if (view !== null && previous && previous.page !== page && previous.view !== view) resetZoom(100);
  }, [page, view, resetZoom]);

  useEffect(() => {
    if (restoreControlsFocus.current) {
      visibilityButton.current?.focus({ preventScroll: true });
      restoreControlsFocus.current = false;
    }
  }, [showControls]);

  function toggleControls() {
    restoreControlsFocus.current = true;
    setShowControls(value => !value);
  }

  function jumpTo(target: ScrollTarget, id = visibleRelease) {
    setScrollTarget({ ...target, release: id });
  }

  function applyReaderSettings(settings: ReaderSettings) {
    if (settings.layout !== layout || settings.mode !== mode) setNavigation(current => ({ ...current, forward: false }));
    if (settings.mode !== 'paged' && (settings.mode !== mode || !!settings.continuousReleases !== continuous)) {
      const saved = release?.qualified ?? progress;
      const resume = saved.pageIndex === page && page > 0;
      const offset = saved.pageIndex === page ? saved.scrollOffset ?? 0 : 0;
      jumpTo(atEnding && book ? { page: book.pageCount, offset: 0, resume: true }
        : { page, offset: paged ? offset : scrollPosition.current.offset, resume });
    }
    setReaderSettings(settings);
  }

  useEffect(() => {
    const request = new AbortController();
    let initialImageUrl: string | undefined;
    active.current = true;

    async function open() {
      const response = await fetch(bookUrl, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const body = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(body?.message ?? 'Could not open this file.');
      }
      const { initialPage, ...details } = await response.json() as Book;
      if (request.signal.aborted) return;
      const opened = readerRelease(contentId, details, source, releaseContext, initialHref.current);
      if (initialPage) {
        const decoded = atob(initialPage.bytes);
        const bytes = new Uint8Array(decoded.length);
        for (let index = 0; index < bytes.length; index++) bytes[index] = decoded.charCodeAt(index);
        initialImageUrl = URL.createObjectURL(new Blob([bytes], { type: initialPage.mediaType }));
        setInitialImage({ release: opened.id, index: initialPage.index, url: initialImageUrl });
      } else setInitialImage(null);
      setVisibleRelease(opened.id);
      setProfileChoice(chosenProfile(details.preferences));
      setReaderSettings(resolveReaderPreferences(details.preferences));
      const reopenEnding = resumeEnding && !details.mappingFallback && (!details.mapping || details.progress.completed);
      const synced = doNotTrack || reopenEnding ? null : details.continuity?.resume;
      const chapterEntryPage = doNotTrack || reopenEnding ? undefined : details.continuity?.chapterEntryPage;
      if (!doNotTrack) {
        const savedPage = synced?.pageIndex ?? chapterEntryPage ?? details.progress.pageIndex;
        const page = reopenEnding ? details.pageCount - 1 : Math.min(savedPage, details.pageCount - 1);
        const savedOffset = synced ? synced.scrollOffset : chapterEntryPage === undefined ? details.progress.scrollOffset : 0;
        setNavigation({ page, forward: false });
        setScrollTarget({ release: opened.id, page: reopenEnding ? details.pageCount : page,
          offset: reopenEnding ? 0 : savedOffset ?? 0, resume: true });
        if (reopenEnding) setAtEnding(true);
      }
      opened.chapterEntryPage = chapterEntryPage;
      if (synced) opened.qualified = synced;
      setReleases([opened]);
    }

    void open().catch(error => {
      if (!request.signal.aborted) setBookError(error instanceof Error ? error.message : 'Could not open this file.');
    });
    const pending = requests.current;
    return () => {
      active.current = false;
      request.abort();
      if (initialImageUrl) URL.revokeObjectURL(initialImageUrl);
      for (const controller of pending.values()) controller.abort();
      pending.clear();
    };
  }, [bookUrl, contentId, onSignedOut, doNotTrack, resumeEnding]); // The route mount owns the initial release context.

  useEffect(() => {
    if (initialImage && (atEnding || page !== initialImage.index || visibleRelease !== initialImage.release)) {
      URL.revokeObjectURL(initialImage.url);
      setInitialImage(null);
    }
  }, [initialImage, page, visibleRelease, atEnding]);

  async function discoverContinuity(current: ReaderRelease) {
    const { book } = current;
    const key = `continuity:${current.id}`;
    if (!book.continuity?.discoveryPending || !book.manifestFingerprint || requests.current.has(key)) return;
    const request = new AbortController();
    requests.current.set(key, request);
    book.continuity.discoveryPending = false;
    const query = new URLSearchParams({ file: book.file.id, root: book.file.rootId,
      series: book.file.seriesKey, manifest: book.manifestFingerprint });
    try {
      const response = await fetch(`/api/reader/${current.contentId}/continuity?${query}`, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) return;
      const chapters = await response.json() as NonNullable<Book['continuity']>['chapters'];
      if (!request.signal.aborted) {
        book.continuity.chapters = chapters;
        redraw();
      }
    } catch {
      // Optional chapter matching leaves the displayed book and its saved position usable.
    } finally {
      if (requests.current.get(key) === request) requests.current.delete(key);
    }
  }

  async function loadFollowing(current: ReaderRelease, next: Continuation) {
    const key = `following:${current.id}`;
    if (current.followingFailed || requests.current.has(key) || releases.some(item => sameContinuation(item, next))) return;
    const request = new AbortController();
    requests.current.set(key, request);
    const query = new URLSearchParams({ file: next.fileId, root: next.rootId, series: next.seriesKey });
    if (intake) query.set('preview', 'true');
    const context = continuationContext(next, doNotTrack, current.context.ignoreReleasePolicy);
    if (!intake) {
      applyMappingQuery(query, context);
      if (next.position) { query.set('fromContent', next.position.contentId); query.set('fromManifest', next.position.manifest);
        query.set('fromPage', String(next.position.index)); }
    }
    const href = seriesReaderHref(next.contentId, next.rootId, next.seriesKey, intake, context);
    try {
      const response = await fetch(`/api/reader/${next.contentId}?${query}`, { signal: request.signal });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      const details = await response.json() as Book;
      if (!request.signal.aborted) setReleases(previous => {
        const following = readerRelease(next.contentId, details, query, context, href);
        if (previous.at(-1)?.id !== current.id || previous.some(item => item.id === following.id)) return previous;
        return [...previous, following];
      });
    } catch {
      if (!request.signal.aborted) { current.followingFailed = true; redraw(); }
    } finally {
      if (requests.current.get(key) === request) requests.current.delete(key);
    }
  }

  async function checkEnding(current: ReaderRelease, preload: boolean, prefetch = false) {
    if (current.endingFailed) return;
    const key = `ending:${current.id}`;
    if (!current.ending) {
      if (requests.current.has(key)) return;
      const request = new AbortController();
      requests.current.set(key, request);
      try {
        const response = await fetch(readerEndpoint(current, 'ending'), { signal: request.signal });
        if (response.status === 401) return onSignedOut();
        if (response.status === 409 && current.book.mapping) {
          fallBack(current);
          return;
        }
        if (!response.ok) throw new Error();
        const details = await response.json() as ReaderEnding;
        if (request.signal.aborted) return;
        current.ending = details;
      } catch {
        if (!request.signal.aborted && !prefetch) current.endingFailed = true;
      } finally {
        if (requests.current.get(key) === request) requests.current.delete(key);
        if (!request.signal.aborted) {
          if (prefetch) current.endingPrefetchFinished = true;
          redraw();
        }
      }
    }
    if (preload && current.ending?.next && !current.ending.gap) await loadFollowing(current, current.ending.next);
  }

  const checkVisibleEnding = useEffectEvent((prefetch = false) => {
    if (release) void checkEnding(release, continuous, prefetch);
  });
  useEffect(() => {
    if (atEnd || atEnding) {
      checkVisibleEnding();
      return;
    }
    if (!nearStandaloneEnding || endingPrefetchFinished) return;
    // A quick turn should let the last page initiate the normal lookup.
    const timer = window.setTimeout(() => checkVisibleEnding(true), endingPrefetchDelayMs);
    return () => window.clearTimeout(timer);
  }, [atEnd, atEnding, continuous, endingPrefetchFinished, nearStandaloneEnding, visibleRelease]);

  const seriesProfileUrl = book ? `${ROOTS_URL}/${book.file.rootId}/series/${book.file.seriesKey}/reader-profile` : '';

  function updateSeriesSettings(settings: ReaderSettings) {
    setProfileChoice('custom');
    applyReaderSettings(settings);
    if (!book?.canSaveProfile) return;
    enqueue(seriesProfileUrl, async () => {
      try {
        const response = await putReaderPreferences(seriesProfileUrl, { profile: 'custom', settings });
        if (response.status === 401) return onSignedOut();
        if (!response.ok) throw new Error();
        notify('success', 'Custom reader settings saved.');
      } catch {
        notify('error', 'Could not save custom reader settings.');
      }
    });
  }

  async function selectProfile(profile: ReaderProfileChoice) {
    if (!book || profile === 'custom' || selectingProfile || writingSettings) return;
    setSelectingProfile(true);
    try {
      if (book.canSaveProfile) {
        const response = await putReaderPreferences(seriesProfileUrl, { profile, settings: null });
        if (response.status === 401) return onSignedOut();
        if (!response.ok) throw new Error();
        const saved = await response.json() as ReaderPreferences;
        setProfileChoice(chosenProfile(saved));
        applyReaderSettings(resolveReaderPreferences(saved));
        notify('success', 'Series reader profile saved.');
      } else {
        const response = await fetch(readerProfileUrl);
        if (response.status === 401) return onSignedOut();
        if (!response.ok) throw new Error();
        const configuration = await response.json() as ProfileConfiguration;
        const named = profile === 'default' || profile === 'automatic' ? undefined : configuration.profiles[profile];
        const settings = named?.custom ?? named?.inherited ?? configuration.defaults ?? readBrowserReaderSettings();
        setProfileChoice(profile);
        applyReaderSettings(settings);
      }
    } catch {
      notify('error', book.canSaveProfile ? 'Could not save the series reader profile.' : 'Could not load the reader profile.');
    } finally {
      setSelectingProfile(false);
    }
  }

  function leaveEnding() {
    setAtEnding(false);
    setAutoContinue(false);
  }

  function markFinished(current = release) {
    if (!current || doNotTrack || current.finishWanted || current.progress.completed) return;
    current.finishWanted = true;
    current.finishing = true;
    redraw();
    void savePosition(current, current.book.pageCount - 1, true, undefined, true).finally(() => {
      current.finishing = false;
      if (active.current) redraw();
    });
  }

  function recordBoundary(current: ReaderRelease) {
    const position = current.qualified ?? current.progress;
    const readThrough = current.book.pageCount > 1 && position.pageIndex >= current.book.pageCount - 1 &&
      (!current.book.mapping || !!current.qualified || current.book.mapping.canFinishFromResume);
    if (current.id === visibleRelease) setAutoContinue(readThrough || doNotTrack || current.progress.completed);
    if (readThrough) markFinished(current);
  }

  function enterEnding(readable: boolean) {
    if (!release || !readable || atEnding) return;
    setAtEnding(true);
    recordBoundary(release);
  }

  function recordRead(current: ReaderRelease, firstPage: number, position: ReadingPosition) {
    const entry = current.chapterEntryPage;
    if (entry !== undefined && !current.qualified && position.pageIndex <= entry) return;
    const saved = current.qualified ?? (entry === undefined ? current.progress : { pageIndex: entry });
    if (current.conflict || current.progress.completed || firstPage > saved.pageIndex + 1) return;
    if (position.pageIndex > saved.pageIndex || position.pageIndex === saved.pageIndex && position.scrollOffset !== undefined
      && position.scrollOffset > (saved.scrollOffset ?? -1)) {
      void savePosition(current, position.pageIndex, undefined, position.scrollOffset);
    }
  }

  function openNext() {
    if (!nextHref || nextBlocked) return;
    const next = ending?.next;
    const following = continuous && !ending?.gap && next && releases.find(item => sameContinuation(item, next));
    if (following) jumpTo({ page: 0, offset: 0, forward: true }, following.id);
    else navigate(nextHref);
  }

  function fullFileHref(current: ReaderRelease, fallback = false) {
    const file = current.book.file;
    return seriesReaderHref(current.contentId, file.rootId, file.seriesKey, intake, {
      fileId: file.id, whole: true, doNotTrack,
      fallbackWindow: fallback ? current.book.mapping?.id : undefined,
    });
  }

  function fallBack(current: ReaderRelease) {
    if (!current.book.mapping || fallingBack.current || current.id !== visibleRelease) return;
    fallingBack.current = true;
    navigate(fullFileHref(current, true));
  }

  function move(amount: number) {
    if (!book) return;
    if (atEnding) {
      if (amount > 0) openNext();
      else {
        leaveEnding();
        if (!paged) jumpTo({ page: book.pageCount - 1, offset: 0 });
      }
      return;
    }
    if (amount > 0 && atEnd) {
      enterEnding(pageStatus === 'ready');
      if (!paged && pageStatus === 'ready') jumpTo({ page: book.pageCount, offset: 0, forward: true });
      return;
    }
    if (!paged) {
      const current = scrollPosition.current.page;
      const target = current + amount;
      if (target >= 0 && target < book.pageCount) {
        jumpTo({ page: target, offset: 0, forward: amount > 0 && pageStatus === 'ready' });
      } else if (continuous && amount < 0) {
        const previous = releases[releases.findIndex(item => item.id === visibleRelease) - 1];
        if (previous) jumpTo({ page: previous.book.pageCount, offset: 0 }, previous.id);
      }
      return;
    }
    setNavigation(current => {
      const [start, end] = pageRange(current.page, book.pageCount, layout);
      if (amount > 0) return end + 1 < book.pageCount
        ? { page: end + 1, forward: pageStatus === 'ready' && current.page === page } : current;
      return start > 0 ? { page: pageRange(start - 1, book.pageCount, layout)[0], forward: false } : current;
    });
  }

  const handleKey = useEffectEvent((event: KeyboardEvent) => {
    if (event.defaultPrevented || dialog || event.altKey || event.ctrlKey || event.metaKey ||
      (event.target instanceof HTMLElement && event.target.closest('input, textarea, select, [contenteditable], dialog, [popover]'))) return;
    if (event.key === '+' || event.key === '=' || event.key === '-' || event.key === '0') {
      event.preventDefault();
      changeZoom(event.key === '0' ? 100 : zoom + (event.key === '-' ? -25 : 25));
      return;
    }
    if (event.shiftKey) return;
    if (event.key === 'Escape' && !showControls) {
      restoreControlsFocus.current = true;
      setShowControls(true);
      return;
    }
    const forward = forwardOnLeft ? 'ArrowLeft' : 'ArrowRight';
    const backward = forwardOnLeft ? 'ArrowRight' : 'ArrowLeft';
    const step = event.key === forward || atEnding && mode === 'vertical' && event.key === 'ArrowDown' ? 1
      : event.key === backward || atEnding && mode === 'vertical' && event.key === 'ArrowUp' ? -1 : 0;
    if (step) {
      event.preventDefault();
      if (event.repeat && step > 0 && (atEnd || atEnding)) return;
      move(step);
    }
  });
  const loaded = !!book;
  useEffect(() => {
    if (!loaded) return;
    const key = (event: KeyboardEvent) => handleKey(event);
    window.addEventListener('keydown', key);
    return () => window.removeEventListener('keydown', key);
  }, [loaded]);

  async function write(current: ReaderRelease, update: Update) {
    current.saving = true;
    if (active.current) redraw();
    try {
      const response = await csrfFetch(readerEndpoint(current, 'progress'), {
        method: 'PUT', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ ...update, expectedManifest: current.book.manifestFingerprint }),
      });
      if (response.status === 401) {
        onSignedOut();
        return;
      }
      if (response.status === 409) {
        const result = await response.json() as Progress & { mappingChanged?: boolean };
        if (result.mappingChanged) {
          fallBack(current);
          return;
        }
        current.conflict = result;
        current.retry = null;
        return;
      }
      if (current.book.mapping && (response.status === 404 || response.status === 422)) {
        fallBack(current);
        return;
      }
      if (!response.ok) throw new Error();
      current.progress = await response.json() as Progress;
      if (current.progress.completed || update.finishBoundary) current.finishWanted = false;
      current.retry = null;
    } catch {
      current.retry = update;
    } finally {
      current.saving = false;
      if (active.current) redraw();
    }
  }

  function savePosition(current: ReaderRelease, pageIndex: number, completed?: boolean, scrollOffset?: number, finishBoundary?: boolean) {
    if (doNotTrack) return Promise.resolve();
    if (completed === undefined) current.qualified = { pageIndex, scrollOffset };
    current.serial = current.serial.then(async () => {
      if (current.conflict || current.retry) return;
      const progress = current.progress;
      if (completed === undefined && progress.revision > 0 && progress.pageIndex === pageIndex
        && (scrollOffset === undefined || scrollOffset <= (progress.scrollOffset ?? -1))) return;
      await write(current, { updateId: updateId(), baseRevision: progress.revision, pageIndex, completed, scrollOffset, finishBoundary });
    });
    return current.serial;
  }

  function acceptSavedPosition(current: ReaderRelease) {
    if (!current.conflict) return;
    const saved = current.conflict;
    current.finishWanted = false;
    current.progress = saved;
    current.chapterEntryPage = undefined;
    current.qualified = null;
    current.conflict = null;
    if (current.id === visibleRelease) {
      leaveEnding();
      setNavigation({ page: saved.pageIndex, forward: false });
      jumpTo({ page: saved.pageIndex, offset: saved.scrollOffset ?? 0, resume: true });
    }
    redraw();
  }

  function retryPosition(current: ReaderRelease) {
    current.serial = current.serial.then(async () => {
      if (!current.retry || current.conflict) return;
      await write(current, current.retry);
      const position = current.qualified;
      const progress = current.progress;
      if (!current.retry && !current.conflict && current.finishWanted && !progress.completed) {
        await write(current, { updateId: updateId(), baseRevision: progress.revision, pageIndex: current.book.pageCount - 1,
          completed: true, finishBoundary: true });
        return;
      }
      if (!current.retry && !current.conflict && position && (progress.pageIndex !== position.pageIndex
        || position.scrollOffset !== undefined && position.scrollOffset > (progress.scrollOffset ?? -1))) {
        await write(current, { updateId: updateId(), baseRevision: progress.revision, ...position });
      }
    });
  }

  function retryEnding(current: ReaderRelease) {
    current.endingFailed = false;
    current.followingFailed = false;
    redraw();
    void checkEnding(current, continuous);
  }

  function showScrollPosition(current: ReaderRelease, position: ScrollPosition, status: 'loading' | 'ready' | 'error', boundary: boolean) {
    scrollPosition.current = position;
    if (continuous) {
      setVisibleRelease(current.id);
      replaceReaderLocation(current.href);
    }
    setAtEnding(boundary);
    if (!boundary) setAutoContinue(false);
    if (!boundary && status === 'ready') void discoverContinuity(current);
    if (status === 'error') fallBack(current);
    setNavigation(previous => previous.page === position.page ? previous : { page: position.page, forward: false });
    if (status === 'loading') setSettled(null);
    else setSettled(previous => previous?.view === view && previous.readable === (status === 'ready')
      ? previous : { view, readable: status === 'ready' });
  }

  function finishCard(current: ReaderRelease, following?: ReaderRelease) {
    const { book } = current;
    const ending = current.ending;
    const next = ending?.next;
    return <ReaderFinishTile ending={ending} failed={current.endingFailed || current.followingFailed}
      kind={book.mapping && !book.mapping.reviewedWhole ? book.mapping.chapter ? 'Chapter' : 'Section' : book.series?.volumeArchive ? 'Volume' : book.series?.chapters.length ? 'Chapter' : 'File'}
      releaseName={releaseHeading(book)} nextName={following?.book.mapping?.label ?? next?.label ?? following?.book.series?.releaseTitle ?? undefined}
      tracked={!doNotTrack} completed={current.progress.completed}
      blocked={current.finishing || current.saving || !!current.conflict || !!current.retry} rtl={forwardOnLeft}
      continuous={!!following} onNext={() => {
        if (next) navigate(seriesReaderHref(next.contentId, next.rootId, next.seriesKey, intake,
          continuationContext(next, doNotTrack, release?.context.ignoreReleasePolicy)));
      }} onMark={() => markFinished(current)} onRetry={() => retryEnding(current)} />;
  }

  const finishTile = skipTile
    ? <ReaderLoadingCard>{progress.completed || doNotTrack ? 'Opening next release…' : 'Saving completion…'}</ReaderLoadingCard>
    : release && finishCard(release);
  const nextDisabled = atEnding ? !nextHref || nextBlocked || !!skipTile : atEnd && pageStatus !== 'ready';
  const displayedPageUrl = (current: ReaderRelease, page: number) =>
    initialImage?.release === current.id && initialImage.index === page ? initialImage.url : readerPageUrl(current, page);
  const pageUrl = (page: number) => release ? displayedPageUrl(release, page) : '';
  const scrollReleases: ScrollRelease[] = (continuous ? releases : release ? [release] : []).map((current, index) => {
    const following = continuous ? releases[index + 1] : undefined;
    return {
      id: current.id, pages: current.book.pageSizes,
      pageUrl: page => displayedPageUrl(current, page),
      followed: !!following,
      ending: continuous ? finishCard(current, following) : atEnding ? finishTile : undefined,
    };
  });
  const progressProblem = releases.find(item => item.conflict || item.retry);

  return (
    <main className="reader-shell flex h-dvh flex-col overflow-hidden bg-reader-canvas text-ink
      ps-[env(safe-area-inset-left)] pe-[env(safe-area-inset-right)] pt-[env(safe-area-inset-top)] pb-[env(safe-area-inset-bottom)]">
      {(showControls || !book) && <header className="flex shrink-0 flex-wrap items-center justify-between gap-x-2 gap-y-1 border-b border-line
        bg-sidebar px-3 py-2 lg:grid lg:grid-cols-[minmax(17.25rem,1fr)_minmax(0,2fr)_minmax(17.25rem,1fr)]">
        <ActionLink variant="ghost" icon={ArrowLeft} href={back} className="justify-self-start">{backLabel}</ActionLink>
        <div className="order-last w-full min-w-0 text-center lg:order-0">
          {doNotTrack && <p className="m-0 text-xs text-muted">{intake ? 'Import preview' : 'Progress tracking off'}</p>}
          <h1 className="m-0 line-clamp-2 text-lg leading-tight font-semibold wrap-anywhere" title={heading}>{heading}</h1>
          {book && <p className="m-0 truncate text-sm text-muted" title={book.title}>{book.title}
            {book.mapping && !book.mapping.reviewedWhole && release && <> · <ActionLink variant="ghost" size="compact" href={fullFileHref(release)}>Open full file</ActionLink></>}
          </p>}
        </div>
        {book && <div className="ms-auto flex gap-0.5 justify-self-end">
          <Button className={headerButton} variant="ghost" icon={Settings2} aria-label="Reader settings" title="Reader settings" onClick={() => setDialog('settings')} />
          <Button className={headerButton} ref={visibilityButton} variant="ghost" icon={EyeOff} aria-label="Hide controls" title="Hide controls" onClick={toggleControls} />
          <Button className={headerButton} variant="ghost" icon={BookOpen} aria-label="Series metadata" title="Series metadata" onClick={() => setDialog('series')} />
          <ReaderReleaseMenu url={url + '/releases'} source={release?.query ?? ''} contentId={release?.contentId ?? contentId} fileId={book.file.id}
            manifest={book.manifestFingerprint}
            positionUrl={book.mapping && release ? readerEndpoint(release, 'position/' + page) : undefined}
            releaseReviewUrl={book.mapping && release ? readerEndpoint(release, 'release-switch/' + page) : undefined}
            preview={intake} doNotTrack={doNotTrack} context={activeReleaseContext} page={page} revision={releaseRevision} className={headerButton} onSignedOut={onSignedOut} />
          <EditReleaseTags rootId={book.file.rootId} fileId={book.file.id} iconOnly className={headerButton}
            onSignedOut={onSignedOut} onSaved={() => setReleaseRevision(value => value + 1)} />
          <Button className={headerButton} variant="ghost" icon={Info} aria-label="File details" title="File details" onClick={() => setDialog('file')} />
        </div>}
      </header>}
      {!book && !bookError && <div className="grid min-h-0 flex-1 place-items-center p-4">
        <ReaderLoadingCard>Checking archive pages…</ReaderLoadingCard>
      </div>}
      {bookError && <p role="alert" className="px-4 text-danger">{bookError}</p>}
      {book?.preferredReleaseUnavailable && <p role="status" className="m-0 bg-sidebar px-4 py-1 text-center text-sm text-muted">
        Your preferred release is unavailable at this position. The requested file is open.
      </p>}
      {book?.fallbackRelease && <p role="status" className="m-0 bg-sidebar px-4 py-1 text-center text-sm text-muted">
        Reading a verified equivalent from {book.fallbackRelease}.
      </p>}
      {book?.mappingFallback && <p role="status" className="m-0 bg-sidebar px-4 py-1 text-center text-sm text-muted">
        The mapped pages changed or are unavailable. Showing the full file.
      </p>}
      {progressProblem?.conflict && <div className="mx-auto my-3 flex w-fit flex-wrap items-center gap-3 rounded-xl border border-warning p-3">
        <span role="status">Another device saved page {progressProblem.conflict.pageIndex + 1} in {releaseHeading(progressProblem.book)}.</span>
        <Button onClick={() => acceptSavedPosition(progressProblem)}>Use saved position</Button>
      </div>}
      {progressProblem?.retry && <div className="mx-auto my-3 flex w-fit flex-wrap items-center gap-3 rounded-xl border border-warning p-3">
        <span role="alert">Reading progress could not be saved for {releaseHeading(progressProblem.book)}.</span>
        <Button onClick={() => retryPosition(progressProblem)} disabled={progressProblem.saving}>Retry save</Button>
      </div>}
      {book && <div className="relative isolate min-h-0 min-w-0 flex-1">
        <div key={view} ref={viewport} dir="ltr" aria-label="Reading page" tabIndex={paged ? undefined : 0}
          className={`absolute inset-0 overscroll-contain [container-type:size] [overflow-anchor:none]
            [touch-action:pan-x_pan-y] data-[dragging=true]:cursor-grabbing ${paged ? 'overflow-auto' :
                mode === 'vertical' ? 'overflow-x-auto overflow-y-scroll' : 'overflow-x-scroll overflow-y-auto'}`}
          {...mouseDrag}
          onClick={event => {
            if (atEnding || suppressClick.current || event.detail === 0) return;
            const port = event.currentTarget;
            const bounds = port.getBoundingClientRect();
            const x = event.clientX - bounds.left;
            const y = event.clientY - bounds.top;
            if (x < port.clientLeft || y < port.clientTop || x >= port.clientLeft + port.clientWidth
              || y >= port.clientTop + port.clientHeight) return;
            const position = x / bounds.width;
            if (paged && zoneWidth > 0 && position < zoneWidth / 100) move(forwardOnLeft ? 1 : -1);
            else if (paged && zoneWidth > 0 && position >= 1 - zoneWidth / 100) move(forwardOnLeft ? -1 : 1);
            else if (!showControls && (!paged || zoom === 100 && fit === 'page') && pageStatus !== 'error') toggleControls();
          }}>
          {paged ? atEnding ? <ReaderFinishFrame className="h-full">{finishTile}</ReaderFinishFrame> :
            <ReaderCanvas viewport={viewport} canvas={canvas} pageUrl={pageUrl} first={first} last={last} pageSizes={book.pageSizes} direction={direction}
            fit={fit} zoom={zoom} onSettled={readable => {
              setSettled({ view, readable });
              if (readable && release) {
                void discoverContinuity(release);
                if (forward) recordRead(release, first, { pageIndex: last });
              } else if (release) fallBack(release);
            }} /> : <ReaderScroll canvas={canvas} releases={scrollReleases} settings={readerSettings} zoom={zoom}
            target={scrollTarget} onPosition={(id, position, status, boundary) => {
              const current = releases.find(item => item.id === id);
              if (current) showScrollPosition(current, position, status, boundary);
            }} onRead={(id, position) => {
              const current = releases.find(item => item.id === id);
              if (current) recordRead(current, position.page, { pageIndex: position.page, scrollOffset: position.offset });
            }} onFinish={id => {
              const current = releases.find(item => item.id === id);
              if (current) recordBoundary(current);
            }} onApproach={id => {
              const current = releases.find(item => item.id === id);
              if (current && continuous) void checkEnding(current, true);
            }} />}
        </div>
        {!atEnding && pageStatus === 'loading' && <div className="pointer-events-none absolute inset-0 grid place-items-center p-4">
          <ReaderLoadingCard>Loading {paged && first !== last ? 'spread' : 'page'}…</ReaderLoadingCard>
        </div>}
        {paged && pageStatus === 'error' && <p role="alert" className="pointer-events-none absolute inset-x-0 bottom-0 m-0 bg-sidebar p-3 text-center text-danger">
          A page changed or could not be read. Return to the folder and rescan.
        </p>}
        {/* The scrollport handles pointer clicks so touch panning stays native. */}
        {paged && !atEnding && zoneWidth > 0 && (['left', 'right'] as const).map(side => {
          const step = (side === 'left') === forwardOnLeft ? 1 : -1;
          const label = `${step === 1 ? nextLabel : 'Previous page'} (${side} edge)`;
          return <button key={side} type="button" aria-label={label}
            disabled={step < 0 ? first === 0 : nextDisabled} onClick={() => move(step)}
            className={`reader-page-turn-zone pointer-events-none absolute inset-y-0 outline-offset-[-4px] ${side === 'left' ? 'left-0' : 'right-0'}
              ${dialog === 'settings' ? 'reader-page-turn-preview' : ''}`}
            style={{ width: `${zoneWidth}%` }} />;
        })}
      </div>}
      {book && showControls && <ReaderPagination first={first + 1} last={last + 1} count={book.pageCount} direction={controlDirection}
        spread={paged && layout === 'spread'}
        nextLabel={nextLabel} nextDisabled={nextDisabled} atEnding={atEnding}
        onPage={number => {
          leaveEnding();
          if (paged) {
            const [start] = pageRange(number - 1, book.pageCount, layout);
            setNavigation({ page: start, forward: false });
            return start + 1;
          }
          jumpTo({ page: number - 1, offset: 0 });
          return number;
        }} onMove={move}>
        {!doNotTrack && release && progress.completed && <Button variant="ghost" disabled={saving || !!conflict || failed}
          onClick={() => { setAutoContinue(false); void savePosition(release, progress.pageIndex, false); }}>Mark unread</Button>}
      </ReaderPagination>}
      {book && !showControls && <Button ref={visibilityButton} icon={Eye} aria-label="Show controls" title="Show controls"
        className="fixed end-[max(.75rem,env(safe-area-inset-right))] bottom-[max(.75rem,env(safe-area-inset-bottom))] z-10"
        onClick={toggleControls} />}
      {dialog === 'settings' && <Modal title="Reader settings" wide onClose={() => setDialog(null)}
        className="bg-sidebar backdrop:bg-scrim/15!">
        <div className="@container grid gap-5" aria-busy={selectingProfile || writingSettings}>
          <Select label="Reader profile" value={profileChoice} className="max-w-64"
            options={readerProfileChoices.filter(option => option.value !== 'custom' || profileChoice === 'custom')}
            disabled={!book || selectingProfile || writingSettings} onChange={value => void selectProfile(value)} />
          {!book?.canSaveProfile && <p className="m-0 text-sm text-muted">Changes apply to this session.</p>}
          <ReaderPreferenceFields settings={readerSettings} onChange={updateSeriesSettings} disabled={!book || selectingProfile} />
        </div>
      </Modal>}
      {dialog === 'series' && <SeriesMetadataDialog metadata={series?.metadata ?? null} fallbackTitle={series?.title ?? book?.title}
        cover={seriesCover ? { src: seriesCover, largeSrc: `${seriesCover}?highResolution=true` } : undefined}
        onClose={() => setDialog(null)} />}
      {dialog === 'file' && book && <Modal title="File details" onClose={() => setDialog(null)}>
        <dl className="m-0 grid gap-3 text-sm wrap-anywhere">
          <div><dt className="text-muted">Filename</dt><dd>{book.title}</dd></div>
          <div><dt className="text-muted">Library folder</dt><dd><code>{book.file.rootPath}</code></dd></div>
          <div><dt className="text-muted">Relative path</dt><dd><code>{book.file.relativePath}</code></dd></div>
          <div><dt className="text-muted">Format and size</dt><dd>{book.file.format} · {formatSize(book.file.size)}</dd></div>
          <div><dt className="text-muted">Readable pages</dt><dd>{pageCountLabel(book.pageCount)}</dd></div>
          <div><dt className="text-muted">Modified</dt><dd>{new Date(book.file.modifiedAt).toLocaleString()}</dd></div>
          <div><dt className="text-muted">SHA-256</dt><dd><code>{book.file.sha256}</code></dd></div>
        </dl>
      </Modal>}
    </main>
  );
}
