import { useEffect, useRef, useState } from 'react';
import { coverageChange, coverageLabels } from './fileCoverage';
import type { CoverageFields, CoverageFile, CoverageTarget } from './fileCoverage';
import { CoverageFieldInputs, saveCoverageChanges } from './FileCoverageEditor';
export type { FileCoverageState } from './fileCoverage';
import { ROOTS_URL } from './library';
import { useToast } from './Toast';

type Labels = CoverageFields;
type Draft = Labels & CoverageTarget & { original: Labels; suggested?: boolean };

const batchLimit = 500;

export function useBulkFileCoverage(rootId: string, published: boolean, onSignedOut: () => void, onSaved: () => void) {
  const [drafts, setDrafts] = useState<Map<string, Draft> | null>(null);
  const [busy, setBusy] = useState(false);
  const [suggesting, setSuggesting] = useState(false);
  const suggestionRequest = useRef<AbortController | null>(null);
  const notify = useToast();

  useEffect(() => () => suggestionRequest.current?.abort(), []);

  function update(file: CoverageFile, field: keyof Labels, value: string) {
    const { coverage, contentId } = file;
    if (!coverage || !contentId) return;

    setDrafts(current => {
      if (!current) return current;
      const entries = new Map(current);
      const original = coverageLabels(coverage);
      const existing = current.get(contentId) ?? {
        fileId: file.id, contentId, seriesKey: file.seriesKey, revision: coverage.revision, original, ...original,
      };
      const next = { ...existing, [field]: value, suggested: false };
      if (next.volume === existing.original.volume && next.chapters === existing.original.chapters) entries.delete(contentId);
      else entries.set(contentId, next);
      return entries;
    });
  }

  async function suggest(query: URLSearchParams) {
    if (!drafts || busy || suggestionRequest.current) return;
    const available = batchLimit - drafts.size;
    if (available <= 0) {
      notify('error', 'Apply or cancel the current batch before adding more suggestions.');
      return;
    }
    const request = new AbortController();
    suggestionRequest.current = request;
    setSuggesting(true);
    const proposed = new Map<string, Draft>();
    const evidence = new Map<string, string>();
    const ambiguous = new Set<string>();
    const params = new URLSearchParams(query);
    params.set('suggestCoverage', 'true');
    const limit = 100;
    params.set('limit', String(limit));
    try {
      for (let offset = 0; ; offset += limit) {
        params.set('offset', String(offset));
        const response = await fetch(`${ROOTS_URL}/${rootId}/files?${params}`, { signal: request.signal });
        if (response.status === 401) return onSignedOut();
        if (!response.ok) throw new Error('Could not load coverage suggestions.');
        const { items, total } = await response.json() as { items: CoverageFile[]; total: number };
        for (const { id, contentId, seriesKey, coverage } of items) {
          if (!contentId || !coverage || drafts.has(contentId) || coverage.multipleVolumes) continue;
          const labels = coverageLabels(coverage.suggestion ?? coverage);
          const comparable = labels.volume || labels.chapters ? JSON.stringify(labels) : null;
          if (!comparable) continue;
          const previous = evidence.get(contentId);
          if (previous && previous !== comparable) ambiguous.add(contentId);
          evidence.set(contentId, comparable);
          if (coverage.suggestion && !proposed.has(contentId)) {
            proposed.set(contentId, { fileId: id, contentId, seriesKey, revision: coverage.revision,
              original: coverageLabels(coverage), ...labels, suggested: true });
          }
        }
        if (offset + limit >= total || items.length === 0) break;
      }
      if (request.signal.aborted) return;
      const candidates = [...proposed].filter(([id]) => !ambiguous.has(id));
      const added = candidates.slice(0, available);
      if (added.length === 0) {
        notify('success', 'No missing assignments could be suggested from these filenames.');
        return;
      }
      setDrafts(new Map([...drafts, ...added]));
      notify('success', added.length < candidates.length
        ? `Added ${added.length} suggestions to this batch. Run suggestions again after applying these changes.`
        : `Added ${added.length} ${added.length === 1 ? 'suggestion' : 'suggestions'}. Review the draft before applying changes.`);
    } catch (reason) {
      if (!request.signal.aborted) notify('error', reason instanceof Error ? reason.message : 'Could not load coverage suggestions.');
    } finally {
      if (suggestionRequest.current === request) {
        suggestionRequest.current = null;
        setSuggesting(false);
      }
    }
  }

  async function apply() {
    if (!drafts?.size || busy || suggesting) return;
    if (drafts.size > batchLimit) {
      notify('error', 'Apply changes to up to 500 releases at a time.');
      return;
    }
    setBusy(true);
    try {
      const changes = [...drafts.values()].map(draft => coverageChange(draft, draft));
      if (!await saveCoverageChanges(rootId, published, changes, onSignedOut)) return;
      setDrafts(null);
      notify('success', `Updated coverage for ${changes.length} ${changes.length === 1 ? 'release' : 'releases'}.`);
      onSaved();
    } catch (reason) {
      notify('error', reason instanceof Error ? reason.message : 'Could not apply coverage changes.');
    } finally {
      setBusy(false);
    }
  }

  function cancel() {
    suggestionRequest.current?.abort();
    suggestionRequest.current = null;
    setSuggesting(false);
    setDrafts(null);
  }

  return { drafts, busy, suggesting, update, apply, suggest, start: () => setDrafts(new Map()), cancel };
}

export function BulkCoverageRow({ file, editor, mappedCoverage }: { file: CoverageFile; editor: ReturnType<typeof useBulkFileCoverage>; mappedCoverage?: string }) {
  const { coverage, contentId, relativePath } = file;
  const draft = contentId ? editor.drafts?.get(contentId) : undefined;
  const editable = coverage;
  const disabled = editor.busy || editor.suggesting;
  return <li className="grid min-w-0 items-end gap-2.5 border-b border-line px-4 py-3 last:border-b-0
    @[40rem]:grid-cols-[minmax(0,1fr)_7rem_minmax(10rem,1fr)]">
    <div className="grid min-w-0 gap-0.5 self-center">
      <code className="text-sm wrap-anywhere">{relativePath}</code>
      {mappedCoverage && <span className="text-xs text-muted">Mapped coverage · {mappedCoverage}</span>}
      {draft && <span className="text-xs text-accent-readable">{draft.suggested ? 'Suggested from filename' : 'Edited'}</span>}
    </div>
    {editable ? <>
      <CoverageFieldInputs relativePath={relativePath} value={draft ?? coverageLabels(editable)}
        disabled={disabled} onChange={(field, value) => editor.update(file, field, value)} />
    </> : <p className="m-0 text-sm text-muted @[40rem]:col-span-2">
      Content identity unavailable.
    </p>}
  </li>;
}
