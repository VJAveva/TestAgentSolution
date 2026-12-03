import { create } from 'zustand';
import { apiFetch, apiErrorMessage } from '../lib/api';
import type { Zoom } from '../lib/timelineLayout';
import type { RunTimeline, TimelineRunSummary } from '../types/timeline';

/** Progress events arrive in bursts; re-read the model at most this often. */
export const RELOAD_THROTTLE_MS = 250;

interface RunTimelineState {
  runs: TimelineRunSummary[];
  selectedId: string | null;
  /** Set when the user picks a run, so a new run starting does not take the view away. */
  userPicked: boolean;
  model: RunTimeline | null;
  loading: boolean;
  error: string | null;
  zoom: Zoom;
  followNow: boolean;
  onlyAgentsInRun: boolean;
  loadRuns: () => Promise<void>;
  loadModel: () => Promise<void>;
  select: (sessionId: string) => Promise<void>;
  /** A SignalR event about a run: refresh the picker on start/end, the model when it is the run on screen. */
  onRunChanged: (sessionId: string | undefined, listChanged: boolean) => void;
  setZoom: (zoom: Zoom) => void;
  setFollowNow: (on: boolean) => void;
  setOnlyAgentsInRun: (on: boolean) => void;
}

let modelVersion = 0;
let pending: { list: boolean; model: boolean } | null = null;

export const useRunTimelineStore = create<RunTimelineState>((set, get) => ({
  runs: [],
  selectedId: null,
  userPicked: false,
  model: null,
  loading: false,
  error: null,
  zoom: 'fit',
  followNow: true,
  onlyAgentsInRun: true,

  loadRuns: async () => {
    try {
      const runs = await apiFetch<TimelineRunSummary[]>('/api/execution/timeline/runs');
      const { selectedId, userPicked } = get();
      const keep = runs.find(r => r.sessionId === selectedId);
      // Default: the newest running run, else the newest finished one. A run the user picked stays picked.
      const next = userPicked && keep ? keep : runs.find(r => r.isRunning) ?? keep ?? runs[0];
      set({ runs, selectedId: next?.sessionId ?? null, error: null });
    } catch (e) {
      set({ error: apiErrorMessage(e, 'Could not load the run list') });
      return;
    }
    await get().loadModel();
  },

  loadModel: async () => {
    const id = get().selectedId;
    const version = ++modelVersion;
    if (!id) { set({ model: null, loading: false }); return; }
    set({ loading: true });
    try {
      const model = await apiFetch<RunTimeline>(`/api/execution/sessions/${encodeURIComponent(id)}/timeline`);
      // A newer request started while this one was in flight: let it win.
      if (version === modelVersion) set({ model, loading: false, error: null });
    } catch (e) {
      if (version === modelVersion) set({ loading: false, error: apiErrorMessage(e, 'Could not load the timeline') });
    }
  },

  select: async (sessionId) => {
    set({ selectedId: sessionId, userPicked: true });
    await get().loadModel();
  },

  onRunChanged: (sessionId, listChanged) => {
    if (!listChanged && sessionId !== get().selectedId) return;
    const first = pending === null;
    pending = { list: (pending?.list ?? false) || listChanged, model: true };
    if (!first) return;
    setTimeout(() => {
      const what = pending;
      pending = null;
      if (what?.list) void get().loadRuns();
      else void get().loadModel();
    }, RELOAD_THROTTLE_MS);
  },

  setZoom: (zoom) => set({ zoom }),
  setFollowNow: (followNow) => set({ followNow }),
  setOnlyAgentsInRun: (onlyAgentsInRun) => set({ onlyAgentsInRun }),
}));

/** Test hook: forget throttling state between tests. */
export function resetRunTimelineThrottle(): void {
  pending = null;
}
