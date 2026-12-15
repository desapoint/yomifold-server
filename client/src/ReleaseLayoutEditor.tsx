import { ArrowDown, ArrowUp, BookOpen, ChevronDown, ChevronRight, Copy, Focus, GripVertical, Image, Maximize2, Minimize2, Pencil, Plus, Redo2, Tag, Trash2, Undo2 } from 'lucide-react';
import { useEffect, useId, useMemo, useRef, useState } from 'react';
import { getCsrfToken } from './api';
import { SelectionCheckbox, selectionBetween } from './InventorySelection';
import { itemLabel, SourceTree, StructureTree } from './ReleaseMappingTrees';
import { seriesReaderHref } from './library';
import { PagePickerDialog } from './PagePickerDialog';
import { canonicalNumericLabel, comparePublicationLabels } from './publicationLabelOrder';
import { chapterRange } from './provisionalChapters';
import { Select } from './Select';
import { SimplePageMapping } from './SimplePageMapping';
import { pageRoles } from './ReleaseCorrespondenceEditor';
import type { ReleaseOverview, ReleasePortion, SourceSpan } from './ReleaseCorrespondenceEditor';
import { ReleaseCorrespondenceView } from './ReleaseCorrespondenceView';
import { ReleaseDeletionDialog } from './ReleaseDeletionDialog';
import { CopyReleaseChaptersDialog, ReleaseCoverageSummary, ReleaseManagementView } from './ReleaseManagementView';
import { ReleaseSequencePreview } from './ReleaseSequencePreview';
import { EditReleaseTags, EditSourceTags } from './ReleaseTagsEditor';
import type { ReleaseTags } from './ReleaseTagsEditor';
import type { MapFile } from './seriesStructure';
import { ActionLink, Button, Modal, ModalFooter, SegmentedControl } from './ui';

type PageReference = { contentId: string; manifest: string; index: number };
export type LayoutItem = { id: string; parentId: string | null; kind: 'volume' | 'chapter' | 'page'; label?: string;
  title?: string; page?: PageReference; extra?: boolean; role?: string; exclusive?: boolean; open?: boolean; fixedEnd?: boolean };
export type Layout = { name: string; language?: string; publisher?: string; description?: string; edition?: string;
  group?: string; cover?: PageReference; items: LayoutItem[]; correspondence?: ReleasePortion[];
  color?: ReleaseTags['color'] | null; censorship?: ReleaseTags['censorship'] | null; sourceType?: ReleaseTags['sourceType'] | null };
type DefaultSources = { mapped: number; alternatives: number; unavailable: number; beyondLayoutLimit: number };
type Edition = { id: string; revision: number; isDefault: boolean; layout: Layout; defaultSources?: DefaultSources };
type Summary = { id: string; revision: number; name: string; isDefault?: boolean };
type Revision = { revision: number; savedAt: string };
type MihonExport = { releaseId: string; order: 'layout' | 'number'; numbering: 'release' | 'sequential' };
type Draft = { baseline: Layout | null; revision: number; current: Layout; defaultSources?: DefaultSources };
type Edit = { before: Record<string, Layout>; after: Record<string, Layout> };
const visibleLimit = 80;
const assignmentModes = [{ value: 'add', label: 'Add' }, { value: 'move', label: 'Move' }] as const;
const archiveOrder = new Intl.Collator(undefined, { numeric: true });

type Location = { releaseId: string; id: string; parentId?: string | null; extra: boolean; manifest: string; index: number };
type Book = { manifestFingerprint: string; pageCount: number; spans: SourceSpan[]; roles: Record<number, string>;
  paths: string[]; assignments: Location[] };
type SourceRange = { fileId: string; first?: number; last?: number };
type MappingRequest = { sources: SourceRange[]; destination: string | null };
type MappingResult = { layout: Layout; assigned: number; unresolved: number;
  issues: { fileId: string; page?: number; message: string; canReview: boolean }[] };
const structureViews = [{ value: 'mapping', label: 'Map pages' },
  { value: 'correspondence', label: 'Correspondence' }, { value: 'management', label: 'Manage release' }] as const;
const mappingPanes = [{ value: 'source', label: 'Source files' }, { value: 'structure', label: 'Release layout' }] as const;
export type ReleaseWorkspaceView = typeof structureViews[number]['value'];
const filters = [{ value: 'unassigned', label: 'Unassigned' }, { value: 'assigned', label: 'Assigned' }, { value: 'all', label: 'All' }] as const;
const sourceScopes = [{ value: 'series', label: 'Entire series' }, { value: 'file', label: 'Current file' },
  { value: 'selected', label: 'Selected files' }, { value: 'volume', label: 'Volume' },
  { value: 'release', label: 'Files assigned to this release' }] as const;
type PublicationSource = { fileId: string; releaseId: string; mapped: boolean };

function releaseId() {
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, '0')).join('');
}

function emptyDraft(layout: Layout, revision: number, newRelease = false): Draft {
  return { baseline: newRelease ? null : layout, current: layout, revision };
}

function dirty(draft: Draft) {
  return JSON.stringify(draft.current) !== JSON.stringify(draft.baseline);
}

