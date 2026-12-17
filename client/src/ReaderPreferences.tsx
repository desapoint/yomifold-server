import { ChevronLeft, ChevronRight } from 'lucide-react';
import { useEffect, useId, useRef, useState } from 'react';
import { csrfFetch } from './api';
import { SelectionCheckbox } from './InventorySelection';
import { Select } from './Select';
import { Button, RangeSlider, SectionHeader, SegmentedControl } from './ui';
import { useToast } from './Toast';

const fitOptions = [{ value: 'page', label: 'Fit page' }, { value: 'width', label: 'Fit width' },
  { value: 'height', label: 'Fit height' }, { value: 'original', label: 'Original size' }] as const;
const directions = [{ value: 'rtl', label: 'Right to left' }, { value: 'ltr', label: 'Left to right' }] as const;
const layouts = [{ value: 'single', label: 'Single page' }, { value: 'spread', label: 'Two pages' }] as const;
const modes = [{ value: 'paged', label: 'Paged' }, { value: 'vertical', label: 'Vertical scroll' },
  { value: 'horizontal', label: 'Horizontal scroll' }] as const;
const viewerModes = [...modes, { value: 'infinite-vertical', label: 'Infinite vertical scroll' },
  { value: 'infinite-horizontal', label: 'Infinite horizontal scroll' }] as const;
export const readerProfiles = [
  { value: 'default', label: 'Default' }, { value: 'manga', label: 'Manga' },
  { value: 'webtoon', label: 'Webtoon' }, { value: 'western', label: 'Western comics' },
] as const;
export type ReaderProfile = typeof readerProfiles[number]['value'];
export type ReaderProfileChoice = ReaderProfile | 'automatic' | 'custom';
const automaticProfile = { value: 'automatic', label: 'Automatic' } as const;
const customProfile = { value: 'custom', label: 'Custom' } as const;
export const readerProfileChoices = [automaticProfile, ...readerProfiles, customProfile];
export const readerProfileLabel = (profile: ReaderProfile) => readerProfiles.find(option => option.value === profile)!.label;

export type ReaderSettings = {
  direction: typeof directions[number]['value'];
  layout: typeof layouts[number]['value'];
  fit: typeof fitOptions[number]['value'];
  zoneWidth: number;
  mode: typeof modes[number]['value'];
  readingWidth: number;
  readingWidthPercent?: number;
  hideFinishTile?: boolean;
  continuousReleases?: boolean;
};

export type ReaderPreferences = { defaults: ReaderSettings | null; series: ReaderSettings | null;
  profile?: ReaderProfile; profileSettings?: ReaderSettings; profileOrigin?: 'manual' | 'detected' };
type NamedProfile = Exclude<ReaderProfile, 'default'>;
export type ProfileConfiguration = { defaults: ReaderSettings | null;
  profiles: Record<NamedProfile, { inherited: ReaderSettings | null; custom: ReaderSettings | null }> };

export const readerDefaultsUrl = '/api/reader/preferences';
export const readerProfileUrl = '/api/reader/profiles';
const initialWidth = 60;

export function initialReadingWidth(settings: ReaderSettings) {
  return settings.readingWidthPercent ?? (settings.readingWidth === 800 ? initialWidth
    : Math.max(25, Math.min(100, Math.round(settings.readingWidth * 100 / 1280))));
}

function readOption<T extends string>(key: string, options: readonly { value: T }[], fallback: T): T {
  const saved = localStorage.getItem(key);
  return options.find(option => option.value === saved)?.value ?? fallback;
}

export function readBrowserReaderSettings(): ReaderSettings {
  const builtIn: ReaderSettings = { direction: 'rtl', layout: 'single', fit: 'page', zoneWidth: 25,
    mode: 'paged', readingWidth: 800, readingWidthPercent: initialWidth };
  try {
    const savedZone = localStorage.getItem('manga-organizer-reader-zone-width');
    const zoneWidth = Number(savedZone);
    return {
      ...builtIn,
      direction: readOption('manga-organizer-reader-direction', directions, builtIn.direction),
      layout: readOption('manga-organizer-reader-layout', layouts, builtIn.layout),
      fit: readOption('manga-organizer-reader-fit', fitOptions, builtIn.fit),
      zoneWidth: savedZone !== null && Number.isInteger(zoneWidth) && zoneWidth >= 0 && zoneWidth <= 50 ? zoneWidth : builtIn.zoneWidth,
    };
  } catch {
    return builtIn;
  }
}

export function resolveReaderPreferences(preferences: ReaderPreferences): ReaderSettings {
  return preferences.series ?? preferences.profileSettings ?? preferences.defaults ?? readBrowserReaderSettings();
}

