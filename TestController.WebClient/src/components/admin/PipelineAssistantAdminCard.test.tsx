import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';

const { apiFetch } = vi.hoisted(() => ({ apiFetch: vi.fn() }));
vi.mock('../../lib/api', () => ({
  apiFetch: (...a: unknown[]) => apiFetch(...a),
  apiErrorMessage: (_e: unknown, fallback: string) => fallback,
}));

import PipelineAssistantAdminCard, { formatDuration } from './PipelineAssistantAdminCard';
import { usePipelineAssistantStore, type AssistantAdminDto } from '../../stores/pipelineAssistantStore';

const admin: AssistantAdminDto = {
  promoteAfter: 3,
  words: [
    { phrase: 'big box', slot: 'pool', status: 'Learned', value: 'Sanity', evidence: 'Sanity x3 (2026-12-01 to 2026-12-07)' },
    { phrase: 'smallish', slot: 'pool', status: 'Contradicted', value: null, evidence: 'Sanity x2 (2026-12-02), Warm x1 (2026-12-03)' },
  ],
  metrics: {
    requests: 10, accepts: 4, pipelinesAdded: 5, questionsPerPipeline: 0.4, editsAfterProposal: 0.25,
    firstRunPassRate: 0.75, firstRunsKnown: 4, medianRequestToAcceptedSeconds: 130,
  },
};

describe('PipelineAssistantAdminCard', () => {
  beforeEach(() => {
    apiFetch.mockReset();
    apiFetch.mockImplementation((url: string) =>
      Promise.resolve(url.endsWith('/forget') ? { status: 'Undone', message: 'Forgot "big box" (pool): 3 answer(s) removed.' } : admin));
    usePipelineAssistantStore.setState({ admin: null, adminMessage: null, adminError: null });
  });

  it('Should_ShowTheMetricsAndEvidence_When_Loaded', async () => {
    render(<PipelineAssistantAdminCard canRevert />);

    await screen.findByText('big box');
    const card = screen.getByRole('region', { name: 'Pipeline Assistant' }).textContent;
    expect(card).toContain('0.4');
    expect(card).toContain('75% (4 of 5 added pipelines have run)');
    expect(card).toContain('2 min 10 s');
    expect(card).toContain('Sanity x2 (2026-12-02), Warm x1 (2026-12-03)');
  });

  it('Should_PostForgetAndReload_When_RevertIsClicked', async () => {
    render(<PipelineAssistantAdminCard canRevert />);

    fireEvent.click(await screen.findByRole('button', { name: 'Revert big box' }));

    await waitFor(() => expect(apiFetch).toHaveBeenCalledWith('/api/pipeline-assistant/admin/forget',
      expect.objectContaining({ method: 'POST', body: JSON.stringify({ phrase: 'big box', slot: 'pool' }) })));
    await waitFor(() => expect(apiFetch.mock.calls.filter(([u]) => u === '/api/pipeline-assistant/admin')).toHaveLength(2));
    expect(screen.getByRole('status').textContent).toContain('Forgot "big box"');
  });

  it('Should_DisableRevert_When_TheUserCannotAuthor', async () => {
    render(<PipelineAssistantAdminCard canRevert={false} />);

    expect((await screen.findByRole('button', { name: 'Revert big box' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('Should_FormatDurations_When_Shown', () => {
    expect(formatDuration(null)).toBe('-');
    expect(formatDuration(45)).toBe('45 s');
    expect(formatDuration(3725)).toBe('1 h 2 min');
  });
});
