import { Check, Eye, Hourglass, LayoutGrid } from 'lucide-react';
import { useEffect, useEffectEvent, useId, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { getCsrfToken } from './api';
import { useToast } from './Toast';
import { RangeSlider } from './ui';

export const defaultCoverColumns = 10;
const minCoverColumns = 2;
const maxCoverColumns = 14;
const preferencesUrl = '/api/library/preferences';

export function CoverDensity({ columns, visible, onChange, onSignedOut }: {
  columns: number; visible: boolean; onChange: (columns: number) => void; onSignedOut: () => void;
}) {
  const id = useId();
  const notify = useToast();
  const [ready, setReady] = useState(false);
  const requested = useRef<number | null>(null);
  const saving = useRef(false);
  const savedValue = useRef(columns);
  const loadResult = useEffectEvent((response: Response, preferences?: { coverColumns: number }) => {
    if (response.status === 401) return onSignedOut();
    if (!preferences) return notify('error', 'Could not load the covers-per-row setting.');
    savedValue.current = preferences.coverColumns;
    onChange(preferences.coverColumns);
    setReady(true);
  });
  const loadError = useEffectEvent(() => notify('error', 'Could not load the covers-per-row setting.'));

  useEffect(() => {
    const controller = new AbortController();
    void (async () => {
      try {
        const response = await fetch(preferencesUrl, { signal: controller.signal });
        const preferences = response.ok ? await response.json() as { coverColumns: number } : undefined;
        if (!controller.signal.aborted) loadResult(response, preferences);
      } catch {
        if (!controller.signal.aborted) loadError();
      }
    })();
    return () => controller.abort();
  }, []);

  async function save(value: number) {
    onChange(value);
    requested.current = value;
    if (saving.current) return;
    saving.current = true;
    try {
      const token = await getCsrfToken();
      while (requested.current !== null) {
        const coverColumns = requested.current;
        requested.current = null;
        const response = await fetch(preferencesUrl, {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': token },
          body: JSON.stringify({ coverColumns }),
          keepalive: true,
        });
        if (response.status === 401) return onSignedOut();
        if (!response.ok) throw new Error('Could not save the covers-per-row setting.');
        savedValue.current = coverColumns;
      }
    } catch {
      onChange(savedValue.current);
      notify('error', 'Could not save the covers-per-row setting.');
    } finally {
      requested.current = null;
      saving.current = false;
    }
  }

  return <div className={`flex h-13.5 w-28 min-w-0 items-center gap-1 rounded-xl border border-line bg-field
    px-1.5 sm:w-64 sm:gap-2 sm:px-3 ${visible ? '' : 'invisible'}`}>
    <label htmlFor={id} title="Covers per row" className="flex shrink-0 items-center gap-1.5">
      <LayoutGrid aria-hidden="true" className="size-4 text-accent-readable" />
      <span className="sr-only text-xs font-semibold sm:not-sr-only">Covers per row</span>
    </label>
    <RangeSlider id={id} min={minCoverColumns} max={maxCoverColumns} value={columns} disabled={!ready} className="w-0 flex-1"
      onChange={event => void save(Number(event.currentTarget.value))} />
    <output htmlFor={id} className="grid size-6 shrink-0 place-items-center rounded-md bg-nav-active text-xs font-semibold tabular-nums text-accent-readable">
      {columns}
    </output>
  </div>;
}

export const readingBadges = {
  reading: { label: 'Reading', Icon: Eye },
  completed: { label: 'Known/local progress complete', Icon: Check },
  waiting: { label: 'Waiting · known/local progress complete', Icon: Hourglass },
};

export type CoverReading = { status: 'unstarted' | keyof typeof readingBadges; unit: 'volumes' | 'chapters' | null; read: number; total: number; scope?: 'identified-chapters' | 'volume-progress' | 'local-files' };

export function CoverReadingBadge({ status }: { status?: CoverReading['status'] }) {
  if (!status || status === 'unstarted') return null;
  const { label, Icon } = readingBadges[status];
  return <span role="img" aria-label={label} title={label}
    className={`absolute inset-e-0 top-0 size-10 rounded-tr-lg [clip-path:polygon(0_0,100%_0,100%_100%)]
      ${status === 'waiting' ? 'bg-warning text-canvas' : 'bg-accent text-accent-ink'}`}>
    <Icon aria-hidden="true" className="absolute inset-e-0.5 top-0.5 size-4" />
  </span>;
}

export function LibraryCoverFrame({ children, reading }: { children: ReactNode; reading?: CoverReading }) {
  const [hoverX, setHoverX] = useState<number | null>(null);
  const showProgress = !!reading && reading.total > 0;
  const baseUnit = reading?.unit ?? 'files';
  const unit = reading?.total === 1 ? baseUnit.slice(0, -1) : baseUnit;
  const count = showProgress ? `${reading.read}/${reading.total} ${reading.unit === 'chapters' ? 'identified ' : ''}${unit}` : '';
  return <div className="relative [--cover-progress-height:5px]">
    <div className="relative overflow-hidden rounded-lg">
      {children}
      <CoverReadingBadge status={reading?.status} />
      {showProgress && <div role="progressbar" aria-label="Reading progress"
        aria-valuemin={0} aria-valuemax={reading.total} aria-valuenow={reading.read} aria-valuetext={count}
        className="absolute inset-x-0 bottom-0 h-(--cover-progress-height) bg-scrim/65"
        onPointerMove={event => {
          if (event.pointerType !== 'touch') setHoverX(event.clientX - event.currentTarget.getBoundingClientRect().left);
        }}
        onPointerLeave={() => setHoverX(null)}>
        <span className="block h-full max-w-full bg-accent" style={{ width: `${reading.read / reading.total * 100}%` }} />
      </div>}
    </div>
    {showProgress && hoverX !== null && <span role="tooltip"
      className="pointer-events-none absolute bottom-(--cover-progress-height) z-10 mb-1 -translate-x-1/2 whitespace-nowrap
        rounded-md border border-line bg-panel px-2 py-1 text-xs tabular-nums text-ink shadow-md" style={{ left: hoverX }}>
      {count}
    </span>}
  </div>;
}