export function ReleaseLayoutEditor({ url, rootId, seriesKey, files: sourceFiles, initialFile, initialVolume, initialView = 'mapping', initialRelease, initialSimple = false, reportedTotal,
  onClose: closeEditor, onInventoryChanged, onSignedOut }: {
  url: string; rootId: string; seriesKey: string; files: MapFile[]; initialFile?: string; initialVolume?: string;
  initialView?: ReleaseWorkspaceView; initialRelease?: string; initialSimple?: boolean; reportedTotal?: number | null;
  onClose: () => void; onInventoryChanged: () => void; onSignedOut: () => void;
}) {
  const volumeForm = useId();
  const [releases, setReleases] = useState<Summary[]>([]);
  const [simple, setSimple] = useState(initialSimple);
  const [drafts, setDrafts] = useState<Record<string, Draft>>({});
  const [selected, setSelected] = useState('');
  const [assignedSources, setAssignedSources] = useState<PublicationSource[]>([]);
  const [destination, setDestination] = useState<string | null>(null);
  const [assignmentMode, setAssignmentMode] = useState<'move' | 'add'>('add');
  const [dragged, setDragged] = useState<string | null>(null);
  const [mappedSelection, setMappedSelection] = useState<ReadonlySet<string>>(new Set());
  const mappedSelectionAnchor = useRef<string>(undefined);
  const mappedBranchAnchor = useRef<string>(undefined);
  const [editingNode, setEditingNode] = useState<string>();
  const [rolePage, setRolePage] = useState<string | null>(null);
  const [overviewOpen, setOverviewOpen] = useState(false);
  const [overview, setOverview] = useState<ReleaseOverview | null>(null);
  const [draftReport, setDraftReport] = useState<{ layout: Layout; overview: ReleaseOverview }>();
  const [checkingDraft, setCheckingDraft] = useState(false);
  const [sequenceOpen, setSequenceOpen] = useState(false);
  const [mappedOffsets, setMappedOffsets] = useState<Record<string, number>>({});
  const [selectedFile, setSelectedFile] = useState(initialFile ?? '');
  const [showSourcePages, setShowSourcePages] = useState(!!initialFile);
  const [revealFile, setRevealFile] = useState(initialFile);
  const [books, setBooks] = useState<Record<string, Book>>({});
  const [maximized, setMaximized] = useState(false);
  const [panelWidth, setPanelWidth] = useState(38);
  const [view, setView] = useState<ReleaseWorkspaceView>(initialView);
  const [mappingPane, setMappingPane] = useState<typeof mappingPanes[number]['value']>('source');
  const placementPanel = useRef<HTMLElement>(null);
  const tagsEdited = useRef(false);
  const [filter, setFilter] = useState<typeof filters[number]['value']>('all');
  const [includeOther, setIncludeOther] = useState(false);
  const [sourceSearch, setSourceSearch] = useState('');
  const [sourceScope, setSourceScope] = useState<typeof sourceScopes[number]['value']>(initialFile ? 'file' : initialVolume ? 'volume' : 'series');
  const [scopeVolume, setScopeVolume] = useState(initialVolume ?? '');
  const [linkedDestinations, setLinkedDestinations] = useState(!!initialFile || !!initialVolume);
  const [pickSource, setPickSource] = useState<'first' | 'last' | null>(null);
  const [structureSearch, setStructureSearch] = useState('');
  const [destinationSearch, setDestinationSearch] = useState('');
  const [checkedFiles, setCheckedFiles] = useState<ReadonlySet<string>>(new Set());
  const [checkedSourcePages, setCheckedSourcePages] = useState<ReadonlySet<string>>(new Set());
  const [expandedNodes, setExpandedNodes] = useState<ReadonlySet<string>>(new Set());
  const [openMappedGroups, setOpenMappedGroups] = useState<ReadonlySet<string>>(new Set());
  const [sourceDrag, setSourceDrag] = useState<SourceRange[] | null>(null);
  const [revealSource, setRevealSource] = useState<number | null>(null);
  const [revealMapped, setRevealMapped] = useState<string | null>(null);
  const [locationsToShow, setLocationsToShow] = useState<Location[] | null>(null);
  const [moveFrom, setMoveFrom] = useState('');
  const [edits, setEdits] = useState<{ past: Edit[]; future: Edit[] }>({ past: [], future: [] });
  const [mapping, setMapping] = useState(false);
  const [review, setReview] = useState<MappingRequest | null>(null);
  const [placement, setPlacement] = useState<{ parent: string; sources: SourceRange[] } | null>(null);
  const [first, setFirst] = useState('1');
  const [last, setLast] = useState('1');
  const [chapterNumbers, setChapterNumbers] = useState<{ parentId: string | null; first: string; last: string }>();
  const [volumeNumber, setVolumeNumber] = useState<string | null>(null);
  const [history, setHistory] = useState<Revision[] | null>(null);
  const [error, setError] = useState('');
  const [mappingNotice, setMappingNotice] = useState('');
  const [mappingResults, setMappingResults] = useState<Record<string, MappingResult | null>>({});
  const [saving, setSaving] = useState(false);
  const [confirmClose, setConfirmClose] = useState(false);
  const [removal, setRemoval] = useState<{ id: string; revision: number }>();
  const [copyChapters, setCopyChapters] = useState(false);
  const [removedPaths, setRemovedPaths] = useState<ReadonlySet<string>>(new Set());
  const [assignmentRevision, setAssignmentRevision] = useState(0);
  const [mihon, setMihon] = useState<MihonExport | null>(null);
  const [exportOpen, setExportOpen] = useState(false);
  const initialScope = useRef({ file: initialFile, volume: initialVolume });
  const destinationByRelease = useRef<Record<string, { destination: string | null; offsets: Record<string, number>;
    selection: ReadonlySet<string>; expanded: ReadonlySet<string>; open: ReadonlySet<string> }>>({});
  const files = useMemo(() => sourceFiles.filter(file => !removedPaths.has(file.relativePath)), [sourceFiles, removedPaths]);
  const filesById = useMemo(() => new Map(files.map(file => [file.id, file])), [files]);

  const draft = drafts[selected];
  const autoMapResult = mappingResults[selected];
  const summary = releases.find(item => item.id === selected);
  const layout = draft?.current;
  const draftCoverage = draftReport?.layout === layout ? draftReport?.overview : undefined;
  const savedCoverageApplies = !!draft?.baseline && layout?.items === draft.baseline.items &&
    layout?.correspondence === draft.baseline.correspondence && layout?.cover === draft.baseline.cover;
  const currentCoverage = draftCoverage ?? (savedCoverageApplies ? overview ?? undefined : undefined);
  const showOverview = overviewOpen || view !== 'mapping';
  const includeOverviewSources = view !== 'correspondence';
  const cover = layout?.cover;
  const savedCover = draft?.baseline?.cover;
  const revision = draft?.revision ?? 0;
  const coverUrl = cover && (revision > 0 && cover.contentId === savedCover?.contentId &&
    cover.manifest === savedCover.manifest && cover.index === savedCover.index
    ? `${url}/${selected}/cover?revision=${revision}`
    : `/api/reader/${cover.contentId}/pages/${cover.index}`);
  const nodes = useMemo(() => layout?.items.filter(item => item.kind !== 'page') ?? [], [layout]);
  const nodesById = useMemo(() => new Map(nodes.map(item => [item.id, item])), [nodes]);
  const filesByContent = new Map(files.map(file => [file.contentId, file.relativePath]));
  const source = filesById.get(selectedFile);
  const book = books[selectedFile] ?? null;
  const batchSize = checkedFiles.size;
  const batchLabel = `${batchSize.toLocaleString()} ${batchSize === 1 ? 'file' : 'files'}`;
  const destinationId = destination?.split(':')[0] ?? '';
  const parent = nodesById.has(destinationId) ? destinationId : null;
  const extras = destination?.endsWith(':extra') ?? false;
  const hasDestination = destination !== null && (!destinationId || parent !== null);
  function destinationLabel(id: string | null, isExtra = false) {
    const entry = id ? nodesById.get(id) : undefined;
    const volume = entry?.parentId ? nodesById.get(entry.parentId) : undefined;
    const heading = entry ? `${volume ? `${itemLabel(volume)} · ` : ''}${itemLabel(entry)}` : 'Series';
    return heading + (isExtra ? ' · Extras' : entry ? '' : ' pages');
  }
  const destinationOptions = nodes.map(item => ({ value: item.id, label: destinationLabel(item.id) }));
  const currentDestination = hasDestination ? destination || 'series' : 'choose';
  const visibleDestinations = destinationOptions.filter(option => option.value !== currentDestination &&
    option.label.toLowerCase().includes(destinationSearch.trim().toLowerCase())).slice(0, 50);
  const volumesForSelection = new Set((batchSize ? [...checkedFiles].map(id => filesById.get(id)?.coverage) : [source?.coverage])
    .map(coverage => coverage?.multipleVolumes ? null : coverage?.volume ?? null));
  const suggestedVolume = volumesForSelection.size === 1 ? [...volumesForSelection][0] : null;
  const suggestedVolumeNode = suggestedVolume ? nodes.find(node => node.kind === 'volume' && node.label === suggestedVolume) : undefined;
  const savedItems = revision > 0 ? draft?.baseline?.items : undefined;
  const savedChapter = !extras && parent && savedItems?.find(item => item.id === parent && item.kind === 'chapter' && !item.open);
  const chapterPage = savedChapter && savedItems?.find(item => item.parentId === savedChapter.id && item.page && !item.extra)?.page;
  const readPage = chapterPage || savedItems?.find(item => item.page && !item.extra)?.page;
  const readFile = readPage && files.find(file => file.contentId === readPage.contentId);
  const previewQuery = new URLSearchParams({ revision: String(revision), ...(parent && { node: parent }), ...(extras && { extras: 'true' }) });
  const itemsByDestination = useMemo(() => {
    const groups = new Map<string, LayoutItem[]>();
    for (const item of layout?.items ?? []) {
      const key = mappedDestination(item.parentId, !!item.extra);
      const group = groups.get(key) ?? [];
      if (!groups.has(key)) groups.set(key, group);
      group.push(item);
    }
    return groups;
  }, [layout?.items]);
  const items = itemsByDestination.get(mappedDestination(parent, extras)) ?? [];
  const selectedPages = (layout?.items ?? []).filter(item => item.page && mappedSelection.has(item.id));
  const selectedIds = new Set(selectedPages.map(item => item.id));
  const branchPageIds = useMemo(() => {
    const groups = new Map<string, string[]>();
    function add(key: string, id: string) {
      const group = groups.get(key) ?? [];
      if (!groups.has(key)) groups.set(key, group);
      group.push(id);
    }
    for (const item of layout?.items ?? []) {
      if (!item.page) continue;
      const parent = item.parentId ?? '';
      if (!parent || item.extra) add(parent + (item.extra ? ':extra' : ''), item.id);
      if (parent) {
        add(parent, item.id);
        const volume = nodesById.get(parent)?.parentId;
        if (volume) add(volume, item.id);
      }
    }
    return groups;
  }, [layout?.items, nodesById]);
  const activeChapter = parent && nodesById.get(parent)?.kind === 'chapter' && !extras ? nodesById.get(parent) : undefined;
  const chapterStatus = currentCoverage?.chapterDetails.find(chapter => chapter.id === activeChapter?.id);
  const changed = Object.entries(drafts).filter(([, value]) => dirty(value));
  const canSave = changed.length > 0 && changed.length <= 50 && changed.every(([, value]) => !!value.current.name.trim());
  const parentsWithChildren = new Set(layout?.items.map(item => item.parentId) ?? []);
  const locations = useMemo(() => {
    if (!source?.contentId || !book) return [];
    const result = book.assignments.filter(item => !drafts[item.releaseId] && item.manifest === book.manifestFingerprint);
    for (const [releaseId, draft] of Object.entries(drafts)) {
      for (const { id, parentId, extra, page } of draft.current.items) {
        if (page?.contentId === source.contentId && page.manifest === book.manifestFingerprint)
          result.push({ releaseId, id, parentId, extra: !!extra, manifest: page.manifest, index: page.index });
      }
    }
    return result;
  }, [book, drafts, source?.contentId]);
  const locationsByIndex = useMemo(() => {
    const result = new Map<number, Location[]>();
    for (const item of locations) {
      const group = result.get(item.index) ?? [];
      group.push(item);
      result.set(item.index, group);
    }
    return result;
  }, [locations]);
  const assigned = new Set(locations.filter(item => item.releaseId === selected).map(item => item.index)).size;
  const volumeOptions = useMemo(() => [...new Set([
    ...files.flatMap(file => file.coverage?.volume ? [file.coverage.volume] : []),
    ...nodes.flatMap(node => node.kind === 'volume' && node.label ? [node.label] : []),
    ...(initialVolume ? [initialVolume] : []),
  ])].sort((a, b) => a.localeCompare(b, undefined, { numeric: true })), [files, initialVolume, nodes]);
  const effectiveVolume = volumeOptions.includes(scopeVolume) ? scopeVolume : volumeOptions[0];
  const assignedToRelease = useMemo(() => new Set(assignedSources.filter(source => source.releaseId === selected)
    .map(source => source.fileId)), [assignedSources, selected]);
  const mappedInDraft = useMemo(() => new Set(layout?.items.flatMap(item => item.page ? [item.page.contentId] : [])), [layout]);
  const releaseSourceFiles = useMemo(() => files.filter(file => file.contentId &&
    (assignedToRelease.has(file.id) || mappedInDraft.has(file.contentId))), [assignedToRelease, files, mappedInDraft]);
  const releaseSourceIds = useMemo(() => new Set(releaseSourceFiles.map(file => file.id)), [releaseSourceFiles]);
  const unmappedAssignedFiles = files.filter(file => assignedToRelease.has(file.id) && file.contentId && !mappedInDraft.has(file.contentId));
  const mappedVolumeContents = useMemo(() => {
    const volumes = new Set(nodes.filter(item => item.kind === 'volume' && item.label === effectiveVolume).map(item => item.id));
    const parents = new Set([...volumes, ...nodes.flatMap(item => item.parentId && volumes.has(item.parentId) ? [item.id] : [])]);
    return new Set(layout?.items.flatMap(item => item.page && item.parentId && parents.has(item.parentId) ? [item.page.contentId] : []));
  }, [effectiveVolume, layout, nodes]);
  const scopedFiles = useMemo(() => files.filter(file => file.contentId && (
    sourceScope === 'series' || sourceScope === 'file' && file.id === selectedFile ||
    sourceScope === 'release' && releaseSourceIds.has(file.id) ||
    sourceScope === 'selected' && checkedFiles.has(file.id) || sourceScope === 'volume' &&
      (file.coverage?.volume === effectiveVolume || mappedVolumeContents.has(file.contentId)))),
    [checkedFiles, effectiveVolume, files, mappedVolumeContents, releaseSourceIds, selectedFile, sourceScope]);
  const sourceEntries = useMemo(() => {
    const inScope = new Set(scopedFiles.map(file => file.id));
    return files.filter(file => file.contentId && (file.id === revealFile || inScope.has(file.id) &&
      (file.id === selectedFile || file.relativePath.toLowerCase().includes(sourceSearch.trim().toLowerCase()))))
      .map(file => ({ value: file.id, path: file.relativePath,
        detail: assignedToRelease.has(file.id) && !mappedInDraft.has(file.contentId!)
          ? 'Assigned to this release · pages unmapped'
          : file.pageCount == null ? undefined : `${file.pageCount} ${file.pageCount === 1 ? 'page' : 'pages'}` }));
  }, [assignedToRelease, files, mappedInDraft, revealFile, scopedFiles, selectedFile, sourceSearch]);
  const listedFileIds = sourceEntries.map(entry => entry.value);
  const allListedSelected = listedFileIds.length > 0 && listedFileIds.every(id => checkedFiles.has(id));
  const showSourceDetails = sourceEntries.some(entry => entry.value === selectedFile);
  const structureNodes = useMemo(() => {
    if (!linkedDestinations || structureSearch.trim()) return nodes;
    const scopedContent = new Set(scopedFiles.map(file => file.contentId));
    const previewNodes = new Set([parent]);
    const populated = new Set<string>();
    for (const item of layout?.items ?? []) {
      if (!item.page || !item.parentId) continue;
      const volume = nodesById.get(item.parentId)?.parentId;
      populated.add(item.parentId);
      if (volume) populated.add(volume);
      if (scopedContent.has(item.page.contentId)) previewNodes.add(item.parentId);
    }
    for (const node of nodes) {
      if (!populated.has(node.id) || (sourceScope === 'volume' && node.kind === 'volume' && node.label === effectiveVolume))
        previewNodes.add(node.id);
    }
    for (const id of [...previewNodes]) if (id) previewNodes.add(nodesById.get(id)?.parentId ?? null);
    return nodes.filter(item => previewNodes.has(item.id) || (sourceScope === 'volume' && previewNodes.has(item.parentId) &&
      item.parentId && nodesById.get(item.parentId)?.label === effectiveVolume));
  }, [effectiveVolume, layout, linkedDestinations, nodes, nodesById, parent, scopedFiles, sourceScope, structureSearch]);
  const releaseNames = useMemo(() => new Map(releases.map(release =>
    [release.id, drafts[release.id]?.current.name ?? release.name])), [drafts, releases]);
  const releaseNodes = useMemo(() => new Map(Object.entries(drafts).map(([id, entry]) => [id,
    new Map(entry.current.items.filter(item => item.kind !== 'page').map(item => [item.id, item]))])), [drafts]);
  const sourcePages = useMemo(() => {
    const search = sourceSearch.toLowerCase();
    const fileMatches = source?.relativePath.toLowerCase().includes(search);
    return book?.paths.flatMap((path, index) => {
      const targets = locationsByIndex.get(index) ?? [];
      const here = targets.some(target => target.releaseId === selected);
      const other = targets.some(target => target.releaseId !== selected);
      const matches = filter === 'assigned' ? here : filter === 'unassigned' ? !here && (!other || includeOther) : true;
      if (index !== revealSource && (!matches || !fileMatches && !path.toLowerCase().includes(search))) return [];
      const detail = targets.length ? [...new Set(targets.map(target =>
        `${releaseNames.get(target.releaseId) ?? 'Release'} · ${locationLabel(target, releaseNodes)}`))].join(', ') : 'Unassigned';
      return [{ value: String(index), index, path, detail }];
    }) ?? [];
  }, [book, filter, includeOther, locationsByIndex, releaseNames, releaseNodes, revealSource, selected, source?.relativePath, sourceSearch]);
  const sourceRange = { fileId: selectedFile, first: +first - 1, last: +last - 1 };
  const validRange = !!book && Number.isInteger(+first) && Number.isInteger(+last) &&
    +first >= 1 && +first <= +last && +last <= book.pageCount;
  const checkedRanges = sourceRanges(selectedFile, [...checkedSourcePages].map(Number).sort((a, b) => a - b));
  const placementRanges = checkedRanges.length ? checkedRanges : validRange ? [sourceRange] : [];

  async function request<T>(path: string, init?: RequestInit) {
    const response = await fetch(path, init);
    if (response.status === 401) onSignedOut();
    if (!response.ok) {
      const failure = await response.json().catch(() => null) as { message?: string } | null;
      throw new Error(failure?.message ?? 'Could not update release layouts.');
    }
    return response.json() as Promise<T>;
  }

  function failed(failure: unknown) {
    setError(failure instanceof Error ? failure.message : 'Could not update release layouts.');
  }

  function setAutoMapResult(result: MappingResult | null) {
    setMappingResults(current => ({ ...current, [selected]: result }));
  }

  useEffect(() => {
    const abort = new AbortController();
    void fetch(url, { signal: abort.signal }).then(async response => {
      if (response.status === 401) onSignedOut();
      if (!response.ok) throw new Error('Could not load release layouts.');
      const available = await response.json() as Summary[];
      if (abort.signal.aborted) return;
      setReleases(available);
      setSelected(available.find(release => release.id === initialRelease)?.id ?? available[0]?.id ?? '');
    }).catch(failure => { if (!abort.signal.aborted) failed(failure); });
    return () => abort.abort();
  }, [url, onSignedOut, initialRelease]);

  useEffect(() => {
    const abort = new AbortController();
    void fetch(url + '/assigned-sources?includeDefault=true', { signal: abort.signal }).then(async response => {
      if (response.status === 401) return onSignedOut();
      if (!response.ok) throw new Error('Could not load the sources assigned during Import.');
      const result = await response.json() as PublicationSource[];
      if (!abort.signal.aborted) setAssignedSources(result);
    }).catch(failure => { if (!abort.signal.aborted) failed(failure); });
    return () => abort.abort();
  }, [url, onSignedOut, assignmentRevision]);

  const hasDraft = !!draft;
  useEffect(() => {
    if (!selected || hasDraft) return;
    const abort = new AbortController();
    void fetch(`${url}/${selected}`, { signal: abort.signal }).then(async response => {
      if (response.status === 401) onSignedOut();
      if (!response.ok) throw new Error('Could not load this release.');
      const edition = await response.json() as Edition;
      if (!abort.signal.aborted) setDrafts(current => ({ ...current, [edition.id]: {
        ...emptyDraft(edition.layout, edition.revision), defaultSources: edition.defaultSources,
      } }));
    }).catch(failure => { if (!abort.signal.aborted) failed(failure); });
    return () => abort.abort();
  }, [url, selected, hasDraft, onSignedOut]);

  useEffect(() => {
    if (!selected || !showOverview || summary?.revision === undefined || !draft || draft.baseline === null) return;
    const abort = new AbortController();
    setOverview(null);
    void fetch(`${url}/${selected}/overview?includeSources=${includeOverviewSources}`, { signal: abort.signal }).then(async response => {
      if (response.status === 401) onSignedOut();
      if (!response.ok) throw new Error('Could not load release coverage.');
      const details = await response.json() as ReleaseOverview;
      if (!abort.signal.aborted) setOverview(details);
    }).catch(failure => { if (!abort.signal.aborted) failed(failure); });
    return () => abort.abort();
  }, [url, selected, showOverview, includeOverviewSources, summary?.revision, draft?.baseline, onSignedOut]);

  const contentId = source?.contentId;
  const containingVolume = parent ? nodesById.get(parent)?.parentId : null;
  useEffect(() => {
    if (parent) setExpandedNodes(current => current.has(parent) && (!containingVolume || current.has(containingVolume))
      ? current : new Set([...current, parent, ...(containingVolume ? [containingVolume] : [])]));
  }, [parent, containingVolume]);

  useEffect(() => {
    if (!layout) return;
    const { file: fileId, volume } = initialScope.current;
    if (!fileId && !volume) return;
    initialScope.current = { file: undefined, volume: undefined };
    const file = files.find(item => item.id === fileId);
    const fromFile = !file?.coverage?.multipleVolumes ? file?.coverage?.volume : null;
    const volumeNode = layout.items.find(item => item.kind === 'volume' && item.label === (volume ?? fromFile));
    const mappedParents = new Set(file?.contentId ? layout.items.flatMap(item =>
      item.page?.contentId === file.contentId && !item.extra ? [item.parentId] : []) : []);
    const previous = mappedParents.size === 1 ? [...mappedParents][0] : undefined;
    if ((volumeNode || previous !== undefined) && destination === null) chooseDestination(volumeNode?.id ?? previous ?? '');
  }, [files, layout]);

  useEffect(() => {
    if (!contentId || book) return;
    const abort = new AbortController();
    const query = new URLSearchParams({ file: selectedFile });
    void fetch(`${url}/source/${contentId}?${query}`, { signal: abort.signal }).then(async response => {
      if (response.status === 401) onSignedOut();
      if (!response.ok) throw new Error('Could not inspect this source file.');
      const details = await response.json() as Book;
      if (!abort.signal.aborted) {
        setBooks(current => ({ ...current, [selectedFile]: details }));
      }
    }).catch(failure => { if (!abort.signal.aborted) failed(failure); });
    return () => abort.abort();
  }, [contentId, url, selectedFile, onSignedOut, book, revealSource]);

  useEffect(() => {
    if (!revealMapped || destination === null) return;
    const entries = itemsByDestination.get(destination) ?? [];
    const index = entries.filter(item => item.page).findIndex(item => item.id === revealMapped);
    const offset = index < 0 ? 0 : Math.floor(index / visibleLimit) * visibleLimit;
    if ((mappedOffsets[destination] ?? 0) !== offset) {
      setMappedOffsets(current => ({ ...current, [destination]: offset }));
      return;
    }
    const frame = requestAnimationFrame(() => {
      const element = document.getElementById('mapped-' + revealMapped);
      element?.focus({ preventScroll: true });
      element?.scrollIntoView({ block: 'nearest' });
    });
    return () => cancelAnimationFrame(frame);
  }, [revealMapped, destination, itemsByDestination, mappedOffsets]);

  function applyEdit(next: Record<string, Layout>, loaded: Record<string, Draft> = {}) {
    const previous = { ...drafts, ...loaded };
    const before = Object.fromEntries(Object.keys(next).map(id => [id, previous[id]!.current]));
    setError('');
    setDrafts(current => setLayouts({ ...current, ...loaded }, next));
    setEdits(current => ({ past: [...current.past, { before, after: next }], future: [] }));
  }

  function update(next: Layout) {
    if (draft) applyEdit({ [selected]: next });
  }

  function step(backward: boolean) {
    const edit = (backward ? edits.past : edits.future).at(-1);
    if (!edit) return;
    setDrafts(current => setLayouts(current, backward ? edit.before : edit.after));
    setEdits(backward ? { past: edits.past.slice(0, -1), future: [...edits.future, edit] }
      : { future: edits.future.slice(0, -1), past: [...edits.past, edit] });
  }

  function chooseFile(id: string, reveal: number | null = null) {
    if (id !== selectedFile) setCheckedSourcePages(new Set());
    setSelectedFile(id);
    setShowSourcePages(true);
    setRevealFile(reveal === null ? undefined : id);
    setRevealSource(reveal);
    setLocationsToShow(null);
    setFirst(String(reveal === null ? 1 : reveal + 1));
    setLast(String(reveal === null ? 1 : reveal + 1));
    const file = files.find(item => item.id === id);
    const volume = !file?.coverage?.multipleVolumes ? file?.coverage?.volume : null;
    const target = volume && nodes.find(node => node.kind === 'volume' && node.label === volume);
    if (target && !hasDestination) chooseDestination(target.id);
  }

  function chooseDestination(value: string | null) {
    setDestination(value);
    if (value !== null) setOpenMappedGroups(current => current.has(value) ? current : new Set([...current, value]));
    const node = value ? nodesById.get(value.split(':')[0]!) : undefined;
    if (node) setExpandedNodes(current => new Set([...current, node.id, ...(node.parentId ? [node.parentId] : [])]));
    setRolePage(null);
    setRevealMapped(null);
  }

  function toggleMappedEntries(value: string) {
    if (openMappedGroups.has(value)) {
      setOpenMappedGroups(current => toggle(current, value));
      setRevealMapped(null);
    } else chooseDestination(value);
  }

  function toggleNode(id: string) {
    if (expandedNodes.has(id)) setExpandedNodes(current => toggle(current, id));
    else if (containingVolume === id) setExpandedNodes(current => new Set([...current, id]));
    else chooseDestination(id);
  }

  function useVolume(label: string) {
    if (!layout) return;
    const existing = nodes.find(node => node.kind === 'volume' && canonicalNumericLabel(node.label ?? null) === label);
    if (existing) {
      chooseDestination(existing.id);
      return;
    }
    if (layout.items.length >= 16000) { setError('This release already contains 16,000 items.'); return; }
    const item: LayoutItem = { id: releaseId(), parentId: null, kind: 'volume', label };
    update({ ...layout, items: [...layout.items, item] });
    chooseDestination(item.id);
  }

  function selectSourceBoundary(boundary: 'first' | 'last', page: number) {
    setCheckedSourcePages(new Set());
    if (boundary === 'first') {
      setFirst(String(page));
      if (!last || +last < page) setLast(String(page));
    } else {
      setLast(String(page));
      if (!first || +first > page) setFirst(String(page));
    }
    setPickSource(null);
  }

  function showLocations(indices?: number[]) {
    const matches = indices ? indices.flatMap(index => locationsByIndex.get(index) ?? []) : locations;
    setLocationsToShow(matches);
    const ids = [...new Set(matches.map(location => location.releaseId))].filter(id => !drafts[id]).slice(0, 20);
    if (ids.length) void Promise.all(ids.map(async id => [id, await draftFor(id)] as const)).then(loaded => {
      setDrafts(current => ({ ...Object.fromEntries(loaded), ...current }));
    }).catch(failed);
  }

  function locateMapping(target: Location) {
    if (target.releaseId !== selected) select(target.releaseId);
    const preceding = drafts[target.releaseId]?.current.items.find(item => item.id === target.parentId)?.parentId;
    if (preceding) setExpandedNodes(current => new Set([...current, preceding]));
    setView('mapping');
    setMappingPane('structure');
    chooseDestination((target.parentId ?? '') + (target.extra ? ':extra' : ''));
    setRevealMapped(target.id);
    setLocationsToShow(null);
  }

  function locateSource(item: LayoutItem) {
    const page = item.page;
    const file = page && files.find(file => file.contentId === page.contentId);
    if (!page || !file) return setError('The mapped source is no longer in this series.');
    setView('mapping');
    setMappingPane('source');
    chooseFile(file.id, page.index);
  }

  function select(id: string) {
    if (selected) destinationByRelease.current[selected] = { destination, offsets: mappedOffsets, selection: mappedSelection,
      open: openMappedGroups, expanded: expandedNodes };
    const previous = destinationByRelease.current[id];
    setError('');
    setHistory(null);
    chooseDestination(previous?.destination ?? null);
    setMappingNotice('');
    setReview(null);
    setPlacement(null);
    setMoveFrom('');
    setOverview(null);
    setMappedOffsets(previous?.offsets ?? {});
    setOpenMappedGroups(previous?.open ?? new Set());
    setExpandedNodes(previous?.expanded ?? new Set());
    setMappedSelection(previous?.selection ?? new Set());
    mappedSelectionAnchor.current = undefined;
    mappedBranchAnchor.current = undefined;
    setEditingNode(undefined);
    setSelected(id);
  }

  function openChapterMapping(release: string, chapter: string) {
    if (release !== selected) select(release);
    setMappingPane('structure');
    chooseDestination(chapter);
    setView('mapping');
  }

  async function previewCoverage() {
    if (!layout || !selected || checkingDraft) return;
    setCheckingDraft(true);
    setError('');
    try {
      const coverage = await request<ReleaseOverview>(`${url}/${selected}/overview`, { method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ revision, layout }) });
      setDraftReport({ layout, overview: coverage });
    } catch (failure) { failed(failure); } finally { setCheckingDraft(false); }
  }

  function create(copy?: Layout, includePages = true, target?: string, chapters?: ReadonlySet<string>) {
    const id = releaseId();
    const volumes = new Set(chapters ? copy?.items.flatMap(item => chapters.has(item.id) && item.parentId ? [item.parentId] : []) : []);
    const source = copy?.items.filter(item => (includePages || item.kind !== 'page') &&
      (!chapters || chapters.has(item.id) || volumes.has(item.id) || item.kind === 'page' && !!item.parentId && chapters.has(item.parentId))) ?? [];
    const ids = new Map(source.map(item => [item.id, releaseId()]));
    const pagesByChapter = new Map<string, string[]>();
    for (const item of source) {
      if (!item.page || item.extra || !item.parentId) continue;
      const pages = pagesByChapter.get(item.parentId) ?? [];
      pages.push(item.id);
      pagesByChapter.set(item.parentId, pages);
    }
    const cover = includePages ? copy?.cover : undefined;
    const coverIncluded = !chapters || !!cover && source.some(item => item.page?.contentId === cover.contentId &&
      item.page.manifest === cover.manifest && item.page.index === cover.index);
    const next = { ...copy, cover: coverIncluded ? cover : undefined,
      name: copy ? `${copy.name.slice(0, 154)} copy` : 'New release',
      correspondence: includePages ? copy?.correspondence?.flatMap(portion => {
        const chapter = pagesByChapter.get(portion.node) ?? [];
        const first = portion.occurrences[0];
        const start = first ? chapter.indexOf(first) : -1;
        return start >= 0 && portion.occurrences.every((id, index) => chapter[start + index] === id)
          ? [{ ...portion, id: releaseId(), node: ids.get(portion.node)!,
            occurrences: portion.occurrences.map(id => ids.get(id)!), binding: undefined }] : [];
      }) : undefined,
      items: source.map(item => ({ ...item, id: ids.get(item.id)!, parentId: item.parentId ? ids.get(item.parentId)! : null })) };
    setReleases(current => [...current, { id, name: next.name, revision: 0 }]);
    setDrafts(current => ({ ...current, [id]: emptyDraft(next, 0, true) }));
    select(id);
    if (target && ids.has(target)) {
      chooseDestination(ids.get(target)!);
      setView('mapping');
    }
  }

  function addChapter() {
    if (!layout || !canAddChapters) return;
    const siblings = items.filter(item => item.kind === 'chapter');
    const labels = new Set(siblings.map(item => item.label));
    let candidate = 1;
    while (labels.has(String(candidate))) candidate++;
    const item: LayoutItem = { id: releaseId(), parentId: parent, kind: 'chapter', label: String(candidate) };
    update({ ...layout, items: [...layout.items, item] });
  }

  const canAddChapters = !extras && (!parent || nodesById.get(parent)?.kind === 'volume');
  const chapterVolume = chapterNumbers?.parentId ? nodesById.get(chapterNumbers.parentId) : undefined;
  const newChapterRange = chapterNumbers && chapterRange(chapterNumbers.first, chapterNumbers.last, 999_999, 16_000);
  const layoutItems = layout?.items ?? [];
  const releaseLabels = chapterNumbers ? new Set(layoutItems.filter(item => item.kind === 'chapter')
    .map(item => canonicalNumericLabel(item.label ?? null))) : null;
  const newChapterLabels = newChapterRange && releaseLabels ? Array.from({ length: newChapterRange.length },
    (_, index) => String(newChapterRange.first + index)).filter(label => !releaseLabels.has(label)) : [];
  const canAddChapterRange = newChapterLabels.length > 0 && layoutItems.length + newChapterLabels.length <= 16_000;

  function openChapterRange(parentId: string | null) {
    if (!parentId) {
      setChapterNumbers({ parentId, first: '1', last: reportedTotal?.toString() ?? '' });
      return;
    }
    const used = new Set(nodes.filter(item => item.kind === 'chapter').map(item => canonicalNumericLabel(item.label ?? null)));
    let first = 1;
    while (used.has(String(first))) first++;
    setChapterNumbers({ parentId, first: String(first), last: String(first) });
  }

  function addChapterRange() {
    if (!layout || !chapterNumbers || !canAddChapterRange || (chapterNumbers.parentId && chapterVolume?.kind !== 'volume')) return;
    const parentId = chapterNumbers.parentId;
    const additions: LayoutItem[] = newChapterLabels.map(label => ({ id: releaseId(), kind: 'chapter', parentId, label }));
    const next: LayoutItem[] = [];
    let index = 0;
    for (const item of layout.items) {
      if (item.kind === 'chapter' && item.parentId === parentId && item.label) {
        while (index < additions.length && comparePublicationLabels(newChapterLabels[index]!, item.label) < 0)
          next.push(additions[index++]!);
      }
      next.push(item);
    }
    update({ ...layout, items: [...next, ...additions.slice(index)] });
    if (parentId) chooseDestination(parentId);
    setChapterNumbers(undefined);
  }

  function toggleFiles(fileIds: string[], extend = false) {
    setCheckedFiles(current => updateSelection(current, fileIds, extend));
  }

  function wholeFiles(fileIds: Iterable<string>): SourceRange[] {
    return [...fileIds].sort((a, b) => archiveOrder.compare(
      filesById.get(a)?.relativePath ?? a, filesById.get(b)?.relativePath ?? b,
    )).map(fileId => ({ fileId }));
  }

  function clearAssignedFiles(sources: SourceRange[]) {
    const remaining = new Set(checkedFiles);
    for (const { fileId, first, last } of sources) {
      if (first === undefined && last === undefined) remaining.delete(fileId);
    }
    if (remaining.size === checkedFiles.size) return;
    if (!remaining.size && sourceScope === 'selected') setSourceScope('series');
    setCheckedFiles(remaining);
  }

  async function addPages(target: string | null, extra: boolean, sources: SourceRange[],
    position?: { id: string; after: boolean }, replace = false) {
    if (!layout || mapping) return;
    setError('');
    const sourceCount = new Set(sources.map(source => source.fileId)).size;
    setMappingNotice(sourceCount > 1 ? `Assigning ${sourceCount} files…` : 'Assigning pages…');
    setMapping(true);
    try {
      const transfer = assignmentMode === 'move' && moveFrom && moveFrom !== selected ? moveFrom : '';
      const from = transfer ? await draftFor(transfer) : undefined;
      const used = new Map(layout.items.flatMap(item => item.page ? [[pageKey(item.page), item] as const] : []));
      const fromByPage = new Map(from?.current.items.flatMap(item => item.page ? [[pageKey(item.page), item] as const] : []));
      const moved = new Set<string>();
      const removed = new Set<string>();
      const pages: LayoutItem[] = [];
      const seen = new Set<string>();
      for (let start = 0; start < sources.length; start += 4) {
        const archives = await Promise.all(sources.slice(start, start + 4).map(async range => {
          const file = filesById.get(range.fileId);
          if (!file?.contentId) throw new Error('One of the selected source files is unavailable.');
          const details = books[file.id] ?? await request<Book>(`${url}/source/${file.contentId}?${new URLSearchParams({ file: file.id })}`);
          return { range, contentId: file.contentId, details };
        }));
        for (const { range, contentId, details } of archives) {
          for (let index = range.first ?? 0; index <= (range.last ?? details.pageCount - 1); index++) {
            if (index < 0 || index >= details.pageCount) throw new Error('The source page range changed.');
            const page = { contentId, manifest: details.manifestFingerprint, index };
            const key = pageKey(page);
            if (seen.has(key)) continue;
            seen.add(key);
            const existing = used.get(key);
            const previous = fromByPage.get(key);
            const replacingExisting = replace && existing && existing.parentId === target && !!existing.extra === extra;
            if (transfer && !previous || existing && !replacingExisting && (assignmentMode === 'add' || transfer)) continue;
            if (existing) moved.add(existing.id);
            if (previous) removed.add(previous.id);
            pages.push({ id: existing?.id ?? releaseId(), kind: 'page', parentId: target, extra,
              role: existing?.role ?? previous?.role ?? details.roles[index], page });
            if (pages.length > 16000) throw new Error('A release can contain up to 16,000 mapped items.');
          }
        }
        if (start + archives.length < sources.length)
          setMappingNotice(`Checked ${start + archives.length} of ${sources.length} sources…`);
      }
      if (!pages.length) {
        const alreadyThere = seen.size > 0 && [...seen].every(key => {
          const entry = used.get(key);
          return entry && entry.parentId === target && !!entry.extra === extra;
        });
        if (alreadyThere) {
          chooseDestination((target ?? '') + (extra ? ':extra' : ''));
          setMappingNotice(`Those pages are already in ${destinationLabel(target, extra)}.`);
          return;
        }
        throw new Error(transfer ? 'The selected release has no matching pages to move into this destination.'
          : 'Those pages already have an assignment in this release. Choose Move to change their destination.');
      }
      if (replace) {
        for (const item of layout.items.filter(item => item.parentId === target && item.page && !!item.extra === extra))
          moved.add(item.id);
      }
      const remaining = layout.items.filter(item => !moved.has(item.id));
      const anchor = position ? remaining.findIndex(item => item.id === position.id) : -1;
      if (position && anchor < 0) throw new Error('Choose an insertion point outside the moved range.');
      if (remaining.length + pages.length > 16000) throw new Error('A release can contain up to 16,000 mapped items.');
      remaining.splice(anchor < 0 ? remaining.length : anchor + Number(position?.after), 0, ...pages);
      const next = { [selected]: { ...layout, items: confirmChapterPlacement(remaining, target, extra) } };
      if (from && transfer) next[transfer] = { ...from.current, items: from.current.items.filter(item => !removed.has(item.id)) };
      applyEdit(next, from && transfer ? { [transfer]: from } : {});
      chooseDestination((target ?? '') + (extra ? ':extra' : ''));
      setRevealMapped(pages[0]!.id);
      setMappingNotice(`${pages.length} ${pages.length === 1 ? 'page' : 'pages'} placed in ${destinationLabel(target, extra)}.` +
        (seen.size > pages.length ? ` ${seen.size - pages.length} skipped ${transfer ? 'because of the selected move source' : 'because they were already mapped'}.` : ''));
      if (seen.size === pages.length) clearAssignedFiles(sources);
    } catch (failure) {
      setMappingNotice('');
      failed(failure);
    } finally { setMapping(false); }
  }

  async function draftFor(id: string): Promise<Draft> {
    const cached = drafts[id];
    if (cached) return cached;
    const edition = await request<Edition>(`${url}/${id}`);
    return { ...emptyDraft(edition.layout, edition.revision), defaultSources: edition.defaultSources };
  }

  function placePages(target: string | null, extra: boolean, sources: SourceRange[]) {
    if (target && !extra && nodesById.get(target)?.kind === 'chapter' &&
      layout?.items.some(item => item.parentId === target && item.page && !item.extra)) {
      setPlacement({ parent: target, sources });
      return;
    }
    void addPages(target, extra, sources);
  }

  async function autoMap(operation: MappingRequest, reviewed = false) {
    if (!layout || operation.sources.length === 0 || mapping) return;
    if (operation.sources.length > 50) return setError('Select up to 50 files to map at once.');
    setMapping(true);
    setError('');
    try {
      const sources = operation.sources.map(range => {
        const file = files.find(item => item.id === range.fileId);
        if (!file?.contentId) throw new Error('One of the selected source files is unavailable.');
        return { ...range, contentId: file.contentId, manifest: books[range.fileId]?.manifestFingerprint };
      });
      const result = await request<MappingResult>(`${url}/auto-map`, { method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ layout, sources, destination: operation.destination, reviewed }) });
      setAutoMapResult(result);
      if (!reviewed && result.issues.some(issue => issue.canReview)) {
        setReview(operation);
        return;
      }
      setReview(null);
      if (result.assigned) update(result.layout);
    } catch (failure) { failed(failure); } finally { setMapping(false); }
  }

  function dropSource(target: string | null, extra = false, position?: { id: string; after: boolean }) {
    if (!sourceDrag?.length) return;
    const ranges = sourceDrag;
    setSourceDrag(null);
    if (position) void addPages(target, extra, ranges, position);
    else placePages(target, extra, ranges);
  }

  function move(item: LayoutItem, next: LayoutItem | undefined, after = false) {
    if (!layout || !next) return;
    const moving = selectedIds.has(item.id) ? selectedPages.filter(page => sameDestination(page, item.parentId, !!item.extra)) : [item];
    const movingIds = new Set(moving.map(entry => entry.id));
    if (movingIds.has(next.id)) return;
    const reordered = layout.items.filter(candidate => !movingIds.has(candidate.id));
    reordered.splice(reordered.indexOf(next) + Number(after), 0, ...moving);
    update({ ...layout, items: reordered });
  }

  function moveMapped(id: string, target: string | null, extra: boolean) {
    if (!layout) return;
    const item = layout.items.find(item => item.id === id);
    if (!item) return;
    if (item.kind === 'chapter' && !extra && (!target || nodesById.get(target)?.kind === 'volume')) {
      if (item.parentId === target) return;
      if (layout.items.some(other => other.parentId === target && other.kind === 'chapter' && other.label === item.label))
        return setError('This destination already has a chapter with that label. Review them in Release correspondence.');
      update({ ...layout, items: [...layout.items.filter(other => other.id !== id), { ...item, parentId: target }] });
      chooseDestination(target ?? '');
      setRevealMapped(id);
      return;
    }
    if (!item.page) return;
    const moving = selectedIds.has(id) ? selectedPages : [item];
    const ids = new Set(moving.map(item => item.id));
    if (!extra && target && nodesById.get(target)?.kind === 'chapter' &&
        layout.items.some(item => item.parentId === target && item.page && !item.extra && !ids.has(item.id))) {
      setMappedSelection(ids);
      chooseDestination(target);
      setMappingNotice('Use Move selected pages here to append them to this chapter.');
      return;
    }
    relocatePages(moving, target, extra);
  }

  function relocatePages(pages: LayoutItem[], target: string | null, extra: boolean, position?: { id: string; after: boolean }) {
    if (!layout) return;
    const moving = position ? pages : pages.filter(item => !sameDestination(item, target, extra));
    if (!moving.length) return;
    const ids = new Set(moving.map(item => item.id));
    const remaining = layout.items.filter(item => !ids.has(item.id));
    const anchor = position ? remaining.findIndex(item => item.id === position.id) : -1;
    if (position && anchor < 0) return;
    remaining.splice(position ? anchor + Number(position.after) : remaining.length, 0,
      ...moving.map(item => ({ ...item, parentId: target, extra })));
    update({ ...layout, items: confirmChapterPlacement(remaining, target, extra) });
    setMappedSelection(new Set());
    chooseDestination((target ?? '') + (extra ? ':extra' : ''));
    setRevealMapped(moving[0]!.id);
    setMappingNotice(`${moving.length} ${moving.length === 1 ? 'page' : 'pages'} moved to ${destinationLabel(target, extra)}.`);
  }

  function removeMappedEntries(ids: ReadonlySet<string>) {
    if (!layout) return;
    update({ ...layout, items: layout.items.filter(item => !ids.has(item.id)),
      correspondence: layout.correspondence?.filter(portion => !ids.has(portion.node) && !portion.occurrences.some(id => ids.has(id))) });
    setMappedSelection(current => new Set([...current].filter(id => !ids.has(id))));
  }

  function toggleMappedPages(ids: string[], extend = false) {
    setMappedSelection(current => updateSelection(current, ids, extend));
  }

  function mappedBranchCheckbox(key: string, label: string, branches: string[]) {
    const ids = branchPageIds.get(key) ?? [];
    const any = ids.some(id => selectedIds.has(id));
    function selectBranch(extend: boolean) {
      const range = selectedIds.size && extend ? selectionBetween(branches, mappedBranchAnchor.current, key, branch => branch) : undefined;
      if (!range) mappedBranchAnchor.current = key;
      toggleMappedPages(range ? [...new Set(range.flatMap(branch => branchPageIds.get(branch) ?? []))] : ids, !!range);
    }
    return <SelectionCheckbox label={`Select all pages in ${label}`} disabled={!ids.length}
      checked={any && (ids.every(id => selectedIds.has(id)) || 'mixed')}
      onChange={() => selectBranch(false)} onRangeSelect={() => selectBranch(true)} />;
  }

  function editItem(item: LayoutItem, changes: Partial<LayoutItem>) {
    if (layout) update({ ...layout, items: layout.items.map(current => current.id === item.id ? { ...current, ...changes } : current) });
  }

  async function save(close = false) {
    if (saving || !canSave) return;
    setSaving(true);
    setError('');
    try {
      const editions = await request<Edition[]>(url, { method: 'PUT',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify(changed.map(([id, draft]) => ({ id, layout: draft.current, revision: draft.revision }))) });
      setDrafts(current => {
        const next = { ...current };
        for (const edition of editions) {
          const draft = next[edition.id];
          if (draft) next[edition.id] = { ...draft, revision: edition.revision, current: edition.layout,
            baseline: edition.layout, defaultSources: edition.defaultSources };
        }
        return next;
      });
      setReleases(current => current.map(item => {
        const edition = editions.find(edition => edition.id === item.id);
        return edition ? { id: item.id, name: edition.layout.name, revision: edition.revision, isDefault: edition.isDefault } : item;
      }));
      setHistory(null);
      setMappingNotice('Release layout saved.');
      tagsEdited.current = true;
      if (close) onClose();
    } catch (failure) { failed(failure); } finally { setSaving(false); }
  }

  function releaseRemoved(id: string, paths: string[]) {
    const defaultId = releases.find(release => release.isDefault)?.id ?? '';
    setReleases(current => current.filter(release => release.id !== id));
    setEdits({ past: [], future: [] });
    setDrafts(current => {
      const next = { ...current };
      delete next[id];
      const fallback = next[defaultId];
      if (fallback && fallback.revision === 0 && !dirty(fallback)) delete next[defaultId];
      return next;
    });
    setRemovedPaths(current => new Set([...current, ...paths]));
    setBooks({});
    setAssignmentRevision(current => current + 1);
    select(defaultId);
  }

  async function prior(revision?: number) {
    try {
      if (revision === undefined) setHistory(await request<Revision[]>(`${url}/${selected}/history`));
      else update((await request<Edition>(`${url}/${selected}?revision=${revision}`)).layout);
    } catch (failure) { failed(failure); }
  }

  async function openExport() {
    try {
      const { export: choice } = await request<{ export: MihonExport | null }>(url + '/mihon');
      setMihon(choice ?? { releaseId: '', order: 'layout', numbering: 'sequential' });
      setExportOpen(true);
    } catch (failure) { failed(failure); }
  }

  async function saveExport() {
    if (!mihon || saving) return;
    setSaving(true);
    setError('');
    try {
      const response = await fetch(url + '/mihon', { method: 'PUT',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await getCsrfToken() },
        body: JSON.stringify({ export: mihon.releaseId ? mihon : null }) });
      if (response.status === 401) return onSignedOut();
      if (!response.ok) {
        const failure = await response.json().catch(() => null) as { message?: string } | null;
        throw new Error(failure?.message ?? 'Could not save Mihon export.');
      }
      setExportOpen(false);
    } catch (failure) { failed(failure); } finally { setSaving(false); }
  }

  function onClose() {
    if (tagsEdited.current || removedPaths.size > 0) onInventoryChanged();
    closeEditor();
  }

  function tagsSaved() {
    // Refresh the inventory on close so a tag save cannot unmount an unsaved layout draft.
    tagsEdited.current = true;
  }

  function close() {
    if (saving || mapping) return;
    if (changed.length > 0) setConfirmClose(true);
    else onClose();
  }

  function nodeEditor(item: LayoutItem) {
    const label = itemLabel(item);
    const open = editingNode === item.id;
    const siblings = open ? layout?.items.filter(entry => sameDestination(entry, item.parentId, false)) ?? [] : [];
    const index = siblings.indexOf(item);
    return <>
      {item.kind === 'volume' && <Button icon={Plus} variant="ghost" size="compact" aria-label={`Add chapters to ${label}`}
        onClick={() => openChapterRange(item.id)}>Add chapters</Button>}
      <Button icon={Pencil} variant="ghost" size="compact" aria-label={`Edit ${label}`} title={`Edit ${label}`}
        aria-expanded={open} onClick={() => setEditingNode(open ? undefined : item.id)} />
      {open && <div className="grid min-w-0 basis-full gap-1 p-1">
        <div className="grid gap-1 sm:grid-cols-[5rem_minmax(0,1fr)]">
          <input aria-label={item.kind === 'volume' ? 'Volume number' : 'Chapter number'} maxLength={100}
            value={item.label ?? ''} onChange={event => editItem(item, { label: event.target.value })} />
          <input aria-label="Title" placeholder={item.kind === 'volume' ? 'Volume title' : 'Chapter title'} maxLength={200}
            value={item.title ?? ''} onChange={event => editItem(item, { title: event.target.value })} />
        </div>
        <div className="action-row">
          <Button icon={ArrowUp} variant="ghost" size="compact" aria-label="Move up" disabled={index <= 0}
            onClick={() => move(item, siblings[index - 1])} />
          <Button icon={ArrowDown} variant="ghost" size="compact" aria-label="Move down" disabled={index >= siblings.length - 1}
            onClick={() => move(item, siblings[index + 1], true)} />
          <Button icon={Trash2} variant="ghost" size="compact" aria-label={`Remove ${label}`}
            disabled={parentsWithChildren.has(item.id)} onClick={() => removeMappedEntries(new Set([item.id]))} />
        </div>
      </div>}
    </>;
  }

  function renderMappedEntries(target: string | null, extra: boolean) {
    const key = mappedDestination(target, extra);
    const entries = itemsByDestination.get(key) ?? [];
    const mappedPages = entries.filter(item => item.page);
    const lastOffset = Math.max(0, Math.ceil(mappedPages.length / visibleLimit) - 1) * visibleLimit;
    const pageOffset = Math.min(mappedOffsets[key] ?? 0, lastOffset);
    const positions = new Map(entries.map((item, index) => [item.id, index]));
    const selectedHere = entries.filter(item => selectedIds.has(item.id));
    function showPage(offset: number) {
      setRevealMapped(null);
      setMappedOffsets(current => ({ ...current, [key]: offset }));
    }
    return <>
      {mappedPages.length === 0 ? <p className="m-0 text-sm text-muted">No pages mapped here.</p> :
        <ul className="m-0 grid list-none content-start gap-1 p-0" aria-label="Mapped pages">
          {mappedPages.slice(pageOffset, pageOffset + visibleLimit).map((item, row) => {
            const number = pageOffset + row + 1;
            const label = `${extra ? 'Extra' : 'Reading page'} ${number}`;
            const page = item.page!;
            const selectedPage = selectedIds.has(item.id);
            const firstSelected = selectedPage ? selectedHere[0]! : item;
            const lastSelected = selectedPage ? selectedHere.at(-1)! : item;
            const before = positions.get(firstSelected.id)! - 1;
            const after = positions.get(lastSelected.id)! + 1;
            function selectPage(extend: boolean) {
              const range = selectedIds.size && extend
                ? selectionBetween(mappedPages, mappedSelectionAnchor.current, item.id, entry => entry.id) : undefined;
              if (!range) mappedSelectionAnchor.current = item.id;
              toggleMappedPages(range ? range.map(entry => entry.id) : [item.id], !!range);
            }
            return <li key={item.id} draggable id={'mapped-' + item.id} tabIndex={-1}
              onDragStart={event => {
                setDragged(item.id);
                event.dataTransfer.effectAllowed = 'move';
                event.dataTransfer.setData('text/plain', item.id);
              }}
              onDragEnd={() => setDragged(null)}
              onDragOver={event => { if (dragged || sourceDrag) event.preventDefault(); }}
              onDrop={event => {
                event.preventDefault();
                const source = layout?.items.find(entry => entry.id === dragged);
                const bounds = event.currentTarget.getBoundingClientRect();
                const after = event.clientY > (bounds.top + bounds.bottom) / 2;
                if (source && sameDestination(source, target, extra)) move(source, item, after);
                else if (source?.page) relocatePages(selectedIds.has(source.id) ? selectedPages : [source], target, extra, { id: item.id, after });
                else if (sourceDrag) dropSource(target, extra, { id: item.id, after });
                setDragged(null);
              }}
              className={`grid min-w-0 gap-1 rounded-lg border border-line p-2 ${selectedPage || revealMapped === item.id ? 'bg-accent/10' : ''}`}>
              <div className="flex min-w-0 items-center gap-1">
                <span draggable aria-hidden="true" title="Drag page" className="hidden shrink-0 cursor-grab p-1 active:cursor-grabbing lg:block">
                  <GripVertical className="size-4 text-muted" />
                </span>
                <SelectionCheckbox label={`Select ${label.toLowerCase()}`} checked={selectedPage}
                  onChange={() => selectPage(false)} onRangeSelect={() => selectPage(true)} />
                <span className="min-w-0 text-sm wrap-anywhere">{label} · Source page {page.index + 1} · {filesByContent.get(page.contentId) ?? 'Unavailable source'}
                  {item.role && <span className="text-muted"> · {pageRoles.find(role => role.value === item.role)?.label}</span>}</span>
              </div>
              {rolePage === item.id && <Select label="Page role" value={item.role ?? ''} options={pageRoles}
                onChange={role => { editItem(item, { role: role || undefined }); setRolePage(null); }} />}
              <div className="action-row">
                <Button icon={Focus} variant="ghost" size="compact" title="Locate source" aria-label="Locate source" onClick={() => locateSource(item)} />
                <Button icon={Tag} variant="ghost" size="compact" aria-expanded={rolePage === item.id}
                  title="Page role" aria-label="Page role" onClick={() => setRolePage(rolePage === item.id ? null : item.id)} />
                <Button icon={ArrowUp} variant="ghost" size="compact" aria-label="Move up" disabled={before < 0}
                  onClick={() => move(item, entries[before])} />
                <Button icon={ArrowDown} variant="ghost" size="compact" aria-label="Move down" disabled={after >= entries.length}
                  onClick={() => move(item, entries[after], true)} />
                <Button icon={Trash2} variant="ghost" size="compact" aria-label="Remove assignment"
                  onClick={() => removeMappedEntries(new Set([item.id]))} />
              </div>
            </li>;
          })}
        </ul>}
      {mappedPages.length > visibleLimit && <div className="action-row">
        <Button variant="secondary" size="compact" disabled={pageOffset === 0}
          onClick={() => showPage(pageOffset - visibleLimit)}>Previous pages</Button>
        <span className="text-sm text-muted">{pageOffset + 1}–{Math.min(pageOffset + visibleLimit, mappedPages.length)} of {mappedPages.length}</span>
        <Button variant="secondary" size="compact" disabled={pageOffset + visibleLimit >= mappedPages.length}
          onClick={() => showPage(pageOffset + visibleLimit)}>Next pages</Button>
      </div>}
    </>;
  }

  const releasePicker = releases.length > 0 && <Select label="Release" value={selected} onChange={select}
    options={releases.map(release => ({ value: release.id, label: drafts[release.id]?.current.name ?? release.name }))} />;
  const historyActions = <>
    <Button icon={Undo2} variant="ghost" disabled={!edits.past.length} onClick={() => step(true)}>Undo</Button>
    <Button icon={Redo2} variant="ghost" disabled={!edits.future.length} onClick={() => step(false)}>Redo</Button>
  </>;
  const editorFooter = <>
      {confirmClose ? <>
        <span role="status" className="text-sm text-muted">Discard unsaved layout changes?</span>
        <Button variant="secondary" onClick={() => setConfirmClose(false)}>Keep editing</Button>
        <Button variant="ghost" onClick={onClose}>Discard drafts</Button>
      </> : <>
        {changed.length > 0 && <span role="status" className="me-auto text-sm text-muted">
          Unsaved changes · {changed.length} {changed.length === 1 ? 'release' : 'releases'}</span>}
        <Button variant="secondary" disabled={saving} onClick={close}>Close</Button>
      </>}
      <Button disabled={saving || mapping || !canSave} onClick={() => void save(confirmClose)}>
        {saving ? 'Saving…' : changed.length > 1 ? 'Save release layouts' : 'Save release layout'}</Button>
  </>;

  if (simple) {
    if (!layout) return <Modal title="Map pages" onClose={close}>{releasePicker}
      {error ? <p role="alert" className="text-danger">{error}</p> : <p role="status">Loading release layout…</p>}
    </Modal>;
    return <SimplePageMapping key={selected} url={url} release={selected} layout={layout} files={releaseSourceFiles}
      initialFile={selectedFile} initialVolume={initialVolume} busy={saving} onChange={update}
      onClose={close} onAdvanced={() => { setView('mapping'); setSimple(false); }} onSignedOut={onSignedOut}
      toolbar={<>{releasePicker}{historyActions}
        {revision > 0 && readPage && readFile && <ActionLink variant="ghost" icon={BookOpen}
          href={seriesReaderHref(readPage.contentId, rootId, seriesKey, false, { fileId: readFile.id, release: selected })}>Read release</ActionLink>}
        {mappingNotice && <span role="status" className="text-sm text-muted">{mappingNotice}</span>}
        {error && <p role="alert" className="m-0 w-full text-sm text-danger">{error}</p>}</>}
      footer={editorFooter} />;
  }

  return <Modal title="Release layouts" wide onClose={close} bodyClassName="lg:px-6"
    className={maximized ? '!m-0 !h-dvh !max-h-dvh !w-screen !max-w-none !rounded-none' : '!w-[min(86rem,calc(100%-2rem))]'}>
    {error && <p role="alert" className="m-0 text-sm text-danger">{error}</p>}
    <fieldset disabled={saving || mapping} className="grid min-w-0 gap-4 border-0 p-0"
      onDragEnd={() => { setSourceDrag(null); setDragged(null); }}>
      <div className="action-row sticky top-0 z-10 justify-between border-b border-line bg-panel pb-2">
        <SegmentedControl label="Release workspace" value={view} options={structureViews} onChange={setView} compactOnNarrowScreens />
        <Button variant="secondary" size="compact" onClick={() => setSimple(true)}>Simple page mapping</Button>
        <Button icon={maximized ? Minimize2 : Maximize2} variant="ghost" size="compact"
          aria-label={maximized ? 'Restore workspace size' : 'Maximize workspace'}
          onClick={() => setMaximized(value => !value)} />
      </div>
      <div className="action-row items-end">
        {releasePicker}
        {view !== 'correspondence' && <Button icon={Plus} variant="secondary" onClick={() => create()}>New release</Button>}
        {view === 'management' && <Button icon={Copy} variant="secondary" disabled={!layout} onClick={() => create(layout)}>Copy layout</Button>}
        {view === 'management' && <Button variant="ghost" disabled={!layout} onClick={() => create(layout, false)}>Copy structure</Button>}
        {view === 'management' && <Button variant="ghost" disabled={!nodes.some(node => node.kind === 'chapter')}
          onClick={() => setCopyChapters(true)}>Copy selected chapters</Button>}
        {historyActions}
        {view === 'management' && <Button variant="ghost" disabled={!draft?.revision} onClick={() => void prior()}>History</Button>}
        {view === 'mapping' && <Button variant="ghost" disabled={!draft || draft.baseline === null} aria-expanded={overviewOpen}
          onClick={() => setOverviewOpen(open => !open)}>Release overview</Button>}
        {view === 'correspondence' && layout && !savedCoverageApplies && !draftCoverage && <Button variant="secondary" disabled={checkingDraft || !layout.name.trim()}
          onClick={() => void previewCoverage()}>Preview draft correspondence</Button>}
        {view === 'management' && <Button variant="ghost" onClick={() => void openExport()}>Mihon export</Button>}
        {view === 'management' && summary && !summary.isDefault && <Button icon={Trash2} variant="ghost" disabled={!draft?.revision || dirty(draft)}
          onClick={() => setRemoval({ id: selected, revision })}>Delete release</Button>}
      </div>
      {view === 'management' && exportOpen && mihon && <section className="grid gap-2 rounded-lg border border-line p-3" aria-label="Mihon export">
        <h3 className="m-0 text-sm">Mihon export</h3>
        <div className="grid gap-2 sm:grid-cols-3">
          <Select label="Export release" value={mihon.releaseId} onChange={releaseId => setMihon({ ...mihon, releaseId })}
            options={[{ value: '', label: 'Existing library chapters' },
              ...releases.filter(release => release.revision > 0).map(release => ({ value: release.id, label: release.name }))]} />
          <Select label="Export order" value={mihon.order} onChange={order => setMihon({ ...mihon, order })}
            options={[{ value: 'layout', label: 'Release order' }, { value: 'number', label: 'Volume and chapter number' }]} />
          <Select label="Mihon chapter numbers" value={mihon.numbering} onChange={numbering => setMihon({ ...mihon, numbering })}
            options={[{ value: 'sequential', label: 'Sequential numbers' }, { value: 'release', label: 'Release labels' }]} />
        </div>
        <div className="action-row">
          <Button variant="secondary" onClick={() => setExportOpen(false)}>Cancel</Button>
          <Button onClick={() => void saveExport()}>Save Mihon export</Button>
        </div>
      </section>}
      {view === 'management' && history && <section aria-label="Saved revisions" className="action-row">
        {history.map(revision => <Button key={revision.revision} variant="secondary" size="compact" onClick={() => void prior(revision.revision)}>
          Revision {revision.revision} · {new Date(revision.savedAt).toLocaleDateString()}</Button>)}
      </section>}
      {view === 'mapping' && overviewOpen && draft?.baseline && <section aria-label="Release overview" className="grid gap-2 rounded-lg border border-line p-3 text-sm">
        {overview ? <>
          <strong>{overview.volumes} volumes · {overview.chapters} chapters · {overview.normalPages} reading pages · {overview.extras} extras</strong>
          <ReleaseCoverageSummary overview={overview} reportedTotal={reportedTotal} />
          {!savedCoverageApplies && <span className="text-muted">Counts reflect the saved revision.</span>}
        </> : <span role="status">Checking release coverage…</span>}
      </section>}
      {view === 'management' && layout && <ReleaseManagementView key={selected} layout={layout} coverUrl={coverUrl}
        overview={draftCoverage ?? overview ?? undefined} reportedTotal={reportedTotal}
        showSavedCoverage={!savedCoverageApplies && !draftCoverage}
        checking={checkingDraft || !!draft?.baseline && !overview && !error}
        onPreview={!savedCoverageApplies && !draftCoverage && !!layout.name.trim() ? () => void previewCoverage() : undefined}
        rootId={rootId} sourceFiles={releaseSourceFiles} onSignedOut={onSignedOut} onTagsSaved={tagsSaved}
        onChange={changes => update({ ...layout, ...changes })}
        onMapping={() => { setMappingPane('source'); setView('mapping'); }} onCorrespondence={() => setView('correspondence')} />}
      {view === 'correspondence' && layout && <ReleaseCorrespondenceView url={url} release={selected} items={layout.items}
        overview={currentCoverage} portions={layout.correspondence ?? []}
        peerOptions={releases.filter(release => release.id !== selected && (release.revision > 0 || release.isDefault))
          .map(release => ({ value: release.id, label: release.name, revision: release.revision }))}
        fileOptions={files.filter(file => file.contentId).map(file => ({ value: file.id, label: file.relativePath }))}
        selectedFile={selectedFile} chapter={activeChapter}
        source={contentId && source && book ? { contentId, path: source.relativePath,
          manifest: book.manifestFingerprint, spans: book.spans } : undefined}
        onFile={id => { if (id) chooseFile(id); else setSelectedFile(''); }} onChapter={chooseDestination}
        onMapping={openChapterMapping} onSignedOut={onSignedOut}
        onAdd={portion => update({ ...layout, correspondence: [...(layout.correspondence ?? []), { ...portion, id: releaseId() }] })}
        onRemove={id => update({ ...layout, correspondence: layout.correspondence?.filter(portion => portion.id !== id) })}
        onExclusive={() => { if (activeChapter) editItem(activeChapter, { exclusive: !activeChapter.exclusive }); }} />}
      {view === 'mapping' && layout && <div className="grid min-w-0 gap-3">
        <section ref={placementPanel} aria-label="Place in this release" tabIndex={-1}
          className="grid min-w-0 scroll-mt-24 gap-3 rounded-xl border border-line bg-inset p-3">
          <div className="action-row justify-between">
            <h3 className="m-0 text-sm">Place pages</h3>
            <Button variant="secondary" size="compact" icon={Plus} onClick={() => setVolumeNumber('')}>Add volume</Button>
          </div>
          <div className="grid min-w-0 gap-3 lg:grid-cols-2">
            <div className="grid min-w-0 content-start gap-2">
              {batchSize > 0 ? <div>
                <p className="m-0 font-semibold">{batchLabel} selected</p>
                <p className="m-0 mt-1 text-sm text-muted">Choose one destination for all selected files.
                  <span className="hidden lg:inline"> You can also drag any checked file to drop the whole selection.</span></p>
              </div> : showSourceDetails && source ? <>
                <div className="action-row justify-between">
                  <div className="min-w-0">
                    <p className="m-0 text-sm font-semibold wrap-anywhere" title={source.relativePath}>{source.relativePath.split('/').at(-1)}</p>
                    {book && <p className="m-0 text-xs text-muted">{assigned} of {book.pageCount} pages assigned in this release</p>}
                  </div>
                  <EditReleaseTags rootId={rootId} fileId={source.id} onSignedOut={onSignedOut} onSaved={tagsSaved} />
                </div>
                {book ? <>
                  <div className="grid grid-cols-2 gap-2">
                    <label className="grid min-w-0 gap-1 text-sm">First page<input type="number" min="1" max={book.pageCount}
                      value={first} onChange={event => { setFirst(event.target.value); setCheckedSourcePages(new Set()); }} /></label>
                    <label className="grid min-w-0 gap-1 text-sm">Last page<input type="number" min={first || '1'} max={book.pageCount}
                      value={last} onChange={event => { setLast(event.target.value); setCheckedSourcePages(new Set()); }} /></label>
                  </div>
                  <div className="action-row">
                    <Button variant="secondary" size="compact" icon={Image} onClick={() => setPickSource('first')}>Pick first page</Button>
                    <Button variant="secondary" size="compact" onClick={() => setPickSource('last')}>Pick last page</Button>
                    <Button variant="ghost" size="compact" onClick={() => {
                      setFirst('1'); setLast(String(book.pageCount)); setCheckedSourcePages(new Set());
                    }}>Whole file</Button>
                  </div>
                </> : <p role="status" className="m-0 text-sm text-muted">Checking source pages…</p>}
              </> : <p className="m-0 text-sm text-muted">Check files to assign them together, or open a file to pick pages.
                <span className="hidden lg:inline"> Drag a file or folder to a volume or chapter to place it directly.</span></p>}
            </div>
            <div className="grid min-w-0 content-start gap-2">
              {destinationOptions.length > 50 && <label className="grid gap-1 text-sm">Find destination
                <input type="search" value={destinationSearch} onChange={event => setDestinationSearch(event.target.value)} />
              </label>}
              <Select label="Destination" value={currentDestination} options={[
                { value: 'choose', label: 'Choose a volume, chapter or series' },
                { value: 'series', label: 'Series pages' }, { value: ':extra', label: 'Series · Extras' },
                ...(parent ? [{ value: currentDestination, label: destinationLabel(parent, extras) }] : []),
                ...visibleDestinations,
              ]} onChange={value => chooseDestination(value === 'choose' ? null : value === 'series' ? '' : value)} />
              {!!suggestedVolume && suggestedVolumeNode?.id !== parent && <Button variant="secondary" size="compact"
                className="justify-self-start" onClick={() => useVolume(suggestedVolume)}>
                {suggestedVolumeNode ? 'Use' : 'Add and use'} Volume {suggestedVolume}</Button>}
              <SegmentedControl label="Page assignment mode" value={assignmentMode} options={assignmentModes} onChange={setAssignmentMode} />
              <p className="m-0 text-xs text-muted">{assignmentMode === 'add'
                ? 'Add keeps existing page assignments.'
                : moveFrom ? 'Move transfers pages that belong to the selected release.'
                  : 'Move can reassign pages within this release.'}</p>
              {assignmentMode === 'move' && <Select label="Move from" value={moveFrom} onChange={setMoveFrom}
                options={[{ value: '', label: 'This release' }, ...releases.filter(release => release.id !== selected).map(release => ({
                  value: release.id, label: drafts[release.id]?.current.name ?? release.name }))]} />}
            </div>
          </div>
          {batchSize === 0 && showSourceDetails && book && <div className="action-row justify-between border-t border-line pt-2">
            <div className="action-row">
              <p role="status" className="m-0 text-xs text-muted">{checkedSourcePages.size
                ? `${checkedSourcePages.size} ${checkedSourcePages.size === 1 ? 'page' : 'pages'} checked` : validRange
                  ? first === last ? `Page ${first} selected` : `Pages ${first}–${last} selected (${+last - +first + 1})`
                  : `Choose an ordered range from 1 to ${book.pageCount}.`}</p>
              {checkedSourcePages.size > 0 && <Button variant="ghost" size="compact" onClick={() => setCheckedSourcePages(new Set())}>
                Clear checked pages</Button>}
            </div>
            <Button disabled={!placementRanges.length || !hasDestination} onClick={() => placePages(parent, extras, placementRanges)}>
              {assignmentMode === 'add' ? 'Add' : 'Move'} pages to {hasDestination ? destinationLabel(parent, extras) : 'destination'}</Button>
          </div>}
          {batchSize > 0 && <div className="action-row justify-between border-t border-line pt-2">
            <div className="action-row">
              <EditSourceTags rootId={rootId} fileIds={[...checkedFiles]} label="Edit selected tags" compact
                onSignedOut={onSignedOut} onSaved={tagsSaved} />
              <Button variant="ghost" size="compact" onClick={() => { setCheckedFiles(new Set()); if (sourceScope === 'selected') setSourceScope('series'); }}>
                Clear selection</Button>
            </div>
            <Button disabled={!hasDestination} onClick={() => placePages(parent, extras, wholeFiles(checkedFiles))}>
              {assignmentMode === 'add' ? 'Assign' : 'Move'} {batchLabel}{hasDestination ? ` to ${destinationLabel(parent, extras)}` : ''}</Button>
          </div>}
          {mappingNotice && <p role="status" className="m-0 rounded-lg border border-line bg-panel px-3 py-2 text-sm">{mappingNotice}</p>}
        </section>
        <div className="action-row justify-between">
          <div className="lg:hidden"><SegmentedControl label="Mapping panels" value={mappingPane}
            options={mappingPanes} onChange={setMappingPane} /></div>
          <label className="ms-auto hidden items-center gap-2 text-sm text-muted lg:flex">Source panel width
            <input className="accent-accent" type="range" min="25" max="60" value={panelWidth} onChange={event => setPanelWidth(+event.target.value)} />
          </label>
        </div>
        <div className="grid min-w-0 gap-3 lg:grid-cols-[minmax(0,var(--mapping-sources))_minmax(0,1fr)]"
          style={{ '--mapping-sources': `${panelWidth}%` } as React.CSSProperties}>
        <section aria-label="Source files"
          className={`${mappingPane === 'source' ? 'grid' : 'hidden'} min-w-0 content-start gap-3 rounded-xl border border-line p-3 lg:grid lg:max-h-[52dvh] lg:overflow-auto`}>
          <h3 className="m-0 text-sm">Source files</h3>
          <div className="action-row">
            <Select label="Source scope" value={sourceScope} options={sourceScopes.filter(({ value }) =>
              value === sourceScope || value === 'series' || value === 'file' && !!source || value === 'selected' && !!checkedFiles.size ||
              value === 'volume' && !!volumeOptions.length || value === 'release' && !!releaseSourceFiles.length)}
              onChange={value => { setSourceScope(value); setRevealFile(undefined); }} />
            {sourceScope === 'volume' && volumeOptions.length > 0 && <Select label="Source volume" value={effectiveVolume ?? ''}
              onChange={value => { setScopeVolume(value); setRevealFile(undefined); }}
              options={volumeOptions.map(value => ({ value, label: `Volume ${value}` }))} />}
          </div>

          {draft?.defaultSources && <p className="m-0 text-sm text-muted">
            {draft.defaultSources.mapped} sources mapped from this folder.
            {draft.defaultSources.alternatives > 0 && ` ${draft.defaultSources.alternatives} alternatives are available below.`}
            {draft.defaultSources.unavailable > 0 && ` ${draft.defaultSources.unavailable} could not be read.`}
            {draft.defaultSources.beyondLayoutLimit > 0 && ` ${draft.defaultSources.beyondLayoutLimit} exceed this layout’s page limit.`}
          </p>}
          {(checkedFiles.size > 0 || unmappedAssignedFiles.length > 0) && <div className="action-row">
            {checkedFiles.size > 0 && <Button variant="ghost" size="compact" disabled={extras} onClick={() => void autoMap({
              sources: [...checkedFiles].map(fileId => ({ fileId })), destination: parent })}>Auto-map {checkedFiles.size} selected files</Button>}
            {unmappedAssignedFiles.length > 0 && <Button variant="ghost" size="compact" disabled={extras} onClick={() => void autoMap({
              sources: unmappedAssignedFiles.map(file => ({ fileId: file.id })), destination: parent,
            })}>Auto-map assigned files</Button>}
          </div>}
          <label className="grid gap-1 text-sm">Find sources
            <input type="search" value={sourceSearch} onChange={event => setSourceSearch(event.target.value)} />
          </label>
          <div className="action-row justify-between">
            <SelectionCheckbox label="Select all listed files" showLabel disabled={!listedFileIds.length} checked={allListedSelected ||
              (listedFileIds.some(id => checkedFiles.has(id)) ? 'mixed' : false)} onChange={() => toggleFiles(listedFileIds)} />
            {batchSize > 0 && <Button variant="secondary" size="compact" onClick={() => {
              const panel = placementPanel.current;
              panel?.scrollIntoView({ block: 'start' });
              panel?.querySelector<HTMLElement>('input[type="search"], [role="combobox"]')?.focus({ preventScroll: true });
            }}>Choose destination</Button>}
          </div>
          <SourceTree label="Source files tree" entries={sourceEntries} active={batchSize === 0 ? selectedFile : undefined} reveal={revealFile}
            focusReveal={revealSource === null}
            checked={checkedFiles} onCheck={(entries, extend) => toggleFiles(entries.map(entry => entry.value), extend)}
            onSelect={entry => { if (batchSize > 0) toggleFiles([entry.value]); else chooseFile(entry.value); }}
            onDrag={entry => setSourceDrag(wholeFiles(checkedFiles.has(entry.value) ? checkedFiles : [entry.value]))}
            onFolderDrag={entries => setSourceDrag(wholeFiles(entries.every(entry => checkedFiles.has(entry.value))
              ? checkedFiles : entries.map(entry => entry.value)))}
            detailsEntry={selectedFile} showEntryContents={batchSize === 0 && showSourcePages}
            onEntryToggle={entry => {
              if (batchSize > 0) setCheckedFiles(new Set());
              if (entry.value === selectedFile && batchSize === 0) {
                setShowSourcePages(!showSourcePages);
                if (showSourcePages) setRevealSource(null);
                return;
              }
              chooseFile(entry.value);
              if (sourceScope === 'selected') setSourceScope('series');
            }}
            entryContents={book ? <>
            <SegmentedControl label="Source assignment filter" value={filter} options={filters}
              onChange={value => { setFilter(value); setRevealSource(null); }} />
            {filter === 'unassigned' && <SelectionCheckbox label="Include pages mapped in other releases" showLabel checked={includeOther}
              onChange={() => setIncludeOther(value => !value)} />}
            <SourceTree key={selectedFile} label="Archive pages" entries={sourcePages}
              activeRange={!checkedSourcePages.size && validRange ? sourceRange : undefined} checked={checkedSourcePages}
              onCheck={(entries, extend) => setCheckedSourcePages(current => updateSelection(current, entries.map(entry => entry.value), extend))}
              reveal={revealSource === null ? undefined : String(revealSource)}
              onEntryLabel={entry => `Page ${entry.index! + 1} · ${entry.path.split('/').at(-1)}`}
              onSelect={(entry, range) => {
                setRevealSource(null);
                setCheckedSourcePages(new Set());
                if (!range || !validRange) { setFirst(String(entry.index! + 1)); setLast(String(entry.index! + 1)); }
                else { setFirst(String(Math.min(+first, entry.index! + 1))); setLast(String(Math.max(+first, entry.index! + 1))); }
              }}
              onLocate={entry => showLocations([entry.index!])}
              onFolderLocate={entries => showLocations(entries.map(entry => entry.index!))}
              onFolderDrag={entries => {
                const indices = entries.flatMap(entry => entry.index === undefined ? [] : [entry.index]).sort((a, b) => a - b);
                setSourceDrag(entries.every(entry => checkedSourcePages.has(entry.value)) ? checkedRanges : sourceRanges(selectedFile, indices));
              }}
              onDrag={entry => setSourceDrag(checkedSourcePages.has(entry.value) ? checkedRanges : [
                !checkedSourcePages.size && validRange && entry.index! >= sourceRange.first && entry.index! <= sourceRange.last
                  ? sourceRange : { fileId: selectedFile, first: entry.index, last: entry.index }])}
              preview={entry => contentId ? `/api/reader/${contentId}/pages/${entry.index}` : undefined} />
            <div className="action-row">
              <Button variant="ghost" icon={Focus} onClick={() => showLocations()}>Locate this file in mapping</Button>
            </div>
            {locationsToShow && <section aria-label="Mapped destinations" className="grid gap-2 rounded-md border border-line p-2">
              {locationsToShow.length === 0 && <p className="m-0 text-sm text-muted">No mapped destinations for these pages.</p>}
              {groupLocations(locationsToShow).map(({ location, count }) => <Button
                key={location.releaseId + ':' + (location.parentId ?? '') + ':' + location.extra} size="compact" variant="ghost"
                onClick={() => locateMapping(location)}>
                {drafts[location.releaseId]?.current.name ?? releases.find(item => item.id === location.releaseId)?.name}
                {' · '}{locationLabel(location, releaseNodes)} · {count} {count === 1 ? 'page' : 'pages'}
              </Button>)}
              <Button variant="ghost" size="compact" onClick={() => setLocationsToShow(null)}>Close destinations</Button>
            </section>}
            <Button variant="ghost" disabled={extras}
              onClick={() => void autoMap({ sources: [{ fileId: selectedFile }], destination: parent })}>Auto-map verified chapters</Button>
            <Button variant="ghost" disabled={!placementRanges.length} onClick={() => {
              const index = placementRanges[0]?.first;
              if (contentId && index !== undefined) update({ ...layout, cover: { contentId, manifest: book.manifestFingerprint, index } });
            }}>Use first selected page as release cover</Button>
            </> : <p role="status" className="m-0 text-sm text-muted">Checking source pages…</p>} />
          {coverUrl && <div className="grid justify-items-start gap-2">
            <img className="max-h-40 max-w-full rounded-md object-contain" alt="Release cover"
              src={coverUrl} />
            <Button variant="ghost" onClick={() => update({ ...layout, cover: undefined })}>Clear release cover</Button>
          </div>}
          {autoMapResult && <details open className="rounded-lg border border-line p-2 text-sm">
            <summary>{autoMapResult.assigned} pages added · {autoMapResult.unresolved} still unassigned</summary>
            {!!autoMapResult.issues.length && <ul className="mb-0 grid gap-1 pl-5">
              {autoMapResult.issues.map((issue, index) => <li key={issue.fileId + ':' + index}>
                {issue.message} <Button variant="ghost" size="compact" onClick={() => chooseFile(issue.fileId, issue.page ?? null)}>Locate source</Button>
              </li>)}
            </ul>}
          </details>}
        </section>
        <section aria-label="Mapped structure"
          className={`${mappingPane === 'structure' ? 'grid' : 'hidden'} min-w-0 content-start gap-3 rounded-xl border border-line p-3 lg:grid lg:max-h-[52dvh] lg:overflow-auto`}>
            <div className="action-row justify-between">
              <h3 className="m-0 text-sm">Release layout</h3>
              <div className="action-row">
                <Button variant="secondary" size="compact" disabled={!canAddChapters} onClick={addChapter}>Add chapter</Button>
                <Button variant="ghost" size="compact" disabled={!canAddChapters} onClick={() => openChapterRange(parent)}>Add chapter range</Button>
              </div>
            </div>
            {selectedPages.length > 0 && <div role="group" className="action-row rounded-md border border-line bg-inset p-2" aria-label="Selected page actions">
              <span role="status" className="text-sm tabular-nums">{selectedPages.length} selected</span>
              <Button variant="secondary" size="compact" onClick={() => relocatePages(selectedPages, parent, extras)}
                disabled={!hasDestination || selectedPages.every(item => sameDestination(item, parent, extras))}>
                Move selected pages here</Button>
              {parent && !extras && <Button variant="ghost" size="compact" onClick={() => relocatePages(selectedPages, parent, true)}>
                Move to Extras</Button>}
              <Button variant="ghost" icon={Trash2} size="compact" onClick={() => removeMappedEntries(selectedIds)}>Remove selected assignments</Button>
              <Button variant="ghost" size="compact" onClick={() => setMappedSelection(new Set())}>Clear selection</Button>
            </div>}
            <div className="grid gap-1">
              {([false, true] as const).map(extra => {
                const value = extra ? ':extra' : '';
                const open = openMappedGroups.has(value);
                return <div key={value} className="grid min-w-0 gap-1">
                  <div className="action-row">
                    {mappedBranchCheckbox(value, extra ? 'Series Extras' : 'Series pages', ['', ':extra'])}
                    <Button variant="secondary" size="compact" className="justify-self-start"
                      icon={open ? ChevronDown : ChevronRight} aria-expanded={open} aria-pressed={destination === value}
                      onClick={() => toggleMappedEntries(value)}
                      onDragOver={event => { if (sourceDrag || dragged) event.preventDefault(); }}
                      onDrop={event => {
                        event.preventDefault();
                        if (dragged) moveMapped(dragged, null, extra);
                        else dropSource(null, extra);
                      }}>{extra ? 'Series Extras' : 'Series pages'}</Button>
                  </div>
                  {open && <div className="ms-3 grid min-w-0 gap-2 border-s border-line py-1 ps-2">{renderMappedEntries(null, extra)}</div>}
                </div>;
              })}
            </div>
            <p className={`m-0 text-sm ${sourceDrag ? 'font-semibold text-accent-readable' : 'text-muted'}`}>
              {sourceDrag ? (sourceDrag.every(range => range.first === undefined && range.last === undefined)
                ? `Drop ${sourceDrag.length} ${sourceDrag.length === 1 ? 'file' : 'files'} on a destination.`
                : 'Drop the selected pages on a destination.')
                : hasDestination ? destinationLabel(parent, extras) : 'Choose a destination.'}
            </p>
            <label className="grid gap-1 text-sm">Find volumes and chapters
              <input type="search" value={structureSearch} onChange={event => setStructureSearch(event.target.value)} />
            </label>
            <SelectionCheckbox label="Show linked destinations only" showLabel checked={linkedDestinations}
              onChange={() => setLinkedDestinations(value => !value)} />
            <StructureTree nodes={structureNodes} selected={parent} expanded={expandedNodes} search={structureSearch}
              onExpand={toggleNode} onSelect={chooseDestination} onTogglePages={toggleMappedEntries}
              openGroups={openMappedGroups} renderPages={renderMappedEntries} selectPages={mappedBranchCheckbox} nodeEditor={nodeEditor}
              onDragNode={setDragged}
              dragging={!!sourceDrag || !!dragged} onDrop={(target, extra) => {
                if (dragged) moveMapped(dragged, target, extra);
                else dropSource(target, extra);
              }} />
          {chapterStatus && <p className="m-0 text-sm text-muted">
            {chapterStatus.pages} mapped pages · {chapterStatus.availability}
            {chapterStatus.exclusive ? ' · Release exclusive' : ` · ${chapterStatus.unresolvedPages} pages without verified correspondence`}
          </p>}
          <div className="action-row">
            <Button variant="ghost" disabled={!revision} aria-expanded={sequenceOpen}
              onClick={() => setSequenceOpen(open => !open)}>Preview saved order</Button>
            {activeChapter && <Button variant="ghost" onClick={() => setView('correspondence')}>Review chapter correspondence</Button>}
            {readFile?.contentId && <ActionLink icon={BookOpen} variant="secondary"
              href={seriesReaderHref(readFile.contentId, rootId, seriesKey, false,
                { release: selected, node: chapterPage && savedChapter ? savedChapter.id : undefined, fileId: readFile.id })}>
              {chapterPage ? 'Read saved chapter' : 'Read saved layout'}
            </ActionLink>}
          </div>
          {sequenceOpen && revision > 0 && <ReleaseSequencePreview key={selected + previewQuery.toString()}
            url={`${url}/${selected}/sequence`} query={previewQuery.toString()} onSignedOut={onSignedOut} />}
        </section>
        </div>
      </div>}
      {review && <Modal title="Review Auto-map conflicts" onClose={() => { setReview(null); setAutoMapResult(null); }}>
        <p>Apply the verified ranges to {nodesById.has(review.destination ?? '') ? itemLabel(nodesById.get(review.destination!)!) : layout?.name}?
          The original source numbering is retained. Competing assignments stay in place for review.</p>
        <ul>{autoMapResult?.issues.filter(issue => issue.canReview).map((issue, index) =>
          <li key={index}>{issue.message}</li>)}</ul>
        <ModalFooter>
          <Button variant="secondary" onClick={() => { setReview(null); setAutoMapResult(null); }}>Cancel</Button>
          <Button disabled={mapping} onClick={() => void autoMap(review, true)}>Continue</Button>
        </ModalFooter>
      </Modal>}
      {placement && <Modal title="Place pages in populated chapter" onClose={() => setPlacement(null)}>
        <p>Choose how to place the selected pages. Replacing the mapping keeps the source files.</p>
        <ModalFooter>
          <Button variant="secondary" onClick={() => setPlacement(null)}>Cancel</Button>
          <Button variant="secondary" onClick={() => {
            setPlacement(null);
            chooseDestination(placement.parent ?? '');
            setError('Drop the selected range before or after a mapped page, or choose Insert at start.');
          }}>Choose position</Button>
          <Button variant="secondary" onClick={() => {
            const first = layout?.items.find(item => item.parentId === placement.parent && item.page && !item.extra);
            setPlacement(null);
            if (first) void addPages(placement.parent, false, placement.sources, { id: first.id, after: false });
          }}>Insert at start</Button>
          <Button variant="secondary" onClick={() => {
            setPlacement(null);
            void addPages(placement.parent, false, placement.sources, undefined, true);
          }}>Replace mapping</Button>
          <Button variant="secondary" onClick={() => { setPlacement(null); create(layout, false, placement.parent); }}>Create alternative release</Button>
          <Button onClick={() => { setPlacement(null); void addPages(placement.parent, false, placement.sources); }}>Append</Button>
        </ModalFooter>
      </Modal>}
      {pickSource && book && contentId && <PagePickerDialog key={pickSource} title={`Pick ${pickSource} source page`}
        pageCount={book.pageCount} initialPage={Number(pickSource === 'first' ? first : last) || 1}
        pageAt={page => ({ url: `/api/reader/${contentId}/pages/${page - 1}`, detail: book.paths[page - 1] })}
        chooseLabel={`Use as ${pickSource} page`} onChoose={page => selectSourceBoundary(pickSource, page)} onClose={() => setPickSource(null)} />}
    </fieldset>
    {volumeNumber !== null && <Modal title="Add volume" onClose={() => setVolumeNumber(null)}>
      <form id={volumeForm} onSubmit={event => {
        event.preventDefault();
        const label = canonicalNumericLabel(volumeNumber);
        if (label !== null) { useVolume(label); setVolumeNumber(null); }
      }}>
        <label className="grid gap-1 text-sm">Volume number
          <input value={volumeNumber} inputMode="decimal" maxLength={13} placeholder="1" required
            onChange={event => setVolumeNumber(event.target.value)} />
        </label>
      </form>
      <ModalFooter>
        <Button variant="secondary" onClick={() => setVolumeNumber(null)}>Cancel</Button>
        <Button type="submit" form={volumeForm} disabled={canonicalNumericLabel(volumeNumber) === null}>Use volume</Button>
      </ModalFooter>
    </Modal>}
    {chapterNumbers && <Modal title={chapterVolume ? `Add chapters to ${itemLabel(chapterVolume)}` : 'Add chapter range'}
      onClose={() => setChapterNumbers(undefined)}>
      <div className="grid gap-3">
        <p className="m-0 text-sm text-muted">{chapterVolume ? 'Use the same number in both fields to add one chapter. ' :
          reportedTotal ? 'Starts with the reported numbering. ' : ''}Existing chapters keep their pages and order.</p>
        <div className="grid grid-cols-2 gap-2">
          <label className="grid gap-1">First chapter <input type="number" min={1} value={chapterNumbers.first}
            onChange={event => {
              const first = event.target.value;
              setChapterNumbers({ ...chapterNumbers, first,
                last: chapterVolume && chapterNumbers.first === chapterNumbers.last ? first : chapterNumbers.last });
            }} /></label>
          <label className="grid gap-1">Last chapter <input type="number" min={1} value={chapterNumbers.last}
            onChange={event => setChapterNumbers({ ...chapterNumbers, last: event.target.value })} /></label>
        </div>
        <p role="status" className="m-0 text-sm text-muted">{!newChapterRange || layoutItems.length + newChapterLabels.length > 16_000
          ? 'Enter a range that fits within the 16,000 items allowed per release.'
          : `${newChapterLabels.length.toLocaleString()} new chapters · ${(newChapterRange.length - newChapterLabels.length).toLocaleString()} already in this release`}</p>
      </div>
      <ModalFooter><Button variant="secondary" onClick={() => setChapterNumbers(undefined)}>Cancel</Button>
        <Button disabled={!canAddChapterRange} onClick={addChapterRange}>Add to draft</Button></ModalFooter>
    </Modal>}
    {copyChapters && layout && <CopyReleaseChaptersDialog layout={layout} onClose={() => setCopyChapters(false)}
      onCopy={selected => { setCopyChapters(false); create(layout, true, undefined, selected); }} />}
    {removal && <ReleaseDeletionDialog endpoint={`${url}/${removal.id}/deletion`} revision={removal.revision}
      onSignedOut={onSignedOut} onClose={() => setRemoval(undefined)} onRemoved={paths => releaseRemoved(removal.id, paths)} />}
    <ModalFooter>{editorFooter}</ModalFooter>
  </Modal>;
}

