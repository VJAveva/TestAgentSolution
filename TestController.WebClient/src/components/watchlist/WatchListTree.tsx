import { useState, useEffect, useMemo, useRef, memo } from 'react';
import { useRenderCount } from '../../hooks/useRenderCount';
import { useVirtualizer } from '@tanstack/react-virtual';
import { useWatchListStore, useFilteredWatchItems } from '../../stores/watchlistStore';
import { useLockStore } from '../../stores/lockStore';
import { useAuthStore } from '../../stores/authStore';
import { useSystemModeStore } from '../../stores/systemModeStore';
import { useCan } from '../../hooks/useCapabilities';
import { useExecution } from '../../hooks/useExecution';
import type { TreeNode, NodeKind } from '../../types/api';
import { ChevronDown, ChevronRight, Eye, Zap, FolderTree, Play, Settings, Link2, FileText, List, Circle, Lock } from 'lucide-react';
import type { PipelineLockDto } from '../../stores/lockStore';
import LockBadge from './LockBadge';
import { PreflightButton } from './PreflightButton';
import DisabledTriggerButton from '../common/DisabledTriggerButton';
import TriggerDialog from '../execution/TriggerDialog';
import NodeRunDialog from './NodeRunDialog';
import LockConflictModal from '../dialogs/LockConflictModal';
import NodeContextMenu from './NodeContextMenu';
import { useNodeMenuStore, nodeAddress } from '../../stores/nodeMenuStore';

/** Node kinds that can be run on their own. Mirrors RunnableNodeKind in Core. */
const RUNNABLE_KINDS: ReadonlySet<NodeKind> = new Set<NodeKind>(['Event', 'ActionGroup', 'Action', 'Ref']);

/** Label for the per-node run control, matching what the run actually scopes to. */
const runLabel: Partial<Record<NodeKind, string>> = {
  Event: 'Run',
  ActionGroup: 'Run group',
  Action: 'Run action',
  Ref: 'Run template',
};

const kindIcon: Record<NodeKind, React.ReactNode> = {
  WatchList:    <List size={14} className="text-accent" />,
  WatchItem:    <Eye size={14} className="text-acc-blue" />,
  Event:        <Zap size={14} className="text-acc-yellow" />,
  ActionGroup:  <FolderTree size={14} className="text-acc-mauve" />,
  Action:       <Play size={14} className="text-acc-green" />,
  Initialize:   <Settings size={14} className="text-text-secondary" />,
  Ref:          <Link2 size={14} className="text-acc-peach" />,
  TemplateList: <List size={14} className="text-acc-mauve" />,
  Template:     <FileText size={14} className="text-acc-mauve" />,
};

/** Action-type badge config: maps NodeKind to badge label + color class */
const kindBadge: Partial<Record<NodeKind, { label: string; cls: string }>> = {
  Event:       { label: 'EVT',  cls: 'border-badge-evt text-badge-evt bg-badge-evt/20' },
  ActionGroup: { label: 'SEQ',  cls: 'border-badge-seq text-badge-seq bg-badge-seq/20' },
  Initialize:  { label: 'INIT', cls: 'border-badge-init text-badge-init bg-badge-init/20' },
  Ref:         { label: 'REF',  cls: 'border-badge-ref text-badge-ref bg-badge-ref/20' },
};

/** Determine badge for Action nodes (RMT vs cmd) */
function getActionBadge(node: TreeNode): { label: string; cls: string } | null {
  if (node.nodeKind !== 'Action') return null;
  const model = node.model as { type?: string } | undefined;
  if (model?.type === 'RunRemoteCommand') {
    return { label: 'RMT', cls: 'border-badge-rmt text-badge-rmt bg-badge-rmt/20' };
  }
  return { label: 'cmd', cls: 'border-badge-cmd text-badge-cmd bg-badge-cmd/20' };
}

