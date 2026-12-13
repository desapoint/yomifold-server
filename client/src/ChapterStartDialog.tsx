import { BookOpen, Image } from 'lucide-react';
import { useEffect, useId, useState } from 'react';
import { getCsrfToken } from './api';
import { ROOTS_URL, seriesReaderHref } from './library';
import { PagePickerDialog } from './PagePickerDialog';
import { useToast } from './Toast';
import { ActionLink, Button, Modal, ModalFooter } from './ui';

type ChapterStart = { chapterId: string; chapter: string; volume: string; page: number | null };
type ChapterStartReview = { pageCount: number; chapters: ChapterStart[]; revision: string };

export function ChapterStartDialog({ rootId, seriesKey, fileId, contentId, path, onClose, onSignedOut }: {
  rootId: string; seriesKey: string; fileId: string; contentId: string; path: string;
  onClose: () => void; onSignedOut: () => void;
}) {
  const form = useId();
  const endpoint = `${ROOTS_URL}/${rootId}/series/${seriesKey}/chapter-starts/${fileId}?${new URLSearchParams({ contentId })}`;
  const [review, setReview] = useState<ChapterStartReview | null>(null);
  const [values, setValues] = useState<Record<string, string>>({});
  const [picking, setPicking] = useState<ChapterStart | null>(null);
  const [error, setError] = useState('');
  const [reload, setReload] = useState(0);
  const [stale, setStale] = useState(false);
  const [saving, setSaving] = useState(false);
  const notify = useToast();

  useEffect(() => {
    const request = new AbortController();
    async function load() {
      setReview(null);
      setError('');
      setStale(false);
      try {
        const response = await fetch(endpoint, { signal: request.signal });
        if (response.status === 401) return onSignedOut();
        if (!response.ok) {
          const failure = await response.json().catch(() => null) as { message?: string } | null;
          throw Error(failure?.message ?? 'Could not load chapter starts.');
        }
        const result = await response.json() as ChapterStartReview;
        if (request.signal.aborted) return;
        setReview(result);
        setValues(Object.fromEntries(result.chapters.map(row => [row.chapterId, row.page?.toString() ?? ''])));
      } catch (failure) {
        if (!request.signal.aborted) setError(failure instanceof Error ? failure.message : 'Could not load chapter starts.');
      }
    }
    void load();
    return () => request.abort();
  }, [endpoint, onSignedOut, reload]);

  const changed = review?.chapters.some(row => values[row.chapterId] !== (row.page?.toString() ?? ''));
  const chapterLabel = (row: ChapterStart) => `${row.volume ? `Vol. ${row.volume} · ` : ''}Chapter ${row.chapter}`;
  function setStart(id: string, page: string) {
    setValues(current => ({ ...current, [id]: page }));
    setError('');
  }
  async function save() {
    if (!review || !changed || stale || saving) return;
    const starts = Object.fromEntries(Object.entries(values).filter(([, value]) => value !== '')
      .map(([id, value]) => [id, Number(value)]));
    const pages = Object.values(starts);
    if (pages.some(page => !Number.isInteger(page) || page < 1 || page > review.pageCount) || new Set(pages).size !== pages.length) {
      setError('Use a different starting page within the file for each chapter.');
      return;
    }
    setError('');
    setSaving(true);
    try {
      const response = await fetch(endpoint, { method: 'PUT', headers: {
        'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken(),
      }, body: JSON.stringify({ revision: review.revision, starts }) });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        if (response.status === 409) setStale(true);
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw Error(failure?.message ?? 'Could not save chapter starts.');
      }
      onClose();
      notify('success', 'Chapter starts saved.');
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'Could not save chapter starts.');
    } finally { setSaving(false); }
  }

  return <><Modal title="Set chapter starts" onClose={() => { if (!saving) onClose(); }}>
    <div className="grid gap-3">
      <strong className="text-sm wrap-anywhere">{path}</strong>
      {!review && !error && <p role="status" className="m-0 text-sm text-muted">Loading chapters and pages…</p>}
      {review && <form id={form} className="grid gap-3" onSubmit={event => { event.preventDefault(); void save(); }}>
        <p className="m-0 text-sm text-muted">Choose the first page of each chapter. The {review.pageCount} archive pages include covers and extras. Leave a start blank to use the automatic reader entry.</p>
        <div className="action-row">
          <ActionLink variant="secondary" icon={BookOpen} target="_blank" rel="noopener"
            href={seriesReaderHref(contentId, rootId, seriesKey, false, { fileId, doNotTrack: true })}>Preview file in new tab</ActionLink>
        </div>
        <ul className="m-0 grid list-none divide-y divide-line rounded-lg border border-line p-0">
          {review.chapters.map(row => <li key={row.chapterId} className="grid gap-2 px-3 py-2 sm:grid-cols-[minmax(0,1fr)_auto] sm:items-center">
            <label className="grid grid-cols-[minmax(0,1fr)_5rem] items-center gap-2">
              <span className="min-w-0 text-sm wrap-anywhere">
                <strong>{chapterLabel(row)}</strong>
                <span className="block text-xs text-muted">Start page</span>
              </span>
              <input type="number" inputMode="numeric" min={1} max={review.pageCount} step={1} placeholder="Auto"
                disabled={saving || stale} value={values[row.chapterId]}
                onChange={event => setStart(row.chapterId, event.target.value)} />
            </label>
            <div className="action-row">
              <Button icon={Image} variant="secondary" size="compact" disabled={saving || stale}
                aria-label={`Choose start page for ${chapterLabel(row)}`} onClick={() => setPicking(row)}>Choose page</Button>
              {!!values[row.chapterId] && <Button variant="ghost" size="compact" disabled={saving || stale}
                aria-label={`Use automatic start for ${chapterLabel(row)}`} onClick={() => setStart(row.chapterId, '')}>Use auto</Button>}
            </div>
          </li>)}
        </ul>
      </form>}
      {error && <div className="action-row">
        <p role="alert" className="m-0 text-sm text-danger">{error}</p>
        {(!review || stale) && <Button variant="secondary" onClick={() => setReload(value => value + 1)}>Reload</Button>}
      </div>}
    </div>
    <ModalFooter>
      <Button variant="secondary" disabled={saving} onClick={onClose}>Cancel</Button>
      <Button type="submit" form={form} disabled={saving || stale || !changed}>{saving ? 'Saving…' : 'Save chapter starts'}</Button>
    </ModalFooter>
  </Modal>
  {picking && review && <PagePickerDialog title={`Choose start page for ${chapterLabel(picking)}`}
    pageCount={review.pageCount} initialPage={Number(values[picking.chapterId]) || 1}
    pageAt={page => ({ url: `/api/reader/${contentId}/pages/${page - 1}`, detail: path })}
    chooseLabel="Use as chapter start" onClose={() => setPicking(null)}
    onChoose={page => { setStart(picking.chapterId, String(page)); setPicking(null); }} />}</>;
}
