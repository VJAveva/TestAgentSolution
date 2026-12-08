import { create } from 'zustand';
import { apiFetch, apiErrorMessage } from '../lib/api';

export interface AssistantQuestionDto { id: string; text: string; chips: string[] }
export interface AssistantPipelineDto { tag: string; summary: string; xml: string }
export interface AssistantProblemDto { level: 'FAIL' | 'WARN'; rule: string; pipeline: string; text: string; fix: string }

/** POST /api/pipeline-assistant/propose */
export interface AssistantProposalDto {
  proposalId: string | null;
  request: string;
  questions: AssistantQuestionDto[];
  confirmations: string[];
  notes: string[];
  pipelines: AssistantPipelineDto[];
  problems: AssistantProblemDto[];
  canApply: boolean;
  canUndo: boolean;
}

/** POST /api/pipeline-assistant/apply and /undo */
export interface AssistantActionDto { status: string; message: string; tags: string[]; canUndo: boolean }

export interface LearnedWordDto { phrase: string; slot: string; status: 'Learned' | 'Candidate' | 'Contradicted'; value: string | null; evidence: string }

/** GET /api/pipeline-assistant/admin */
export interface AssistantAdminDto {
  promoteAfter: number;
  words: LearnedWordDto[];
  metrics: {
    requests: number;
    accepts: number;
    pipelinesAdded: number;
    questionsPerPipeline: number | null;
    editsAfterProposal: number | null;
    firstRunPassRate: number | null;
    firstRunsKnown: number;
    medianRequestToAcceptedSeconds: number | null;
  };
}

interface PipelineAssistantState {
  open: boolean;
  request: string;
  answers: Record<string, string>;
  proposal: AssistantProposalDto | null;
  busy: boolean;
  message: string | null;
  error: string | null;
  canUndo: boolean;
  show: () => void;
  close: () => void;
  setRequest: (request: string) => void;
  propose: () => Promise<void>;
  answer: (questionId: string, chip: string) => Promise<void>;
  edit: () => void;
  /** Resolves true when the pipelines were added, so the caller can reload the tree and re-validate. */
  accept: () => Promise<boolean>;
  undo: () => Promise<boolean>;
  admin: AssistantAdminDto | null;
  adminMessage: string | null;
  adminError: string | null;
  loadAdmin: () => Promise<void>;
  forget: (phrase: string, slot: string) => Promise<void>;
}

/** The action endpoints answer 409/422/404 with the same body as 200; show its message, not the HTTP text. */
function actionError(e: unknown, fallback: string): string {
  const body = (e as { body?: { message?: string } } | null)?.body;
  return body?.message ?? apiErrorMessage(e, fallback);
}

async function post<T>(path: string, body?: unknown): Promise<T> {
  return apiFetch<T>(path, { method: 'POST', body: body === undefined ? undefined : JSON.stringify(body) });
}

export const usePipelineAssistantStore = create<PipelineAssistantState>((set, get) => ({
  open: false,
  request: '',
  answers: {},
  proposal: null,
  busy: false,
  message: null,
  error: null,
  canUndo: false,
  show: () => set({ open: true }),
  close: () => set({ open: false }),
  setRequest: (request) => set({ request }),
  propose: async () => {
    set({ answers: {} });
    await runPropose(set, get);
  },
  answer: async (questionId, chip) => {
    set({ answers: { ...get().answers, [questionId]: chip } });
    await runPropose(set, get);
  },
  edit: () => set({ proposal: null, message: null, error: null }),
  accept: async () => {
    const id = get().proposal?.proposalId;
    if (!id) return false;
    set({ busy: true, error: null, message: null });
    try {
      const result = await post<AssistantActionDto>('/api/pipeline-assistant/apply', { proposalId: id });
      const applied = result.status === 'Applied';
      set({ busy: false, message: result.message, canUndo: result.canUndo, proposal: applied ? null : get().proposal });
      return applied;
    } catch (e) {
      set({ busy: false, error: actionError(e, 'Accept failed') });
      return false;
    }
  },
  undo: async () => {
    set({ busy: true, error: null, message: null });
    try {
      const result = await post<AssistantActionDto>('/api/pipeline-assistant/undo');
      set({ busy: false, message: result.message, canUndo: result.canUndo });
      return true;
    } catch (e) {
      set({ busy: false, error: actionError(e, 'Undo failed') });
      return false;
    }
  },
  admin: null,
  adminMessage: null,
  adminError: null,
  loadAdmin: async () => {
    try {
      set({ admin: await apiFetch<AssistantAdminDto>('/api/pipeline-assistant/admin'), adminError: null });
    } catch (e) {
      set({ adminError: apiErrorMessage(e, 'Could not load the Pipeline Assistant') });
    }
  },
  forget: async (phrase, slot) => {
    try {
      const result = await post<{ status: string; message: string }>('/api/pipeline-assistant/admin/forget', { phrase, slot });
      set({ adminMessage: result.message, adminError: null });
    } catch (e) {
      set({ adminError: actionError(e, 'Revert failed') });
    }
    await get().loadAdmin();
  },
}));

async function runPropose(
  set: (s: Partial<PipelineAssistantState>) => void,
  get: () => PipelineAssistantState,
): Promise<void> {
  const { request, answers } = get();
  if (!request.trim()) return;
  set({ busy: true, error: null, message: null, proposal: null });
  try {
    const proposal = await post<AssistantProposalDto>('/api/pipeline-assistant/propose', {
      request: request.trim(),
      answers: Object.keys(answers).length ? answers : undefined,
    });
    set({ busy: false, proposal, canUndo: proposal.canUndo });
  } catch (e) {
    set({ busy: false, error: apiErrorMessage(e, 'The assistant could not read the request') });
  }
}