/** Get PAR badge for parallel action groups */
function getGroupBadge(node: TreeNode): { label: string; cls: string } | null {
  if (node.nodeKind !== 'ActionGroup') return null;
  const model = node.model as { executionType?: string } | undefined;
  if (model?.executionType === 'Parallel') {
    return { label: 'PAR', cls: 'border-badge-par text-badge-par bg-badge-par/20' };
  }
  return kindBadge.ActionGroup!;
}

function NodeBadge({ node }: { node: TreeNode }) {
  const badge = node.nodeKind === 'Action'
    ? getActionBadge(node)
    : node.nodeKind === 'ActionGroup'
      ? getGroupBadge(node)
      : kindBadge[node.nodeKind] ?? null;

  if (!badge) return null;
  return (
    <span className={`shrink-0 rounded-sm border px-1 py-0 font-mono text-[9px] uppercase leading-tight ${badge.cls}`}>
      {badge.label}
    </span>
  );
}

// Running is a GREEN pulse to match the WPF tree; every other value is terminal and must stay
// visible, so a finished node never silently reverts to showing nothing.
const statusDot: Record<string, string> = {
  Idle:      '',
  Running:   'bg-acc-green animate-pulse',
  Success:   'bg-acc-green',
  Failed:    'bg-acc-red',
  Skipped:   'bg-text-muted',
  Cancelled: 'bg-acc-yellow',
  Warning:   'bg-acc-yellow',
};

const statusTitle: Record<string, string> = {
  Running:   'Running',
  Success:   'Passed',
  Failed:    'Failed',
  Skipped:   'Skipped',
  Cancelled: 'Cancelled',
  Warning:   'Passed with a warning',
};

/**
 * Depth-first flatten of the visible nodes (descending only into expanded
 * nodes), producing the ordered flat list the virtualizer renders. Roots are
 * always emitted; children are emitted only when their parent isExpanded.
 */
function flattenVisible(roots: TreeNode[]): TreeNode[] {
  const out: TreeNode[] = [];
  const walk = (node: TreeNode) => {
    out.push(node);
    if (node.isExpanded && node.children.length > 0) {
      for (const child of node.children) walk(child);
    }
  };
  for (const root of roots) walk(root);
  return out;
}