export function useReaderSettingsWrites() {
  const pending = useRef(new Map<string, () => Promise<void>>());
  const running = useRef(false);
  const [writing, setWriting] = useState(false);
  function enqueue(key: string, write: () => Promise<void>) {
    pending.current.set(key, write);
    if (running.current) return;
    running.current = true;
    setWriting(true);
    void (async () => {
      try {
        for (const [next, save] of pending.current) {
          pending.current.delete(next);
          await save();
        }
      } finally {
        running.current = false;
        setWriting(false);
      }
    })();
  }
  return { writing, enqueue };
}

function withoutZoom({ zoom: _legacyZoom, ...settings }: ReaderSettings & { zoom?: number }) {
  return settings;
}

export function putReaderPreferences(url: string, body: ReaderSettings | { settings: ReaderSettings | null; profile?: ReaderProfileChoice }) {
  const preferences = 'settings' in body ? { ...body, settings: body.settings && withoutZoom(body.settings) } : withoutZoom(body);
  return csrfFetch(url, {
    method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(preferences),
  });
}

export function ReaderPreferenceFields({ settings, onChange, disabled = false }: {
  settings: ReaderSettings; onChange: (settings: ReaderSettings) => void; disabled?: boolean;
}) {
  const { direction, layout, fit, zoneWidth, mode } = settings;
  const width = initialReadingWidth(settings);
  const widthId = useId();
  const zoneId = useId();
  const labelClass = 'text-sm font-medium';
  return <fieldset disabled={disabled} className={`m-0 grid min-w-0 border-0 p-0 ${
    mode === 'horizontal' ? '' : 'gap-6 @3xl:grid-cols-2 @3xl:gap-8'}`}>
    <legend className="sr-only">Reader behavior</legend>
    <div className="grid min-w-0 content-start gap-4">
      <Select label="Viewer mode" options={viewerModes}
        value={settings.continuousReleases && mode !== 'paged' ? `infinite-${mode}` : mode}
        disabled={disabled} className="max-w-64" onChange={value => {
          if (value === 'infinite-horizontal' || value === 'infinite-vertical') {
            onChange({ ...settings, mode: value === 'infinite-horizontal' ? 'horizontal' : 'vertical', continuousReleases: true });
          } else onChange({ ...settings, mode: value, continuousReleases: false });
        }} />
      {!settings.continuousReleases && <SelectionCheckbox label="Hide finish tile between consecutive files" showLabel
        checked={settings.hideFinishTile ?? false} disabled={disabled}
        onChange={() => onChange({ ...settings, hideFinishTile: !settings.hideFinishTile })} />}
      {mode !== 'vertical' && <div className="grid justify-items-start gap-1.5">
        <span className={labelClass} aria-hidden="true">Reading direction</span>
        <SegmentedControl label="Reading direction" options={directions} value={direction} onChange={direction => onChange({ ...settings, direction })} />
      </div>}
      {mode === 'paged' && <div className="grid justify-items-start gap-1.5">
        <span className={labelClass} aria-hidden="true">Page layout</span>
        <SegmentedControl label="Page layout" options={layouts} value={layout} onChange={layout => onChange({ ...settings, layout })} />
      </div>}
    </div>
    {mode !== 'horizontal' && <div className="grid min-w-0 content-start gap-4 @3xl:border-s @3xl:border-line @3xl:ps-8">
      {mode === 'paged' && <div className="grid justify-items-start gap-1.5">
        <span className={labelClass} aria-hidden="true">Image fitting</span>
        <SegmentedControl label="Image fitting" options={fitOptions} value={fit} onChange={fit => onChange({ ...settings, fit })} compactOnNarrowScreens />
      </div>}
      {mode === 'vertical' && <div className="grid gap-1">
        <label htmlFor={widthId} className="flex justify-between gap-2 font-medium">Initial reading width <span aria-hidden="true" className="tabular-nums">{width}%</span></label>
        <RangeSlider id={widthId} min={25} max={100} value={width} aria-valuetext={`${width}% of reader width`} aria-describedby={`${widthId}-hint`}
          onChange={event => onChange({ ...settings, readingWidthPercent: event.currentTarget.valueAsNumber })} />
        <span id={`${widthId}-hint`} className="text-sm text-muted">Share of the available reader width at 100% zoom.</span>
      </div>}
      {mode === 'paged' && <div className="grid gap-1">
        <label htmlFor={zoneId} className="flex justify-between gap-2 font-medium">Page turn zone width <span aria-hidden="true" className="tabular-nums">{zoneWidth}%</span></label>
        <RangeSlider id={zoneId} min={0} max={50} value={zoneWidth} aria-valuetext={`${zoneWidth}% on each side`} aria-describedby={`${zoneId}-hint`}
          onChange={event => onChange({ ...settings, zoneWidth: event.currentTarget.valueAsNumber })} />
        <span aria-hidden="true">
          <span className="relative block h-12 overflow-hidden rounded-lg border border-control bg-inset">
            {zoneWidth > 0 && <>
              <span className="reader-page-turn-preview absolute inset-y-0 left-0" style={{ width: `${zoneWidth}%` }} />
              <span className="reader-page-turn-preview absolute inset-y-0 right-0" style={{ width: `${zoneWidth}%` }} />
            </>}
          </span>
          <span className="mt-1.5 flex justify-between gap-2 text-xs text-muted">
            <span className="flex items-center gap-1"><ChevronLeft className="size-4" />{direction === 'rtl' ? 'Next page' : 'Previous page'}</span>
            <span className="flex items-center gap-1">{direction === 'rtl' ? 'Previous page' : 'Next page'}<ChevronRight className="size-4" /></span>
          </span>
        </span>
        <span id={`${zoneId}-hint`} className="text-sm text-muted">Each edge uses this width. Set to 0% to turn off.</span>
      </div>}
    </div>}
  </fieldset>;
}

