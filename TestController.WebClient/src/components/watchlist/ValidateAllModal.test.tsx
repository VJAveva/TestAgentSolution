import { describe, it, expect, beforeEach } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import ValidateAllModal from './ValidateAllModal';
import { useValidationStore, type ValidateAllDto } from '../../stores/validationStore';

const result: ValidateAllDto = {
  mode: 'Quick',
  summary: '3 pipelines - 1 ready - 1 warning - 1 blocked',
  exitCode: 2,
  elapsedSeconds: 0.1,
  startedUtc: '2026-12-02T00:00:00Z',
  notes: [],
  counts: { ok: 1, warn: 1, fail: 1 },
  pipelines: [
    {
      tag: 'SP2026-Blocked', status: 'Fail', parameterSource: 'SP2026-pipeline-config.json/Sanity', buildNote: '',
      problemSummary: '[_PatchDropLocation] unresolved', tokens: [{ token: '_VCloudPassword', value: '\u2022\u2022\u2022\u2022\u2022\u2022', sourceLayer: 'Global', usedBy: ['Revert'] }],
      problems: [{ severity: 'Fail', message: "[_PatchDropLocation] unresolved - used by 'Install patch'", steps: ['Install patch'] }],
    },
    { tag: 'SP2026-Warned', status: 'Warn', parameterSource: '(none)', buildNote: '', problemSummary: 'w', tokens: [], problems: [] },
    { tag: 'SP2026-Ready', status: 'Ok', parameterSource: '(none)', buildNote: '', problemSummary: '-', tokens: [], problems: [] },
  ],
  text: 'plain', markdown: '# md',
};

describe('ValidateAllModal', () => {
  beforeEach(() => {
    useValidationStore.setState({ open: true, result, loading: false, error: null, filter: 'All', fullMode: false });
  });

  it('Should_ListEveryPipeline_When_Open', () => {
    render(<ValidateAllModal />);

    expect(screen.getByText('SP2026-Blocked')).toBeTruthy();
    expect(screen.getByText('SP2026-Warned')).toBeTruthy();
    expect(screen.getByText('SP2026-Ready')).toBeTruthy();
    expect(screen.getByRole('status').textContent).toContain('1 blocked');
  });

  it('Should_ShowOnlyBlocked_When_FailChipIsChosen', () => {
    render(<ValidateAllModal />);

    fireEvent.click(screen.getByRole('button', { name: 'Show Fail pipelines' }));

    expect(screen.getByText('SP2026-Blocked')).toBeTruthy();
    expect(screen.queryByText('SP2026-Ready')).toBeNull();
  });

  it('Should_ShowProblemsAndMaskedTokens_When_RowIsExpanded', () => {
    render(<ValidateAllModal />);

    fireEvent.click(screen.getByText('SP2026-Blocked'));

    expect(screen.getByText(/used by 'Install patch'/)).toBeTruthy();
    expect(screen.getByText('[_VCloudPassword]')).toBeTruthy();
    expect(screen.getByText('\u2022\u2022\u2022\u2022\u2022\u2022')).toBeTruthy();
  });

  it('Should_RenderNothing_When_Closed', () => {
    useValidationStore.setState({ open: false });
    const { container } = render(<ValidateAllModal />);

    expect(container.innerHTML).toBe('');
  });
});
