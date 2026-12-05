// GET /api/execution/sessions/{id}/failure-analysis (RunFailureAnalysis.cs).

export type ConsequenceLink = 'SameAgent' | 'WaitsOn' | 'After';

export interface FailedStep {
  id: string;
  step: string;
  agent: string;
  groupPath: string;
  startedUtc: string | null;
  durationSeconds: number | null;
  expectedSeconds: number | null;
  exitCode: number | null;
  errorLines: string[];
  label: string;
  /** Plain one-line reason; absent on runs analysed before it existed. */
  reason?: string;
  nextAction?: string;
  summaryPath?: string | null;
  isWarning?: boolean;
}

export interface Consequence {
  id: string;
  step: string;
  agent: string;
  kind: 'Failed' | 'NotRun' | string;
  link: ConsequenceLink;
}

export interface RootCause {
  step: FailedStep;
  consequences: Consequence[];
  failedCount: number;
  notRunCount: number;
}

export interface RunFailureAnalysis {
  sessionId: string;
  pipeline: string;
  status: string;
  verdict: string;
  rootCauses: RootCause[];
  timeLostSeconds: number | null;
  laterFailures: number;
  notRun: number;
  generatedUtc: string;
}

export interface RunFailureReport {
  hasFailures: boolean;
  analysis: RunFailureAnalysis | null;
}
