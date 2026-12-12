import { describe, it, expect, beforeEach, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';

const apiFetch = vi.fn();
vi.mock('../../lib/api', () => ({
  apiFetch: (...args: unknown[]) => apiFetch(...args),
}));

import { PreflightButton, type PreflightReportDto } from './PreflightButton';

const report: PreflightReportDto = {
  target: 'SP2026-WARM Setup', canRun: false, hasErrors: true, hasWarnings: true,
  summary: '1 error, 1 warning', elapsedSeconds: 1.2, tokens: [], text: '',
  checks: [
    { group: 'Agents', name: 'jvkbak', status: 'Fail', detail: 'Registered but offline' },
    { group: 'Disk', name: 'Controller', status: 'Warn', detail: 'below the 15 GB minimum' },
  ],
};

/** The button inside a tree row: virtual rows are positioned with a transform, and the row selects on click. */
function renderInTreeRow(onRowClick = vi.fn()) {
  render(
    <div data-testid="row" style={{ transform: 'translateY(56px)' }} onClick={onRowClick}>
      <PreflightButton pipelineTag="SP2026-WARM Setup" />
    </div>,
  );
  return onRowClick;
}

beforeEach(() => {
  apiFetch.mockReset();
  apiFetch.mockResolvedValue(report);
});

describe('PreflightButton report', () => {
  it('Should_RenderTheReportOutsideTheTreeRow_When_ChecksFinish', async () => {
    renderInTreeRow();

    fireEvent.click(screen.getByRole('button', { name: 'Check only' }));
    const title = await screen.findByText(/Pre-flight/);

    // A transformed ancestor turns position:fixed into "fixed to the row", so the report must not live under it.
    expect(screen.getByTestId('row').contains(title)).toBe(false);
    expect(document.body.contains(title)).toBe(true);
  });

  it('Should_Close_When_TheBackdropIsClicked', async () => {
    renderInTreeRow();
    fireEvent.click(screen.getByRole('button', { name: 'Check only' }));
    const title = await screen.findByText(/Pre-flight/);

    fireEvent.click(title.closest('.fixed')!);

    expect(screen.queryByText(/Pre-flight/)).toBeNull();
  });

  it('Should_NotSelectTheRow_When_ClickingInsideTheReport', async () => {
    const onRowClick = renderInTreeRow();
    fireEvent.click(screen.getByRole('button', { name: 'Check only' }));

    fireEvent.click(await screen.findByText(/Registered but offline/));

    expect(onRowClick).not.toHaveBeenCalled();
    expect(screen.getByText(/Pre-flight/)).toBeTruthy();
  });
});
