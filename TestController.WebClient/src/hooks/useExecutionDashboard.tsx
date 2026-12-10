import React, {
  createContext, useContext, useReducer, useState,
  useCallback, useEffect, useMemo, useRef, type ReactNode, type Dispatch
} from 'react';
import { useConnectionStore, type SignalRStatus } from '../stores/connectionStore';
import { joinSession } from './useSignalR';
import { apiFetch } from '../lib/api';
import { logCatch } from '../lib/logger';
import type {
  SessionSummary, ActionExecution,
  DashboardLogEntry, ActionStatus, SessionStatus
} from '../types/execution';

// ── State shape ──
interface ExecutionDashboardState {
  sessions: Map<string, SessionSummary>;
  logs: DashboardLogEntry[];
  selectedSessionId: string | null;
  selectedAgentName: string | null;
  maxLogs: number;
  /** Finished sessions hidden by "Clear finished". View-only; History is untouched. */
  dismissed: Set<string>;
  demoOn: boolean;
}

const initialState: ExecutionDashboardState = {
  sessions: new Map(),
  logs: [],
  selectedSessionId: null,
  selectedAgentName: null,
  maxLogs: 10000,
  dismissed: new Set(),
  demoOn: false,
};

// ── Actions ──
type Action =
  | { type: 'SET_SESSIONS'; sessions: SessionSummary[] }
  | { type: 'SET_DEMO'; on: boolean; sessions?: SessionSummary[] }
  | { type: 'CLEAR_FINISHED' }
  | { type: 'MERGE_LOGS'; logs: DashboardLogEntry[] }
  | { type: 'EXECUTION_STARTED'; data: any }
  | { type: 'EXECUTION_COMPLETED'; data: any }
  | { type: 'ACTION_PROGRESS'; data: any }
  | { type: 'AGENT_OUTPUT'; data: any }
  | { type: 'AGENT_OUTPUT_BATCH'; batch: any[] }
  | { type: 'LOG_ENTRY'; data: DashboardLogEntry }
  | { type: 'SELECT_SESSION'; sessionId: string | null }
  | { type: 'SELECT_AGENT'; agentName: string | null }
  | { type: 'CLEAR_LOGS' };

