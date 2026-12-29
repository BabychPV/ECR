import { Suspense, useEffect, useId, useMemo, useRef, useState, type JSX, type MouseEvent, type ReactNode, type RefObject } from 'react';
import { createPortal } from 'react-dom';
import { Button, Menu, Text, UnstyledButton } from '@mantine/core';
import type { InputClosedMark } from './sheetCopies/sheetGroups';
import { useDocumentMenuItems } from './documentMenuItems';
import { exportFormatOptions, type ExportFormat } from '@/features/export/exportFormat';
import { decisionLabel, RecalculateKbd, submitLabel, useSheetActions, type SheetActionsModel } from '@/features/workflow/SheetActions';
import { Hint } from '@/shared/ui/Hint';
import { usePeriodName, type PeriodName } from './documentPeriod';
import type { DocumentLock } from './documentLock';
import { useQueryClient } from '@tanstack/react-query';
import { useWorkflowHistory, workflowHistoryQuery } from '@/features/workflow/api';
import { DocumentSheetBanner, returnReasonsOf } from './DocumentSheetBanner';
import { DocumentSaveState } from './DocumentSaveState';
import { DocumentToolbar } from './DocumentToolbar';
// ✎ doc-head-a2 (mockup A″, defect 8): the ▾ next to the primary action (`SubmitPeriodPicker`, `DecisionPeriodPicker`) was removed — the month
// is chosen in the strip, via the «Waiting for you» chip or in «More» («Submit another month» / «Approve or return another month»).
import { useActionMonth, type MonthInAddress } from './useActionMonth';
import { DueText, MonthHead, MonthStrip, ResultRow, RoleText, WarnRow, type WaitingKind } from './header/DocumentHeadParts';
import { afterApproveOf, dueOf, nextWaitingOf, roleLineOf, type HeadPeriod } from './header/headModel';
import { requestCompareVersions, useRequiredHeader } from './header/headSignals';
import { headSlotRef, useHeadSlot } from './header/headSlots';
import { requestIssuesTab } from './notices/useOpenStatus';
import { useStaleResultsReminder, type StaleReminderState } from './useStaleResultsReminder';
import { useApprovedChangedLater } from './calcStatus/useDocumentCalcStatus';
import { useWaitingMonths } from '@/features/grid/waitingMarks';
import { publishIssueReopenAction } from './issues/issueReopenAction';
import { publishIssueRecalcAction } from './issues/issueRecalcAction';
import { SourceRefreshItem, SourceRefreshLine } from './sourceRefresh/SourceRefresh';
import { t } from '@/shared/i18n';
import { InlineNotLoaded, PanelNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

// ⚠ `import()` — the same chunk as before in `DocumentPage` (`D-132`): the import
// is not needed at the moment of the first paint of the page.
const ImportPanel = lazyPart(async () => ({ default: (await import('@/features/import/ImportPanel')).ImportPanel }), PanelNotLoaded);
// ✎ DOCUX L4: calculation state chip (instead of the «Calculation results are out of date» banner) — a separate chunk (`D-132`).
const CalcStatusChip = lazyPart(async () => ({ default: (await import('./calcStatus/CalcStatusChip')).CalcStatusChip }), InlineNotLoaded);
// Export (task, polling, toast with a link) — a separate chunk, loaded with the first run (`D-132`).
const loadExportButton = () => import('@/features/export/ExportButton');
const ExportButton = lazyPart(async () => ({ default: (await loadExportButton()).ExportButton }), InlineNotLoaded);

/** What the page knows about the document and the sheet for the actions row. */
interface DocumentActionBarProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheetDefId: number;
  /** Code of the active sheet — for the «who, when» banner (UI-26). */
  readonly sheetCode: string;
  /** RS: copy of the active sheet; `null`/unset — the original. */
  readonly sheetCopyId?: number | null;
  readonly sheetName: string;
  /** State of the active sheet for the period. */
  readonly state: string;
  readonly lock: DocumentLock | null;
  /** Grids are not editable (sheet state or `F-18`). */
  readonly readOnly: boolean;
  /** Language of the export workbook. */
  readonly language: string;
  readonly canImport: boolean;
  readonly canExport: boolean;
  /** Methodology numbers are out of date: the recalculation item in «More» is called «Recalculate calculations». */
  readonly calculationsStale?: boolean;
  /** Check: only reads what is saved. */
  readonly validate: { readonly loading: boolean; readonly run: () => void };
  /** Rare document actions (key change, version transfer, deletion) — at the end of the menu. */
  readonly documentItems: readonly (JSX.Element | null)[];
  /** Left part of the row: sheet chip, progress, save state. */
  readonly status?: ReactNode;
  /** Methodology results are out of date (derived by the server; `null`/absent — no banner). */
  readonly resultsStale?: boolean | null;
  /** Since when it is out of date (UTC ISO); `null`/absent — no date. */
  readonly resultsStaleSince?: string | null;
  /** ✎ DOCUX: there are calculation issues (messages row) — the «Calculated with issues» chip, not «✓ Calculated». */
  readonly calcIssues?: boolean;
  /** ✎ submitted-months AC-4: calculation issues are still loading — the calculation chip does not say «Calculated». */
  readonly calcIssuesPending?: boolean;
  /** Owner of the «leaving with stale results» reminder is the page (N3-08); without it the row itself reminds. */
  readonly staleReminderHost?: RefObject<StaleReminderState>;
  /** ✎ UAT-recalc-ux: a submitted sheet was recalculated after submission — a mark in the banner for the approver. */
  readonly recalculatedAfterSubmission?: boolean;
  /** ✎ recalc-window: the draft was recalculated in a month closed for input — a mark next to the banner and a hint in the calculation chip. */
  readonly recalculatedAfterInputClosed?: boolean;
  /** The same for every closed month of the year, with what changed in it: the mark of the month on the screen is shown. */
  readonly inputClosedMarks?: readonly InputClosedMark[];
  /** Acceptance 08.11 (i1): action of the closed-period banner — «Reopen … for this document…». */
  readonly periodAction?: JSX.Element | null;
  /** ✎ LAND-YEAR L7a: a «year» document — the lock banner says «Year YYYY» instead of the anchor month. */
  readonly yearLayout?: boolean;
  /** ✎ D-6: month from the approval queue link (`?decide=`) — the default «Approve» target, if it awaits approval. */
  readonly decideMonth?: number | null;
  /** The month chosen in the address of the page (yearly document); absent — the bar keeps its own choice. */
  readonly monthInAddress?: MonthInAddress | null;
  /** The month the header names (year document): a table of source events shows the same one. */
  readonly onShownMonth?: ((periodKey: number) => void) | undefined;
  /** ✎ D-6: `?decide` was applied (or the sheet changed) — the page removes it from the address. */
  readonly onDecideConsumed?: () => void;
  /** ✎ B143 (B75): a template without submission and approval — no state chip and no process row («Nothing to do»). */
  readonly workflowOff?: boolean;
  /** ✎ doc-head-a2: project calendar — the «Due …» deadline and period state in the strip (Late, lock); empty — no deadline. */
  readonly periods?: readonly HeadPeriod[];
  /** ✎ doc-head-a2: months open for THIS document (`reopenedPeriods`) — ↺ in the strip, without «Due». */
  readonly reopenedMonths?: readonly number[];
  /**
   * ✎ doc-head-a2 (defect 3): approved months whose source changed after approval (`sourceChangedPeriods` or the reason
   * of the calculation issues `sourceChangedAt`) — the row «PROBLEM · Source changed after approval · Review changes».
   */
  readonly sourceChangedMonths?: readonly number[];
}

