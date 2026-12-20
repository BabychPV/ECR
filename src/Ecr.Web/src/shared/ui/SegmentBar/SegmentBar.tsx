import type { JSX } from 'react';
import { t } from '@/shared/i18n';
import { statusKey, statusTone, type StatusKind } from '@/shared/ui/StatusBadge';
import './segmentBar.css';

/** Bar segment — one document sheet (or another unit with its own state). */
export interface Segment {
  /** Stable key (sheet code). */
  readonly code: string;

  /** Human-readable name — in the tooltip and in the text for the screen reader. */
  readonly label: string;

  /** State as the server named it. */
  readonly state: string;
}

export interface SegmentBarProps {
  readonly segments: readonly Segment[];

  /** State dictionary; default — sheet state (`D-93`). */
  readonly kind?: StatusKind | undefined;

  /**
   * How many units in total, if more is known than the segments that arrived
   * (`DocumentSummary.sheetCount`). Default — the number of segments.
   */
  readonly total?: number | undefined;

  /** State considered "done" for the "N of M approved" label. */
  readonly doneState?: string | undefined;

  /** `false` — no label next to it (the label is placed elsewhere). */
  readonly summary?: boolean | undefined;

  /** `lg` — wider segments (document header). */
  readonly size?: 'sm' | 'lg' | undefined;
}

/**
 * Document sheet state bar (`KIT.md` §6.7 `SegmentBar`, from mockup B
 * "Control Room"): one segment — one sheet, next to it "N of M approved".
 *
 * ⛔ Color is not the only carrier (`FR-14.18`): each segment has its own SHAPE by
 * state (`segmentBar.css`), a "name — state" tooltip and a full list for the
 * screen reader in the bar's `aria-label` (`role="img"`). The state label is the same string
 * `status.<kind>.<state>` as in `StatusBadge`: one word across the whole screen.
 *
 * ⚠ The segment tone comes from the same table as the badge tone (`statusTone`), not from
 * its own color map: the bar and the badge cannot diverge.
 */
export function SegmentBar({
  segments,
  kind = 'sheet',
  total,
  doneState = 'Approved',
  summary = true,
  size = 'sm',
}: SegmentBarProps): JSX.Element {
  const named = segments.map((segment) => ({
    ...segment,
    stateLabel: t(statusKey(kind, segment.state)),
    // Unknown state — `UnknownStateTone` ("attention"): the same as in the badge.
    tone: statusTone(kind, segment.state),
  }));
  const done = segments.filter((segment) => segment.state === doneState).length;
  const all = Math.max(total ?? segments.length, segments.length);

  return (
    <span className="ecr-segbar" data-size={size} data-segment-bar="">
      <span
        className="ecr-segbar__segs"
        role="img"
        aria-label={named.map((segment) => `${segment.label}: ${segment.stateLabel}`).join(', ')}
      >
        {named.map((segment) => (
          <i
            key={segment.code}
            className="ecr-segbar__sg"
            title={`${segment.label} — ${segment.stateLabel}`}
            data-segment={segment.code}
            data-state={segment.state}
            data-tone={segment.tone}
          />
        ))}
      </span>
      {summary && (
        <span
          className="ecr-segbar__label"
          title={t('segments.approvedOf', { done, total: all })}
          data-segment-summary={`${String(done)}/${String(all)}`}
        >
          {t('segments.approvedOf', { done, total: all })}
        </span>
      )}
    </span>
  );
}