export function reducer(state: ExecutionDashboardState, action: Action): ExecutionDashboardState {
  switch (action.type) {
    case 'SET_SESSIONS': {
      const map = new Map<string, SessionSummary>();

      // Demo cards survive a poll. Rebuilding the map from the server payload alone deleted
      // them every few seconds.
      for (const [id, s] of state.sessions) {
        if (s.isDemo) map.set(id, s);
      }

      for (const s of action.sessions) {
        // A running pipeline is always shown, even if it was cleared earlier.
        if (state.dismissed.has(s.sessionId) && s.status !== 'Running') continue;

        const session = { ...s, agents: s.agents || [] };

        // Recompute progress from agent-level data when agents are present,
        // because the top-level totalActions from the WPF controller may be
        // incorrect (SnapshotNodes.Count only counts top-level nodes).
        if (session.agents.length > 0) {
          const agentTotal = session.agents
            .reduce((sum: number, a: any) => sum + (a.totalCount ?? 0), 0);
          const agentCompleted = session.agents
            .reduce((sum: number, a: any) => sum + (a.completedCount ?? 0), 0);
          if (agentTotal > 0) {
            session.totalActions = agentTotal;
            session.completedActions = agentCompleted;
            session.progressPercent = Math.round(agentCompleted / agentTotal * 100);
          }
        }

        map.set(session.sessionId, session);
      }
      return { ...state, sessions: map };
    }

    case 'SET_DEMO': {
      const map = new Map(state.sessions);
      for (const [id, s] of state.sessions) {
        if (s.isDemo) map.delete(id);
      }
      if (action.on) {
        for (const s of action.sessions || []) {
          map.set(s.sessionId, { ...s, isDemo: true, agents: s.agents || [] });
        }
      }
      return { ...state, sessions: map, demoOn: action.on };
    }

    case 'CLEAR_FINISHED': {
      const map = new Map<string, SessionSummary>();
      const dismissed = new Set(state.dismissed);
      for (const [id, s] of state.sessions) {
        if (s.status === 'Running' || s.status === 'Queued') { map.set(id, s); continue; }
        if (!s.isDemo) dismissed.add(id);
      }
      const stillShown = state.selectedSessionId !== null && map.has(state.selectedSessionId);
      return {
        ...state,
        sessions: map,
        dismissed,
        selectedSessionId: stillShown ? state.selectedSessionId : null,
      };
    }

    case 'MERGE_LOGS': {
      // Merge polled logs, avoiding duplicates by timestamp+message
      const existing = new Set(state.logs.map(
        (l: DashboardLogEntry) => `${l.timestamp}|${l.message}`));
      const newEntries = action.logs.filter(
        (l: DashboardLogEntry) => !existing.has(`${l.timestamp}|${l.message}`));
      if (newEntries.length === 0) return state;
      let logs = [...state.logs, ...newEntries];
      if (logs.length > state.maxLogs) {
        logs = logs.slice(-state.maxLogs);
      }
      return { ...state, logs };
    }

    case 'EXECUTION_STARTED': {
      const d = action.data;

      // Build agent rows from pendingActions (all actions in the pipeline scope)
      const agentMap = new Map<string, ActionExecution[]>();
      if (Array.isArray(d.pendingActions)) {
        for (const pa of d.pendingActions) {
          const name = pa.agentName || 'Controller';
          if (!agentMap.has(name)) agentMap.set(name, []);
          agentMap.get(name)!.push({
            tag: pa.tag || '',
            actionType: pa.actionType || '',
            agentName: name,
            command: pa.command || '',
            status: 'Pending' as ActionStatus,
          });
        }
      }

      const agents = Array.from(agentMap.entries()).map(([name, actions]) => ({
        agentName: name,
        status: 'Idle' as const,
        actions,
        completedCount: 0,
        totalCount: actions.length,
        progressPercent: 0,
      }));

      const session: SessionSummary = {
        sessionId: d.sessionId,
        watchItemTag: d.watchItemTag || '',
        userId: d.userId || '',
        owner: d.owner
          ? { userId: d.owner.userId || '', displayName: d.owner.displayName || '', role: d.owner.role || '' }
          : undefined,
        source: d.source || 'WebClient',
        status: 'Running',
        startedUtc: d.startTime || new Date().toISOString(),
        elapsed: '00:00',
        agents: agents.length > 0 ? agents : (d.agents || []),
        totalActions: agents.length > 0
          ? agents.reduce((sum, a) => sum + a.totalCount, 0)
          : (d.totalActions || 0),
        completedActions: 0,
        passedActions: 0,
        failedActions: 0,
        progressPercent: 0,
        lockedAgents: d.lockedAgents || [],
        buildNumber: d.buildNumber,
      };
      const next = new Map(state.sessions);
      next.set(session.sessionId, session);
      return { ...state, sessions: next };
    }

    case 'EXECUTION_COMPLETED': {
      const d = action.data;
      const next = new Map(state.sessions);
      const existing = next.get(d.sessionId);
      if (existing) {
        next.set(d.sessionId, {
          ...existing,
          status: d.state as SessionStatus,
          owner: d.owner
            ? { userId: d.owner.userId || '', displayName: d.owner.displayName || '', role: d.owner.role || '' }
            : existing.owner,
          passedActions: d.passed > 0 ? d.passed : existing.passedActions,
          failedActions: d.failed > 0 ? d.failed : existing.failedActions,
          elapsed: d.totalDuration ?? existing.elapsed,
          progressPercent: 100,
        });
      }
      return { ...state, sessions: next };
    }

    case 'ACTION_PROGRESS': {
      const d = action.data;
      const next = new Map(state.sessions);

      // Find which session this belongs to
      let targetSession: SessionSummary | undefined;
      if (d.sessionId) {
        targetSession = next.get(d.sessionId);
      }
      if (!targetSession) {
        for (const s of next.values()) {
          if (s.status === 'Running' &&
              s.agents.some(a => a.agentName === d.agentName)) {
            targetSession = s;
            break;
          }
        }
      }

      if (targetSession) {
        const session = { ...targetSession };

        // Find or create agent
        let agentIdx = session.agents
          .findIndex(a => a.agentName === d.agentName);

        if (agentIdx < 0 && d.agentName) {
          session.agents = [...session.agents, {
            agentName: d.agentName,
            status: 'Executing',
            actions: [],
            completedCount: 0,
            totalCount: 0,
            progressPercent: 0,
          }];
          agentIdx = session.agents.length - 1;
        }

        if (agentIdx >= 0) {
          const agent = { ...session.agents[agentIdx] };

          // Find or create action
          const actionIdx = agent.actions
            .findIndex(a => a.tag === d.nodeTag || a.tag === d.actionTag);

          const actionStatus = d.status as ActionStatus;

          if (actionIdx < 0 && (d.nodeTag || d.actionTag)) {
            agent.actions = [...agent.actions, {
              tag: d.nodeTag || d.actionTag || '',
              actionType: d.actionType || '',
              agentName: d.agentName || '',
              command: d.command || '',
              status: actionStatus,
              exitCode: d.exitCode,
              errorMessage: d.errorMessage,
              duration: d.duration,
            }];
          } else if (actionIdx >= 0) {
            // Never downgrade a terminal status (matches WPF AgentRowVM logic)
            const currentStatus = agent.actions[actionIdx].status;
            const isTerminal = currentStatus === 'Success' || currentStatus === 'Failed' || currentStatus === 'Skipped'
              || currentStatus === 'Warning';
            const isDemotion = actionStatus === 'Running' || actionStatus === 'Pending';
            if (!(isTerminal && isDemotion)) {
              agent.actions = [...agent.actions];
              agent.actions[actionIdx] = {
                ...agent.actions[actionIdx],
                status: actionStatus,
                exitCode: d.exitCode,
                errorMessage: d.errorMessage,
                duration: d.duration,
              };
            }
          }

          // Update agent counters
          agent.completedCount = agent.actions
            .filter(a => a.status === 'Success' || a.status === 'Failed' || a.status === 'Warning').length;
          agent.totalCount = Math.max(agent.totalCount, agent.actions.length);
          agent.progressPercent = agent.totalCount > 0
            ? Math.round(agent.completedCount / agent.totalCount * 100)
            : 0;

          // Update agent status
          if (agent.actions.some(a => a.status === 'Failed')) {
            agent.status = 'Failed';
          } else if (agent.actions.some(a => a.status === 'Running')) {
            agent.status = 'Executing';
          } else if (agent.completedCount === agent.totalCount && agent.totalCount > 0) {
            agent.status = 'Success';
          }

          agent.currentAction = agent.actions
            .find(a => a.status === 'Running')?.command;

          session.agents = [...session.agents];
          session.agents[agentIdx] = agent;
        }

        // Update session counters
        session.completedActions = session.agents
          .reduce((sum, a) => sum + a.completedCount, 0);
        session.passedActions = session.agents
          .reduce((sum, a) =>
            sum + a.actions.filter(act => act.status === 'Success' || act.status === 'Warning').length, 0);
        session.failedActions = session.agents
          .reduce((sum, a) =>
            sum + a.actions.filter(act => act.status === 'Failed').length, 0);
        session.totalActions = Math.max(
          session.totalActions,
          session.agents.reduce((sum, a) => sum + a.totalCount, 0));
        session.progressPercent = session.totalActions > 0
          ? Math.round(session.completedActions / session.totalActions * 100)
          : 0;

        next.set(session.sessionId, session);
      }

      return { ...state, sessions: next };
    }

    case 'LOG_ENTRY':
    case 'AGENT_OUTPUT':
    case 'AGENT_OUTPUT_BATCH': {
      const toOutputEntry = (d: any): DashboardLogEntry => ({
        timestamp: d.timestamp || new Date().toLocaleTimeString(),
        sessionId: d.sessionId || '',
        agentName: d.agentName || '',
        category: d.kind || 'output',
        message: d.line || d.message || '',
        severity: d.kind === 'stderr' || d.severity === 'Error' ? 'Error' : 'Info',
      });

      const entries: DashboardLogEntry[] =
        action.type === 'LOG_ENTRY' ? [action.data]
        : action.type === 'AGENT_OUTPUT' ? [toOutputEntry(action.data)]
        : action.batch.map(toOutputEntry);

      if (entries.length === 0) return state;

      let logs = state.logs.concat(entries);
      if (logs.length > state.maxLogs) {
        logs = logs.slice(-state.maxLogs);
      }
      return { ...state, logs };
    }

    case 'SELECT_SESSION':
      return { ...state, selectedSessionId: action.sessionId };

    case 'SELECT_AGENT':
      return { ...state, selectedAgentName: action.agentName };

    case 'CLEAR_LOGS':
      return { ...state, logs: [] };

    default:
      return state;
  }
}

