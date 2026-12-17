import { useCallback, useEffect, useEffectEvent, useState } from 'react';
import type { FormEvent } from 'react';
import { createRoot } from 'react-dom/client';
import { useAppearance } from './appearance';
import { clearCsrfToken, csrfFetch, csrfSessionChanged } from './api';
import { monitorConnection } from './connectionMonitor';
import { installProviderPresentation, type ProviderPresentation } from './providerPresentation';
import { migrateHashBookmark, navigate, useWebLocation, webPath } from './navigation';
import { PageSizeProvider } from './PageSize';
import { Workspace } from './Workspace';
import { FirstRunSetup } from './FirstRunSetup';
import type { SetupStatus } from './FirstRunSetup';
import { ToastProvider, usePersistentToast, useToast } from './Toast';
import { ContainerUpdateNotice } from './SoftwareUpdates';
import { AuthLayout, Button, PageHeader } from './ui';
import './styles.css';

type Server = { id: string; metadataProviders?: ProviderPresentation[] };
type Connection = 'checking' | 'signed-out' | 'unavailable' | Server | SetupStatus;

async function loadServer(signal?: AbortSignal): Promise<Connection> {
  const response = await fetch('/api/server', { cache: 'no-store', signal });
  signal?.throwIfAborted();
  if (response.status === 401) {
    const setup = await fetch('/api/setup', { cache: 'no-store', signal });
    signal?.throwIfAborted();
    if (setup.status === 404) {
      leaveSetup();
      return 'signed-out';
    }
    return setup.ok ? setup.json() as Promise<SetupStatus> : 'unavailable';
  }
  if (!response.ok) return 'unavailable';
  leaveSetup();
  const server = await response.json() as Server;
  signal?.throwIfAborted();
  installProviderPresentation(server.metadataProviders ?? []);
  return server;
}

function leaveSetup() {
  if (webPath(window.location.pathname) === '/setup') navigate('/', { replace: true });
}

async function changeSession(method: 'POST' | 'DELETE', password?: string) {
  const response = await csrfFetch('/api/session', {
    method,
    headers: method === 'POST' ? { 'Content-Type': 'application/json' } : undefined,
    body: method === 'POST' ? JSON.stringify({ password }) : undefined,
  });
  if (response.ok) csrfSessionChanged();
  return response;
}

function App() {
  const location = useWebLocation();
  const [connection, setConnection] = useState<Connection>('checking');
  const [serverUnavailable, setServerUnavailable] = useState<boolean>();
  const [connectionAttempt, setConnectionAttempt] = useState(0);
  const [appearanceRefresh, setAppearanceRefresh] = useState<{ revision: string | null }>({ revision: null });
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const notify = useToast();
  const returnToSignIn = useCallback(() => {
    clearCsrfToken();
    setConnection('signed-out');
  }, []);
  const signedIn = typeof connection === 'object' && 'id' in connection;
  const { appearance, saving: appearanceSaving, saveAppearance } = useAppearance(signedIn, appearanceRefresh, returnToSignIn);
  usePersistentToast('server-connection', 'error', serverUnavailable === false ? null : serverUnavailable && 'Could not reach the server. Retrying…');

  const probeServer = useEffectEvent(async (signal: AbortSignal, reconnecting: boolean) => {
    let next: Connection | undefined;
    if (connection === 'checking' || connection === 'unavailable' ||
      (typeof connection === 'object' && 'libraryConfigured' in connection)) {
      next = await loadServer(signal);
      if (signal.aborted || next === 'unavailable') return false;
      if (typeof next === 'object' && 'libraryConfigured' in next) {
        // The setup process exposes health only after handing off to the configured server.
        setConnection(next);
        return true;
      }
    }

    const health = await fetch('/healthz', { cache: 'no-store', signal });
    if (!health.ok) return false;
    const { status } = await health.json() as { status?: string };
    if (signal.aborted || status !== 'ok') return false;
    const revision = health.headers.get('X-Yomifold-Appearance-Revision');
    // An upstream proxy may omit the revision. Keep refreshing appearance on successful probes in that case.
    setAppearanceRefresh(current => revision && revision === current.revision && !reconnecting ? current : { revision });
    if (next !== undefined) setConnection(next);
    return true;
  });

  useEffect(() => monitorConnection(
    (signal, reconnecting) => probeServer(signal, reconnecting),
    reachable => {
      setServerUnavailable(!reachable);
      if (!reachable) setConnection(current => current === 'checking' ? 'unavailable' : current);
    },
  ), [connectionAttempt]);

  async function signIn(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = event.currentTarget;
    const password = String(new FormData(form).get('password') ?? '');
    setBusy(true);
    setError('');
    try {
      const response = await changeSession('POST', password);
      if (response.status === 401) {
        setError('That password was not accepted.');
      } else if (response.status === 429) {
        setError('Too many attempts. Wait a minute and try again.');
      } else if (!response.ok) {
        setError('The server could not sign you in. Try again.');
      } else {
        form.reset();
        setConnection(await loadServer());
      }
    } catch (cause) {
      if (!(cause instanceof TypeError)) setError('The server could not sign you in. Try again.');
      setConnectionAttempt(current => current + 1);
    } finally {
      setBusy(false);
    }
  }

  async function signOut() {
    setBusy(true);
    setError('');
    try {
      const response = await changeSession('DELETE');
      if (response.ok || response.status === 401) {
        returnToSignIn();
      } else {
        notify('error', 'The server could not sign you out. Try again.');
      }
    } catch (cause) {
      if (!(cause instanceof TypeError)) notify('error', 'Could not sign out. Try again.');
      setConnectionAttempt(current => current + 1);
    } finally {
      setBusy(false);
    }
  }

  if (typeof connection === 'object' && 'libraryConfigured' in connection) {
    return (
      <AuthLayout>
        <FirstRunSetup libraryConfigured={connection.libraryConfigured} />
      </AuthLayout>
    );
  }

  if (typeof connection === 'object') {
    return <PageSizeProvider onSignedOut={returnToSignIn}>
      <ContainerUpdateNotice />
      <Workspace location={location} serverId={connection.id} signingOut={busy} serverUnavailable={serverUnavailable === true}
        onSignOut={signOut} onSignedOut={returnToSignIn} appearance={appearance} appearanceSaving={appearanceSaving}
        onAppearanceChange={saveAppearance} />
    </PageSizeProvider>;
  }

  return (
    <AuthLayout>
      <section className="surface auth-panel" aria-labelledby="server-heading">
        <PageHeader id="server-heading" section="Server access" title="Primary server" />
        {connection === 'checking' && <p role="status">Checking connection…</p>}
        {connection === 'unavailable' && <Button onClick={() => setConnectionAttempt(current => current + 1)}>Try again</Button>}
        {connection === 'signed-out' && (
          <form className="mt-4" onSubmit={signIn}>
            <label htmlFor="password">Owner password</label>
            <input id="password" name="password" type="password" autoComplete="current-password" required maxLength={256} />
            <Button type="submit" disabled={busy}>{busy ? 'Signing in…' : 'Sign in'}</Button>
          </form>
        )}
        {error && <p role="alert" className="error">{error}</p>}
      </section>
    </AuthLayout>
  );
}

migrateHashBookmark();
createRoot(document.getElementById('root')!).render(<ToastProvider><App /></ToastProvider>);
