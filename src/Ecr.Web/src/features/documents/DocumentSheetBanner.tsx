import { type JSX } from 'react';
import { Badge, Button, VisuallyHidden } from '@mantine/core';
import { requestChatFocus, requestChatOpen } from '@/features/tableChat/chatStore';
import { badgeLook } from '@/shared/ui/StatusBadge';
import { isEventOfSheet, useWorkflowHistory, type WorkflowEvent } from '@/features/workflow/api';
import { formatDate } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import type { InputClosedMark } from './sheetCopies/sheetGroups';
import { DocumentLockBanner } from './DocumentLockBanner';
import { usePeriodName, type PeriodName } from './documentPeriod';
import type { DocumentLock } from './documentLock';

interface DocumentSheetBannerProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** Code of the active sheet (visible to this role). */
  readonly sheetCode: string;
  /** ✎ RS: Id of the active sheet's copy; `null`/unset — the original. */
  readonly sheetCopyId?: number | null;
  /** State of the active sheet for the period. */
  readonly state: string;
  readonly lock: DocumentLock | null;
  /** This person can approve or reject the submitted sheet. */
  readonly canDecide: boolean;
  /**
   * ✎ UAT-recalc-ux: the submitted sheet was recalculated AFTER submission. ✎ doc-head-a2: the mark is drawn by the header as a "CHECK ·
   * Recalculated after submit · Compare with submitted" line (`DocumentActionBar`); here the prop is only accepted.
   */
  readonly recalculatedAfterSubmission?: boolean;
  /**
   * ✎ recalc-window (human decision 12.12): a draft was recalculated in a month CLOSED for input (GET /documents/{id} →
   * sheets[].recalculatedAfterInputClosed): numbers of the closed month shifted — the mark is the trace. Disappears when the sheet is submitted.
   */
  readonly inputClosedMark?: InputClosedMark | null;
  /** Acceptance 08.11 (i1): the closed-period action for `DocumentLockBanner`. */
  readonly periodAction?: JSX.Element | null;
  /** ✎ LAND-YEAR L7a: "year" document — wider banner reasons are named "Year YYYY" (`DocumentLockBanner`). */
  readonly yearLayout?: boolean;
  /**
   * ✎ D-6: "year" document — the submitted or approved MONTH the banner is about (the human decision target, otherwise the earliest
   * submitted / approved); `canDecide` — this person decides it. `null` — there is no such month (or not known yet).
   * `undefined` — not a year layout: the banner is about the sheet for the page period, as before.
   */
  readonly monthTarget?:
    | { readonly periodKey: number; readonly state: 'Submitted' | 'Approved'; readonly canDecide: boolean }
    | null
    | undefined;
  /**
   * ✎ fx-returned-reason-year-strip: "year" document — the month the header SHOWS (strip, column mark, link) and its state. The reason of
   * a return and "Reply" belong to it, not to the month the page is anchored to. Unset — no month strip: the page period, as before.
   */
  readonly chosenMonth?: { readonly periodKey: number; readonly status: string | null } | undefined;
  /**
   * ✎ DOCUX L8 (human decision Q7): the permanent states "Submitted / Approved … by …" — a CHIP in the status row (`chips`), not a banner;
   * banners that require action (wider locks, "Rejected" with a reason) — under the action row (`alerts`). `all` — both.
   */
  readonly part?: 'all' | 'chips' | 'alerts';
}

/**
 * Sheet state banner with the "who, when, what next" context (UI-26; mockup
 * `docs/design/hybrid/screen-document.js`, `renderBanner`): "Submitted
 * 17 Sep 2026 by D. Akhmetova" and the next step for this role.
 *
 * ⚠ Wider reasons (`F-18`: archived project, closed or not-open period)
 * and sheets without context — as before `DocumentLockBanner`: they matter more
 * than the sheet state. The text of a submitted and approved sheet stays the same
 * sentence from the manual (section 5.3), with only a heading and a step added.
 *
 * ⛔ Who and when — only from the transition log (`BE-11`) of THIS sheet: the newest
 * event with `toState === state`. No log (loading, failure, empty)
 * — a heading without "who/when", not an invented name. The code is only of the active
 * visible sheet, so a sheet hidden from the role does not get here.
 */