/**
 * Document actions per the mockup (UI-14; `docs/design/hybrid/screen-document.js`,
 * `renderActions`): Draft — «Validate · More · Submit»; Submitted for the
 * approver — «Reject · More · Approve»; approved — «Return for edits ·
 * More». Import, export (formats), recalculation, recall and rare document
 * actions — in «More».
 *
 * ⛔ WHICH actions are allowed is decided by `useSheetActions` (state, right, grant,
 * simulation, `F-18`, A2-08 «the author does not approve their own»), here only the layout.
 * Import and export stay mounted OUTSIDE the menu (file field, preview
 * dialog, export task tracking): the menu unmounts its content as soon as it
 * closes, and the items only trigger them.
 */
export function DocumentActionBar({
  documentId,
  periodKey,
  sheetDefId,
  sheetCode,
  sheetCopyId = null,
  sheetName,
  state,
  lock,
  readOnly,
  language,
  canImport,
  canExport,
  calculationsStale = false,
  recalculatedAfterSubmission = false,
  recalculatedAfterInputClosed = false,
  inputClosedMarks = [],
  validate,
  documentItems,
  status,
  resultsStale,
  resultsStaleSince,
  calcIssues = false,
  calcIssuesPending = false,
  staleReminderHost,
  periodAction = null,
  yearLayout = false,
  decideMonth = null,
  monthInAddress = null,
  onShownMonth,
  onDecideConsumed,
  workflowOff = false,
  periods = NoPeriods,
  reopenedMonths = NoMonths,
  sourceChangedMonths = NoMonths,
}: DocumentActionBarProps): JSX.Element {
  // ✎ perf-live-doc96 (D-132 budget): «More» items from the page's lazy `DocumentMenuActionsHost` — after the passed ones.
  const publishedItems = useDocumentMenuItems();
  const periodLabel = usePeriodName();
  const actions = useSheetActions({
    documentId,
    sheetDefId,
    sheetCopyId,
    sheetName,
    sheetCode,
    periodKey,
    state,
    lock,
    yearLayout,
    decideMonth,
    onDecideConsumed,
  });
  useStaleResultsReminder(documentId, resultsStale === true, actions.recalculate !== null, staleReminderHost);
  // ✎ issue-recalc-action: the same recalculation action — for the Issues item «results are out of date» (the inspector is a neighbour, not a descendant).
  // No dependency list: `run` is fresh on every render, and the snapshot for subscribers changes only when something visible changed.
  useEffect(() => {
    const recalculate = actions.recalculate;
    publishIssueRecalcAction(
      recalculate === null
        ? null
        : { loading: recalculate.loading, running: recalculate.running, blockedReason: recalculate.blockedReason, run: recalculate.run },
    );
  });
  useEffect(() => {
    const reopen = actions.reopen;
    publishIssueReopenAction(reopen === null ? null : { months: reopen.periodKey === null ? [periodKey] : reopen.options, ask: reopen.askFor });
  });
  useEffect(
    () => () => {
      publishIssueRecalcAction(null);
      publishIssueReopenAction(null);
    },
    [],
  );
  // ✎ D-441 CLS: until the server answers WHETHER and WHICH period to submit, the final shape of the actions row is unknown
  // (a «Submit: <period>» button, ▾, «Next to submit: …» or nothing) — a skeleton instead of the actions (`DocumentToolbar`,
  // `ActionsPlaceholder`). The decision lives in the model (`useSheetActions().submitPending`):
  // - only the FIRST response and only the first attempt: a failure with retries does not keep the actions hidden; `isLoading`, not
  //   `isPending`: without a network the query is paused and the skeleton would hang forever;
  // - ✎ a sheet/period change does NOT bring the skeleton: the previous key's response stays (`keepPreviousData`), the row is
  //   in place, and «Submit» is unavailable (`submit.checking`) until the new target arrives;
  // - ✎ a person without the submit right does not see the skeleton: they will not get «Submit» whatever the response.
  // ✎ D-6 (item 5): the yearly layout — also while month states and rights are unknown (no decision actions yet, a skeleton holds the place).
  const actionsPending = actions.submitPending || actions.decisionPending;
  // ✎ LIVE-STATUS: a foreign transition, the new state is on the way — process buttons are in place but unavailable (focus stays).
  const staleProps = actions.stale ? { 'data-disabled': true, 'aria-disabled': true } : {};
  const queryClient = useQueryClient();
  const sourceValues = useWaitingMonths();
  const changedLater = useApprovedChangedLater(documentId, periodKey);
  const month = useActionMonth(documentId, sheetDefId, actions, decideMonth, monthInAddress);
  // ✎ P-1204-ACTION-BAR-A: a yearly document — actions only of the SELECTED month and without its name; the rest — as before.
  const eff = month.active
    ? {
        submit: actions.submit !== null && actions.submit.periodKey === month.selected ? actions.submit : null,
        approve: actions.approve !== null && actions.approve.periodKey === month.selected ? actions.approve : null,
        reject: actions.reject !== null && actions.reject.periodKey === month.selected ? actions.reject : null,
        reopen: actions.reopen !== null && actions.reopen.periodKey === month.selected ? actions.reopen : null,
        recall: actions.recall.filter((recall) => recall.periodKey === month.selected),
      }
    : { submit: actions.submit, approve: actions.approve, reject: actions.reject, reopen: actions.reopen, recall: actions.recall };
  const labelPeriod = (key: number | null): number | null => (month.active ? null : key);

  /*
   * ✎ doc-header-redesign (mockup v5): the header shows ONE month — the one selected in the strip (yearly document) or the page period — and
   * its state. If there is no month with this person's actions — the month the banner talked about until then (the earliest submitted, then approved,
   * `monthBanner`), otherwise the page period if it is among the months, otherwise the first. State — only from the server response
   * (`monthColumns`), before it — unknown (`null`).
   */
  const shownMonth: number | null = month.active
    ? (month.selected ??
      actions.monthBanner?.periodKey ??
      (actions.monthStates.some((m) => m.periodKey === periodKey) ? periodKey : (actions.monthStates[0]?.periodKey ?? null)))
    : periodKey;
  useEffect(() => {
    if (month.active && shownMonth !== null) onShownMonth?.(shownMonth);
  }, [month.active, shownMonth, onShownMonth]);
  const shownStatus: string | null = month.active
    ? (actions.monthStates.find((m) => m.periodKey === shownMonth)?.status ?? null)
    : state;
  const headActions = { submit: eff.submit !== null, decide: eff.approve !== null || eff.reject !== null, reopen: eff.reopen !== null };
  // ✎ doc-head-a2 (defect 7): the role in words only where there is no action or only one («You can return this month»), without «Read-only».
  const roleLine = actionsPending ? null : roleLineOf(shownStatus, headActions, workflowOff);
  // ✎ doc-head-a2 (defect 6): «Due <date>» of the header month — from the project calendar (`graceEndsAt`), only while it still has to be submitted.
  const dueMonth = shownMonth ?? periodKey;
  const due = dueOf(
    periods.find((period) => period.periodKey === dueMonth),
    workflowOff ? null : shownStatus,
    new Date(),
    reopenedMonths.includes(dueMonth),
  );
  const acceptsSubmit = (key: number): boolean => {
    if (!(actions.submit?.options ?? []).includes(key)) return false;
    const state = periods.find((period) => period.periodKey === key)?.state ?? null;
    return state === null || state === 'Open' || state === 'Grace' || reopenedMonths.includes(key);
  };
  // ✎ doc-head-a2 (review L): the decision summary lives while the person is on the month the decision took them to; any month change
  // (strip, column marker, `?decide`, «Waiting for you») removes it — `at` is compared with `month.selected`.
  const [result, setResult] = useState<{
    readonly sheetDefId: number;
    readonly approved: number;
    readonly next: number | null;
    readonly at: number | null;
  } | null>(null);
  const choose = (key: number): void => {
    setResult(null);
    month.choose(key);
  };
  const seenApproval = useRef(actions.lastApproved?.seq ?? 0);
  const approvedSeq = actions.lastApproved?.seq ?? 0;
  useEffect(() => {
    const last = actions.lastApproved;
    if (last === null || last.seq === seenApproval.current) return;
    seenApproval.current = last.seq;
    // After «Approve» — the next month awaiting this person (approval cannot be undone, so no Undo: only the summary).
    const next = month.active ? afterApproveOf(actions.approve?.options ?? [], last.periodKey) : null;
    if (next !== null) month.choose(next);
    setResult({ sheetDefId, approved: last.periodKey, next, at: next ?? month.selected });
  }, [approvedSeq]);
  const shownResult =
    result !== null && result.sheetDefId === sheetDefId && (!month.active || result.at === month.selected) ? result : null;
  // «Can be returned via Return for edits» — only for the one to whom the server gives the return of this month.
  const canUndoResult = shownResult !== null && (actions.reopen?.options ?? []).includes(shownResult.approved);
  const requiredHeader = useRequiredHeader();
  const stripSlot = useHeadSlot('strip');
  // «Submitted … by …» / «Approved … by …» — about the header month (yearly document), not about the earliest submitted.
  const factTarget = !yearLayout
    ? undefined
    : !month.active
      ? actions.monthBanner
      : shownMonth !== null && (shownStatus === 'Submitted' || shownStatus === 'Approved')
        ? { periodKey: shownMonth, state: shownStatus as 'Submitted' | 'Approved', canDecide: headActions.decide }
        : null;
  // ✎ fx-returned-reason-year-strip: status, reason and «Reply» — all about the month the header shows.
  // While the months are on their way nothing is said: the page's own month may not be the one that will be shown.
  const chosenMonth =
    !yearLayout || (!month.active && !actionsPending) || shownMonth === null
      ? undefined
      : { periodKey: shownMonth, status: month.active ? shownStatus : null };
  // The hint of a returned month in the strip names the reason; the same year request as the banner's.
  const someReturned = chosenMonth !== undefined && actions.monthStates.some((m) => m.status === 'Rejected');
  const yearHistory = useWorkflowHistory(documentId, periodKey, someReturned, sheetCopyId ?? null, true);
  // The states of the months are polled, the history is not: a month somebody returned meanwhile needs its reason. No change - no request.
  const stateSignature = chosenMonth === undefined ? null : actions.monthStates.flatMap((m) => [m.periodKey, m.status]).join();
  const knownStates = useRef<{ readonly of: string; readonly signature: string } | null>(null);
  useEffect(() => {
    if (stateSignature === null || stateSignature === '') return;
    const of = `${String(documentId)}:${String(periodKey)}:${String(sheetDefId)}:${String(sheetCopyId)}`;
    const before = knownStates.current;
    knownStates.current = { of, signature: stateSignature };
    if (before === null || before.of !== of || before.signature === stateSignature) return;
    void queryClient.invalidateQueries({ queryKey: workflowHistoryQuery(documentId, periodKey, sheetCopyId ?? null, true).queryKey, exact: true });
  }, [queryClient, documentId, periodKey, sheetDefId, sheetCopyId, stateSignature]);
  const returnReasons = useMemo(
    () => returnReasonsOf(someReturned ? yearHistory.data : undefined, sheetCode, sheetCopyId ?? null),
    [someReturned, yearHistory.data, sheetCode, sheetCopyId],
  );
  const openImport = useRef<((returnTo?: HTMLElement | null) => void) | null>(null);
  const startExport = useExportStarter();

  // ✎ P-1201-SUBMIT-LOCK: on a submitted sheet nobody has import (D-445 cancelled).
  const showImport = canImport && !readOnly;

  // ⚠ «Validate» hides in the menu only where the panel is occupied by the approver's
  // decision or a return to work (mockup: «Reject · More · Approve»,
  // «Return for edits · More»); on a draft and where there are no process actions
  // (view, closed period) the check stays visible.
  const validateVisible =
    eff.submit !== null || (eff.approve === null && eff.reject === null && eff.reopen === null);

  const validateButton = (
    <Button variant="default" loading={validate.loading} onClick={validate.run}>
      {t('document.validate')}
    </Button>
  );

  // ⛔ One primary action (L1): submission or approval — never both; submitPrimary is also needed by the menu below.
  const submitPrimary = eff.submit !== null && eff.approve === null;

  // ✎ doc-head-a2 (defect 2): the reason the primary action is unavailable — the same one the server will refuse with: own recalculation is in progress
  // (`ownRecalculationPending`), the HSE400 source month is not approved, empty required header fields (`ECR-HDR-0422`).
  const whyId = useId();
  const submitWait = submitPrimary && eff.submit !== null && !eff.submit.checking ? eff.submit.waitText : null;
  const approveWait = eff.approve !== null ? eff.approve.waitText : null;
  const requiredMissing = submitPrimary && submitWait === null && requiredHeader !== null ? requiredHeader.missing : 0;
  const recalculateFirst = submitWait !== null && eff.submit?.recalculateFirst === true ? actions.recalculate : null;
  const blockReason =
    recalculateFirst !== null ? (
      <UnstyledButton
        className="ecr-head-link"
        id={whyId}
        data-testid="document-head-recalculate-first"
        disabled={recalculateFirst.loading}
        onClick={recalculateFirst.run}
      >
        {t('document.head.recalculateFirst')}
      </UnstyledButton>
    ) : submitWait !== null || approveWait !== null ? (
      <span className="ecr-head-block" id={whyId} data-testid="document-head-block-reason">
        {submitWait ?? approveWait}
      </span>
    ) : requiredMissing > 0 && requiredHeader !== null ? (
      <UnstyledButton
        className="ecr-head-link"
        id={whyId}
        data-testid="document-head-fill-required"
        onClick={requiredHeader.reveal}
      >
        {t('document.head.fillRequired', { count: requiredMissing })}
      </UnstyledButton>
    ) : null;

  const items: (JSX.Element | null)[] = [
    validateVisible ? null : (
      <Menu.Item key="validate" disabled={validate.loading} onClick={validate.run}>
        {t('document.validate')}
      </Menu.Item>
    ),
    showImport ? (
      <Menu.Item
        key="import"
        // ⚠ Focus after the preview — on «More»: the menu item is unmounted by then.
        onClick={() => openImport.current?.(document.querySelector<HTMLElement>('[data-testid="document-more"]'))}
      >
        {`${t('import.pick')}…`}
      </Menu.Item>
    ) : null,
    ...(canExport
      ? [
          <Menu.Label key="export-label">{t('document.export')}</Menu.Label>,
          ...exportFormatOptions().map((option) => (
            <Menu.Item
              key={`export-${option.value}`}
              onClick={() => startExport.start(option.value)}
              onPointerEnter={() => preloadPart(loadExportButton)}
            >
              {option.label}
            </Menu.Item>
          )),
        ]
      : []),
    // ✎ fx-doc-workflow-ux AC-0 (A-04): there is one primary action — on a submitted sheet it is «Approve»; submitting another period — in «More».
    eff.submit !== null && !submitPrimary ? (
      <Menu.Item
        key="submit-other"
        disabled={eff.submit.checking}
        onClick={eff.submit.run}
        data-testid="document-submit-other"
        data-period-key={eff.submit.periodKey}
      >
        {month.active ? t('document.submit') : submitLabel(eff.submit.periodKey, periodLabel)}
      </Menu.Item>
    ) : null,
    // ✎ doc-head-a2 (defect 8): instead of ▾ next to the primary action — another month here (for the keyboard and rare cases); the item only
    // SELECTS the month (the primary button names it), the person confirms the action itself with the button, as before.
    ...otherMonthItems(month.active, eff, acceptsSubmit, periodLabel),
    actions.recalculate !== null || eff.recall.length > 0 ? <Menu.Divider key="workflow-divider" /> : null,
    actions.recalculate !== null ? (
      <Menu.Item
        key="recalculate"
        disabled={actions.recalculate.loading}
        // RC14-B: a submitted neighbouring sheet - the item stays, `aria-disabled` + the reason instead of a hint.
        {...(actions.recalculate.blockedReason !== null ? { 'data-disabled': true, 'aria-disabled': true } : {})}
        onClick={actions.recalculate.run}
        // `UI-41` (batch-3): F9 — the same action; the key is visible and audible in the «More» menu too.
        aria-keyshortcuts="F9"
        rightSection={<RecalculateKbd />}
        // ✎ ux-typing-1366: the item name is only the title, the hint is the description; otherwise the two blocks stick together
        // («RecalculateRecalculate…»).
        aria-labelledby="menu-recalculate-title"
        aria-describedby="menu-recalculate-hint"
      >
        <Text size="sm" id="menu-recalculate-title">
          {actions.recalculate.running
            ? t('workflow.recalcRunning')
            : calculationsStale
              ? t('workflow.recalculateCalculations')
              : t('workflow.recalculate')}
        </Text>
        <Text size="xs" c="dimmed" maw={280} id="menu-recalculate-hint">
          {actions.recalculate.blockedReason ?? actions.recalculate.queueText ?? t('workflow.recalculateHint')}
        </Text>
      </Menu.Item>
    ) : null,
    // ⚠ Inside «More», mounted only while the menu is open: only then is the server asked whether and how old.
    <SourceRefreshItem key="source-refresh" documentId={documentId} sheetDefId={sheetDefId} sheetCopyId={sheetCopyId} periodKey={shownMonth ?? periodKey} statusPeriodKey={periodKey} />,
    // ✎ PERF-01 (D-564a): the year's «Full recalculation» — only with the Calculation.Recalculate right (the boundary is on the server).
    actions.recalculate?.runFull != null ? (
      <Menu.Item
        key="recalculate-full"
        disabled={actions.recalculate.loading}
        onClick={actions.recalculate.runFull}
        data-testid="document-recalculate-full"
        aria-labelledby="menu-document-recalculate-full-title"
        aria-describedby="menu-document-recalculate-full-hint"
      >
        <Text size="sm" id="menu-document-recalculate-full-title">{t('workflow.recalculateFull')}</Text>
        <Text size="xs" c="dimmed" maw={280} id="menu-document-recalculate-full-hint">
          {t('workflow.recalculateFullHint')}
        </Text>
      </Menu.Item>
    ) : null,
    // ✎ b29 (P-1202-RECALC-FULL-DOC): the whole document — all unapproved sheets in dependency order; the right
    // Calculation.Recalculate (the boundary is on the server), approved ones — as a list of skipped.
    actions.recalculate?.runWholeDocument != null ? (
      <Menu.Item
        key="recalculate-whole"
        disabled={actions.recalculate.loading}
        onClick={actions.recalculate.runWholeDocument}
        data-testid="document-recalculate-whole"
        aria-labelledby="menu-document-recalculate-whole-title"
        aria-describedby="menu-document-recalculate-whole-hint"
      >
        <Text size="sm" id="menu-document-recalculate-whole-title">{t('workflow.recalculateWholeDocument')}</Text>
        <Text size="xs" c="dimmed" maw={280} id="menu-document-recalculate-whole-hint">
          {t('workflow.recalculateWholeDocumentHint')}
        </Text>
      </Menu.Item>
    ) : null,
    // ✎ D-6 (item 4): recall — one item per each month the person can recall («Recall: <month>»), separately
    // from the «Approve» target: the author does not approve, and the decision target says nothing to them.
    ...eff.recall.map((recall) => (
      <Menu.Item
        key={`recall-${String(recall.periodKey ?? 'sheet')}`}
        disabled={actions.stale}
        onClick={recall.ask}
        data-testid="document-recall"
        data-period-key={recall.periodKey ?? undefined}
        aria-describedby={`menu-document-recall-hint-${String(recall.periodKey ?? 'sheet')}`}
      >
        <Text size="sm">{decisionLabel('recall', labelPeriod(recall.periodKey), periodLabel)}</Text>
        <Text size="xs" c="dimmed" maw={280} id={`menu-document-recall-hint-${String(recall.periodKey ?? 'sheet')}`}>
          {t('workflow.recallMenuHint')}
        </Text>
      </Menu.Item>
    )),
  ];

  const rare = [...documentItems, ...publishedItems].filter((item) => item !== null);
  if (rare.length > 0) items.push(<Menu.Divider key="document-divider" />, ...rare);

  // ⛔ One primary action (`L1`): submission or approval — never both `filled`.
  // ✎ D-441: submission goes to the EARLIEST unsubmitted period, not to the open one, so on a submitted sheet
  // the approver-author may have both actions: then the primary one is approval (it is about what is on screen),
  // and submission is a secondary button next to it.
  const primary =
    eff.submit !== null && submitPrimary ? (
      // ⚠ `variant="filled"` explicitly: the screen test counts primary actions by it (`L1`).
      <SubmitAction
        submit={eff.submit}
        variant="filled"
        monthFirst={month.active}
        requiredMissing={requiredHeader?.missing ?? 0}
        describedBy={blockReason !== null ? whyId : undefined}
      />
    ) : eff.approve !== null ? (
      <>
        {/* ⛔ `X-05`: `statusSuccess` is picked for AA 4.5:1 (`theme.ts`, `contrast.test.ts`).
            ✎ D-6: the server will reject approval of the target (the HSE400 source month is not approved) — the button is in place but
            unavailable, the hint and the description for the reader say why; ▾ stays (another month), «Reject» — available.
            ⚠ `Hint` always (only `disabled`): a conditional wrapper would remount the button and lose focus. */}
        <Hint label={eff.approve.blockedReason ?? ''} disabled={eff.approve.blockedReason === null}>
          <Button
            variant="filled"
            color="statusSuccess"
            loading={eff.approve.loading}
            onClick={eff.approve.ask}
            data-testid="document-approve"
            data-period-key={eff.approve.periodKey ?? undefined}
            data-blocked={eff.approve.blockedReason !== null || undefined}
            {...staleProps}
            {...(eff.approve.blockedReason !== null ? { 'data-disabled': true, 'aria-disabled': true } : {})}
            {...(approveWait !== null ? { 'aria-describedby': whyId } : {})}
          >
            <DecisionWord action="approve" periodKey={labelPeriod(eff.approve.periodKey)} />
          </Button>
        </Hint>
      </>
    ) : null;

  // ✎ doc-head-a2 (defect 3): a warning — only when there is a reason, each with an action.
  // ✎ ux-head-waiting-in-strip: there is no separate row — months awaiting THIS person are marked in the month strip:
  // the approver — submitted pending decision, the performer — months «to submit» (their options that accept submission).
  const waiting = new Map<number, WaitingKind>();
  if (month.active && !workflowOff) {
    // Can approve this document (there is something to decide) — only months awaiting a DECISION; otherwise — months that have to be submitted.
    const decide = actions.approve?.options ?? [];
    if (decide.length > 0) for (const key of decide) waiting.set(key, 'decide');
    else for (const key of actions.submit?.options ?? []) if (acceptsSubmit(key)) waiting.set(key, 'submit');
  }
  const nextWaiting = nextWaitingOf([...waiting.keys()], month.selected);
  const recalculatedShown =
    recalculatedAfterSubmission && shownStatus === 'Submitted' && (!month.active || shownMonth === periodKey);
  // The mark belongs to its month: over another one - an open one too - it would be a false alarm that no submission of that month takes away.
  // The flag of the card is about the month the page stands on (in a document of a year, its first month).
  const markedMonth = month.active ? shownMonth : !yearLayout || !actionsPending ? periodKey : null;
  const inputClosedMark: InputClosedMark | null =
    inputClosedMarks.find((mark) => mark.periodKey === markedMonth) ??
    (recalculatedAfterInputClosed && markedMonth === periodKey ? { periodKey, kind: null, causePeriodKey: null } : null);
  const sourceChangedShown = shownMonth !== null && shownStatus === 'Approved' && sourceChangedMonths.includes(shownMonth);
  const earlierPeriod = eff.submit !== null && !eff.submit.checking ? eff.submit.earlierPeriodKey : null;
  // ✎ doc-head-a2 (review L): «Submit <month> first» — only when that month can be submitted: it is among the server's options AND its
  // period accepts submission (`SubmissionPeriodSelector.AcceptsSubmission`: Open/Grace) or is open for this document.
  // A locked month (`Submittable` in the DTO ignores period state) — a CHECK row without an action.
  const earlierSubmittable = earlierPeriod !== null && acceptsSubmit(earlierPeriod);
  const strip = month.active ? (
    <MonthStrip months={actions.monthStates} selected={shownMonth} onSelect={choose} periods={periods} reopened={reopenedMonths} waiting={waiting} next={nextWaiting} reasons={returnReasons} sourceValues={sourceValues} changedLater={changedLater} />
  ) : null;

  return (
    <>
      <div className="ecr-doc-head" data-testid="document-head" data-year-layout={month.active || undefined}>
      {/* ✎ doc-head-a2 (row 1): month strip — in the document name row (the `strip` slot in `PageHeader`); without it — here. */}
      {strip !== null && (stripSlot === null ? <div className="ecr-head-strip-inline">{strip}</div> : createPortal(strip, stripSlot))}
      <DocumentToolbar
        status={
          <>
            {/* ✎ doc-head-a2 (row 2): «<sheet> · <Month YYYY>» + state, who · when, deadline, role; saving and calculation —
                only when something is wrong (defect «the normal screams»). */}
            {shownMonth !== null && !workflowOff && <MonthHead periodKey={shownMonth} status={shownStatus} sheetName={sheetName} />}
            <DocumentSheetBanner
              part="chips"
              documentId={documentId}
              periodKey={periodKey}
              sheetCode={sheetCode}
              sheetCopyId={sheetCopyId}
              state={state}
              lock={lock}
              monthTarget={factTarget}
              chosenMonth={chosenMonth}
              canDecide={actions.approve !== null || actions.reject !== null}
              inputClosedMark={inputClosedMark}
              periodAction={periodAction}
              yearLayout={yearLayout}
            />
            {due !== null && <DueText due={due} />}
            {roleLine !== null && <RoleText role={roleLine} />}
            <DocumentSaveState readOnly={readOnly} periodKey={periodKey} quiet />
            {/* ✎ DOCUX L4 (Q2, Q3): calculation state — one chip (out of date · Recalculate / queued / calculating / failed · Retry /
                with issues); up to date without issues — nothing. State — `GET …/calc-status` (server), before the response — a card. */}
            <Suspense fallback={null}>
              <CalcStatusChip
                documentId={documentId}
                periodKey={periodKey}
                card={{ resultsStale: resultsStale ?? null, resultsStaleSince: resultsStaleSince ?? null }}
                issues={calcIssues}
                issuesPending={calcIssuesPending}
                // A mark that says what changed needs no second sentence of the same in the chip.
                recalculatedAfterInputClosed={inputClosedMark !== null && inputClosedMark.kind === null}
                quiet
                local={{
                  running: actions.recalculate?.running === true && actions.recalculate.queued !== true,
                  queued: actions.recalculate?.queued === true,
                  failed: actions.recalculate?.failed ?? null,
                }}
                recalculate={
                  actions.recalculate === null
                    ? null
                    : { run: actions.recalculate.run, loading: actions.recalculate.loading, blockedReason: actions.recalculate.blockedReason }
                }
              />
            </Suspense>
            {status}
            {/* The export task is in progress — «Building…» here, next to the state. */}
            {canExport && startExport.mounted && (
              <Suspense fallback={null}>
                <ExportButton
                  documentId={documentId}
                  periodKey={periodKey}
                  language={language}
                  withTrigger={false}
                  startRef={startExport.ref}
                />
              </Suspense>
            )}
          </>
        }
        // «Issues» — right after the status texts (via the inspector portal, `headSlots.ts`); a document without a «Document header» row
        // has «Discussion · History» here too.
        tools={<div className="ecr-head-tools-inspector" ref={headSlotRef.inspector} />}
        more={items}
        primary={primary}
        pending={actionsPending}
        fixedActions
      >
        {/* ✎ doc-head-a2 (defect 2): why the primary action is unavailable now — briefly to the LEFT of the buttons (and in its description). */}
        {blockReason}

        {validateVisible && validateButton}

        {/* ⛔ Approval and rejection are a pair: «Reject» next to «Approve». */}
        {eff.reject !== null && (
          <Button
            color="statusError"
            variant="outline"
            onClick={eff.reject.ask}
            data-testid="document-reject"
            data-period-key={eff.reject.periodKey ?? undefined}
            {...staleProps}
          >
            <DecisionWord action="reject" periodKey={labelPeriod(eff.reject.periodKey)} />
          </Button>
        )}

        {/* ⚠ On an approved sheet there is no primary action — the return to work
            (a separate dangerous right, a reason is required) stays visible. */}
        {eff.reopen !== null && (
          <Button
            variant="default"
            onClick={eff.reopen.ask}
            data-testid="document-reopen"
            data-period-key={eff.reopen.periodKey ?? undefined}
            {...staleProps}
          >
            <DecisionWord action="reopen" periodKey={labelPeriod(eff.reopen.periodKey)} />
          </Button>
        )}
      </DocumentToolbar>

      <SourceRefreshLine documentId={documentId} sheetDefId={sheetDefId} sheetCopyId={sheetCopyId} periodKey={shownMonth ?? periodKey} statusPeriodKey={periodKey} />

      {/* ✎ doc-head-a2: rows under the state — ONLY when there is a reason: decision summary, a warning with an action, «Waiting for you»,
          a return with a reason and «Reply» (⛔ `F-18`: WHY nothing can be changed here — right under the actions row). */}
      <div className="ecr-doc-head-rows" data-testid="document-head-rows">
        {shownResult !== null && (
          <ResultRow>
            <span>
              {shownResult.next === null
                ? t('document.head.approvedDone', { month: periodLabel(shownResult.approved) })
                : t('document.head.approvedNext', { month: periodLabel(shownResult.approved), next: periodLabel(shownResult.next) })}
            </span>
            {canUndoResult && (
              <span className="ecr-head-sig" data-testid="document-head-undo-hint">
                {t('document.head.approvedUndoHint', { month: periodLabel(shownResult.approved) })}
              </span>
            )}
          </ResultRow>
        )}
        {recalculatedShown && (
          <WarnRow
            tone="check"
            kind="recalculatedAfterSubmit"
            text={t('sheet.recalculatedAfterSubmission')}
            action={t('document.head.compareSubmitted')}
            onAction={requestCompareVersions}
          />
        )}
        {sourceChangedShown && (
          <WarnRow
            tone="problem"
            kind="sourceChanged"
            text={t('document.head.sourceChanged')}
            action={t('document.head.reviewChanges')}
            onAction={requestIssuesTab}
          />
        )}
        {/* ⛔ D-441: the button submits the SELECTED month, and an earlier unsubmitted one must not get lost — a CHECK with a jump to it
            (without ▾ next to the button: defect 8). */}
        {earlierPeriod !== null && (
          <WarnRow
            tone="check"
            kind="earlierPeriod"
            textTestId="submit-earlier-period"
            text={t('workflow.submitEarlierPeriod', { period: periodLabel(earlierPeriod) })}
            {...(earlierSubmittable
              ? {
                  action: t('document.head.submitEarlierFirst', { month: periodLabel(earlierPeriod) }),
                  onAction: () => (month.active ? choose(earlierPeriod) : eff.submit?.pick(earlierPeriod)),
                }
              : {})}
          />
        )}
        <DocumentSheetBanner
          part="alerts"
          documentId={documentId}
          periodKey={periodKey}
          sheetCode={sheetCode}
          sheetCopyId={sheetCopyId}
          state={state}
          lock={lock}
          // ✎ D-6: yearly layout — a month banner (submitted / approved), not «the whole sheet»; an anchored Rejected has its own.
          monthTarget={yearLayout ? actions.monthBanner : undefined}
          chosenMonth={chosenMonth}
          canDecide={actions.approve !== null || actions.reject !== null}
          inputClosedMark={inputClosedMark}
          periodAction={periodAction}
          yearLayout={yearLayout}
        />
      </div>
      {/* ✎ fx-dochead-legend-popup (human 11.12): «Document header» — a separate full-width row. ✎ fx-doc-discussion-history-placement
          (owner 21.12, 22.12): «Discussion · History» at its right end. No header fields — no row at all. */}
      <div className="ecr-head-header-row" data-testid="document-head-header-row">
        <div className="ecr-head-header-toggle" ref={headSlotRef.header} />
        <div className="ecr-head-tools-inspector ecr-head-header-tools" ref={headSlotRef.headerTools} />
      </div>
      </div>

      {showImport && (
        <Suspense fallback={null}>
          <ImportPanel documentId={documentId} periodKey={periodKey} withTrigger={false} openRef={openImport} />
        </Suspense>
      )}

      {actions.dialogs}
    </>
  );
}

