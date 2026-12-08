import { describe, it, expect, vi, beforeEach } from 'vitest';

const apiFetch = vi.fn();
vi.mock('../lib/api', () => ({
  apiFetch: (...args: unknown[]) => apiFetch(...args),
  apiErrorMessage: (_e: unknown, fallback: string) => fallback,
}));

import { usePipelineAssistantStore, type AssistantProposalDto } from './pipelineAssistantStore';

const proposal: AssistantProposalDto = {
  proposalId: 'a'.repeat(32),
  request: 'SP2026 five nodes',
  questions: [],
  confirmations: [],
  notes: [],
  pipelines: [{ tag: 'SP2026-Five Nodes', summary: 'Revert, prep, install, smoke', xml: '<WatchItem />' }],
  problems: [],
  canApply: true,
  canUndo: false,
};

function body(call: number): unknown {
  return JSON.parse((apiFetch.mock.calls[call][1] as RequestInit).body as string);
}

describe('pipelineAssistantStore', () => {
  beforeEach(() => {
    apiFetch.mockReset();
    usePipelineAssistantStore.setState({
      open: true, request: 'SP2026 five nodes', answers: {}, proposal: null, busy: false, message: null, error: null, canUndo: false,
    });
  });

  it('Should_PostTheTrimmedRequestWithoutAnswers_When_Proposing', async () => {
    usePipelineAssistantStore.setState({ request: '  SP2026 five nodes  ', answers: { pool: 'old' } });
    apiFetch.mockResolvedValue(proposal);

    await usePipelineAssistantStore.getState().propose();

    expect(apiFetch.mock.calls[0][0]).toBe('/api/pipeline-assistant/propose');
    expect(body(0)).toEqual({ request: 'SP2026 five nodes' });
    expect(usePipelineAssistantStore.getState().proposal?.pipelines[0].tag).toBe('SP2026-Five Nodes');
  });

  it('Should_SendEveryAnswerSoFar_When_AChipIsClicked', async () => {
    apiFetch.mockResolvedValue({ ...proposal, proposalId: null, pipelines: [], questions: [{ id: 'pool', text: 'Which nodes?', chips: ['Sanity (5 nodes)'] }] });
    await usePipelineAssistantStore.getState().answer('release', 'SP2026');

    await usePipelineAssistantStore.getState().answer('pool', 'Sanity (5 nodes)');

    expect(body(1)).toEqual({ request: 'SP2026 five nodes', answers: { release: 'SP2026', pool: 'Sanity (5 nodes)' } });
  });

  it('Should_ClearTheProposalAndAllowUndo_When_AcceptIsApplied', async () => {
    usePipelineAssistantStore.setState({ proposal });
    apiFetch.mockResolvedValue({ status: 'Applied', message: 'Applied: WatchList: +1 pipeline(s)', tags: ['SP2026-Five Nodes'], canUndo: true });

    const applied = await usePipelineAssistantStore.getState().accept();

    expect(applied).toBe(true);
    expect(body(0)).toEqual({ proposalId: proposal.proposalId });
    const s = usePipelineAssistantStore.getState();
    expect(s.proposal).toBeNull();
    expect(s.canUndo).toBe(true);
    expect(s.message).toContain('Applied');
  });

  it('Should_ShowTheServerMessage_When_AcceptIsRefused', async () => {
    usePipelineAssistantStore.setState({ proposal });
    apiFetch.mockRejectedValue({ status: 409, body: { status: 'Busy', message: 'The WatchList editor has unsaved changes.' } });

    const applied = await usePipelineAssistantStore.getState().accept();

    expect(applied).toBe(false);
    expect(usePipelineAssistantStore.getState().error).toBe('The WatchList editor has unsaved changes.');
    expect(usePipelineAssistantStore.getState().proposal).toBe(proposal);
  });

  it('Should_PostUndo_When_UndoIsClicked', async () => {
    apiFetch.mockResolvedValue({ status: 'Undone', message: 'Undone', tags: [], canUndo: false });

    expect(await usePipelineAssistantStore.getState().undo()).toBe(true);

    expect(apiFetch.mock.calls[0][0]).toBe('/api/pipeline-assistant/undo');
    expect(usePipelineAssistantStore.getState().canUndo).toBe(false);
  });
});
