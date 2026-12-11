import { useEffect, useState } from 'react';
import { ArrowLeft, ArrowRight } from 'lucide-react';
import { Button } from './ui';

export function ReleaseSequencePreview({ url, query, onSignedOut }: {
  url: string; query: string; onSignedOut: () => void;
}) {
  const [sequence, setSequence] = useState<{ available: boolean; pageCount: number } | null>(null);
  const [page, setPage] = useState(0);
  const [error, setError] = useState('');

  useEffect(() => {
    const abort = new AbortController();
    void fetch(`${url}?${query}`, { signal: abort.signal }).then(async response => {
      if (response.status === 401) onSignedOut();
      if (!response.ok) throw new Error('Could not open the saved sequence.');
      const manifest = await response.json() as { available: boolean; pageCount: number };
      if (!abort.signal.aborted) setSequence(manifest);
    }).catch(() => {
      if (!abort.signal.aborted) setError('Could not open the saved sequence.');
    });
    return () => abort.abort();
  }, [url, query, onSignedOut]);

  return <section aria-label="Saved reading order" className="grid justify-items-center gap-3 rounded-lg border border-line p-3">
    {error && <p role="alert" className="m-0 text-sm text-danger">{error}</p>}
    {!sequence && !error && <p role="status" className="m-0 text-sm text-muted">Checking saved pages…</p>}
    {sequence && !sequence.available && <p className="m-0 text-sm text-muted">A source file is unavailable or has changed.</p>}
    {sequence?.available && sequence.pageCount === 0 && <p className="m-0 text-sm text-muted">There are no saved pages here.</p>}
    {sequence?.available && sequence.pageCount > 0 && <>
      <img src={`${url}/${page}?${query}`} alt={`Reading page ${page + 1}`}
        className="max-h-80 max-w-full object-contain" onError={() => setError('This page could not be opened.')} />
      <div className="action-row">
        <Button icon={ArrowLeft} variant="ghost" size="compact" aria-label="Previous preview page"
          disabled={page === 0} onClick={() => { setError(''); setPage(page - 1); }} />
        <span className="text-sm" role="status">{page + 1} of {sequence.pageCount}</span>
        <Button icon={ArrowRight} variant="ghost" size="compact" aria-label="Next preview page"
          disabled={page + 1 >= sequence.pageCount} onClick={() => { setError(''); setPage(page + 1); }} />
      </div>
    </>}
  </section>;
}