/**
 * The label of a decision. No room in the row (`useHeadFit`) - the month is not painted (`docHead.css`): the head names it beside the sheet, the
 * whole label stays in the hint and for the screen reader.
 */
function DecisionWord({ action, periodKey }: { readonly action: 'approve' | 'reject' | 'reopen'; readonly periodKey: number | null }): JSX.Element {
  const periodLabel = usePeriodName();
  const label = decisionLabel(action, periodKey, periodLabel);
  if (periodKey === null) return <>{label}</>;

  return (
    <span className="ecr-head-action" data-short={decisionLabel(action, null, periodLabel)} title={label}>
      {label}
    </span>
  );
}

/**
 * «Start export to format» for «More» items when the export button itself is a lazy chunk (`D-132`).
 *
 * ⚠ Before the first run `ExportButton` is not mounted (there is nothing to track yet): the menu item remembers
 * the format and mounts it, and as soon as the button puts its launcher into the `ref` (the `ExportButton` effect), the remembered
 * format goes into it — exactly once. After that the button stays mounted: the task, «Building…» and the toast
 * live in it, as before.
 */
function useExportStarter(): {
  readonly mounted: boolean;
  readonly ref: { current: ((format: ExportFormat) => void) | null };
  readonly start: (format: ExportFormat) => void;
} {
  const [mounted, setMounted] = useState(false);
  const [state] = useState(() => {
    let current: ((format: ExportFormat) => void) | null = null;
    let queued: ExportFormat | null = null;

    const ref = {
      get current(): ((format: ExportFormat) => void) | null {
        return current;
      },
      set current(next: ((format: ExportFormat) => void) | null) {
        current = next;
        if (next === null || queued === null) return;

        const format = queued;
        queued = null;
        next(format);
      },
    };

    const enqueue = (format: ExportFormat): boolean => {
      if (current !== null) {
        current(format);
        return true;
      }
      queued = format;
      return false;
    };

    return { ref, enqueue };
  });

  return {
    mounted,
    ref: state.ref,
    start: (format) => {
      if (!state.enqueue(format)) setMounted(true);
    },
  };
}

