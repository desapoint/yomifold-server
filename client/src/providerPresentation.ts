export type ProviderPresentation = {
  id: string; label: string; listingUrlTemplate?: string | null; features?: string[] | null;
  alternateIdPrefix?: string | null; alternateListingUrlTemplate?: string | null;
};

// Populated from the authenticated server response before the workspace mounts.
// These source labels are application concepts rather than external providers.
const localNames: Record<string, string> = { manual: 'Manual', combined: 'Combined metadata', legacy: 'Source unknown' };
export const providerNames: Record<string, string> = Object.assign(Object.create(null), localNames);
const definitions = new Map<string, ProviderPresentation>();
export function installProviderPresentation(items: ProviderPresentation[]) {
  definitions.clear();
  for (const key of Object.keys(providerNames)) delete providerNames[key];
  Object.assign(providerNames, localNames);
  for (const item of items) {
    definitions.set(item.id, item);
    providerNames[item.id] = item.label;
  }
}

export function providerLabel(id: string) {
  return providerNames[id] ?? id;
}

export function providerHasFeature(id: string, feature: string) {
  return definitions.get(id)?.features?.includes(feature) ?? false;
}

function safeHttps(value: string): string | undefined {
  if (!URL.canParse(value)) return undefined;
  const url = new URL(value);
  return url.protocol === 'https:' && !url.username && !url.password ? url.href : undefined;
}

export function listingUrl({ provider, id }: { provider: string; id: string }): string | undefined {
  // Preserve explicit upstream HTTPS URLs, including link-only identities.
  if (URL.canParse(id)) return safeHttps(id);
  const definition = definitions.get(provider);
  const template = definition?.alternateIdPrefix && id.startsWith(definition.alternateIdPrefix)
    ? definition.alternateListingUrlTemplate : definition?.listingUrlTemplate;
  return template ? safeHttps(template.replace('{id}', encodeURIComponent(id))) : undefined;
}