type ProfileDraft = { settings: ReaderSettings; inherit: boolean };

export function ReaderProfilesSetting({ onSignedOut }: { onSignedOut: () => void }) {
  const heading = useId();
  const notify = useToast();
  const [configuration, setConfiguration] = useState<ProfileConfiguration>();
  const [drafts, setDrafts] = useState<Partial<Record<ReaderProfile, ProfileDraft>>>({});
  const [active, setActive] = useState<ReaderProfile>('default');
  const { writing, enqueue } = useReaderSettingsWrites();
  const [error, setError] = useState('');
  const [attempt, setAttempt] = useState(0);
  const profile = active === 'default' ? undefined : configuration?.profiles[active];
  const draft = drafts[active] ?? (configuration && {
    settings: profile?.custom ?? profile?.inherited ?? configuration.defaults ?? readBrowserReaderSettings(),
    inherit: active === 'manga' && !profile?.custom,
  });

  function updateDraft(next: ProfileDraft) {
    setError('');
    setDrafts(current => ({ ...current, [active]: next }));
    enqueue(active, () => save(active, next));
  }

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      try {
        const response = await fetch(readerProfileUrl, { signal: request.signal });
        if (response.status === 401) return onSignedOut();
        if (!response.ok) throw new Error();
        const loaded = await response.json() as ProfileConfiguration;
        if (!request.signal.aborted) setConfiguration(loaded);
      } catch {
        if (!request.signal.aborted) setError('Could not load reader profiles.');
      }
    }
    void load();
    return () => request.abort();
  }, [attempt, onSignedOut]);

  async function save(profile: ReaderProfile, edited: ProfileDraft) {
    try {
      const response = profile === 'default' ? await putReaderPreferences(readerDefaultsUrl, edited.settings)
        : await putReaderPreferences(`${readerProfileUrl}/${profile}`, { settings: edited.inherit ? null : edited.settings });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error();
      setConfiguration(current => {
        if (!current) return current;
        const profiles = { ...current.profiles };
        if (profile === 'default') {
          for (const name of Object.keys(profiles) as NamedProfile[])
            profiles[name] = { ...profiles[name], inherited: edited.settings };
          return { defaults: edited.settings, profiles };
        }
        profiles[profile] = { ...profiles[profile], custom: edited.inherit ? null : edited.settings };
        return { ...current, profiles };
      });
      setDrafts(current => current[profile] === edited ? { ...current, [profile]: undefined } : current);
      notify('success', profile === 'default' ? 'Reader defaults saved.' : `${readerProfileLabel(profile)} reader profile saved.`);
    } catch {
      notify('error', `Could not save the ${readerProfileLabel(profile)} reader profile.`);
    }
  }

  return <section className="surface @container grid gap-5 p-4 sm:p-5" aria-labelledby={heading}>
    <div className="grid gap-1">
      <SectionHeader id={heading} title="Reader profiles" />
    </div>
    {draft ? <div className="grid gap-5" aria-busy={writing}>
      <div className="grid items-end gap-4 @3xl:grid-cols-2 @3xl:gap-8">
        <Select label="Reader profile" value={active} options={readerProfiles} className="max-w-64"
          onChange={value => { setError(''); setActive(value); }} />
        {active === 'manga' && <div className="grid gap-1">
          <SelectionCheckbox label="Use defaults" showLabel checked={draft.inherit}
            onChange={() => updateDraft({ ...draft, inherit: !draft.inherit })} />
          <span className="text-sm text-muted">Follow the global reader settings.</span>
        </div>}
      </div>
      {!draft.inherit && <ReaderPreferenceFields settings={draft.settings}
        onChange={settings => updateDraft({ ...draft, settings })} />}
    </div> : error ? <Button variant="secondary" className="justify-self-start" onClick={() => { setError(''); setAttempt(value => value + 1); }}>Retry</Button>
      : <p role="status" className="m-0">Loading reader profiles…</p>}
    {error && <p role="alert" className="m-0 text-danger">{error}</p>}
  </section>;
}