export default function WatchListTree() {
  useRenderCount('WatchListTree');
  const treeRoots = useWatchListStore(s => s.treeRoots);
  const loading = useWatchListStore(s => s.loading);
  const error = useWatchListStore(s => s.error);
  // Assignment-aware view: Engineers in Secured mode see only their assigned
  // WatchItems plus a "Showing N of M pipelines" label (mirrors WPF MainViewModel).
  // All other roles/modes get the full list with an empty label.
  const { items: filteredWatchItems, label: filterLabel } = useFilteredWatchItems();
  const { triggerByTag } = useExecution();
  const [triggerTarget, setTriggerTarget] = useState<string | null>(null);
  const [nodeRunTarget, setNodeRunTarget] = useState<TreeNode | null>(null);
  const [conflictLock, setConflictLock] = useState<PipelineLockDto | null>(null);
  const parentRef = useRef<HTMLDivElement>(null);

  // Listen for 409 lock conflict events from useExecution
  useEffect(() => {
    const handler = (e: Event) => {
      const lock = (e as CustomEvent).detail?.lock as PipelineLockDto | undefined;
      if (lock) setConflictLock(lock);
    };
    window.addEventListener('pipeline-lock-conflict', handler);
    return () => window.removeEventListener('pipeline-lock-conflict', handler);
  }, []);

  // Rebuild the WatchList root with assignment-filtered children so expand/collapse,
  // selection, and root annotations keep working while honoring the Engineer's
  // assigned-pipeline visibility. Non-WatchList roots (e.g. Templates) are unchanged.
  const watchListRoot = treeRoots[0];
  const isAssignmentFiltered = filterLabel.length > 0;
  const hideWatchListRoot = isAssignmentFiltered && filteredWatchItems.length === 0;

  // Flat, virtualizable list of all currently-visible nodes.
  const flatNodes = useMemo(() => {
    const roots: TreeNode[] = [];
    if (watchListRoot && !hideWatchListRoot) {
      roots.push({ ...watchListRoot, children: filteredWatchItems });
    }
    roots.push(...treeRoots.slice(1));
    return flattenVisible(roots);
  }, [watchListRoot, treeRoots, filteredWatchItems, hideWatchListRoot]);

  const virtualizer = useVirtualizer({
    count: flatNodes.length,
    getScrollElement: () => parentRef.current,
    estimateSize: () => 28,
    overscan: 15,
  });

  const handleTriggerWithParams = async (buildNumber: string, dropLocation: string, lockVersion?: number) => {
    if (!triggerTarget) return;
    try {
      await triggerByTag(triggerTarget, {
        buildNumber: buildNumber || undefined,
        dropLocation: dropLocation || undefined,
        lockVersion,
      });
    } catch (e) {
      console.error('Trigger failed:', e);
    }
    setTriggerTarget(null);
  };

  if (loading) {
    return <p className="p-3 text-xs text-text-muted">Loading WatchList…</p>;
  }

  if (error) {
    return <p className="p-3 text-xs text-red-400">{error}</p>;
  }

  if (treeRoots.length === 0) {
    return <p className="p-3 text-xs text-text-muted">No WatchList loaded.</p>;
  }

  return (
    <div className="flex flex-col h-full select-none">
      <div className="px-3 pt-1 pb-2 shrink-0 text-[10px] text-text-muted flex flex-wrap items-center gap-3">
        <span className="inline-flex items-center gap-1"><Circle size={8} className="fill-state-triggerable text-state-triggerable" /> Triggerable</span>
        <span className="inline-flex items-center gap-1"><Circle size={8} className="fill-state-viewonly text-state-viewonly" /> View only</span>
        <span className="inline-flex items-center gap-1"><Circle size={8} className="fill-state-disabled text-state-disabled" /> Disabled</span>
        <span className="inline-flex items-center gap-1"><Lock size={8} className="text-state-locked" /> Locked</span>
        {filterLabel && (
          <span className="ml-auto inline-flex items-center gap-1 text-acc-teal">{filterLabel}</span>
        )}
      </div>

      {hideWatchListRoot && (
        <p className="px-3 py-2 shrink-0 text-xs text-text-muted">
          No pipelines are assigned to you. Contact an administrator to request access.
        </p>
      )}

      <div ref={parentRef} className="flex-1 min-h-0 overflow-auto">
        <div style={{ height: `${virtualizer.getTotalSize()}px`, width: '100%', position: 'relative' }}>
          {virtualizer.getVirtualItems().map(virtualRow => {
            const node = flatNodes[virtualRow.index];
            return (
              <div
                key={node.id}
                data-index={virtualRow.index}
                ref={virtualizer.measureElement}
                className="absolute top-0 left-0 w-full"
                style={{ transform: `translateY(${virtualRow.start}px)` }}
              >
                <TreeNodeRow node={node} onTriggerRequest={setTriggerTarget} onOverrideRequest={setConflictLock} onNodeRunRequest={setNodeRunTarget} />
              </div>
            );
          })}
        </div>
      </div>

      {triggerTarget && (
        <TriggerDialog
          watchItemTag={triggerTarget}
          isOpen={true}
          onClose={() => setTriggerTarget(null)}
          onTrigger={handleTriggerWithParams}
        />
      )}

      {conflictLock && (
        <LockConflictModal
          open={true}
          lock={conflictLock}
          onClose={() => setConflictLock(null)}
        />
      )}

      {nodeRunTarget && (
        <NodeRunDialog
          node={nodeRunTarget}
          onClose={() => setNodeRunTarget(null)}
          onRan={() => setNodeRunTarget(null)}
        />
      )}

      <NodeContextMenu onTriggerRequest={setTriggerTarget} onNodeRunRequest={setNodeRunTarget} />
    </div>
  );
}

