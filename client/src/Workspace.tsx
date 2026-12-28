import { ChevronDown, Compass, Ellipsis, Folders, Inbox, LayoutGrid, Library, LogOut, PanelLeftClose, PanelLeftOpen, SlidersHorizontal, Wrench } from 'lucide-react';
import type { LucideIcon } from 'lucide-react';
import { lazy, useEffect, useId, useLayoutEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import type { Appearance } from './appearance';
import { Catalog } from './Catalog';
import type { CatalogView } from './Catalog';
import { PageSizeSetting } from './PageSize';
import { ReaderProfilesSetting } from './ReaderPreferences';
import { ReaderAccessSettings } from './ReaderAccessSettings';
import { MetadataProviderSettings } from './MetadataProviderSettings';
import { intakeSeriesHref, readerLocation, seriesHref, seriesLocation, toolsLocation } from './library';
import { toolsNavigation } from './toolsNavigation';
import { Brand, Button, SectionHeader, SegmentedControl, WorkspacePanel } from './ui';
import { navigate, readerOrigin, webPath, WebLink } from './navigation';

const Browse = lazy(() => import('./SourceBrowser').then(module => ({ default: module.Browse })));
const Reader = lazy(() => import('./Reader').then(module => ({ default: module.Reader })));

type Destination = { id: CatalogView | 'browse'; href: string; label: string; title: string; section: string; icon: LucideIcon };

const destinations = [
  { id: 'overview', href: '/', label: 'Overview', title: 'Your next chapter awaits.', section: 'Library', icon: LayoutGrid },
  { id: 'library', href: '/library', label: 'Library', title: 'Library catalog', section: 'Library', icon: Library },
  { id: 'browse', href: '/browse', label: 'Browse', title: 'Browse', section: 'Library', icon: Compass },
  { id: 'import', href: '/intake', label: 'Import intake', title: 'Import intake', section: 'Management', icon: Inbox },
  { id: 'settings', href: '/settings', label: 'Settings', title: 'Library settings', section: 'System', icon: SlidersHorizontal },
  { id: 'collections', href: '/collections', label: 'Collections', title: 'Collections', section: 'Library', icon: Folders },
  { id: 'tools', href: '/tools', label: 'Tools', title: 'Tools', section: 'Management', icon: Wrench },
] as const satisfies readonly Destination[];

const sidebarSections = ['Library', 'Management', 'System'] as const;
const overflowDestinations = [destinations[6], destinations[5], destinations[4]];

function currentDestination(path: string) {
  if (seriesLocation(path)) return destinations[1];
  if (seriesLocation(path, 'intake')) return destinations[3];
  if (toolsLocation(path)) return destinations[6];
  return destinations.find(item => item.href === path) ?? destinations[0];
}

function NavigationItem({ destination: { href, label, icon: Icon }, current, mobile, compact, onNavigate }: {
  destination: Pick<Destination, 'href' | 'label' | 'icon'>; current: boolean; mobile?: boolean; compact?: boolean; onNavigate?: () => void;
}) {
  const layout = mobile
    ? 'min-h-14 flex-col justify-center gap-1 px-1 py-1 text-center text-[.72rem]'
    : 'min-h-11 gap-2.5 px-2 py-1.5 text-sm';
  return (
    <WebLink href={href} onClick={onNavigate} aria-current={current ? 'page' : undefined} title={compact ? label : undefined}
      className={`group flex min-w-0 items-center rounded-xl border border-transparent font-semibold leading-tight text-muted no-underline
        transition-colors duration-200 hover:bg-nav-hover hover:text-ink motion-reduce:transition-none
        aria-[current=page]:border-nav-line aria-[current=page]:bg-nav-active aria-[current=page]:text-ink ${layout}`}>
      <span className="grid size-7 shrink-0 place-items-center rounded-lg text-nav-icon group-aria-[current=page]:bg-accent group-aria-[current=page]:text-accent-ink">
        <Icon className="size-4" aria-hidden="true" />
      </span>
      <span className={compact ? 'sr-only' : undefined}>{label}</span>
    </WebLink>
  );
}

type ToolsModule = NonNullable<ReturnType<typeof toolsLocation>>['module'];

function ToolsMenu({ active, compact, onNavigate }: { active?: ToolsModule; compact?: boolean; onNavigate?: () => void }) {
  const id = useId();
  const [open, setOpen] = useState(active !== undefined);
  useEffect(() => {
    if (active) setOpen(true);
  }, [active]);

  return <div>
    <button type="button" aria-expanded={open} aria-controls={id} aria-label="Tools" title={compact ? 'Tools' : undefined}
      data-active={active !== undefined}
      className="flex min-h-11 w-full cursor-pointer items-center gap-2.5 rounded-xl border border-transparent bg-transparent px-2 py-1.5 text-sm
        leading-tight font-semibold text-muted hover:bg-nav-hover hover:text-ink data-[active=true]:border-nav-line data-[active=true]:bg-nav-active
        data-[active=true]:text-ink"
      onClick={() => setOpen(value => !value)}>
      <span className="grid size-7 shrink-0 place-items-center rounded-lg text-nav-icon"><Wrench className="size-4" aria-hidden="true" /></span>
      {!compact && <><span className="flex-1 text-start">Tools</span>
        <ChevronDown className={`size-4 shrink-0 ${open ? 'rotate-180' : ''}`} aria-hidden="true" /></>}
    </button>
    <ul id={id} aria-label="Tools modules" hidden={!open} className={`m-0 list-none p-0 ${compact ? '' : 'ps-4'}`}>
      {toolsNavigation.map(destination => <li key={destination.module}>
        <NavigationItem destination={destination} current={active === destination.module} compact={compact} onNavigate={onNavigate} />
      </li>)}
    </ul>
  </div>;
}

function MobileNavigation({ location, view, tools, signingOut, onSignOut }: {
  location: string; view: Destination['id']; tools?: ToolsModule; signingOut: boolean; onSignOut: () => void;
}) {
  const overflow = useRef<HTMLDetailsElement>(null);

  function closeOverflow() {
    if (overflow.current) overflow.current.open = false;
  }

  useEffect(closeOverflow, [location]);

  return (
    <nav aria-label="Library views" className="fixed inset-x-0 bottom-0 z-20 grid grid-cols-5 gap-1 border-t border-line bg-sidebar
      px-[max(.5rem,env(safe-area-inset-left))] pt-1.5 pb-[max(.5rem,env(safe-area-inset-bottom))] desktop:hidden">
      {destinations.filter(item => !overflowDestinations.some(destination => destination.id === item.id)).map(item => (
        <NavigationItem key={item.id} destination={item} current={view === item.id} mobile />
      ))}
      <details ref={overflow} className="group relative" onKeyDown={event => {
        if (event.key === 'Escape' && overflow.current?.open) {
          closeOverflow();
          overflow.current.querySelector('summary')?.focus();
        }
      }}>
        <summary data-current={overflowDestinations.some(destination => destination.id === view)}
          className="flex min-h-14 cursor-pointer list-none flex-col items-center justify-center gap-1 rounded-xl border border-transparent
            px-1 py-1 text-center text-[.72rem] leading-tight font-semibold text-muted hover:bg-nav-hover
            data-[current=true]:border-nav-line data-[current=true]:bg-nav-active data-[current=true]:text-ink [&::-webkit-details-marker]:hidden">
          <span className="grid size-7 place-items-center rounded-lg text-nav-icon"><Ellipsis className="size-4" aria-hidden="true" /></span>
          More
        </summary>
        <div className="absolute end-0 bottom-full mb-2 grid max-h-[calc(100dvh-7rem)] w-60 max-w-[calc(100vw-1rem)] gap-1 overflow-y-auto rounded-xl border border-line
          bg-elevated p-2 shadow-lg">
          {overflowDestinations.map(item => item.id === 'tools' ? <ToolsMenu key={item.id} active={tools} onNavigate={closeOverflow} /> :
            <NavigationItem key={item.id} destination={item} current={view === item.id} onNavigate={closeOverflow} />)}
          <Button variant="ghost" align="start" icon={LogOut} onClick={onSignOut} disabled={signingOut}>
            {signingOut ? 'Signing out…' : 'Sign out'}
          </Button>
        </div>
      </details>
    </nav>
  );
}

function SettingsDetails({ appearance, appearanceSaving, onAppearanceChange, serverId, onSignedOut }: {
  appearance: Appearance; appearanceSaving: boolean; onAppearanceChange: (change: Partial<Appearance>) => void;
  serverId: string; onSignedOut: () => void;
}) {
  return (
    <>
      <div className="@container">
        <div className="grid gap-4 @min-[42rem]:grid-cols-2 @min-[66rem]:grid-cols-3 @min-[66rem]:items-start">
          <section className="surface grid content-start gap-4 p-4 sm:p-5" aria-labelledby="appearance-heading">
            <SectionHeader id="appearance-heading" title="Appearance" />
            <p className="m-0 text-sm text-muted">Applies to everyone using this server.</p>
            <div className="flex flex-wrap items-center justify-between gap-2">
              <span>Theme</span>
              <SegmentedControl label="Theme" value={appearance.theme} disabled={appearanceSaving}
                options={[{ value: 'yomi', label: 'Yomi' }, { value: 'ink', label: 'Ink' }, { value: 'paper', label: 'Paper' }]}
                onChange={theme => { if (theme !== appearance.theme) onAppearanceChange({ theme }); }} />
            </div>
            <div className="flex flex-wrap items-center justify-between gap-2">
              <span>Accent</span>
              <SegmentedControl label="Accent" value={appearance.accent} disabled={appearanceSaving}
                options={[{ value: 'default', label: 'Theme default' }, { value: 'mint', label: 'Mint' }, { value: 'coral', label: 'Coral' }]}
                onChange={accent => { if (accent !== appearance.accent) onAppearanceChange({ accent }); }} />
            </div>
          </section>
          <div className="contents @min-[66rem]:grid @min-[66rem]:gap-4">
            <section className="surface grid content-start gap-3 p-4 sm:p-5" aria-labelledby="pagination-heading">
              <SectionHeader id="pagination-heading" title="Lists" />
              <div className="max-w-56"><PageSizeSetting /></div>
            </section>
            <section className="surface grid content-start gap-3 p-4 sm:p-5" aria-labelledby="server-details">
              <SectionHeader id="server-details" title="Primary server" />
              <dl className="m-0">
                <dt className="text-sm">Server ID</dt>
                <dd><code>{serverId}</code></dd>
              </dl>
            </section>
          </div>
          <ReaderAccessSettings onSignedOut={onSignedOut} />
        </div>
      </div>
      <MetadataProviderSettings onSignedOut={onSignedOut} />
      <ReaderProfilesSetting onSignedOut={onSignedOut} />
    </>
  );
}

function ReaderOverlay({ origin, children }: { origin?: string; children: ReactNode }) {
  const dialog = useRef<HTMLDialogElement>(null);
  useLayoutEffect(() => {
    const overlay = dialog.current;
    if (!overlay) return;
    const previous = document.activeElement;
    const { scrollX, scrollY } = window;
    overlay.showModal();
    return () => {
      overlay.close();
      window.scrollTo({ left: scrollX, top: scrollY, behavior: 'instant' });
      if (previous instanceof HTMLElement && previous.isConnected) previous.focus({ preventScroll: true });
    };
  }, []);
  return origin ? <dialog ref={dialog} aria-label="Reader" className="fixed inset-0 m-0 h-dvh max-h-none w-screen max-w-none overflow-hidden border-0 bg-reader-canvas p-0"
    onCancel={event => { event.preventDefault(); navigate(origin); }}>{children}</dialog> : children;
}

export function Workspace({ location, serverId, signingOut, serverUnavailable, onSignOut, onSignedOut, appearance, appearanceSaving, onAppearanceChange }: {
  location: string;
  serverId: string;
  signingOut: boolean;
  serverUnavailable: boolean;
  onSignOut: () => void;
  onSignedOut: () => void;
  appearance: Appearance;
  appearanceSaving: boolean;
  onAppearanceChange: (change: Partial<Appearance>) => void;
}) {
  const [compact, setCompact] = useState(false);
  const queryStart = location.indexOf('?');
  const reader = readerLocation(webPath(queryStart < 0 ? location : location.slice(0, queryStart)));
  const origin = reader ? readerOrigin() : undefined;
  const workspaceLocation = origin ?? location;
  const path = webPath(workspaceLocation.split('?', 1)[0]!);
  const view = currentDestination(path);
  const series = seriesLocation(path);
  const intakeSeries = seriesLocation(path, 'intake');
  const tools = toolsLocation(path);

  useEffect(() => { window.scrollTo(0, 0); }, [workspaceLocation]);

  let readerPanel: ReactNode;
  if (reader) {
    const { contentId, intake, rootId, seriesKey } = reader;
    const scoped = !!(rootId && seriesKey);
    const query = new URLSearchParams(queryStart < 0 ? '' : location.slice(queryStart));
    const file = query.get('file');
    const doNotTrack = intake || query.get('doNotTrack') === 'true';
    const back = origin ?? (intake ? scoped ? intakeSeriesHref(rootId, seriesKey) : '/intake'
      : scoped ? seriesHref(rootId, seriesKey) : '/library');
    const backLabel = origin ? intakeSeries || series ? 'Back to series' : `Back to ${view.title.toLowerCase()}`
      : intake ? 'Back to intake' : scoped ? 'Back to series' : 'Back to library';
    readerPanel = <ReaderOverlay origin={origin}><WorkspacePanel key={location} loading="Opening reader…"><Reader
      contentId={contentId} onSignedOut={onSignedOut} rootId={rootId} seriesKey={seriesKey}
      fileId={file && /^[a-f0-9]{32}$/i.test(file) ? file : undefined}
      intake={intake} doNotTrack={doNotTrack} resumeEnding={!doNotTrack && query.get('atEnding') === 'true'}
      releaseContext={{ chapter: query.get('chapter') ?? undefined, volume: query.get('volume'), release: query.get('release'),
        node: query.get('node'), whole: query.get('whole') === 'true', fallbackWindow: query.get('fallbackWindow') ?? undefined,
        returnRelease: query.get('returnRelease') ?? undefined, ignoreReleasePolicy: query.get('unmanagedOrder') === 'true',
        startRelease: query.get('startRelease') === 'true' }}
      switchFrom={query.get('fromContent') ?? undefined} switchPage={query.get('fromPage') ?? undefined}
      switchManifest={query.get('fromManifest') ?? undefined}
      back={back} backLabel={backLabel} /></WorkspacePanel></ReaderOverlay>;
  }

  return <>
    {(!reader || origin) && <div className={`min-h-svh desktop:grid ${compact ? 'desktop:grid-cols-[4.5rem_minmax(0,1fr)]' : 'desktop:grid-cols-[14.5rem_minmax(0,1fr)]'}`}>
      <header className="border-b border-line bg-sidebar px-4 pt-[max(.75rem,env(safe-area-inset-top))] pb-3 desktop:hidden">
        <WebLink href="/" className="inline-flex rounded-xl no-underline"><Brand /></WebLink>
      </header>
      <aside aria-label="Yomifold Server" className="sticky top-0 hidden h-svh flex-col gap-5 overflow-y-auto border-e border-line bg-sidebar
        px-3.5 pt-5 pb-4 desktop:flex">
        <WebLink href="/" className="flex min-h-11 items-center rounded-xl no-underline"><Brand compact={compact} /></WebLink>
        <nav id="sidebar-navigation" className="grid gap-5" aria-label="Library views">
          {sidebarSections.map(section => (
            <div key={section} className="grid gap-1.5">
              {!compact && <span className="px-2 text-[.65rem] font-semibold tracking-[.16em] text-muted uppercase">{section}</span>}
              {destinations.filter(item => item.section === section).map(item => item.id === 'tools' ?
                <ToolsMenu key={item.id} active={tools?.module} compact={compact} /> :
                <NavigationItem key={item.id} destination={item} current={view.id === item.id} compact={compact} />)}
            </div>
          ))}
        </nav>
        <div className="mt-auto grid gap-1 border-t border-line pt-3">
          <Button variant="ghost" align={compact ? 'center' : 'start'} icon={compact ? PanelLeftOpen : PanelLeftClose}
            aria-expanded={!compact} aria-controls="sidebar-navigation" aria-label={compact ? 'Expand sidebar' : 'Collapse sidebar'}
            title={compact ? 'Expand sidebar' : undefined} size={compact ? 'compact' : 'regular'} onClick={() => setCompact(value => !value)}>
            {!compact && 'Collapse sidebar'}
          </Button>
          <Button variant="ghost" align={compact ? 'center' : 'start'} icon={LogOut} onClick={onSignOut} disabled={signingOut}
            aria-label={compact ? 'Sign out' : undefined} title={compact ? 'Sign out' : undefined} size={compact ? 'compact' : 'regular'}>
            {!compact && (signingOut ? 'Signing out…' : 'Sign out')}
          </Button>
        </div>
      </aside>
      <main className="min-w-0 px-[clamp(1rem,3vw,3rem)] pt-[clamp(1.5rem,4vw,3rem)]
        pb-[calc(6rem+env(safe-area-inset-bottom))] wrap-anywhere desktop:pb-10">
        {view.id === 'browse' ? <Browse onSignedOut={onSignedOut} /> : <Catalog view={view.id} title={view.title} section={view.section} onSignedOut={onSignedOut} series={series}
          intakeSeries={intakeSeries} tools={tools} serverUnavailable={serverUnavailable}>
          {view.id === 'settings' && <SettingsDetails appearance={appearance} appearanceSaving={appearanceSaving}
            onAppearanceChange={onAppearanceChange} serverId={serverId} onSignedOut={onSignedOut} />}
        </Catalog>}
      </main>
      <MobileNavigation location={workspaceLocation} view={view.id} tools={tools?.module} signingOut={signingOut} onSignOut={onSignOut} />
    </div>}
    {readerPanel}
  </>;
}
