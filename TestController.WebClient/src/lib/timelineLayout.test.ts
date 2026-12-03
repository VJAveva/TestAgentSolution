import { describe, it, expect } from 'vitest';
import {
  geometry, headerTexts, MIN_BAR_WIDTH, ms, overBadge, rowText, stepZoom, tickStepMinutes, ticks, NO_BAR, type Scale,
} from './timelineLayout';
import type { RunTimeline, TimelineBar, TimelineRow } from '../types/timeline';

const S = Date.parse('2026-12-03T23:02:10Z');
const at = (sec: number) => new Date(S + sec * 1000).toISOString();
const onePx: Scale = { startMs: S, endMs: S + 3600_000, pxPerSec: 1 };

function bar(kind: TimelineBar['kind'], startSec: number | null, endSec: number | null, extra: Partial<TimelineBar> = {}): TimelineBar {
  return {
    id: 'n1#1', nodeId: 'n1', occurrence: 1, agent: 'warmgr', step: 'Execute RDI', groupPath: '', kind,
    startUtc: startSec === null ? null : at(startSec), endUtc: endSec === null ? null : at(endSec),
    expectedSeconds: null, sampleCount: 0, estimateSource: 'None', endIsLowerBound: false, timeoutSeconds: 0,
    exitCode: null, reason: null, isReboot: false, rebootSentUtc: null, backOnlineUtc: null, lastOutputUtc: null, ...extra,
  };
}

describe('timelineLayout geometry', () => {
  it('Should_SplitElapsedAndExpectedRemaining_When_RunningUnderItsEstimate', () => {
    const g = geometry(bar('Running', 100, null, { expectedSeconds: 600 }), onePx, S + 400_000);
    expect([g.x, g.mainWidth, g.remainX, g.remainWidth, g.overWidth, g.width]).toEqual([100, 300, 300, 300, 0, 600]);
  });

  it('Should_ShowTheTimeOverTheEstimate_When_RunningPastIt', () => {
    const g = geometry(bar('Running', 100, null, { expectedSeconds: 600 }), onePx, S + 900_000);
    expect([g.mainWidth, g.overX, g.overWidth, g.remainWidth, g.width]).toEqual([600, 600, 200, 0, 800]);
  });

  it('Should_KeepTheMinimumWidth_When_AStepIsTooShortToSee', () => {
    const g = geometry(bar('Done', 0, 1), { ...onePx, pxPerSec: 0.1 }, S + 3600_000);
    expect([g.mainWidth, g.width]).toEqual([MIN_BAR_WIDTH, MIN_BAR_WIDTH]);
  });

  it('Should_DrawNothing_When_TheStepWasSkipped', () => {
    expect(geometry(bar('Skipped', 0, 0), onePx, S)).toEqual(NO_BAR);
  });

  it('Should_MarkTheRebootWindow_When_TheAgentIsRebooting', () => {
    const g = geometry(bar('Running', 0, null, { expectedSeconds: 900, isReboot: true, rebootSentUtc: at(60) }), onePx, S + 300_000);
    expect([g.rebootX, g.rebootWidth]).toEqual([60, 240]);
  });
});

describe('timelineLayout axis', () => {
  it.each([[900, 900, 5], [4 * 3600, 900, 30], [60, 1200, 1]])(
    'Should_KeepLabelsAtLeast80PxApart_When_Zoomed (%s s in %s px -> %s min)', (visible, px, expected) => {
      expect(tickStepMinutes(px / visible)).toBe(expected);
    });

  it('Should_MoveOneZoomStepAndStopAtTheEnds_When_CtrlWheelIsUsed', () => {
    expect(stepZoom('fit', -1)).toBe('4h');
    expect(stepZoom('15m', -1)).toBe('15m');
    expect(stepZoom('1h', 3)).toBe('4h');
    expect(stepZoom('fit', 1)).toBe('fit');
  });

  it('Should_LandOnWholeSteps_When_TheWindowStartsMidStep', () => {
    const t = ticks({ startMs: S, endMs: S + 20 * 60_000, pxPerSec: 1 }, 0);
    expect(t.map(x => x.label)).toEqual(['23:05', '23:10', '23:15', '23:20']);
    expect(t[0].x).toBe(170);
  });

  it('Should_ReadAZonelessTimeAsUtc_When_TheServerOmitsTheSuffix', () => {
    expect(ms('2026-12-03T23:02:10')).toBe(S);
  });
});

