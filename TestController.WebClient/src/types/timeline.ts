// GET /api/execution/sessions/{id}/timeline and /api/execution/timeline/runs (RunTimeline.cs). Enums arrive as text.

export type StepState = 'Waiting' | 'Running' | 'Done' | 'Failed' | 'Skipped' | 'NotRun';
export type RowState = 'Idle' | 'Waiting' | 'Running' | 'Done' | 'Failed';
export type EstimateSource = 'SameAgent' | 'AnyAgent' | 'RebootMedian' | 'None' | 'Unavailable';

export interface ProgressSplit { done: number; failed: number; running: number; waiting: number }

export interface TimelineHeader {
  sessionId: string;
  pipeline: string;
  status: string;
  isRunning: boolean;
  build: string;
  startedUtc: string;
  finishedUtc: string | null;
  expectedFinishUtc: string;
  finishIsLowerBound: boolean;
  stepsWithoutEstimate: number;
  stepsDone: number;
  stepsTotal: number;
  failed: number;
  progressPercent: number;
  split: ProgressSplit;
}

export interface TimelineRow {
  agent: string;
  isController: boolean;
  inRun: boolean;
  state: RowState;
  focusBarId: string | null;
}

export interface TimelineBar {
  id: string;
  nodeId: string;
  occurrence: number;
  agent: string;
  step: string;
  groupPath: string;
  kind: StepState;
  startUtc: string | null;
  endUtc: string | null;
  expectedSeconds: number | null;
  sampleCount: number;
  estimateSource: EstimateSource;
  endIsLowerBound: boolean;
  timeoutSeconds: number;
  exitCode: number | null;
  reason: string | null;
  isReboot: boolean;
  rebootSentUtc: string | null;
  backOnlineUtc: string | null;
  lastOutputUtc: string | null;
}

export interface RunTimeline {
  header: TimelineHeader;
  rows: TimelineRow[];
  bars: TimelineBar[];
  estimatesAvailable: boolean;
  generatedUtc: string;
}

export interface TimelineRunSummary {
  sessionId: string;
  pipeline: string;
  startedUtc: string;
  status: string;
  isRunning: boolean;
  durationSeconds: number;
}
