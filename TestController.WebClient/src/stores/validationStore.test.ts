import { describe, it, expect, vi, beforeEach } from 'vitest';

const apiFetch = vi.fn();
vi.mock('../lib/api', () => ({
  apiFetch: (...args: unknown[]) => apiFetch(...args),
  apiErrorMessage: (_e: unknown, fallback: string) => fallback,
}));

import { useValidationStore, matchesFilter, stepTarget, findNodePath, revealInTree } from './validationStore';
import { useWatchListStore } from './watchlistStore';
import type { TreeNode } from '../types/api';

function node(id: string, nodeKind: TreeNode['nodeKind'], tag: string, children: TreeNode[] = [], extra: Partial<TreeNode> = {}): TreeNode {
  return { id, nodeKind, tag, displayText: tag, executionStatus: 'Idle', children, isExpanded: false, depth: 0, ...extra } as TreeNode;
}

function tree(): TreeNode[] {
  return [
    node('root', 'WatchList', '', [
      node('p1', 'WatchItem', 'SP2026-Blocked', [
        node('e1', 'Event', 'Renamed', [
          node('g1', 'ActionGroup', 'Install', [node('a1', 'Action', 'Setup')]),
          node('r1', 'Ref', 'Prep', [], { model: { templateID: 'Prep' } as unknown as TreeNode['model'] }),
        ]),
      ]),
      node('p2', 'WatchItem', 'SP2026-Ready'),
    ], { isExpanded: true }),
  ];
}

describe('validationStore', () => {
  beforeEach(() => {
    apiFetch.mockReset();
    useValidationStore.setState({ open: false, result: null, loading: false, error: null, filter: 'All', fullMode: false });
    useWatchListStore.setState({ treeRoots: tree(), selectedNode: null });
  });

  it('Should_RequestQuick_When_FullModeIsOff', async () => {
    apiFetch.mockResolvedValue({ pipelines: [] });

    await useValidationStore.getState().openAndRun();

    expect(apiFetch).toHaveBeenCalledWith('/api/pipelines/validate?mode=quick');
    expect(useValidationStore.getState().open).toBe(true);
  });

  it('Should_RequestFull_When_FullModeIsOn', async () => {
    apiFetch.mockResolvedValue({ pipelines: [] });
    useValidationStore.getState().setFullMode(true);

    await useValidationStore.getState().run();

    expect(apiFetch).toHaveBeenCalledWith('/api/pipelines/validate?mode=full');
  });

  it('Should_KeepTheError_When_TheRequestFails', async () => {
    apiFetch.mockRejectedValue({ status: 403 });

    await useValidationStore.getState().run();

    expect(useValidationStore.getState().error).toBe('Validate All failed to run');
    expect(useValidationStore.getState().loading).toBe(false);
  });

  it('Should_MatchTheChip_When_Filtering', () => {
    expect(matchesFilter('Fail', 'All')).toBe(true);
    expect(matchesFilter('Fail', 'Fail')).toBe(true);
    expect(matchesFilter('Warn', 'Fail')).toBe(false);
    expect(matchesFilter('Ok', 'OK')).toBe(true);
    expect(matchesFilter('Ok', 'Warn')).toBe(false);
  });

  it.each([
    ['Setup', 'Setup'],
    ['WatchItem[P].Event[Renamed].Group[Install]', 'Install'],
    ['WatchItem[P]/ActionGroup[Install]/Action[Setup]', 'Setup'],
    ['WatchItem[P].Event[Renamed]', null],
    ['', null],
  ])('Should_NameTheDeepestStep_When_Given %s', (step, expected) => {
    expect(stepTarget(step)).toBe(expected);
  });

  it('Should_FindTheStep_When_ItIsInThePipeline', () => {
    expect(findNodePath(tree(), 'sp2026-blocked', 'Setup')).toEqual(['root', 'p1', 'e1', 'g1', 'a1']);
    expect(findNodePath(tree(), 'SP2026-Blocked', 'WatchItem[SP2026-Blocked].Event[Renamed].Ref[Prep]'))
      .toEqual(['root', 'p1', 'e1', 'r1']);
  });

  it('Should_FallBackToThePipeline_When_TheStepIsElsewhere', () => {
    expect(findNodePath(tree(), 'SP2026-Ready', 'Setup')).toEqual(['root', 'p2']);
    expect(findNodePath(tree(), 'Gone', 'Setup')).toBeNull();
  });

  it('Should_ExpandAncestorsAndSelect_When_Revealed', () => {
    expect(revealInTree('SP2026-Blocked', 'Setup')).toBe(true);

    const state = useWatchListStore.getState();
    expect(state.selectedNode?.id).toBe('a1');
    const p1 = state.treeRoots[0].children[0];
    expect(p1.isExpanded).toBe(true);
    expect(p1.children[0].isExpanded).toBe(true);
    expect(p1.children[0].children[0].isExpanded).toBe(true);
  });
});
