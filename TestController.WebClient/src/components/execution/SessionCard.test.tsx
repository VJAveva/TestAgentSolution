import { describe, it, expect, beforeEach, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';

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

import { SessionCard } from './SessionCard';
import { useFailureAnalysisStore } from '../../stores/failureAnalysisStore';
import type { SessionSummary, ActionExecution } from '../../types/execution';
import type { RunFailureAnalysis } from '../../types/failureAnalysis';

const action = (tag: string, agentName: string, status: ActionExecution['status']): ActionExecution =>
  ({ tag, agentName, actionType: 'RunRemoteCommand', command: 'cmd', status });

const session: SessionSummary = {
  sessionId: 's1', watchItemTag: 'Five Nodes', userId: 'qa', source: 'WPF', status: 'Failed',
  startedUtc: '2026-12-03T09:00:00Z', elapsed: '00:30:00', totalActions: 3, completedActions: 2,
  passedActions: 1, failedActions: 1, progressPercent: 100, lockedAgents: [],
  failureVerdict: 'Install build failed on jvgr1 (exit 1603). 1 step did not run as a result.',
  agents: [
    { agentName: 'jvgr1', status: 'Failed', completedCount: 1, totalCount: 2, progressPercent: 50,
      actions: [action('Install build', 'jvgr1', 'Failed'), action('Smoke', 'jvgr1', 'Pending')] },
    { agentName: 'jvhist', status: 'Success', completedCount: 1, totalCount: 1, progressPercent: 100,
      actions: [action('Prep', 'jvhist', 'Success')] },
  ],
};

const analysis: RunFailureAnalysis = {
  sessionId: 's1', pipeline: 'Five Nodes', status: 'Failed',
  verdict: 'Install build failed on jvgr1 (exit 1603). 1 step did not run as a result.',
  rootCauses: [{
    step: {
      id: 'n1#1', step: 'Install build', agent: 'jvgr1', groupPath: 'Stages', startedUtc: '2026-12-03T09:01:00Z',
      durationSeconds: 540, expectedSeconds: null, exitCode: 1603, errorLines: ['[FAIL] msiexec returned 1603'],
      label: 'Install build on jvgr1',
    },
    consequences: [{ id: 'n2#1', step: 'Smoke', agent: 'jvgr1', kind: 'NotRun', link: 'WaitsOn' }],
    failedCount: 0, notRunCount: 1,
  }],
  timeLostSeconds: 1200, laterFailures: 0, notRun: 1, generatedUtc: '2026-12-03T09:30:00Z',
};

beforeEach(() => {
  apiFetch.mockReset();
  apiFetch.mockResolvedValue({ hasFailures: true, analysis });
  selectSession.mockReset();
  selectAgent.mockReset();
  useFailureAnalysisStore.setState({ analyses: {}, signatures: {} });
  window.location.hash = '#/monitor/pipeline';
});

describe('SessionCard failure panel', () => {
  it('Should_ShowTheVerdictAndRootCause_When_TheRunFailed', async () => {
    render(<SessionCard session={session} isSelected={false} onSelect={() => {}} />);

    expect((await screen.findByTestId('failure-verdict')).textContent).toBe(analysis.verdict);
    expect(screen.getByText('Install build on jvgr1')).toBeTruthy();
    expect(screen.getByText('[FAIL] msiexec returned 1603')).toBeTruthy();
    expect(screen.getByText(/run went on for 20m/)).toBeTruthy();
    expect(apiFetch).toHaveBeenCalledWith('/api/execution/sessions/s1/failure-analysis');
  });

  it('Should_KeepConsequencesCollapsed_When_FirstShown', async () => {
    render(<SessionCard session={session} isSelected={false} onSelect={() => {}} />);

    const toggle = await screen.findByRole('button', { name: /1 step did not run because of this/ });
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(screen.queryByText('Smoke on jvgr1 — did not run')).toBeNull();

    fireEvent.click(toggle);
    expect(screen.getByText('Smoke on jvgr1 — did not run')).toBeTruthy();
  });

  it('Should_MarkTheRootChipAndDimItsConsequence_When_TheAnalysisIsLoaded', async () => {
    const { container } = render(<SessionCard session={session} isSelected={false} onSelect={() => {}} />);
    await screen.findByTestId('failure-verdict');

    const root = container.querySelector('[data-cause="Root"]')!;
    const consequence = container.querySelector('[data-cause="Consequence"]')!;
    expect(root.textContent).toContain('Install build');
    expect(consequence.textContent).toContain('Smoke');
    expect(consequence.className).toContain('opacity-50');
    expect(consequence.getAttribute('title')).toContain('Consequence of: Install build on jvgr1');
    expect(container.querySelectorAll('[data-cause]').length).toBe(2);
  });

  it('Should_OpenTheFilteredLog_When_OpenLogIsClicked', async () => {
    render(<SessionCard session={session} isSelected={false} onSelect={() => {}} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Open the log of Install build on jvgr1' }));

    expect(selectSession).toHaveBeenCalledWith('s1');
    expect(selectAgent).toHaveBeenCalledWith('jvgr1');
    expect(window.location.hash).toBe('#/monitor/log');
  });

  it('Should_NotAskForAnAnalysis_When_NothingFailed', () => {
    render(<SessionCard session={{ ...session, status: 'Success', failedActions: 0 }} isSelected={false} onSelect={() => {}} />);

    expect(apiFetch).not.toHaveBeenCalled();
    expect(screen.getByText('Succeeded')).toBeTruthy();
  });

  it('Should_SayCompletedWithFailures_When_EveryFailureWasTolerated', () => {
    apiFetch.mockResolvedValue({ hasFailures: false, analysis: null });
    render(<SessionCard session={{ ...session, status: 'PartialFailure' }} isSelected={false} onSelect={() => {}} />);

    expect(screen.getByText('Completed with failures')).toBeTruthy();
  });
});

describe('SessionCard build', () => {
  const ok: SessionSummary = { ...session, status: 'Success', failedActions: 0, failureVerdict: null };

  it('Should_ShowThePatchBuildWithTheBaseBeside_When_TheRunPatched', () => {
    render(<SessionCard session={{ ...ok, buildNumber: 'OAK_B1', patches: 'OAK_P01, OAK_P02',
      buildLabel: 'OAK_B1 + OAK_P01, OAK_P02', patchBuildNumber: 'OAK_P02' }} isSelected={false} onSelect={() => {}} />);

    expect(screen.getByText('OAK_P02')).toBeTruthy();
    expect(screen.getByText('base OAK_B1')).toBeTruthy();
  });

  it('Should_ShowTheProductBuild_When_TheRunDidNotPatch', () => {
    render(<SessionCard session={{ ...ok, buildNumber: 'OAK_B1', buildLabel: 'OAK_B1' }} isSelected={false} onSelect={() => {}} />);

    expect(screen.getByText('OAK_B1')).toBeTruthy();
    expect(screen.queryByText(/^base /)).toBeNull();
  });
});

describe('failureAnalysisStore', () => {
  it('Should_FetchOnce_When_TheRunHasNotChanged', async () => {
    await useFailureAnalysisStore.getState().load('s1', '1|2|Failed');
    await useFailureAnalysisStore.getState().load('s1', '1|2|Failed');
    await useFailureAnalysisStore.getState().load('s1', '2|3|Failed');

    expect(apiFetch).toHaveBeenCalledTimes(2);
  });
});
