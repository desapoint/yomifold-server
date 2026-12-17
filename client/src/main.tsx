import { useCallback, useEffect, useEffectEvent, useState } from 'react';
import type { FormEvent } from 'react';
import { createRoot } from 'react-dom/client';
import { useAppearance } from './appearance';
import { clearCsrfToken, csrfFetch, csrfSessionChanged } from './api';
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
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const notify = useToast();
  const returnToSignIn = useCallback(() => {
    clearCsrfToken();
    setConnection('signed-out');
  }, []);
  const signedIn = typeof connection === 'object' && 'id' in connection;
  const { appearance, saving: appearanceSaving, refreshAppearance, saveAppearance } = useAppearance(signedIn, returnToSignIn);
  usePersistentToast('server-connection', 'error', serverUnavailable === false ? null : serverUnavailable && 'Could not reach the server. Retrying…');

  const probeServer = useEffectEvent(async (signal: AbortSignal) => {
    if (connection === 'checking' || connection === 'unavailable') {
      const [next, reachable] = await Promise.all([loadServer(signal), refreshAppearance(signal)]);
      if (signal.aborted || next === 'unavailable' || !reachable) return false;
      setConnection(next);
      return true;
    }

    // Appearance is public, so this also checks reachability while signed out.
    return refreshAppearance(signal);
  });

  useEffect(() => {
    const request = new AbortController();
    let timer: number | undefined;
    let checking = false;

    async function checkConnection() {
      if (checking || request.signal.aborted) return;
      checking = true;
      window.clearTimeout(timer);
      const signal = AbortSignal.any([request.signal, AbortSignal.timeout(5_000)]);
      const reachable = await probeServer(signal).catch(() => false);
      if (request.signal.aborted) return;
      setServerUnavailable(!reachable);
      if (!reachable) setConnection(current => current === 'checking' ? 'unavailable' : current);
      checking = false;
      timer = window.setTimeout(checkConnection, reachable ? 5_000 : 2_000);
    }

    function checkVisibleTab() {
      if (document.visibilityState === 'visible') void checkConnection();
    }

    void checkConnection();
    window.addEventListener('offline', checkConnection);
    window.addEventListener('online', checkConnection);
    document.addEventListener('visibilitychange', checkVisibleTab);
    return () => {
      request.abort();
      window.clearTimeout(timer);
      window.removeEventListener('offline', checkConnection);
      window.removeEventListener('online', checkConnection);
      document.removeEventListener('visibilitychange', checkVisibleTab);
    };
  }, [connectionAttempt]);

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
