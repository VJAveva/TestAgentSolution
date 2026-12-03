import { describe, it, expect, beforeEach, vi } from 'vitest';
import { render, screen, fireEvent, within } from '@testing-library/react';

const apiFetch = vi.fn();
vi.mock('../../lib/api', () => ({
  apiFetch: (...args: unknown[]) => apiFetch(...args),
  apiErrorMessage: (_e: unknown, fallback: string) => fallback,
}));
const selectSession = vi.fn();
const selectAgent = vi.fn();
vi.mock('../../hooks/useExecutionDashboard', () => ({
  useExecutionDashboard: () => ({ selectSession, selectAgent }),
}));
vi.mock('./StatsBar', () => ({ StatsBar: () => null }));

import TimelineView from './TimelineView';
import { useRunTimelineStore, resetRunTimelineThrottle } from '../../stores/runTimelineStore';
import { useAgentStore } from '../../stores/agentStore';
import type { RunTimeline, TimelineBar } from '../../types/timeline';

const iso = (offsetSec: number) => new Date(Date.now() + offsetSec * 1000).toISOString();

function bar(id: string, agent: string, step: string, kind: TimelineBar['kind'], start: number, end: number | null, expected: number | null): TimelineBar {
  return {
    id, nodeId: id, occurrence: 1, agent, step, groupPath: '', kind, startUtc: iso(start), endUtc: end === null ? null : iso(end),
    expectedSeconds: expected, sampleCount: expected === null ? 0 : 5, estimateSource: expected === null ? 'None' : 'SameAgent',
    endIsLowerBound: false, timeoutSeconds: 0, exitCode: null, reason: null, isReboot: false,
    rebootSentUtc: null, backOnlineUtc: null, lastOutputUtc: null,
  };
}

function model(running: boolean): RunTimeline {
  return {
    header: {
      sessionId: 'live', pipeline: 'WARM Setup', status: running ? 'Running' : 'Succeeded', isRunning: running, build: 'Build 42',
      startedUtc: iso(-600), finishedUtc: running ? null : iso(-10), expectedFinishUtc: iso(running ? 1200 : -10),
      finishIsLowerBound: false, stepsWithoutEstimate: 0, stepsDone: 1, stepsTotal: 3, failed: 0, progressPercent: 33,
      split: { done: 33, failed: 0, running: 33, waiting: 34 },
    },
    rows: [
      { agent: 'Controller', isController: true, inRun: true, state: 'Waiting', focusBarId: 'm#1' },
      { agent: 'agentA', isController: false, inRun: true, state: 'Running', focusBarId: 'p#1' },
    ],
    bars: [
      bar('p#1', 'agentA', 'Prep', running ? 'Running' : 'Done', -480, running ? null : -60, 1440),
      bar('m#1', 'Controller', 'Mail', running ? 'Waiting' : 'Done', 960, running ? 990 : -20, 30),
      bar('s#1', 'agentA', 'Skipped step', 'Skipped', -500, -500, null),
    ],
    estimatesAvailable: true,
    generatedUtc: iso(0),
  };
}

function serve(running: boolean) {
  apiFetch.mockImplementation(async (path: string) =>
    path === '/api/execution/timeline/runs'
      ? [{ sessionId: 'live', pipeline: 'WARM Setup', startedUtc: iso(-600), status: running ? 'Running' : 'Succeeded', isRunning: running, durationSeconds: 600 }]
      : model(running));
}

beforeEach(() => {
  apiFetch.mockReset();
  selectSession.mockReset();
  selectAgent.mockReset();
  resetRunTimelineThrottle();
  useRunTimelineStore.setState({ runs: [], selectedId: null, userPicked: false, model: null, loading: false, error: null, zoom: 'fit', followNow: true, onlyAgentsInRun: true });
  useAgentStore.setState({ agents: [] });
  window.location.hash = '#/monitor/timeline';
});

describe('TimelineView', () => {
  it('Should_RenderANamedButtonPerVisibleBar_When_ARunIsLoaded', async () => {
    serve(true);
    render(<TimelineView />);

    expect(await screen.findByRole('button', { name: 'Prep on agentA, running' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Mail on Controller, waiting' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Skipped step/ })).toBeNull();
    expect(screen.getByTestId('row-status-agentA').textContent).toMatch(/^Prep · 8m of ~24m · ~16m left$/);
    expect(screen.getByTestId('now-line')).toBeTruthy();
    expect(within(screen.getByRole('table')).getByText('Prep')).toBeTruthy();
  });

  it('Should_OpenTheFilteredLog_When_ABarIsClicked', async () => {
    serve(true);
    render(<TimelineView />);

    fireEvent.click(await screen.findByRole('button', { name: 'Prep on agentA, running' }));

    expect(selectSession).toHaveBeenCalledWith('live');
    expect(selectAgent).toHaveBeenCalledWith('agentA');
    expect(window.location.hash).toBe('#/monitor/log');
  });

  it('Should_AddTheOtherRegisteredAgents_When_OnlyAgentsInRunIsOff', async () => {
    serve(true);
    useAgentStore.setState({ agents: [{ name: 'jvgr1' } as never, { name: 'AGENTA' } as never] });
    render(<TimelineView />);
    await screen.findByRole('button', { name: 'Prep on agentA, running' });

    fireEvent.click(screen.getByLabelText('Only agents in this run'));

    expect(screen.getByTestId('row-status-jvgr1').textContent).toBe('Not in this run');
    expect(screen.queryByTestId('row-status-AGENTA')).toBeNull();
  });

  it('Should_ZoomInWithoutZoomingThePage_When_CtrlWheelIsUsedOnTheChart', async () => {
    serve(true);
    render(<TimelineView />);
    await screen.findByRole('button', { name: 'Prep on agentA, running' });

    const wheel = new WheelEvent('wheel', { deltaY: -100, ctrlKey: true, bubbles: true, cancelable: true });
    screen.getByTestId('timeline-scroll').dispatchEvent(wheel);

    expect(useRunTimelineStore.getState().zoom).toBe('4h');
    expect(wheel.defaultPrevented).toBe(true);
  });

  it('Should_ShowNoNowLine_When_TheRunIsFinished', async () => {
    serve(false);
    render(<TimelineView />);

    await screen.findByRole('button', { name: 'Prep on agentA, done' });
    expect(screen.queryByTestId('now-line')).toBeNull();
    expect(screen.getByText('finished')).toBeTruthy();
  });
});
