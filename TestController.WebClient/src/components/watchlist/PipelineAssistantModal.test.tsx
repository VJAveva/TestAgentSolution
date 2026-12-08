import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import PipelineAssistantModal from './PipelineAssistantModal';
import { usePipelineAssistantStore, type AssistantProposalDto } from '../../stores/pipelineAssistantStore';

const proposal: AssistantProposalDto = {
  proposalId: 'a'.repeat(32),
  request: 'SP2026R2 five nodes with patch',
  questions: [],
  confirmations: [],
  notes: [],
  pipelines: [{ tag: 'SP2026R2-Five Nodes', summary: 'Revert, prep, install, smoke', xml: '<WatchItem Tag="SP2026R2-Five Nodes" />' }],
  problems: [],
  canApply: true,
  canUndo: false,
};

function open(state: Partial<ReturnType<typeof usePipelineAssistantStore.getState>>) {
  usePipelineAssistantStore.setState({
    open: true, request: proposal.request, answers: {}, proposal: null, busy: false, message: null, error: null, canUndo: false, ...state,
  });
}

describe('PipelineAssistantModal', () => {
  beforeEach(() => open({}));

  it('Should_ShowChips_When_TheAssistantAsksAQuestion', () => {
    const answer = vi.fn().mockResolvedValue(undefined);
    open({ answer, proposal: { ...proposal, proposalId: null, pipelines: [], questions: [{ id: 'release', text: 'Which release?', chips: ['SP2026', 'All releases'] }] } });
    render(<PipelineAssistantModal canAuthor onChanged={vi.fn()} />);

    fireEvent.click(screen.getByRole('button', { name: 'All releases' }));

    expect(answer).toHaveBeenCalledWith('release', 'All releases');
    expect(screen.getByRole('status').textContent).toContain('I need one answer');
  });

  it('Should_ShowTheFailWithItsFixAndBlockAccept_When_AProblemIsAFail', () => {
    open({ proposal: { ...proposal, problems: [{ level: 'FAIL', rule: 'RELEASE_PATCH_SUPPORTED', pipeline: 'SP2026R2P01-Five Nodes', text: 'SP2026R2 has no patch support', fix: 'Patch only for releases with patch support' }] } });
    render(<PipelineAssistantModal canAuthor onChanged={vi.fn()} />);

    const problems = screen.getByRole('list', { name: 'Problems' });
    expect(problems.textContent).toContain('SP2026R2 has no patch support');
    expect(problems.textContent).toContain('Fix: Patch only for releases with patch support');
    expect((screen.getByRole('button', { name: 'Accept' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('Should_KeepTheXmlCollapsed_Until_TheToggleIsClicked', () => {
    open({ proposal });
    render(<PipelineAssistantModal canAuthor onChanged={vi.fn()} />);
    expect(screen.queryByText(/<WatchItem Tag=/)).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: /WatchItem XML/ }));

    expect(screen.getByText(/<WatchItem Tag=/)).toBeTruthy();
  });

  it('Should_BlockAccept_When_TheUserCannotAuthor', () => {
    open({ proposal });
    render(<PipelineAssistantModal canAuthor={false} onChanged={vi.fn()} />);

    const accept = screen.getByRole('button', { name: 'Accept' }) as HTMLButtonElement;
    expect(accept.disabled).toBe(true);
    expect(accept.title).toContain('Administrator');
  });

  it('Should_CloseAndReloadAndRevalidate_When_AcceptAddsThePipelines', async () => {
    const onChanged = vi.fn();
    open({ proposal, accept: vi.fn().mockResolvedValue(true) });
    render(<PipelineAssistantModal canAuthor onChanged={onChanged} />);

    fireEvent.click(screen.getByRole('button', { name: 'Accept' }));

    await waitFor(() => expect(onChanged).toHaveBeenCalledTimes(1));
    expect(usePipelineAssistantStore.getState().open).toBe(false);
  });
});