export function DocumentSheetBanner(props: DocumentSheetBannerProps): JSX.Element | null {
  const periodLabel = usePeriodName();
  const banner = <SheetBannerBody {...props} />;
  // The draft mark — in the "chips" part (status row), next to any banner or without one.
  const mark = props.inputClosedMark ?? null;
  if (mark === null || props.part === 'alerts') return banner;

  const { tone, text, hint } = inputClosedWords(mark, periodLabel);
  const warn = badgeLook(tone);
  return (
    <>
      {banner}
      <Badge
        size="sm"
        variant="transparent"
        radius="xs"
        c={warn.text}
        bg={warn.bg}
        styles={{ root: { textTransform: 'none', letterSpacing: 'normal', fontWeight: 700 } }}
        title={hint}
        data-recalculated-after-input-closed={mark.kind ?? ''}
      >
        {text}
        <VisuallyHidden>{`: ${hint}`}</VisuallyHidden>
      </Badge>
    </>
  );
}

/** A number of the closed month itself changed: check it. Only figures of the year kept in it changed: information, the cause is named when it is one other month. */
function inputClosedWords(mark: InputClosedMark, periodLabel: PeriodName): { tone: 'warning' | 'info'; text: string; hint: string } {
  const month = periodLabel(mark.periodKey);
  if (mark.kind === 'yearTotal') {
    return {
      tone: 'info',
      text:
        mark.causePeriodKey === null
          ? t('sheet.inputClosedYearTotalOther')
          : t('sheet.inputClosedYearTotal', { cause: periodLabel(mark.causePeriodKey) }),
      hint: t('sheet.inputClosedYearTotalHint', { month }),
    };
  }

  return {
    tone: 'warning',
    text: mark.kind === 'month' ? t('sheet.inputClosedMonth', { month }) : t('sheet.recalculatedAfterInputClosed'),
    hint: t('sheet.recalculatedAfterInputClosedHint'),
  };
}

function SheetBannerBody({
  documentId,
  periodKey,
  sheetCode,
  sheetCopyId = null,
  state,
  lock,
  canDecide,
  periodAction = null,
  yearLayout = false,
  monthTarget,
  chosenMonth,
  part = 'all',
}: DocumentSheetBannerProps): JSX.Element | null {
  const chips = part !== 'alerts';
  const alerts = part !== 'chips';
  if (chosenMonth !== undefined) {
    const common = { documentId, sheetCode, sheetCopyId, yearOf: periodKey };

    return (
      <>
        {alerts && widerLock(lock) && <DocumentLockBanner lock={lock} periodKey={periodKey} periodAction={periodAction} yearLayout={yearLayout} />}
        {alerts && chosenMonth.status === 'Rejected' && (
          <SheetStateBanner {...common} periodKey={chosenMonth.periodKey} state="Rejected" canDecide={false} month />
        )}
        {alerts && chosenMonth.status === 'Draft' && !widerLock(lock) && <ReturnedBanner {...common} periodKey={chosenMonth.periodKey} />}
        {chips && !widerLock(lock) && monthTarget !== undefined && monthTarget !== null && (
          <SheetStateBanner {...common} periodKey={monthTarget.periodKey} state={monthTarget.state} canDecide={monthTarget.canDecide} month />
        )}
      </>
    );
  }

  // ✎ fx-doc-workflow-ux AC-0 (A-06): a draft returned to work ("Return for edits") — a banner with the reason, as with Reject.
  const returned =
    alerts && state === 'Draft' && !widerLock(lock) ? (
      <ReturnedBanner documentId={documentId} periodKey={periodKey} sheetCode={sheetCode} sheetCopyId={sheetCopyId} />
    ) : null;
  // ✎ D-6: year layout — each month has its own state: the banner speaks about a MONTH, not "sheet submitted, editing closed".
  if (monthTarget !== undefined && !widerLock(lock)) {
    const rejected = state === 'Rejected';
    if (!rejected && monthTarget === null) return returned;

    return (
      <>
        {returned}
        {/* A rejected anchor stays visible together with the reason — even when another month is submitted. */}
        {rejected && alerts && (
          <SheetStateBanner
            documentId={documentId}
            periodKey={periodKey}
            sheetCode={sheetCode}
            sheetCopyId={sheetCopyId}
            state="Rejected"
            canDecide={false}
            month
          />
        )}
        {monthTarget !== null && chips && (
          <SheetStateBanner
            documentId={documentId}
            periodKey={monthTarget.periodKey}
            sheetCode={sheetCode}
            sheetCopyId={sheetCopyId}
            state={monthTarget.state}
            canDecide={monthTarget.canDecide}
            month
          />
        )}
      </>
    );
  }

  const contextual =
    !widerLock(lock) && (lock === 'sheetSubmitted' || lock === 'sheetApproved' || state === 'Rejected');

  if (!contextual) {
    if (!alerts) return null;
    return (
      <>
        {returned}
        <DocumentLockBanner lock={lock} periodKey={periodKey} periodAction={periodAction} yearLayout={yearLayout} />
      </>
    );
  }

  const contextualState = lock === 'sheetSubmitted' ? 'Submitted' : lock === 'sheetApproved' ? 'Approved' : 'Rejected';
  if (contextualState === 'Rejected' ? !alerts : !chips) return null;

  return (
    <SheetStateBanner
      documentId={documentId}
      periodKey={periodKey}
      sheetCode={sheetCode}
      sheetCopyId={sheetCopyId}
      state={lock === 'sheetSubmitted' ? 'Submitted' : lock === 'sheetApproved' ? 'Approved' : 'Rejected'}
      canDecide={canDecide}
      month={false}
    />
  );
}