type PipelineState = 'triggerable' | 'viewOnly' | 'disabled' | 'locked';

const TreeNodeRow = memo(function TreeNodeRow({ node, onTriggerRequest, onOverrideRequest, onNodeRunRequest }: { node: TreeNode; onTriggerRequest: (tag: string) => void; onOverrideRequest: (lock: PipelineLockDto) => void; onNodeRunRequest: (node: TreeNode) => void }) {
  const selectNode = useWatchListStore(s => s.selectNode);
  const openMenu = useNodeMenuStore(s => s.open);
  const toggleExpand = useWatchListStore(s => s.toggleExpand);
  const selectedNode = useWatchListStore(s => s.selectedNode);
  const status = useWatchListStore(s => (node.tag ? s.nodeStatus[node.tag.toLowerCase()] : undefined) ?? 'Idle');
  const isSelected = selectedNode?.id === node.id;
  const hasChildren = node.children.length > 0;

  // Permission state for WatchItem rows
  const isWatchItem = node.nodeKind === 'WatchItem';
  const isSecured = useSystemModeStore(s => s.isSecured);
  const canTrigger = useCan('Pipeline_Trigger', node.tag ?? undefined);
  const hasActiveLock = useLockStore(s => isWatchItem && node.tag ? s.hasActiveLock(node.tag) : false);
  const lock = useLockStore(s => isWatchItem && node.tag ? s.locks[node.tag] : undefined);
  const currentUserId = useAuthStore(s => s.user?.userId);

  // Phase 6: disabled pipeline detection (only explicit false is disabled)
  const isPipelineDisabled =
    isWatchItem && (node.model as { isEnabled?: boolean } | undefined)?.isEnabled === false;

  // Derive state: locked > disabled > viewOnly > triggerable.
  // Single-run: ANY active lock (owner included) shows 'locked' and blocks triggering.
  const permissionState: PipelineState =
    isWatchItem
      ? hasActiveLock ? 'locked' : isPipelineDisabled ? 'disabled' : !canTrigger ? 'viewOnly' : 'triggerable'
      : 'triggerable';

  // View-only is intentionally dimmed; disabled stays readable.
  const rowOpacity = permissionState === 'viewOnly' ? 'opacity-[0.65]' : '';
  const isOwnLock = !!lock && lock.ownerUserId === currentUserId;
  const canForceRelease = useCan('Pipeline_ForceRelease', node.tag ?? undefined);
  const { cancelSession, fetchSessions } = useExecution();

  // Node-run authority is the OWNING pipeline's, not the node's own tag (an action's tag is a
  // label, never a pipeline id) — granted the pipeline means run any node in it.
  const canRunNode = useCan('Pipeline_Trigger', node.watchItemTag ?? undefined);
  const canForceReleaseOwner = useCan('Pipeline_ForceRelease', node.watchItemTag ?? undefined);
  const ownerPipelineLocked = useLockStore(
    s => (node.watchItemTag ? s.hasActiveLock(node.watchItemTag) : false));
  const ownerPipelineLock = useLockStore(
    s => (node.watchItemTag ? s.locks[node.watchItemTag] : undefined));
  const ownerPipelineStatus = useWatchListStore(
    s => (node.watchItemTag ? s.nodeStatus[node.watchItemTag.toLowerCase()] : undefined) ?? 'Idle');

  const isRunnableNode =
    !isWatchItem && RUNNABLE_KINDS.has(node.nodeKind) && !!node.nodePath && !!node.watchItemTag;
  const showNodeRun = isRunnableNode && canRunNode && !ownerPipelineLocked;
  // A node-run takes the pipeline lock, so an admin must be able to clear a blocking lock from the
  // node they are standing on rather than hunting for the pipeline row.
  const showNodeOverride =
    isRunnableNode && ownerPipelineLocked && !!ownerPipelineLock
    && ownerPipelineLock.ownerUserId !== currentUserId && canForceReleaseOwner;

  // The lock identifies the pipeline but not the run, so resolve the session on demand rather
  // than depending on the execution store being populated in the WatchList view.
  const cancelOwnRun = async () => {
    if (!node.tag || !confirm(`Cancel your run of "${node.tag}"?`)) return;
    const data = await fetchSessions();
    const session = data.sessions?.find(s => s.watchItemTag === node.tag);
    if (session) await cancelSession(session.sessionId);
  };

  return (
    <div
      className={`group flex flex-wrap items-start gap-x-1.5 gap-y-0.5 py-1 pr-2 cursor-pointer text-xs transition-colors
        ${isSelected ? 'bg-accent/15 text-accent' : 'hover:bg-white/5 text-text-primary'}
        ${rowOpacity}`}
      style={{ paddingLeft: `${node.depth * 20 + 8}px` }}
      onClick={() => selectNode(node)}
      onContextMenu={(e) => {
        if (!nodeAddress(node)) return;
        e.preventDefault();
        selectNode(node);
        void openMenu(node, e.clientX, e.clientY);
      }}
    >
      {/* Expand/collapse toggle */}
      {hasChildren ? (
        <button
          className="p-0.5 hover:bg-white/10 rounded"
          onClick={(e) => { e.stopPropagation(); toggleExpand(node.id); }}
        >
          {node.isExpanded
            ? <ChevronDown size={12} className="text-text-muted" />
            : <ChevronRight size={12} className="text-text-muted" />}
        </button>
      ) : (
        <span className="w-4" />
      )}

      {/* Glanceable trigger state indicator (WatchItem only) */}
      {isWatchItem && <TriggerStateIndicator state={permissionState} />}

      {/* Status indicator */}
      {status !== 'Idle' && (
        <span
          className={`w-2 h-2 rounded-full shrink-0 ${statusDot[status] ?? 'bg-acc-red'}`}
          title={statusTitle[status] ?? status}
          aria-label={`Status: ${statusTitle[status] ?? status}`}
        />
      )}

      {/* Icon + label. Wraps rather than truncating, with a width floor so the pills and Run button
          wrap to their own line instead of squeezing the name down to one word per line. */}
      {kindIcon[node.nodeKind]}
      <span className="flex-1 min-w-[8rem] break-words leading-snug" title={node.displayText}>{node.displayText}</span>

      {/* Action-type badge */}
      <NodeBadge node={node} />

      {/* Permission pill for WatchItem rows */}
      {isWatchItem && <PermissionPill state={permissionState} isSecured={isSecured} />}

      {/* Per-row action: cancel your own run, override another owner's lock, otherwise trigger */}
      {isWatchItem && node.tag && (
        <div className="shrink-0 ml-1 flex items-center gap-1" onClick={(e) => e.stopPropagation()}>
          {isOwnLock ? (
            <button
              className="px-2 py-0.5 text-[10px] rounded border border-acc-red/40 text-acc-red hover:bg-acc-red/10"
              title="Cancel your run"
              onClick={cancelOwnRun}
            >
              Cancel
            </button>
          ) : (
            <DisabledTriggerButton
              pipelineTag={node.tag}
              label="Trigger"
              className="px-2 py-0.5 text-[10px]"
              forceDisabled={isPipelineDisabled}
              forceReason="This pipeline is disabled"
              onTrigger={() => onTriggerRequest(node.tag!)}
            />
          )}

          {lock && !isOwnLock && canForceRelease && (
            <button
              className="px-2 py-0.5 text-[10px] rounded bg-acc-mauve/80 text-white hover:bg-acc-mauve"
              title={`Override the lock held by ${lock.ownerDisplayName}`}
              onClick={() => onOverrideRequest(lock)}
            >
              Override
            </button>
          )}

          <PreflightButton pipelineTag={node.tag} />
        </div>
      )}

      {/* Per-node run. Revealed on hover but ALSO on keyboard focus, so it is never hover-only. */}
      {isRunnableNode && (
        <div className="shrink-0 ml-1 flex items-center gap-1" onClick={(e) => e.stopPropagation()}>
          {ownerPipelineLocked ? (
            <>
              <span className="inline-flex items-center gap-1 text-[10px] font-semibold text-acc-green">
                <span className="w-1.5 h-1.5 rounded-full bg-acc-green animate-pulse" />
                {ownerPipelineStatus === 'Running' ? 'RUNNING' : 'LOCKED'}
              </span>
              {showNodeOverride && (
                <button
                  className="rounded-sm bg-acc-mauve/80 px-1.5 py-0.5 text-[10px] font-semibold text-white
                    hover:bg-acc-mauve"
                  title={`Override the lock held by ${ownerPipelineLock!.ownerDisplayName}`}
                  onClick={() => onOverrideRequest(ownerPipelineLock!)}
                >
                  Override
                </button>
              )}
            </>
          ) : showNodeRun ? (
            <button
              className="inline-flex items-center gap-1 rounded-sm border border-bdr px-1.5 py-0.5 text-[10px]
                font-semibold text-accent opacity-0 transition-opacity hover:bg-accent hover:text-white
                hover:border-accent focus:opacity-100 focus-visible:opacity-100 group-hover:opacity-100"
              title={`${runLabel[node.nodeKind]} in isolation`}
              onClick={() => onNodeRunRequest(node)}
            >
              <Play size={9} />
              {runLabel[node.nodeKind]}
            </button>
          ) : null}
        </div>
      )}

      {/* Child count annotation */}
      {hasChildren && (
        <span className="shrink-0 text-[10px] text-text-muted mr-1">
          {node.children.length} {node.children.length === 1 ? 'item' : 'items'}
        </span>
      )}

      {/* Pipeline lock badge for WatchItem nodes */}
      {isWatchItem && lock && <LockBadge lock={lock} isOwn={isOwnLock} />}
    </div>
  );
});

