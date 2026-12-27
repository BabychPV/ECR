import type { CSSProperties, JSX, ReactNode } from 'react';
import { UnstyledButton } from '@mantine/core';
import { formatDate } from '@/shared/format/datetime';
import { formatMonthName } from '@/shared/format/period';
import { t } from '@/shared/i18n';
import { stripCellLabel } from '../DocumentYearStrip';
import { usePeriodName } from '../documentPeriod';
import { stripCell } from '../yearStripModel';
import { stateWord } from '../YearMonthsStatus';
import { stripGlyphOf, type HeadDue, type HeadPeriod, type RoleLine } from './headModel';
import { monthCellOf } from './monthStatus';
import './docHead.css';

/**
 * ✎ doc-head-a2 (mockup A″ `.sync-local/design/doc-head-1216`, human 16.12: "yes, implement A″"): parts of the document header.
 *
 * Row 1 (document name and key) — the page's `PageHeader`; on its right — the month strip (`MonthStrip`, via a portal into the
 * `strip` slot). Row 2 — "<sheet> · <Month YYYY>" + state + who/when + deadline + role, on the right Issues · Discussion · History and actions.
 * Below — only rows with a reason (a warning with an action, "Waiting for you", the decision result).
 *
 * ⛔ "Nothing jumps around" (human 09.12): the month and the chip have a CONSTANT width (`docHead.css`), the state colour is one palette
 * (`monthStatus.ts` / `yearStripModel.ts`) with the word next to it (chip, strip `aria-label`/`title`), not colour alone (WCAG 1.4.1).
 */

/** Readable minimum of the sheet name (up to 6 characters, never more than the name itself) for `min-width` in `docHead.css` (width derived from data, not from names). */
function sheetMinStyle(sheetName: string | undefined): CSSProperties | undefined {
  if (sheetName === undefined || sheetName.length === 0) return undefined;
  return { '--ecr-sheet-min': `${String(Math.min(sheetName.length, 6))}ch` } as CSSProperties;
}

/** /** "March 2026" + the month state chip (colour = state, the state word — as text). `status === null` — state not known yet. */
export function MonthHead({
  periodKey,
  status,
  sheetName,
}: {
  readonly periodKey: number;
  readonly status: string | null;
  /**
   * ✎ fx-month-state-partly (human 16.12): the name of the ACTIVE sheet (the same as on the tab; for a copy — the copy's name) before the month:
   * the state chip is about this sheet for the month, not about the whole document. A long name — with an ellipsis, the full one in `title`.
   */
  readonly sheetName?: string;
}): JSX.Element {
  const periodLabel = usePeriodName();
  const cell = monthCellOf(status);
  const named = sheetName !== undefined && sheetName.length > 0;

  return (
    <>
      <span className="ecr-head-title" data-testid="document-head-title">
        {named && (
          <span className="ecr-head-sheet-wrap" title={sheetName} style={sheetMinStyle(sheetName)}>
            <span className="ecr-head-sheet" data-testid="document-head-sheet" title={sheetName}>
              {sheetName}
            </span>
            <span className="ecr-head-sheet-sep"> · </span>
          </span>
        )}
        <span className="ecr-head-month" data-testid="document-head-month" data-period-key={periodKey} title={periodLabel(periodKey)}>
          {periodLabel(periodKey)}
        </span>
      </span>
      {/* ⛔ No state (the table has no such month, or it is not known yet) — no chip: an empty frame says nothing. */}
      {status !== null && (
        <span className="ecr-head-chip" data-testid="document-head-status" data-cell={cell} data-status={status}>
          <span className="ecr-month-swatch" data-cell={cell} aria-hidden="true" />
          <span className="ecr-head-chip-word">{stateWord(status)}</span>
        </span>
      )}
    </>
  );
}

/** The whole reason is in the row under the header; a hint is a line. */
function shortReason(reason: string): string {
  const line = reason.replace(/\s+/g, ' ').trim();

  return line.length <= 160 ? line : `${[...line].slice(0, 159).join('').trimEnd()}…`;
}

