import { create } from 'zustand';
import { apiFetch, apiErrorMessage } from '../lib/api';
import type { TreeNode } from '../types/api';
import { useWatchListStore } from './watchlistStore';

export type PipelineReadiness = 'Ok' | 'Warn' | 'Fail';
export type ValidationFilter = 'All' | 'Fail' | 'Warn' | 'OK';

export interface ValidationProblemDto {
  severity: 'Pass' | 'Info' | 'Warn' | 'Fail';
  message: string;
  steps: string[];
  fixHint?: string | null;
  token?: string | null;
}

export interface ValidationTokenDto {
  token: string;
  value: string;
  sourceLayer: string;
  usedBy: string[];
}

export interface PipelineValidationDto {
  tag: string;
  status: PipelineReadiness;
  parameterSource: string;
  buildNote: string;
  problemSummary: string;
  problems: ValidationProblemDto[];
  tokens: ValidationTokenDto[];
}

/** GET /api/pipelines/validate — the same model the WPF window and the command line show. */
export interface ValidateAllDto {
  mode: 'Quick' | 'Full';
  summary: string;
  exitCode: number;
  elapsedSeconds: number;
  startedUtc: string;
  notes: string[];
  counts: { ok: number; warn: number; fail: number };
  pipelines: PipelineValidationDto[];
  text: string;
  markdown: string;
}

interface ValidationState {
  open: boolean;
  result: ValidateAllDto | null;
  loading: boolean;
  error: string | null;
  filter: ValidationFilter;
  fullMode: boolean;
  openAndRun: () => Promise<void>;
  run: () => Promise<void>;
  close: () => void;
  setFilter: (filter: ValidationFilter) => void;
  setFullMode: (fullMode: boolean) => void;
}

export const useValidationStore = create<ValidationState>((set, get) => ({
  open: false,
  result: null,
  loading: false,
  error: null,
  filter: 'All',
  fullMode: false,
  openAndRun: async () => {
    set({ open: true });
    await get().run();
  },
  run: async () => {
    set({ loading: true, error: null });
    try {
      const mode = get().fullMode ? 'full' : 'quick';
      const result = await apiFetch<ValidateAllDto>(`/api/pipelines/validate?mode=${mode}`);
      set({ result, loading: false });
    } catch (e) {
      set({ error: apiErrorMessage(e, 'Validate All failed to run'), loading: false });
    }
  },
  close: () => set({ open: false }),
  setFilter: (filter) => set({ filter }),
  setFullMode: (fullMode) => set({ fullMode }),
}));

export function matchesFilter(status: PipelineReadiness, filter: ValidationFilter): boolean {
  return filter === 'All' || (filter === 'OK' ? status === 'Ok' : status === filter);
}

/**
 * The tree node a step refers to: a step name as-is, or the last Action/Group/Ref/Initialize segment of a
 * structure node path. Mirrors ValidateAllViewModel.StepTarget in the WPF client.
 */
export function stepTarget(step: string | null | undefined): string | null {
  if (!step || !step.trim()) return null;
  if (!step.includes('[')) return step.trim();
  const segments = [...step.matchAll(/([A-Za-z]+)\[([^\]]*)\]/g)];
  for (let i = segments.length - 1; i >= 0; i--) {
    if (['Action', 'Group', 'ActionGroup', 'Ref', 'Initialize'].includes(segments[i][1])) return segments[i][2];
  }
  return null;
}

/** Ids from the pipeline down to the named step (or just the pipeline), or null when the pipeline is gone. */
export function findNodePath(roots: TreeNode[], pipelineTag: string, step?: string | null): string[] | null {
  const same = (a: string | undefined, b: string) => (a ?? '').toLowerCase() === b.toLowerCase();

  function findPipeline(nodes: TreeNode[], trail: string[]): string[] | null {
    for (const n of nodes) {
      if (n.nodeKind === 'WatchItem' && same(n.tag, pipelineTag)) return [...trail, n.id];
      const found = findPipeline(n.children, [...trail, n.id]);
      if (found) return found;
    }
    return null;
  }

  function findStep(node: TreeNode, name: string, trail: string[]): string[] | null {
    for (const c of node.children) {
      const names = c.nodeKind === 'Action' || c.nodeKind === 'ActionGroup' || c.nodeKind === 'Initialize'
        ? same(c.tag, name)
        : c.nodeKind === 'Ref' && same((c.model as { templateID?: string } | undefined)?.templateID, name);
      if (names) return [...trail, c.id];
      const found = findStep(c, name, [...trail, c.id]);
      if (found) return found;
    }
    return null;
  }

  const toPipeline = findPipeline(roots, []);
  if (!toPipeline) return null;
  const name = stepTarget(step);
  if (!name) return toPipeline;

  const pipeline = nodeAt(roots, toPipeline);
  return (pipeline && findStep(pipeline, name, toPipeline)) ?? toPipeline;
}

function nodeAt(roots: TreeNode[], ids: string[]): TreeNode | undefined {
  let node: TreeNode | undefined;
  let level = roots;
  for (const id of ids) {
    node = level.find(n => n.id === id);
    level = node?.children ?? [];
  }
  return node;
}

/** Expands every ancestor and selects the pipeline (or the step) in the WatchList tree. */
export function revealInTree(pipelineTag: string, step?: string | null): boolean {
  const store = useWatchListStore;
  const path = findNodePath(store.getState().treeRoots, pipelineTag, step);
  if (!path) return false;

  // toggleExpand rebuilds the tree, so every lookup starts again from the current roots.
  for (let i = 1; i < path.length; i++) {
    const ancestor = nodeAt(store.getState().treeRoots, path.slice(0, i));
    if (ancestor && !ancestor.isExpanded) store.getState().toggleExpand(ancestor.id);
  }

  const target = nodeAt(store.getState().treeRoots, path);
  if (target) store.getState().selectNode(target);
  return target !== undefined;
}
