let csrfTokenRequest: Promise<string> | undefined;

export function clearCsrfToken() {
  csrfTokenRequest = undefined;
}

const sessionChanges = typeof window !== 'undefined' && typeof BroadcastChannel !== 'undefined'
  ? new BroadcastChannel('yomifold-session') : undefined;
sessionChanges?.addEventListener('message', clearCsrfToken);

export function csrfSessionChanged() {
  clearCsrfToken();
  sessionChanges?.postMessage(null);
}

function getCsrfToken() {
  if (csrfTokenRequest) return csrfTokenRequest;
  const challenge: Promise<string> = fetch('/api/csrf', { cache: 'no-store' }).then(async response => {
    if (!response.ok) throw new Error('Could not reach the server. Try again.');
    const { token } = await response.json() as { token?: string };
    if (!token) throw new Error('Could not get a request token. Try again.');
    return token;
  }).catch(error => {
    if (csrfTokenRequest === challenge) clearCsrfToken();
    throw error;
  });
  csrfTokenRequest = challenge;
  return challenge;
}

export async function csrfFetch(url: string, options: RequestInit & { method: string }): Promise<Response> {
  options.signal?.throwIfAborted();
  const challenge = getCsrfToken();
  const token = await challenge;
  options.signal?.throwIfAborted();
  if (csrfTokenRequest !== challenge) throw new Error('The session changed. Try the action again.');
  const headers = new Headers(options.headers);
  headers.set('X-CSRF-Token', token);
  const response = await fetch(url, { ...options, headers, mode: 'same-origin' });
  // These statuses can signal a rejected token. Leave the response and any retry to the caller.
  if ([400, 401, 403].includes(response.status) && csrfTokenRequest === challenge) clearCsrfToken();
  return response;
}

// Capability-first provider API. Shared by all metadata settings/search and
// provider artwork preview callers; series-owned operations keep their own URLs.
const metadataProviderBase = '/api/providers/metadata';
export const metadataProviderRoutes = {
  settings: metadataProviderBase + '/settings',
  search: metadataProviderBase + '/search',
  gallery: (providerId: string) => metadataProviderBase + '/' + encodeURIComponent(providerId) + '/gallery',
  coverPreview: (url: string, action = false) => metadataProviderBase + '/cover-preview?url=' + encodeURIComponent(url) + (action ? '&action=true' : ''),
};
