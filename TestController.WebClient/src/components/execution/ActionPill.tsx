import type { ActionExecution } from '../../types/execution';

const pillClasses: Record<string, { classes: string; icon: string }> = {
  Pending: {
    classes: 'bg-bg border-bdr text-text-muted',
    icon: '\u25CB',
  },
  Running: {
    classes: 'bg-accent/10 border-accent/30 text-accent',
    icon: '\u25CF',
  },
  Success: {
    classes: 'bg-acc-green/10 border-acc-green/30 text-acc-green',
    icon: '\u2713',
  },
  Failed: {
    classes: 'bg-acc-red/10 border-acc-red/30 text-acc-red',
    icon: '\u2717',
  },
  Skipped: {
    classes: 'bg-bg-surface border-bdr text-text-muted',
    icon: '\u2212',
  },
  Warning: {
    classes: 'bg-acc-yellow/10 border-acc-yellow/30 text-acc-yellow',
    icon: '\u26A0',
  },
};

interface Props {
  action: ActionExecution;
  /** Root cause: marked. Consequence: dimmed, and the tooltip names the cause. */
  cause?: { role: 'Root' | 'Consequence'; text: string };
}

export function ActionPill({ action, cause }: Props) {
  const style = pillClasses[action.status] || pillClasses.Pending;

  // Shorten command for display
  let label = action.tag || action.command || 'Action';
  if (label.length > 22) {
    label = label.substring(0, 20) + '...';
  }

  // Add progress if running
  if (action.status === 'Running' && action.progressPercent) {
    label += ` ${Math.round(action.progressPercent)}%`;
  }

  return (
    <span
      title={
        `${action.command || action.tag}\n` +
        `Status: ${action.status}\n` +
        (action.exitCode !== undefined ? `Exit: ${action.exitCode}\n` : '') +
        (action.errorMessage || '') +
        (action.duration ? `\nDuration: ${action.duration}` : '') +
        (cause ? `\n${cause.text}` : '')
      }
      data-cause={cause?.role}
      className={`inline-flex items-center gap-1 text-[11px] px-2 py-0.5 rounded border whitespace-nowrap max-w-[200px] overflow-hidden text-ellipsis cursor-default ${style.classes} ${
        cause?.role === 'Root' ? 'border-2 border-acc-red' : cause?.role === 'Consequence' ? 'opacity-50' : ''
      }`}
    >
      {cause?.role === 'Root' && (
        <span className="text-[9px] font-bold px-1 rounded-sm bg-acc-red text-white shrink-0">ROOT</span>
      )}
      <span className="text-[10px] shrink-0">{style.icon}</span>
      {label}
    </span>
  );
}