/**
 * «Submit: <period>» (D-441): the button names the period it will submit — the earliest unsubmitted Open/Grace.
 * ✎ doc-head-a2 (defect 8): the ▾ next to it was removed — another month is chosen in the strip or in «More» (`otherMonthItems`).
 */
function SubmitAction({
  submit,
  variant,
  monthFirst = false,
  requiredMissing = 0,
  describedBy,
}: {
  readonly submit: NonNullable<SheetActionsModel['submit']>;
  /** ✎ doc-head-a2: id of the visible reason of the adjacent block (Hint adds its description to it). */
  readonly describedBy?: string | undefined;
  readonly variant: 'filled' | 'default';
  /** ✎ P-1204-ACTION-BAR-A: the month is already selected above — a button without its name. */
  readonly monthFirst?: boolean;
  /**
   * ✎ doc-head-a2 (defect 2): number of empty required header fields by saved values — the server will refuse (`ECR-HDR-0422`,
   * `RequiredHeaderCheck`); the button is unavailable, the reason is a «Fill N required fields» link next to it.
   */
  readonly requiredMissing?: number;
}): JSX.Element {
  // ✎ D-441 «skeleton flicker»: the sheet/period just changed, the target is still the previous one (`submit.checking`) —
  // the button stays THE SAME (same text and width: «More» does not move), but unavailable: `aria-disabled`
  // + `data-disabled` (not `disabled`: focus and hover stay) and the hint «Loading…» in the description; the click is swallowed,
  // and the model's `run` sends nothing itself. ⚠ `Hint` — always (only `disabled`), not a conditional wrapper: that one
  // would remount the button on every toggle, and keyboard focus would fall to `body` (WCAG 2.4.3).
  // ⚠ `data-period-key` — only a confirmed target: there is no attribute during the check.
  const periodLabel = usePeriodName();
  const checking = submit.checking;
  // ✎ D-6 (item 11): the server will reject submission of this period (the HSE400 source month is not approved, own recalculation is running) —
  // the button is in place but unavailable, and the hint (and the description for the reader) say why.
  const blockedByServerRule = !checking && submit.blockedReason !== null;
  const blockedByHeader = !checking && !blockedByServerRule && requiredMissing > 0;
  const blocked = blockedByServerRule || blockedByHeader;
  const inert = checking || blocked;
  const reason = blockedByServerRule
    ? (submit.blockedReason ?? '')
    : blockedByHeader
      ? t('document.head.fillRequiredHint', { count: requiredMissing })
      : t('common.loading');
  return (
    <Hint label={reason} disabled={!inert}>
      <Button
        variant={variant}
        loading={submit.loading}
        onClick={
          inert
            ? (event: MouseEvent<HTMLButtonElement>) => {
                event.preventDefault();
                // Never submits: a blocked `run` only asks the server again, where that can help.
                if (blockedByServerRule) submit.run();
              }
            : submit.run
        }
        data-disabled={inert}
        aria-disabled={inert || undefined}
        aria-busy={checking || undefined}
        aria-describedby={inert ? describedBy : undefined}
        data-testid="document-submit"
        data-period-key={checking ? undefined : submit.periodKey}
        data-checking={checking || undefined}
        data-blocked={blocked || undefined}
        data-blocked-by={blockedByHeader ? 'requiredHeader' : blockedByServerRule ? 'server' : undefined}
      >
        {monthFirst ? t('document.submit') : submitLabel(submit.periodKey, periodLabel)}
      </Button>
    </Hint>
  );
}