export type WaitingKind = 'decide' | 'submit';

/** /** Month state for the strip: the sheet state (server, `monthColumns`). */
export interface StripMonth {
  readonly periodKey: number;
  readonly status: string;
}

/**
 * Year month strip (flaw 1 A′): each cell — the name "Jan…Dec" + a state sign (✓ ● ↩ ! ↺ 🔒) + colour; the selected one — a frame,
 * bold underlined name and `aria-pressed`; `aria-label`/`title` — "May 2026 — Submitted". A click selects the month the buttons
 * act on (the same choice as the ▾ next to the main action before).
 */
export function MonthStrip({
  months,
  selected,
  onSelect,
  periods = [],
  reopened = [],
  waiting,
  next = null,
  reasons,
  sourceValues,
  changedLater,
}: {
  readonly months: readonly StripMonth[];
  readonly selected: number | null;
  readonly onSelect: (periodKey: number) => void;
  /** Project calendar (period state: Grace → "Late", Closed → lock); empty — only the sheet state. */
  readonly periods?: readonly HeadPeriod[];
  /** Months open for THIS document (`reopenedPeriods`). */
  readonly reopened?: readonly number[];
  /** Months waiting for THIS person: `decide` — a decision (approver), `submit` — submit (performer). */
  readonly waiting?: ReadonlyMap<number, WaitingKind>;
  /** "Next waiting ›" — the next such month (one button next to the strip). */
  readonly next?: number | null;
  /** Why a returned month was returned (`periodKey` → reason): in the hint of its button. */
  readonly reasons?: ReadonlyMap<number, string>;
  /** How many values of sources wait for an approved month. */
  readonly sourceValues?: ReadonlyMap<number, number>;
  /** Approved months whose calculations may use data that was changed after the approval: the numbers stay, the month says so. */
  readonly changedLater?: ReadonlySet<number>;
}): JSX.Element | null {
  const periodLabel = usePeriodName();
  if (months.length === 0) return null;
  const year = Math.trunc(months[0]!.periodKey / 100);
  const periodState = new Map(periods.map((period) => [period.periodKey, period.state]));

  return (
    <div className="ecr-month-strip" role="group" aria-label={t('document.strip.label', { year })} data-testid="document-month-strip">
      {months.map((month) => {
        const cell = stripCell(month.status, periodState.get(month.periodKey) ?? null, reopened.includes(month.periodKey));
        // No calendar yet (or the month is outside it) — the sheet state as a word, not "Unknown".
        const word = cell === 'unknown' ? stateWord(month.status) : stripCellLabel(cell);
        const wait = waiting?.get(month.periodKey);
        const base = t('document.actionMonth.option', { period: periodLabel(month.periodKey), status: word });
        const reason = month.status === 'Rejected' ? shortReason(reasons?.get(month.periodKey) ?? '') : '';
        const named = reason === '' ? base : `${base}: «${reason}»`;
        const asked = wait === undefined ? named : `${named} · ${t(wait === 'decide' ? 'document.head.strip.waitDecide' : 'document.head.strip.waitSubmit')}`;
        const values = sourceValues?.get(month.periodKey) ?? 0;
        const counted = values === 0 ? asked : `${asked} · ${t('issues.waiting.badge', { count: values })}`;
        const changed = changedLater?.has(month.periodKey) === true;
        const label = changed ? `${counted} · ${t('document.head.strip.changedLater')}` : counted;
        const glyph = stripGlyphOf(cell);
        return (
          <UnstyledButton
            key={month.periodKey}
            className="ecr-month-strip-btn"
            data-cell={monthCellOf(month.status)}
            data-strip-cell={cell}
            data-action-month={month.periodKey}
            data-month-status={month.status}
            data-waiting={wait}
            aria-pressed={month.periodKey === selected}
            aria-label={label}
            title={label}
            onClick={() => onSelect(month.periodKey)}
          >
            <span className="ecr-month-strip-name">{formatMonthName(month.periodKey % 100).slice(0, 3)}</span>
            {glyph !== '' && (
              <span className="ecr-month-strip-glyph" aria-hidden="true">
                {glyph}
              </span>
            )}
            {values > 0 && (
              <span className="ecr-month-strip-values" aria-hidden="true" data-month-source-values={values}>
                {values > 99 ? '99+' : values}
              </span>
            )}
            {changed && (
              <span className="ecr-month-strip-changed" aria-hidden="true" data-month-changed-later={month.periodKey}>
                ⚠
              </span>
            )}
            {wait !== undefined && <span className="ecr-month-strip-wait" aria-hidden="true" />}
          </UnstyledButton>
        );
      })}
      {next !== null && (
        <UnstyledButton
          className="ecr-month-strip-next"
          data-testid="document-head-next-waiting"
          data-next-month={next}
          onClick={() => onSelect(next)}
        >
          {`${t('document.head.nextWaiting')} ›`}
        </UnstyledButton>
      )}
    </div>
  );
}

