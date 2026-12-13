import { Archive, ShieldCheck } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { DuplicateFileEvidence } from './DuplicateFileEvidence';
import { byteGroups, chapterKey, fileName, isBundle, matchingCoverage, sameVolume } from './duplicateCoverage';
import type { Chapter, CoverageChapter, CoverageFile, CoverageVolume } from './duplicateCoverage';
import { postFileOperation } from './FileOperations';
import type { Operation } from './FileOperations';
import { Button, Modal, ModalFooter } from './ui';
import type { ArchivePageCoverage } from './useArchiveEvidence';

export const MAX_MARKED_FILES = 50;
type Pair = { source: CoverageFile; keep: CoverageFile };
type Impact = { retainedPath: string; volume: string | null; chapters: Chapter[]; language: string | null; edition: string | null;
  archive?: ArchivePageCoverage | null };
type Preview = Pair & { plan?: Operation | null; impact?: Impact | null; error?: string | null };
type BatchPreview = Pick<Preview, 'plan' | 'impact' | 'error'> & { index: number };
type BatchResult = { id: string; result: Operation | null; error: string | null };
export type DuplicateScope = { kind: 'file'; file: CoverageFile } | { kind: 'chapter'; chapter: CoverageChapter } | { kind: 'volume'; volume: CoverageVolume } |
  { kind: 'copies'; pairs: Pair[]; explicit?: boolean };

const comparisonPath = (file: CoverageFile, other: CoverageFile) => file.rootId === other.rootId ? file.relativePath : file.fullPath;

export function exactCopyPairs(sources: CoverageFile[], retained: CoverageFile[]): Pair[] {
  const byHash = new Map<string, CoverageFile[]>();
  for (const file of retained) {
    if (!file.sha256) continue;
    const group = byHash.get(file.sha256) ?? [];
    group.push(file);
    byHash.set(file.sha256, group);
  }
  return sources.flatMap(source => {
    const keep = source.sha256 && byHash.get(source.sha256)?.find(file =>
      file.fileId !== source.fileId && file.size === source.size && matchingCoverage(source, file));
    return keep ? [{ source, keep }] : [];
  });
}

function quarantineCandidates(files: CoverageFile[], nearby: CoverageChapter[], rootId: string, focus?: CoverageFile) {
  const coveredFiles = new Set(nearby.flatMap(chapter => chapter.files.map(file => file.fileId)));
  const exactMatches = byteGroups(files.filter(file => file.rootId === rootId));
  const pairs: Pair[] = [];
  for (const group of exactMatches) {
    const remaining = [...group].sort((a, b) => Number(b.fileId === focus?.fileId) - Number(a.fileId === focus?.fileId));
    while (remaining.length > 1) {
      const keep = remaining.shift()!;
      const matches = remaining.filter(file => matchingCoverage(file, keep));
      for (const file of matches) remaining.splice(remaining.indexOf(file), 1);
      if (!focus || keep.fileId === focus.fileId || (isBundle(focus) && !isBundle(keep) &&
        [keep, ...matches].some(file => coveredFiles.has(file.fileId)))) {
        pairs.push(...matches.map(source => ({ source, keep })));
      }
    }
  }
  return pairs;
}