/**
 * Banner of one sheet state for a period: who and when (the transition log of this period), what next for this role.
 * ✎ D-6: `month` — year layout: the heading names the month, and the text speaks about the month column, not the whole sheet.
 */
function SheetStateBanner({
  documentId,
  periodKey,
  sheetCode,
  sheetCopyId,
  state,
  canDecide,
  month,
  yearOf,
}: {
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheetCode: string;
  readonly sheetCopyId: number | null;
  readonly state: 'Submitted' | 'Approved' | 'Rejected';
  readonly canDecide: boolean;
  readonly month: boolean;
  readonly yearOf?: number;
}): JSX.Element {
  const history = useMonthHistory(documentId, periodKey, sheetCode, sheetCopyId, yearOf, state);
  const periodLabel = usePeriodName();
  const period = periodLabel(periodKey);
  // ✎ D-6: "Submitted 17 Sep by D. Akhmetova · April 2026" — the month in the heading, so it does not read as about the anchor.
  const monthSuffix = month ? ` · ${period}` : '';

  const event = latestInto(history, sheetCode, sheetCopyId, state);
  const who = event === null ? null : { name: event.byDisplayName, date: formatDate(event.at) };
  const lock = state === 'Submitted' ? 'sheetSubmitted' : state === 'Approved' ? 'sheetApproved' : undefined;

  // ✎ doc-head-a2 (mockup A″): the month state is already told by the header chip (`MonthHead`), so here — only "who · when" ("D. Akhmetova ·
  // 15 Dec"), without an explanatory sentence (it repeated the buttons). No log — we invent nothing (only the hidden state).
  if (state === 'Submitted' || state === 'Approved') {
    const title =
      state === 'Submitted'
        ? (who === null ? t('document.banner.submitted') : t('document.banner.submittedBy', who)) + monthSuffix
        : (who === null ? t('document.banner.approved') : t('document.banner.approvedBy', who)) + monthSuffix;

    return (
      <span
        className="ecr-head-sig"
        data-testid="document-sheet-banner"
        data-document-lock={lock}
        data-banner-period={month ? periodKey : undefined}
        data-sheet-state-chip={state}
        data-can-decide={canDecide || undefined}
        // No room for the name: the date stays (`useHeadFit`), the whole text is in the hint.
        data-short={who?.date}
        title={title}
      >
        {who === null ? <VisuallyHidden>{title}</VisuallyHidden> : t('document.head.whoWhen', who)}
      </span>
    );
  }

  // Rejected: the sheet is editable again — the banner states the reason and what to do next.
  const reason = event?.reason ?? '';

  return (
    <ReturnCallout
      title={(who === null ? t('document.banner.rejected') : t('document.banner.rejectedBy', who)) + monthSuffix}
      reason={reason}
      next={t('document.banner.rejectedNext')}
      data={{ 'data-banner-period': month ? String(periodKey) : undefined }}
    />
  );
}

/**
 * ✎ doc-head-a2 (mockup A″, defect 5): return — ONE line "<who/when>: "reason"" + "Reply", which opens the Discussion
 * (both the reply and the history are there). No reason — the next step in words. Long text — with an ellipsis, full — in `title`.
 */
function ReturnCallout({
  title,
  reason,
  next,
  data,
}: {
  readonly title: string;
  readonly reason: string;
  readonly next: string;
  readonly data: Record<string, string | undefined>;
}): JSX.Element {
  const text = reason.length > 0 ? `«${reason}»` : next;
  return (
    <div className="ecr-head-callout" role="status" data-testid="document-sheet-banner" {...data}>
      <span className="ecr-head-callout-text" title={`${title}: ${text}`}>
        <b>{`${title}:`}</b>{' '}
        <span data-testid={reason.length > 0 ? 'document-banner-reason' : undefined}>{text}</span>
      </span>
      <Button
        size="xs"
        variant="default"
        data-testid="document-head-reply"
        onClick={() => {
          requestChatFocus();
          requestChatOpen();
        }}
      >
        {t('document.head.reply')}
      </Button>
    </div>
  );
}

