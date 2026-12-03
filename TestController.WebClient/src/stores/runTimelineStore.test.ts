import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';

const apiFetch = vi.fn();
vi.mock('../lib/api', () => ({
  apiFetch: (...args: unknown[]) => apiFetch(...args),
  apiErrorMessage: (_e: unknown, fallback: string) => fallback,
}));

import { useRunTimelineStore, resetRunTimelineThrottle, RELOAD_THROTTLE_MS } from './runTimelineStore';

const run = (sessionId: string, isRunning: boolean) =>
  ({ sessionId, pipeline: 'P', startedUtc: '2026-12-03T23:00:00Z', status: isRunning ? 'Running' : 'Succeeded', isRunning, durationSeconds: 60 });
const modelFor = (id: string) => ({ header: { sessionId: id }, rows: [], bars: [], estimatesAvailable: true, generatedUtc: '' });

function routes(runs: unknown[]) {
  apiFetch.mockImplementation(async (path: string) => {
    if (path === '/api/execution/timeline/runs') return runs;
    const m = /sessions\/([^/]+)\/timeline/.exec(path);
    return modelFor(decodeURIComponent(m![1]));
  });
}

beforeEach(() => {
  apiFetch.mockReset();
  resetRunTimelineThrottle();
  useRunTimelineStore.setState({ runs: [], selectedId: null, userPicked: false, model: null, loading: false, error: null });
});
afterEach(() => vi.useRealTimers());

describe('runTimelineStore', () => {
  it('Should_SelectTheRunningRun_When_ItIsNotFirst', async () => {
    routes([run('done', false), run('live', true)]);

    await useRunTimelineStore.getState().loadRuns();

    const s = useRunTimelineStore.getState();
    expect(s.selectedId).toBe('live');
    expect(s.model?.header.sessionId).toBe('live');
    expect(apiFetch).toHaveBeenCalledWith('/api/execution/sessions/live/timeline');
  });

  it('Should_KeepTheUsersPick_When_ANewRunStarts', async () => {
    routes([run('live', true), run('done', false)]);
    await useRunTimelineStore.getState().loadRuns();
    await useRunTimelineStore.getState().select('done');

    routes([run('newer', true), run('live', true), run('done', false)]);
    await useRunTimelineStore.getState().loadRuns();

    expect(useRunTimelineStore.getState().selectedId).toBe('done');
  });

  it('Should_ReloadTheModelOnce_When_ProgressEventsArriveInABurst', async () => {
    vi.useFakeTimers();
    routes([run('live', true)]);
    useRunTimelineStore.setState({ selectedId: 'live' });

    for (let i = 0; i < 5; i++) useRunTimelineStore.getState().onRunChanged('live', false);
    useRunTimelineStore.getState().onRunChanged('other', false);
    await vi.advanceTimersByTimeAsync(RELOAD_THROTTLE_MS);

    expect(apiFetch).toHaveBeenCalledTimes(1);
    expect(apiFetch).toHaveBeenCalledWith('/api/execution/sessions/live/timeline');
  });

  it('Should_IgnoreProgress_When_ItIsForAnotherRun', async () => {
    vi.useFakeTimers();
    useRunTimelineStore.setState({ selectedId: 'live' });

    useRunTimelineStore.getState().onRunChanged('other', false);
    await vi.advanceTimersByTimeAsync(RELOAD_THROTTLE_MS);

    expect(apiFetch).not.toHaveBeenCalled();
  });

  it('Should_KeepTheNewestModel_When_AnOlderRequestFinishesLast', async () => {
    let releaseSlow: (v: unknown) => void = () => {};
    apiFetch.mockImplementationOnce(() => new Promise(r => { releaseSlow = r; }))
      .mockImplementationOnce(async () => modelFor('b'));
    useRunTimelineStore.setState({ selectedId: 'a' });
    const slow = useRunTimelineStore.getState().loadModel();
    await useRunTimelineStore.getState().select('b');

    releaseSlow(modelFor('a'));
    await slow;

    expect(useRunTimelineStore.getState().model?.header.sessionId).toBe('b');
  });

  it('Should_KeepTheError_When_TheTimelineRequestFails', async () => {
    apiFetch.mockRejectedValue({ status: 404 });
    useRunTimelineStore.setState({ selectedId: 'gone' });

    await useRunTimelineStore.getState().loadModel();

    expect(useRunTimelineStore.getState().error).toBe('Could not load the timeline');
  });
});