function TriggerStateIndicator({ state }: { state: PipelineState }) {
  if (state === 'triggerable') {
    return (
      <span className="shrink-0" title="Triggerable">
        <Circle size={8} className="fill-state-triggerable text-state-triggerable" />
      </span>
    );
  }
  if (state === 'viewOnly') {
    return (
      <span className="shrink-0" title="View only">
        <Circle size={8} className="fill-state-viewonly text-state-viewonly" />
      </span>
    );
  }
  if (state === 'disabled') {
    return (
      <span className="shrink-0" title="Disabled">
        <Circle size={8} className="fill-state-disabled text-state-disabled" />
      </span>
    );
  }
  return (
    <span className="shrink-0" title="Locked">
      <Lock size={8} className="text-state-locked" />
    </span>
  );
}

/** Permission pill matching WPF visual language */
function PermissionPill({ state, isSecured }: { state: PipelineState; isSecured: boolean }) {
  // Disabled pill: admin-disabled in config (read-only in web)
  if (state === 'disabled') {
    return (
      <span className="inline-flex items-center gap-0.5 px-1.5 py-0 rounded text-[9px] font-medium shrink-0 border border-state-disabled/60 bg-state-disabled/10 text-state-disabled">
        Disabled
      </span>
    );
  }

  // Triggerable pill: only show in Secured mode (in Default mode everyone is viewOnly, no "assigned" concept)
  if (state === 'triggerable' && isSecured) {
    return (
      <span className="inline-flex items-center gap-0.5 px-1.5 py-0 rounded text-[9px] font-medium shrink-0 bg-state-triggerable/15 text-state-triggerable">
        Assigned to you
      </span>
    );
  }

  // ViewOnly pill: grey with eye icon
  if (state === 'viewOnly') {
    return (
      <span className="inline-flex items-center gap-0.5 px-1.5 py-0 rounded text-[9px] font-medium shrink-0 bg-state-viewonly/10 text-state-viewonly">
        <Eye size={9} />
        View only
      </span>
    );
  }

  // Locked state: handled by LockBadge.
  return null;
}