/**
 * ✎ fx-doc-workflow-ux AC-0 (A-06): "Return for edits" left the author a plain draft without a reason (it was only in History).
 * The banner — when the NEWEST event of this sheet is `Reopen` into `Draft` (any later event, including a new submission, removes it).
 */
function ReturnedBanner({
  documentId,
  periodKey,
  sheetCode,
  sheetCopyId,
  yearOf,
}: {
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheetCode: string;
  readonly sheetCopyId: number | null;
  readonly yearOf?: number;
}): JSX.Element | null {
  const history = useMonthHistory(documentId, periodKey, sheetCode, sheetCopyId, yearOf, 'Draft');
  const latest = Array.isArray(history)
    ? (history.find((event) => isEventOfSheet(event, sheetCode, sheetCopyId)) ?? null)
    : null;
  if (latest === null || latest.action !== 'Reopen' || latest.toState !== 'Draft') return null;

  return (
    <ReturnCallout
      title={t('document.banner.returnedBy', { date: formatDate(latest.at), name: latest.byDisplayName })}
      reason={latest.reason ?? ''}
      next={t('document.banner.returnedNext')}
      data={{ 'data-banner-kind': 'returned' }}
    />
  );
}

/** A reason wider than the sheet state (`F-18`). */
function widerLock(lock: DocumentLock | null): boolean {
  return lock === 'projectArchived' || lock === 'periodClosed' || lock === 'periodNotOpen';
}

/**
 * Events of one month. In a "year" document (`yearOf` — its page period) they come from ONE request for the whole year, so choosing
 * another month asks the server for nothing.
 *
 * ⛔ The year's answer holds only the newest events, of all sheets together, and may be older than the month's state. It is trusted only when
 * the NEWEST event of THIS sheet in this month led into the state the month has; otherwise the month is asked for by itself. (Review of
 * #1502: events of other sheets hid that ours was gone, and an older reason could stand there as the present one.)
 * A draft may have no event at all: it is asked for only when the server says the answer was cut (`olderOmitted` on its oldest event).
 */
function useMonthHistory(
  documentId: number,
  periodKey: number,
  sheetCode: string,
  sheetCopyId: number | null,
  yearOf: number | undefined,
  state: string,
): readonly WorkflowEvent[] | undefined {
  const { data } = useWorkflowHistory(documentId, yearOf ?? periodKey, true, sheetCopyId, yearOf !== undefined);
  const own = yearOf === undefined || !Array.isArray(data) ? data : data.filter((event) => event.periodKey === periodKey);
  const newest = Array.isArray(own) ? own.find((event) => isEventOfSheet(event, sheetCode, sheetCopyId)) : undefined;
  const missing =
    yearOf !== undefined && Array.isArray(data) && newest?.toState !== state && (state !== 'Draft' || newest !== undefined || data.at(-1)?.olderOmitted === true);
  const single = useWorkflowHistory(documentId, periodKey, missing, sheetCopyId);

  return missing ? single.data : own;
}

/** Reason of the last return of every month of the year that has one — for the hint of the month strip. */
export function returnReasonsOf(events: readonly WorkflowEvent[] | undefined, sheetCode: string, sheetCopyId: number | null): ReadonlyMap<number, string> {
  const reasons = new Map<number, string>();
  if (!Array.isArray(events)) return reasons;
  const seen = new Set<number>();
  for (const event of events as readonly WorkflowEvent[]) {
    const month = event.periodKey ?? null;
    if (month === null || seen.has(month) || !isEventOfSheet(event, sheetCode, sheetCopyId)) continue;
    // Only the newest event of the month speaks: the reason of an earlier return is not the present one.
    seen.add(month);
    if (event.toState === 'Rejected') reasons.set(month, event.reason ?? '');
  }

  return reasons;
}

/** The newest transition event of the sheet into this state (the log — newest first). */
function latestInto(
  events: readonly WorkflowEvent[] | undefined,
  sheetCode: string,
  sheetCopyId: number | null,
  state: string,
): WorkflowEvent | null {
  // ⚠ The response is not an array (older server, stub) — there is no log.
  if (!Array.isArray(events)) return null;

  return events.find((event) => isEventOfSheet(event, sheetCode, sheetCopyId) && event.toState === state) ?? null;
}
