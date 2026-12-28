import { useSyncExternalStore } from 'react';
import type { ComponentProps } from 'react';
import { readerLocation, seriesLocation, toolsLocation } from './library';

const navigationEvent = 'manga-organizer:navigate';
const pages = new Set(['/', '/library', '/browse', '/intake', '/collections', '/settings', '/setup']);
let renderedLocation: string | undefined;

export function webPath(path: string) {
  return path.toLowerCase().replace(/\/+$/, '') || '/';
}

function isWebPath(path: string) {
  return pages.has(path) || Boolean(seriesLocation(path) || seriesLocation(path, 'intake') || toolsLocation(path) || readerLocation(path));
}

export function migrateHashBookmark() {
  const { pathname, hash, search } = window.location;
  if (pathname !== '/' || !hash) return;
  if (hash.startsWith('#setup=')) {
    window.history.replaceState(window.history.state, '', '/setup' + hash);
    return;
  }
  const fragment = hash.slice(1);
  const separator = fragment.indexOf('?');
  const path = webPath('/' + (separator < 0 ? fragment : fragment.slice(0, separator)));
  const query = separator < 0 ? search : fragment.slice(separator);
  if (path === '/overview' || isWebPath(path)) {
    window.history.replaceState(window.history.state, '', (path === '/overview' ? '/' : path) + query);
  }
}

export function currentWebLocation() {
  return window.location.pathname + window.location.search;
}

function subscribe(listener: () => void) {
  const changed = () => {
    migrateHashBookmark();
    renderedLocation = currentWebLocation();
    listener();
  };
  window.addEventListener('popstate', changed);
  window.addEventListener('hashchange', changed);
  window.addEventListener(navigationEvent, changed);
  return () => {
    window.removeEventListener('popstate', changed);
    window.removeEventListener('hashchange', changed);
    window.removeEventListener(navigationEvent, changed);
  };
}

export function useWebLocation() {
  return useSyncExternalStore(subscribe, () => renderedLocation ??= currentWebLocation());
}

export function readerOrigin() {
  const origin: unknown = window.history.state?.readerOrigin;
  return typeof origin === 'string' && origin.startsWith('/') && !origin.startsWith('//') ? origin : undefined;
}

export function replaceReaderLocation(href: string) {
  // Advancing within the mounted strip updates bookmarks without mounting a new reader.
  if (href !== currentWebLocation()) window.history.replaceState(window.history.state, '', href);
}

function webDestination(url: URL) {
  return url.origin === window.location.origin && !url.hash && isWebPath(webPath(url.pathname));
}

export function navigate(href: string, { replace = false } = {}) {
  const url = new URL(href, window.location.href);
  if (!webDestination(url)) {
    window.location.assign(url.href);
    return;
  }
  const next = url.pathname + url.search;
  if (next === currentWebLocation() && !window.location.hash) return;
  const reading = Boolean(readerLocation(webPath(window.location.pathname)));
  const openingReader = Boolean(readerLocation(webPath(url.pathname)));
  const origin = reading ? readerOrigin() : undefined;
  if (origin === next || next === '/library' && window.history.state?.fromLibrary && window.location.pathname.startsWith('/series/')) {
    window.history.back();
    return;
  }
  if (openingReader && !reading && !replace) {
    window.history.pushState({ readerOrigin: currentWebLocation() }, '', next);
  } else if (replace || openingReader && origin) {
    window.history.replaceState(openingReader ? window.history.state : null, '', next);
  } else {
    const fromLibrary = window.location.pathname === '/library' && url.pathname.startsWith('/series/');
    window.history.pushState(fromLibrary ? { fromLibrary: true } : null, '', next);
  }
  window.dispatchEvent(new Event(navigationEvent));
}

export function WebLink({ href, target, download, onClick, ...props }: ComponentProps<'a'>) {
  return <a {...props} href={href} target={target} download={download} onClick={event => {
    onClick?.(event);
    if (!href || event.defaultPrevented || event.button !== 0 || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey
      || download !== undefined || target && target !== '_self' || href.startsWith('#')) return;
    const url = new URL(event.currentTarget.href);
    if (!webDestination(url)) return;
    event.preventDefault();
    navigate(url.href);
  }} />;
}