describe('timelineLayout texts', () => {
  it('Should_DescribeTheRunningStep_When_TheAgentIsBusy', () => {
    const b = bar('Running', 0, null, { expectedSeconds: 24 * 60 });
    const row: TimelineRow = { agent: 'warmgr', isController: false, inRun: true, state: 'Running', focusBarId: b.id };
    expect(rowText(row, b, S + 8 * 60_000, true, 0)).toBe('Execute RDI · 8m of ~24m · ~16m left');
    expect(rowText(row, b, S + 28 * 60_000, true, 0)).toBe('Execute RDI · 28m of ~24m · 4m over');
    expect(rowText(row, b, S + 8 * 60_000, false, 0)).toBe('Execute RDI · 8m · estimate unavailable');
  });

  it('Should_NameTheNextStep_When_TheAgentIsWaiting', () => {
    const row: TimelineRow = { agent: 'Controller', isController: true, inRun: true, state: 'Waiting', focusBarId: 'n1#1' };
    expect(rowText(row, bar('Waiting', 44 * 60, 45 * 60, { step: 'Sending Email', expectedSeconds: 30 }), S, true, 0))
      .toBe('Idle · next: Sending Email ~23:46');
    expect(rowText(row, bar('Waiting', 44 * 60, 44 * 60, { step: 'Sending Email' }), S, true, 0))
      .toBe('Idle · next: Sending Email ≥ 23:46');
  });

  it('Should_ShowTheExitCode_When_TheLastStepFailed', () => {
    const row: TimelineRow = { agent: 'warmhist', isController: false, inRun: true, state: 'Failed', focusBarId: 'n1#1' };
    expect(rowText(row, bar('Failed', 0, 900, { step: 'Install build', exitCode: 1603 }), S, true, 0))
      .toBe('Install build failed (exit 1603)');
  });

  const model = (running: boolean, extra: Partial<RunTimeline['header']> = {}, available = true): RunTimeline => ({
    header: {
      sessionId: 's1', pipeline: 'WARM', status: running ? 'Running' : 'Succeeded', isRunning: running, build: 'Build 42',
      startedUtc: at(0), finishedUtc: running ? null : at(3600), expectedFinishUtc: at(65 * 60), finishIsLowerBound: false,
      stepsWithoutEstimate: 0, stepsDone: 3, stepsTotal: 8, failed: 1, progressPercent: 40,
      split: { done: 30, failed: 10, running: 20, waiting: 40 }, ...extra,
    },
    rows: [], bars: [], estimatesAvailable: available, generatedUtc: at(0),
  });

  it('Should_ShowALowerBound_When_StepsHaveNoEstimate', () => {
    const h = headerTexts(model(true, { finishIsLowerBound: true, stepsWithoutEstimate: 2 }), S + 600_000, 0);
    expect([h.elapsed, h.finish, h.finishNote, h.remaining]).toEqual(['10:00', '≥ 00:07', '2 steps without estimate', '≥ ~55m']);
  });

  it('Should_SayEstimateUnavailable_When_TheHostHasNoHistory', () => {
    const h = headerTexts(model(true, {}, false), S + 600_000, 0);
    expect([h.remaining, h.finish, h.finishNote]).toEqual(['—', '—', 'estimate unavailable']);
  });

  it('Should_ShowTheActualFinish_When_TheRunIsOver', () => {
    const h = headerTexts(model(false), S + 5 * 3600_000, 0);
    expect([h.elapsed, h.remaining, h.finish, h.finishNote]).toEqual(['1:00:00', '—', '00:02', 'finished']);
  });

  it('Should_ShowTheOverrun_When_AFinishedStepTookLongerThanExpected', () => {
    expect(overBadge(bar('Done', 0, 32 * 60, { expectedSeconds: 24 * 60 }))).toBe('+8m');
    expect(overBadge(bar('Done', 0, 20 * 60, { expectedSeconds: 24 * 60 }))).toBe('');
    expect(overBadge(bar('Running', 0, 32 * 60, { expectedSeconds: 24 * 60 }))).toBe('');
  });
});
