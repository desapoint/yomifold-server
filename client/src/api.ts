export async function getCsrfToken(): Promise<string> {
  const challenge = await fetch('/api/csrf');
  if (!challenge.ok) throw new Error('Could not reach the server. Try again.');
  const { token } = await challenge.json() as { token: string };
  return token;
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