/** /** "Due 20 Dec" (≤ 2 days or overdue — red, bold, ⏰: not colour alone). */
export function DueText({ due }: { readonly due: HeadDue }): JSX.Element {
  const [y, m, d] = due.day.split('-').map(Number);
  const date = formatDate(new Date(Date.UTC(y ?? 1970, (m ?? 1) - 1, d ?? 1)), { day: 'numeric', month: 'short', timeZone: 'UTC' });
  const text =
    due.daysLeft < 0
      ? t('document.head.overdue', { date })
      : due.urgent
        ? t('document.head.dueSoon', { date, days: due.daysLeft })
        : t('document.head.due', { date });

  return (
    <span className="ecr-head-due" data-testid="document-head-due" data-urgent={due.urgent || undefined} data-due-day={due.day}>
      {due.urgent && <span aria-hidden="true">⏰ </span>}
      {text}
    </span>
  );
}

/** /** Role row (flaw 7): "You can return this month" / "View only — approved" / "View only — waiting for approver". */
export function RoleText({ role }: { readonly role: RoleLine }): JSX.Element {
  const text =
    role === 'canReturn'
      ? t('document.head.role.canReturn')
      : role === 'viewApproved'
        ? t('document.head.role.viewApproved')
        : t('document.head.role.viewSubmitted');

  return (
    <span className="ecr-head-sig" data-testid="document-head-role" data-role-line={role}>
      {text}
    </span>
  );
}

/** /** Warning with an action (flaw 3): a severity word (PROBLEM / CHECK) + text + action. The row exists only when there is a reason. */
export function WarnRow({
  tone,
  text,
  action,
  onAction,
  kind,
  textTestId,
}: {
  readonly tone: 'problem' | 'check';
  /** Test identifier of the text (stable identifiers of existing hints, e.g. `submit-earlier-period`). */
  readonly textTestId?: string;
  readonly text: string;
  /** Without an action (e.g. an earlier month cannot be submitted by this person) — only text with a tag. */
  readonly action?: string | undefined;
  readonly onAction?: (() => void) | undefined;
  readonly kind: string;
}): JSX.Element {
  return (
    <div className="ecr-head-warn" data-testid="document-head-warn" data-warn={kind} data-tone={tone}>
      <span className="ecr-head-warn-tag" data-tone={tone}>
        {tone === 'problem' ? t('document.head.tag.problem') : t('document.head.tag.check')}
      </span>
      <span data-testid={textTestId}>{text}</span>
      {action !== undefined && onAction !== undefined && (
        <>
          <span aria-hidden="true">·</span>
          <UnstyledButton className="ecr-head-link" onClick={onAction} data-testid={`document-head-warn-${kind}`}>
            {action}
          </UnstyledButton>
        </>
      )}
    </div>
  );
}

/** /** Short decision summary (flaw 4): "Mar 2026 approved. Opened next waiting month: May 2026." */
export function ResultRow({ children }: { readonly children: ReactNode }): JSX.Element {
  return (
    <div className="ecr-head-result" role="status" data-testid="document-head-result">
      <span aria-hidden="true">✓</span>
      {children}
    </div>
  );
}