function setLayouts(drafts: Record<string, Draft>, changes: Record<string, Layout>) {
  const next = { ...drafts };
  for (const [id, current] of Object.entries(changes)) {
    if (next[id]) next[id] = { ...next[id], current };
  }
  return next;
}

function toggle(current: ReadonlySet<string>, id: string) {
  const next = new Set(current);
  if (next.has(id)) next.delete(id);
  else next.add(id);
  return next;
}

function updateSelection(current: ReadonlySet<string>, ids: string[], extend: boolean) {
  const next = new Set(current);
  const remove = !extend && ids.every(id => next.has(id));
  for (const id of ids) {
    if (remove) next.delete(id);
    else next.add(id);
  }
  return next;
}

function sourceRanges(fileId: string, indices: number[]) {
  const result: { fileId: string; first: number; last: number }[] = [];
  for (const index of indices) {
    const previous = result.at(-1);
    if (previous && previous.last + 1 === index) previous.last = index;
    else result.push({ fileId, first: index, last: index });
  }
  return result;
}

function groupLocations(locations: Location[]) {
  const result = new Map<string, { location: Location; count: number }>();
  for (const location of locations) {
    const key = location.releaseId + ':' + (location.parentId ?? '') + ':' + location.extra;
    const group = result.get(key);
    if (group) group.count++;
    else result.set(key, { location, count: 1 });
  }
  return [...result.values()];
}

function locationLabel(location: Location, releaseNodes: Map<string, Map<string, LayoutItem>>) {
  const parent = location.parentId ? releaseNodes.get(location.releaseId)?.get(location.parentId) : undefined;
  const scope = parent ? itemLabel(parent) : location.parentId ? 'Mapped pages' : 'Series';
  return scope + (location.extra ? ' Extras' : '');
}

function pageKey(page: PageReference) {
  return page.contentId + ':' + page.manifest + ':' + page.index;
}

function sameDestination(item: LayoutItem, parent: string | null, extra: boolean) {
  return item.parentId === parent && !!item.extra === extra;
}

function mappedDestination(parent: string | null, extra: boolean) {
  return (parent ?? '') + (extra ? ':extra' : '');
}


function confirmChapterPlacement(items: LayoutItem[], chapter: string | null, extra: boolean) {
  if (!chapter || extra || !items.some(item => item.id === chapter && item.open)) return items;
  return items.map(item => item.id === chapter ? { ...item, open: undefined, fixedEnd: true } : item);
}