const NoPeriods: readonly HeadPeriod[] = [];
const NoMonths: readonly number[] = [];

/** Actions on the month left after the month is chosen by the strip (yearly layout) or without it. */
interface MonthTargets {
  readonly submit: SheetActionsModel['submit'];
  readonly approve: SheetActionsModel['approve'];
  readonly reopen: SheetActionsModel['reopen'];
}

/**
 * ✎ doc-head-a2 (defect 8): «Submit another month» / «Approve or return another month» in «More» instead of ▾ next to the primary action —
 * only outside the yearly layout (there the month is chosen in the strip). The item SELECTS the month (the same `pick` as ▾ before); the primary
 * button names it, and the person confirms the action with it.
 */
function otherMonthItems(yearStrip: boolean, eff: MonthTargets, acceptsSubmit: (key: number) => boolean, periodLabel: PeriodName): JSX.Element[] {
  if (yearStrip) return [];
  const items: JSX.Element[] = [];
  const submit = eff.submit;
  const submitOthers =
    submit === null || submit.checking ? [] : submit.options.filter((key) => key !== submit.periodKey && acceptsSubmit(key));
  if (submit !== null && submitOthers.length > 0) {
    items.push(<Menu.Label key="submit-other-label">{t('document.head.more.submitOther')}</Menu.Label>);
    for (const key of submitOthers) {
      items.push(
        <Menu.Item key={`submit-pick-${String(key)}`} onClick={() => submit.pick(key)} data-testid="document-submit-pick" data-period-key={key}>
          {periodLabel(key)}
        </Menu.Item>,
      );
    }
  }
  const approve = eff.approve;
  const reopen = eff.reopen;
  const approveOthers = approve === null ? [] : approve.options.filter((key) => key !== approve.periodKey);
  const reopenOthers = reopen === null ? [] : reopen.options.filter((key) => key !== reopen.periodKey);
  if (approveOthers.length + reopenOthers.length > 0) {
    items.push(<Menu.Label key="decide-other-label">{t('document.head.more.decideOther')}</Menu.Label>);
    for (const key of approveOthers) {
      items.push(
        <Menu.Item key={`approve-pick-${String(key)}`} onClick={() => approve?.pick(key)} data-testid="document-approve-pick" data-period-key={key}>
          {decisionLabel('approve', key, periodLabel)}
        </Menu.Item>,
      );
    }
    for (const key of reopenOthers) {
      items.push(
        <Menu.Item key={`reopen-pick-${String(key)}`} onClick={() => reopen?.pick(key)} data-testid="document-reopen-pick" data-period-key={key}>
          {decisionLabel('reopen', key, periodLabel)}
        </Menu.Item>,
      );
    }
  }
  return items;
}