export function DuplicateBatch({ scope, files, chapters, colors, version, rootId, canReview, onClose, onChanged, onSignedOut }: {
  scope: DuplicateScope; files: CoverageFile[]; chapters: CoverageChapter[]; rootId: string;
  colors: Map<string, string>; version: string; canReview: boolean; onClose: () => void; onChanged: () => void; onSignedOut: () => void;
}) {
  const explicit = scope.kind === 'copies' && scope.explicit;
  const file = scope.kind === 'file' ? scope.file : undefined;
  const chapter = scope.kind === 'chapter' ? scope.chapter : undefined;
  const volumeCell = scope.kind === 'volume' ? scope.volume : undefined;
  const volume = file && isBundle(file);
  const [marked, setMarked] = useState<string[]>(() => scope.kind === 'copies'
    ? scope.pairs.slice(0, MAX_MARKED_FILES).map(item => item.source.fileId) : []);
  const [useTrash, setUseTrash] = useState(false);
  const [retention, setRetention] = useState('30');
  const [previews, setPreviews] = useState<Preview[] | null>(null);
  const [acknowledged, setAcknowledged] = useState(false);
  const [results, setResults] = useState<BatchResult[] | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const startedPreview = useRef(false);
  const keys = new Set(file?.chapters.map(chapterKey));
  const covered = chapters.filter(chapter => keys.has(chapter.key));
  const reviewFiles = chapter ? chapter.files.filter(item => !isBundle(item)) : volumeCell?.files ?? files;
  const candidates = !canReview ? [] : scope.kind === 'copies' ? scope.pairs : quarantineCandidates(reviewFiles, covered, file?.rootId ?? rootId, file);
  const volumeFiles = file && volume ? [file, ...files.filter(other => other.fileId !== file.fileId && sameVolume(file, other))] : volumeCell?.files ?? [];
  const ids = previews?.flatMap(item => item.plan ? [item.plan.id] : []) ?? [];
  const retainedPaths = new Set(previews?.flatMap(item => item.impact ? [item.impact.retainedPath] : []));
  const retentionDays = Number(retention);
  const validRetention = !useTrash || /^\d+$/.test(retention) && retentionDays >= 0 && retentionDays <= 3650;

  async function preview() {
    setBusy(true);
    setError('');
    const pairs = candidates.filter(item => marked.includes(item.source.fileId));
    try {
      const preview = await postFileOperation<BatchPreview[]>('/quarantine-batch-preview', onSignedOut, {
        items: pairs.map(pair => ({ rootId: pair.source.rootId, sourceFile: pair.source.fileId, keepRootId: pair.keep.rootId,
          keepFile: pair.keep.fileId, trashRetentionDays: useTrash ? retentionDays : undefined })),
      });
      if (preview) {
        setAcknowledged(false);
        setPreviews(preview.flatMap(result => {
          const pair = pairs[result.index];
          return pair ? [{ ...pair, plan: result.plan, impact: result.impact, error: result.error }] : [];
        }));
      }
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not verify these copies.');
    } finally {
      setBusy(false);
    }
  }

  useEffect(() => {
    if (!explicit || startedPreview.current) return;
    startedPreview.current = true;
    void preview();
  }, [explicit]);

  async function apply() {
    setBusy(true);
    setError('');
    try {
      setResults(await postFileOperation<BatchResult[]>('/batch-apply', onSignedOut, { ids }));
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not finish the selected operations. Check file operation history.');
    } finally {
      setBusy(false);
    }
  }

  function close() {
    if (busy) return;
    onClose();
    if (results?.some(item => item.result?.state === 'completed')) onChanged();
  }

  const trashOptions = <>
    <label className="flex items-center gap-2"><input type="checkbox" checked={useTrash} disabled={busy}
      onChange={event => { setUseTrash(event.target.checked); setPreviews(null); }} /> Track these copies in Managed trash</label>
    {useTrash && <label className="grid max-w-xs gap-1">Retention days (0 keeps indefinitely)
      <input type="number" value={retention} min={0} max={3650} disabled={busy}
        onChange={event => { setRetention(event.target.value); setPreviews(null); }} />
    </label>}
  </>;

  const title = explicit ? 'Review quarantine' : volumeCell ? `Compare volume ${volumeCell.volume}` : chapter ? 'Review chapter duplicates'
    : volume ? covered.length ? 'Review volume chapters' : 'Review volume duplicates' : 'Review exact copies';
  return <Modal title={title} wide onClose={close}>
    <div className="grid gap-4">
      {file && <p className="m-0 font-semibold wrap-anywhere">{fileName(file)}</p>}
      {volumeFiles.length > 1 && !previews && <details open={covered.length === 0} className="rounded-lg border border-line px-3 pb-2">
        <summary className="min-h-11 cursor-pointer py-2.5 font-semibold">Compare volume files ({volumeFiles.length})</summary>
        <DuplicateFileEvidence files={volumeFiles} colors={colors} version={version} onSignedOut={onSignedOut} />
      </details>}
      {chapter && <details open={previews === null} className="rounded-lg border border-line px-3">
        <summary className="min-h-11 cursor-pointer py-2.5 font-semibold">Chapter {chapter.chapter}{chapter.volume && ` · Vol. ${chapter.volume}`} files</summary>
        <ul aria-label="Chapter files and protection" className="m-0 grid list-none gap-2 pb-3 pl-0" role="list">
          {chapter.files.map(item => <li key={item.fileId} className="border-t border-line pt-2 text-sm wrap-anywhere">
            <strong>{item.relativePath}</strong>
            <p className="m-0 text-xs text-muted">{isBundle(item) ? 'Volume or bundle · Review from its file entry' : 'Standalone chapter'}</p>
          </li>)}
        </ul>
      </details>}
      {file && volume && <details open={previews === null} className="rounded-lg border border-line px-3">
        <summary className="flex min-h-11 cursor-pointer items-center font-semibold">Chapters covered by this file ({covered.length})</summary>
        <ul className="m-0 grid list-none gap-2 pb-3 pl-0" role="list">
          {covered.map(chapter => <li key={chapter.key} className="border-t border-line pt-2 text-sm">
            <strong>Chapter {chapter.chapter}{chapter.volume && ` · Vol. ${chapter.volume}`}</strong>
            <ul className="m-0 list-none pl-0 text-muted" role="list">
              {chapter.files.filter(other => other.fileId !== file.fileId).map(other => <li key={other.fileId} className="wrap-anywhere">{other.relativePath}</li>)}
              {chapter.files.length === 1 && <li>No other indexed release</li>}
            </ul>
          </li>)}
          {!covered.length && <li className="text-sm text-muted">Chapter coverage is unknown.</li>}
        </ul>
      </details>}
      {error && <p role="alert" className="m-0 text-danger">{error}</p>}
      {!previews && <>
        {candidates.length ? <>
          <p className="m-0 text-sm text-muted">{explicit
            ? 'The marked copies move to recoverable quarantine after confirmation.'
            : 'Select the copies to remove from the library. Each one moves to recoverable quarantine and keeps the listed matching file in place.'}</p>
          {!explicit && <div className="flex flex-wrap items-center gap-2">
            <Button variant="secondary" onClick={() => setMarked(candidates.slice(0, MAX_MARKED_FILES).map(item => item.source.fileId))}>Mark exact copies</Button>
            {marked.length > 0 && <Button variant="ghost" onClick={() => setMarked([])}>Clear marks</Button>}
          </div>}
          <ul role="list" className="m-0 grid list-none gap-2 p-0">
            {candidates.map(({ source, keep }) => <li key={source.fileId} className="rounded-lg border border-line p-2.5">
              <div className="flex min-h-11 items-start gap-2 text-sm">
                {!explicit && <input aria-label={`Quarantine ${source.fullPath}`} type="checkbox" className="min-h-0 p-0" checked={marked.includes(source.fileId)}
                  disabled={busy || (marked.length >= MAX_MARKED_FILES && !marked.includes(source.fileId))}
                  onChange={event => setMarked(previous => event.target.checked ? [...previous, source.fileId] : previous.filter(id => id !== source.fileId))} />}
                <span className="min-w-0 wrap-anywhere"><strong className="block">Move to quarantine · {explicit ? source.fullPath : comparisonPath(source, keep)}</strong>
                  <span className="text-muted">Keep · {explicit ? keep.fullPath : comparisonPath(keep, source)}</span></span>
              </div>
            </li>)}
          </ul>
          {trashOptions}
          {busy && <p className="m-0 text-sm text-muted" role="status">Verifying the selected paths…</p>}
          <ModalFooter>
            <Button icon={ShieldCheck} disabled={busy || !marked.length || !validRetention} onClick={() => void preview()}>Preview removal of {marked.length} {marked.length === 1 ? 'copy' : 'copies'}</Button>
          </ModalFooter>
        </> : <p className="m-0 text-sm text-muted">{canReview ? 'No exact copies with matching whole-file coverage in this review.' : 'Quarantine is available in scanned folders with managed file operations enabled.'}</p>}
      </>}
      {previews && <section aria-label="Confirm quarantine" className="grid gap-3">
        {ids.length > 0 && <div className="surface grid gap-1 p-3" aria-label="Batch impact" role="region">
          <strong>{ids.length} {ids.length === 1 ? 'copy' : 'copies'} to move · {retainedPaths.size} verified retained {retainedPaths.size === 1 ? 'path' : 'paths'}</strong>
          <p className="m-0 text-sm text-muted">Each approved copy keeps an identical release outside the batch. The retained files preserve their indexed chapter coverage, language and edition.</p>
        </div>}
        <ul role="list" className="m-0 grid list-none gap-2 p-0">
          {previews.map(({ source, keep, plan, impact, error: problem }) => {
            const result = results?.find(item => item.id === plan?.id);
            return <li key={source.fileId} className="grid gap-1 rounded-lg border border-line p-3 text-sm wrap-anywhere">
              <strong>Move to quarantine · {explicit ? source.fullPath : comparisonPath(source, keep)}</strong>
              <span className="text-muted">Keep · {explicit ? keep.fullPath : comparisonPath(keep, source)}</span>
              {impact && <span className="text-muted">{[
                impact.volume && `Volume ${impact.volume}`,
                impact.chapters.length ? `Chapters ${impact.chapters.map(chapter => chapter.chapter).join(', ')}` : 'Chapter coverage unknown',
                impact.language ? `Language ${impact.language}` : 'Language unknown',
                impact.edition ? `Edition ${impact.edition}` : 'Edition unknown',
              ].filter(Boolean).join(' · ')}</span>}
              {impact?.archive && <details className="text-muted">
                <summary className="cursor-pointer">{impact.archive.pageCount} pages retained · {impact.archive.unmappedPages} outside verified chapter ranges</summary>
                <ul className="mb-0 pl-5">{impact.archive.ranges.map(range => <li key={range.chapterId}>
                  {range.volume && `Volume ${range.volume} · `}Chapter {range.chapter} · pages {range.firstPage + 1}–{range.lastPage + 1}
                </li>)}</ul>
              </details>}
              {plan && <span className="font-mono text-xs text-muted">{plan.target}</span>}
              {(problem || result?.error) && <span role="status" className="text-warning">{problem ?? result?.error}</span>}
              {result?.result?.state === 'completed' && <span className="text-positive">Quarantined · Restore from file operation history</span>}
              {result?.result && result.result.state !== 'completed' && <span className="text-warning">{result.result.message ?? 'Review file operation history.'}</span>}
            </li>;
          })}
        </ul>
        {!results && <>
          {explicit && trashOptions}
          {ids.length > 0 && <label className="flex min-h-11 items-center gap-2">
            <input type="checkbox" className="min-h-0 p-0" checked={acknowledged} disabled={busy} onChange={event => setAcknowledged(event.target.checked)} />
            I reviewed the files to quarantine and the copies to retain.
          </label>}
          <ModalFooter>
            {ids.length > 0 && <Button icon={Archive} disabled={busy || !acknowledged} onClick={() => void apply()}>Confirm quarantine</Button>}
            <Button variant="secondary" disabled={busy} onClick={explicit ? close : () => setPreviews(null)}>Back to review</Button>
          </ModalFooter>
        </>}
      </section>}
    </div>
  </Modal>;
}