// ── Context ──
interface ExecutionDashboardContextValue {
  state: ExecutionDashboardState;
  dispatch: Dispatch<Action>;
  activeSessions: SessionSummary[];
  completedSessions: SessionSummary[];
  filteredLogs: DashboardLogEntry[];
  fetchError: string | null;
  selectSession: (id: string | null) => void;
  selectAgent: (name: string | null) => void;
  reload: () => Promise<unknown>;
}

const ExecutionDashboardContext = createContext<ExecutionDashboardContextValue>(
  null as any);

export function useExecutionDashboard() {
  return useContext(ExecutionDashboardContext);
}

// The proxy-merge route exists only on the standalone WebApi; the WPF-embedded
// host serves the plain one. Which host we are talking to is discovered at runtime.
const PROXY_SESSIONS_PATH = '/api/execution/proxy/dashboard-sessions';
const LOCAL_SESSIONS_PATH = '/api/execution/dashboard-sessions';

// ── Provider ──
export function ExecutionDashboardProvider({ children }: { children: ReactNode }) {
  const [state, dispatch] = useReducer(reducer, initialState);
  const [fetchError, setFetchError] = useState<string | null>(null);
  const connection = useConnectionStore((s: { connection: any }) => s.connection);

  // Fetch sessions from the proxy-merge endpoint so the dashboard shows runs
  // triggered from ANY client — the WPF controller's own sessions (relayed via
  // ControllerProxyService) are merged with this WebApi's local sessions. The
  // plain /dashboard-sessions endpoint only returns this host's local sessions,
  // so WPF-origin runs never appeared via polling. Falls back to local data when
  // no controller proxy is configured.
  const sessionsPathRef = useRef(PROXY_SESSIONS_PATH);

  const fetchProxySessions = useCallback(async () => {
    const load = (path: string) =>
      apiFetch<{ active: SessionSummary[]; history: SessionSummary[] }>(path);

    try {
      let data: { active: SessionSummary[]; history: SessionSummary[] };
      try {
        data = await load(sessionsPathRef.current);
      } catch (err: any) {
        // Against the WPF-embedded host the proxy route does not exist. Latch onto
        // the local route so the next poll does not repeat the 404 every interval.
        if (err?.status !== 404 || sessionsPathRef.current === LOCAL_SESSIONS_PATH) throw err;
        sessionsPathRef.current = LOCAL_SESSIONS_PATH;
        data = await load(LOCAL_SESSIONS_PATH);
      }

      setFetchError(null);
      const all = [
        ...(data.active || []),
        ...(data.history || []).slice(0, 20),
      ];
      dispatch({ type: 'SET_SESSIONS', sessions: all });

      // Join SignalR groups for active sessions
      for (const s of data.active || []) {
        joinSession(connection, s.sessionId);
      }
      return data;
    } catch (err: any) {
      setFetchError(err?.detail || err?.error || 'Failed to load sessions');
      throw err;
    }
  }, [connection]);

  // Load existing sessions on mount
  useEffect(() => {
    fetchProxySessions().catch(logCatch('useExecutionDashboard', 'fetchSessions'));
  }, [fetchProxySessions]);

  // Poll the proxy endpoint so that sessions triggered from the WPF
  // controller (whose SignalR events don't flow to this WebApi hub) still
  // appear and update in real-time.
  // Track active state so the interval can speed up (3s) or slow down (8s).
  const [hasActive, setHasActive] = useState(false);
  useEffect(() => {
    const interval = hasActive ? 3000 : 8000;
    const id = setInterval(() => {
      fetchProxySessions().catch(() => {/* swallow – proxy may be down */});
    }, interval);
    return () => clearInterval(id);
  }, [fetchProxySessions, hasActive]);

  // Poll logs from WPF controller for active sessions.
  // The shared ExecutionController exposes /api/execution/{sessionId}/recent-logs.
  const [activeSessionIds, setActiveSessionIds] = useState<string[]>([]);
  useEffect(() => {
    if (activeSessionIds.length === 0) return;

    const fetchLogs = () => {
      for (const sid of activeSessionIds) {
        apiFetch<{ logs: DashboardLogEntry[]; sessionId: string }>(
          `/api/execution/${encodeURIComponent(sid)}/recent-logs`
        )
          .then(data => {
            if (!data.logs || data.logs.length === 0) return;
            const mapped: DashboardLogEntry[] = data.logs.map((l: any) => ({
              timestamp: l.timestamp || '',
              sessionId: data.sessionId || sid,
              agentName: l.agentName || '',
              category: l.category || 'log',
              message: l.message || '',
              severity: l.severity || 'Info',
            }));
            dispatch({ type: 'MERGE_LOGS', logs: mapped });
          })
          .catch(() => {/* proxy may be down */});
      }
    };

    fetchLogs();
    const id = setInterval(fetchLogs, 4000);
    return () => clearInterval(id);
  }, [activeSessionIds.join(',')]); // eslint-disable-line react-hooks/exhaustive-deps

  // Subscribe to SignalR events for dashboard-specific state
  useEffect(() => {
    if (!connection) return;

    const onStarted = (data: any) => {
      dispatch({ type: 'EXECUTION_STARTED', data });
      joinSession(connection, data.sessionId);
    };
    const onCompleted = (data: any) => {
      dispatch({ type: 'EXECUTION_COMPLETED', data });
    };
    const onProgress = (data: any) => {
      dispatch({ type: 'ACTION_PROGRESS', data });
    };
    const onOutput = (data: any) => {
      dispatch({ type: 'AGENT_OUTPUT', data });
    };
    const onLog = (data: any) => {
      dispatch({ type: 'LOG_ENTRY', data });
    };

    const onCancelled = (data: any) => {
      dispatch({ type: 'EXECUTION_COMPLETED', data: { ...data, state: 'Cancelled' } });
    };

    // The server batches output every ~500ms specifically to cut message rate;
    // fanning it back out to one dispatch per line would undo that.
    const onOutputBatch = (batch: any[]) => {
      dispatch({ type: 'AGENT_OUTPUT_BATCH', batch });
    };

    connection.on('ExecutionStarted', onStarted);
    connection.on('ExecutionCompleted', onCompleted);
    connection.on('ExecutionCancelled', onCancelled);
    connection.on('ActionProgress', onProgress);
    connection.on('AgentOutput', onOutput);
    connection.on('AgentOutputBatch', onOutputBatch);
    connection.on('LogEntry', onLog);

    return () => {
      connection.off('ExecutionStarted', onStarted);
      connection.off('ExecutionCompleted', onCompleted);
      connection.off('ExecutionCancelled', onCancelled);
      connection.off('ActionProgress', onProgress);
      connection.off('AgentOutput', onOutput);
      connection.off('AgentOutputBatch', onOutputBatch);
      connection.off('LogEntry', onLog);
    };
  }, [connection]);

  // Derived data. These recompute only when their real inputs change — before,
  // every SignalR message re-filtered up to maxLogs (10k) entries.
  const sessions: SessionSummary[] = useMemo(
    () => Array.from(state.sessions.values()), [state.sessions]);

  const activeSessions = useMemo(() => sessions
    .filter((s: SessionSummary) => s.status === 'Running' || s.status === 'Queued')
    .sort((a: SessionSummary, b: SessionSummary) =>
      new Date(b.startedUtc).getTime() - new Date(a.startedUtc).getTime()), [sessions]);

  // Update polling speed and log targets when active sessions change
  const currentHasActive = activeSessions.length > 0;
  const currentActiveIds = activeSessions.map(s => s.sessionId);
  useEffect(() => {
    setHasActive(currentHasActive);
  }, [currentHasActive]);
  useEffect(() => {
    setActiveSessionIds(prev => {
      const next = currentActiveIds;
      if (prev.length === next.length && prev.every((id, i) => id === next[i])) return prev;
      return next;
    });
  }, [currentActiveIds.join(',')]); // eslint-disable-line react-hooks/exhaustive-deps

  const completedSessions = useMemo(() => sessions
    .filter((s: SessionSummary) => s.status !== 'Running' && s.status !== 'Queued')
    .sort((a: SessionSummary, b: SessionSummary) =>
      new Date(b.completedUtc || b.startedUtc).getTime() -
      new Date(a.completedUtc || a.startedUtc).getTime())
    .slice(0, 20), [sessions]);

  // Filtered logs based on selection
  const filteredLogs = useMemo(() => state.logs.filter((entry: DashboardLogEntry) => {
    if (state.selectedSessionId && entry.sessionId !== state.selectedSessionId) {
      return false;
    }
    if (state.selectedAgentName && entry.agentName !== state.selectedAgentName) {
      return false;
    }
    return true;
  }), [state.logs, state.selectedSessionId, state.selectedAgentName]);

  const selectSession = useCallback((id: string | null) => {
    dispatch({ type: 'SELECT_SESSION', sessionId: id });
    dispatch({ type: 'SELECT_AGENT', agentName: null });
  }, []);

  const selectAgent = useCallback((name: string | null) => {
    dispatch({ type: 'SELECT_AGENT', agentName: name });
  }, []);

  // A fresh object literal here re-rendered every consumer on every provider render.
  const value = useMemo(() => ({
    state, dispatch,
    activeSessions, completedSessions, filteredLogs,
    fetchError, selectSession, selectAgent,
    reload: fetchProxySessions,
  }), [state, activeSessions, completedSessions, filteredLogs, fetchError, selectSession, selectAgent, fetchProxySessions]);

  return (
    <ExecutionDashboardContext.Provider value={value}>
      {children}
    </ExecutionDashboardContext.Provider>
  );
}
