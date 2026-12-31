import { Suspense, useEffect, useRef, useState, type ComponentProps, type JSX } from 'react';
import { Anchor, Button, Divider, Modal, Stack, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { apiFetch, EcrApiError } from '@/api/client';
import type {
  ApproveSheetRequest,
  DocumentSummary,
  JobStatus,
  RecalculateDocumentRequest,
  ReopenDocumentRequest,
  SheetWorkflowRequest,
} from '@/api/types';
import { locksDataActions, type DocumentLock } from '@/features/documents/documentLock';
import { recalcBlockOf, serverEligibility } from './recalcAvailability';
import { calcStatusKey, calcStatusQuery, refreshRuns } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { onlyOtherMonths, OwedKind } from '@/features/documents/calcStatus/calcStatusModel';
import { afterFormulasText } from '@/features/documents/calcStatus/afterFormulasText';
import { useJobFollowed } from '@/features/documents/calcStatus/followedJobs';
import { calculationIssuesKey, calculationIssuesYearKey, getCalculationIssues } from '@/features/calculationIssues/api';
import { issueWarningCount, sourceChangedPeriods } from './issueWarning';
import { invalidateSlices } from '@/features/grid/sliceCache';
import { refreshSheetWorkflow } from './refreshSheetWorkflow';
import { useStatusStale } from './statusStale';
import { acknowledgeApprovalRevision, forgetApprovalRevision, seenApprovalRevision } from './approvalRevision';
import { can, useSession, type MeDto } from '@/shared/session/useSession';
import { LazyApproveModal, LazyConfirmModal, LazyReasonModal, LazySourceImpactModal } from './lazyDialogs';
import { pendingSlices, usePendingCount } from '@/features/grid/pendingStore';
import {
  editedMonths,
  editedPeriods,
  fetchSourceImpact,
  holdsMonths,
  impactRefusal,
  isEditNoticeSuppressed,
  joinedImpact,
  joinMonths,
  recalculateApprovedDependents,
  suppressEditNotice,
  type ConfirmedImpact,
  type EditImpact,
  type SourceImpact,
  type SourceImpactAction,
} from './sourceImpact';
import { Hint } from '@/shared/ui/Hint';
import { notificationCloseButtonProps, showApiError, showDone, showWarning } from '@/shared/ui/notify';
import { submissionTargetKey, type SubmissionTarget } from './api';
import { changesSinceSubmissionKey } from './changesSinceSubmission';
import { useApproverEditAvailability, useRecallAvailability, useSubmissionTarget, type RecallSheetRequest } from './sheetActionsApi';
import { jobRefetchInterval, outcomeOf } from './jobFollow';
import { queueText } from '@/features/jobs/queueEta';
import { useSettledAction } from '@/features/grid/settleEdits';
import { isRecalculateKey, isTypingOrDialogTarget } from '@/features/grid/shortcutKey';
import { useNarrowScreen } from '@/shared/narrowScreen';
import { RecalcSkippedList, type RecalcRequestOutcome } from './RecalcSkippedList';
import { isAllowed, type WorkflowAction } from './transitions';
import { clearDecisionTarget, pickDecisionMonth, publishDecisionView, useDecisionPicks, type DecisionKind } from './decisionTarget';
import { editsDeferToServer, isEditable } from './sheetEditability';
import { GrantOrder, meetsGrant, type GrantLevelName } from './grantLevels';
import { roleGrantsApply } from '@/features/documents/projectGrant';
import { t } from '@/shared/i18n';
import { periodNameOf, usePeriodName, type PeriodName } from '@/features/documents/documentPeriod';
import { DisabledReason } from '@/features/common/DisabledReason';
import {
  guardSubmitNeedsInput,
  isOwnRecalculationPending,
  isSubmitWrongState,
  showSubmitWaitsRecalc,
  SubmitWaitsRecalcNoticeId,
} from './submitGuide';
import { withdrawNotice } from '@/features/documents/notices/noticeStore';
import { isRequiredInputsRefusal, refreshAllRequiredInputs } from '@/features/grid/requiredInputsServer';
import { InlineNotLoaded, PanelNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/**
 * The failure reason of an unsuccessful recalculation in the toast is a separate chunk (`D-132`): it appears only when the
 * background job fails, and `SheetActions` sits inside the `DocumentPage`/`PeriodsPage` budget.
 */
const LazyJobFailureView = lazyPart(async () => ({ default: (await import('@/features/jobs/JobFacts')).JobFailure }), InlineNotLoaded);
const RetiredReadsNotice = lazyPart(() => import('@/features/documents/retiredReads/RetiredReadsNotice'), PanelNotLoaded);

/** The same props as `JobFailure`: the toast carries the code and correlation (`X-04`), while the component code appears only on failure. */
function JobFailure(props: ComponentProps<typeof LazyJobFailureView>): JSX.Element {
  return (
    <Suspense fallback={null}>
      <LazyJobFailureView {...props} />
    </Suspense>
  );
}

/**
 * Failure of an action on a sheet - with the sheet name (A2-08), as a separate chunk.
 *
 * ⚠ Lazy: the module is needed only on failure, and `SheetActions` sits inside the
 * `DocumentPage`/`PeriodsPage` budget (250 KB limit). Not loaded yet - the server text is used.
 */
function showSheetError(error: unknown, sheetName: string | null): void {
  import('./sheetDenial').then(
    (module) => module.showSheetError(error, sheetName),
    () => showApiError(error),
  );
}

/**
 * B46(2), live pass W15s: the F9 / "Recalculate" toast showed the raw job identifier
 * ("… as job Recalculation-doc96-p202610-s218-…" - `humanizeJobId` does not recognise this form).
 * Now it is only "sheet recalculation queued"; the job progress is visible anyway on the sheet button (the polling of
 * `GET /jobs/{id}` below) and in the "My tasks" drawer (all roles, `mine=true`).
 *
 * The path to the job itself is a link to `/admin/jobs?id=<raw jobId>` (the same one as in the `SourcesPage`
 * collection toast), and ONLY with `System.ViewHealth`: the `/admin/jobs` route is closed by this permission
 * (`routes.ts`), without it the link would lead to a 403.
 *
 * ⚠ Toasts live outside `RouterProvider` (`App.tsx`), so a `Link` in a toast has no context. B98(2): the navigation is
 * a plain link by `href` (B107: in a NEW tab), without `UNSAFE_NavigationContext` (not a
 * stable API). The application's `router.navigate` is unavailable here: `features` do not import `app`, even
 * dynamically (the `ClientLayerRulesTests` guard), and there is no navigation bridge in `shared` yet.
 */
function showSheetRecalcQueued(jobId: string, mayOpenJob: boolean): void {
  const message = t('workflow.sheetRecalcQueued');

  if (!mayOpenJob) {
    showDone(message);
    return;
  }

  const to = `/admin/jobs?id=${encodeURIComponent(jobId)}`;
  const id = notifications.show({
    color: 'statusSuccess',
    closeButtonProps: notificationCloseButtonProps,
    message: (
      <Stack gap="xs">
        <Text size="sm">{message}</Text>
        <Anchor
          href={to}
          // B107(a): new tab - the sheet on which F9 was pressed stays open (a full load of the
          // jobs page in the current tab would reset its state).
          target="_blank"
          rel="noopener noreferrer"
          size="sm"
          onClick={() => notifications.hide(id)}
        >
          {t('registries.impact.openJob')}
        </Anchor>
      </Stack>
    ),
  });
}

/** The sheet on which the workflow actions are performed. */
interface SheetActionsProps {
  /** The document. */
  documentId: number;
  /** The sheet; the workflow granularity is `sheet × period` (D-38). */
  sheetDefId: number;
  /**
   * RS: a sheet copy (`sheetCopyId` from `GET …/tables`); `null`/unset - the original. Goes into the submit,
   * approve, return and recall requests (contract: the optional `sheetCopyId`).
   */
  sheetCopyId?: number | null | undefined;
  /** The period. */
  periodKey: number;
  /** The current state of the sheet for this period. */
  state: string;

  /**
   * The sheet name in the interface language - for `ECR-ACCS-0403` failures (A2-08):
   * "sheet «Emissions» cannot…", not "sheet 2". Unset - the server text.
   */
  sheetName?: string | null | undefined;
  /** ✎ DOCUX Q3: the sheet code - the states of the original and the copies in the card (`sheetStates[CODE]`, `sheetStates[CODE#copy]`). */
  sheetCode?: string | null | undefined;

  /**
   * Why the document cannot be changed for this period (`F-18`): an archived project, a closed
   * or not yet opened period. `null`/unset - nothing prevents it.
   */
  lock?: DocumentLock | null | undefined;

  /**
   * ✎ D-6: a document with the "year, months in columns" layout - one sheet for all 12 months, and each month has its own
   * approval state. The page stands on the year anchor, so `state`/`periodKey` are anchor ones; the decisions (approve, reject,
   * return, recall) take the TARGET month from `submission-target.monthColumns`, like submit does (D-441).
   */
  yearLayout?: boolean | undefined;

  /**
   * ✎ D-6: the month the viewer wants to decide on (`?decide=202604` from "My tasks → Awaiting my approval → Review"):
   * the `?periodKey` of the yearly page is normalised to the anchor, so the queue month goes as a separate parameter. It applies only when the
   * month really awaits approval; otherwise - the earliest one that awaits.
   */
  decideMonth?: number | null | undefined;

  /**
   * ✎ D-6: `?decide` has been made the target (or it does not fit) or the sheet changed - the page removes the parameter from the address so that
   * it does not apply to the next openings and other sheets.
   */
  onDecideConsumed?: (() => void) | undefined;
}

// Grant levels (`GrantOrder`, `meetsGrant`) are in `grantLevels.ts` (route budget, D-132); re-exported for existing imports.
export { meetsGrant, type GrantLevelName } from './grantLevels';

/**
 * The effective grant level for workflow actions on a sheet.
 *
 * ⛔ This is an EXACT mirror of `EditRules.Effective` for three decisions - `CanSubmit`,
 * `CanApprove`, `CanReopen` - and that is why it is possible on the client at all.
 * All three come from `AccessDecisionService` with `columnDefId: 0`, and
 * `BuildContextAsync` with `columnDefId == 0` does NOT read the template metadata and leaves
 * `tableDefId = 0`. So the resource chain for them is exactly
 * `Project:{id} → Sheet:{id} → Table:0 → Column:0`, and the first two are enough:
 * there are no grants on `Table:0`/`Column:0`, because zero is not an identifier.
 *
 * ⚠ There is no such mirror for CELLS and there cannot be (`features/grid/permissions.ts`:
 * "the client does not repeat the access rules") - there the chain includes the real
 * `Table`/`Column`, column computability, access windows and the row state, and
 * so the server returns ready decisions as a slice. Here the server does not return the decision
 * at all, while `/api/v1/me` returns `grants`/`denies` precisely so as not to
 * show a button that would give a 403 (`GetCurrentUserHandler`, `useSession`).
 *
 * ⚠ An unknown level name is `None`, not "let it through": extending
 * the server list must not open the button silently.
 *
 * @param me The profile from `/api/v1/me`.
 * @param projectId The document project; `null` - not known yet.
 * @param sheetDefId The sheet.
 * @param actsAsDeputy Card: the owner's deputy (`DocumentSummary.actsAsDeputy`, a server decision).
 */
/** In place of the owner the person fills in and submits (the server decides about each sheet); a denial of their own is stronger. */
function standInGrant(
  me: MeDto | undefined,
  document: { readonly projectId: number; readonly myAccess?: string | null },
  sheetDefId: number,
): GrantLevelName {
  if (document.myAccess !== 'StandIn' || me === undefined) return 'None';

  return [`Project:${String(document.projectId)}`, `Sheet:${String(sheetDefId)}`].some((scope) => (me.denies ?? []).includes(scope))
    ? 'None'
    : 'Submit';
}

export function effectiveGrant(
  me: MeDto | undefined,
  projectId: number | null,
  sheetDefId: number,
  actsAsDeputy = false,
): GrantLevelName {
  if (me === undefined || projectId === null) return 'None';

  /*
   * ⚠ `denies`/`grants` are taken DEFENSIVELY, although they are required in the type.
   * The profile arrives over the network: an older server, a proxy-trimmed response or a stub
   * in a test gives an object without these fields - and a crash here would take down the whole document
   * header through the error boundary, instead of simply not showing the button.
   * A missing field = no grant = `None`: the refusal is closed, not open.
   */
  const denies: readonly string[] = me.denies ?? [];
  const grants: Readonly<Record<string, string>> = me.grants ?? {};

  // From the widest to the narrowest - the same array as in `EditRules.Effective`.
  const scopes = [`Project:${projectId}`, `Sheet:${sheetDefId}`, 'Table:0', 'Column:0'];

  // A deny wins at any level (FR-6.6).
  if (scopes.some((scope) => denies.includes(scope))) return 'None';

  /*
   * ⛔ S2 - the same precondition as in `EditRules.Effective`: a sheet grant
   * applies only in a project the user can see (a project grant ≥ `Read`).
   * The sheet Id belongs to the TEMPLATE VERSION, shared by all projects of the template;
   * without this condition `Sheet:S = Approve` "from project A" would show the button in B.
   * `None` and an unknown level name are not a precondition.
   */
  const projectLevel = grants[`Project:${projectId}`];
  if (projectLevel === undefined || (GrantOrder as readonly string[]).indexOf(projectLevel) < GrantOrder.indexOf('Read')) {
    // ✎ P-1201-DEPUTY: a deputy without a project grant - exactly Submit (sheet grants do not apply here, S2).
    return actsAsDeputy ? 'Submit' : 'None';
  }

  // The permission comes from the narrowest DECLARED level: a sheet grant overrides
  // a project grant, and this is how rights are narrowed point-wise.
  for (let i = scopes.length - 1; i >= 0; i--) {
    const level: string | undefined = grants[scopes[i] ?? ''];
    if (level === undefined) continue;

    const known = (GrantOrder as readonly string[]).includes(level) ? (level as GrantLevelName) : 'None';
    // ✎ P-1201-DEPUTY: at the PROJECT level (i = 0) - at least Submit; a narrower grant still narrows point-wise.
    return actsAsDeputy && i === 0 && !meetsGrant(known, 'Submit') ? 'Submit' : known;
  }

  return 'None';
}

/**
 * The level threshold from which the SERVER accepts the action.
 *
 * ⛔ `reject` is also `Approve`, and this is not a typo: a reject goes through the same
 * `POST /documents/{id}/approve` with `approved: false`, i.e. via
 * `ApproveSheetHandler` → `CanApproveAsync` → `EditRules.CanApprove`. The server has
 * two thresholds, not three.
 */
const RequiredGrant: Readonly<Record<'submit' | 'approve' | 'reject', GrantLevelName>> = {
  submit: 'Submit',
  approve: 'Approve',
  reject: 'Approve',
};

/**
 * Sheet workflow: submit, approve, reject, return, recalculate.
 *
 * ⛔ The component appeared after the audit, and the finding was the most expensive of the project:
 * **of forty write actions, nineteen had no button in the interface**, and
 * among them `POST /documents/{id}/approve`. So the workflow broke off at
 * submission: a document could be submitted and could not be approved, and without `Approved`
 * the data does not become valid (`FR-5.14`) and does not reach the reports for the regulator
 * (`ФВ-10.11`).
 *
 * ⚠ The API tests were green and right meanwhile: they prove that the endpoint
 * works, not that a button leads to it. None of the guards saw this by
 * construction - all of them went from the client to the server. Now there is a thirteenth one that goes
 * the other way.
 *
 * ⛔ The button is shown under TWO conditions: the sheet state (`transitions.ts`) and
 * the permission. The state says whether there is anything to do; the permission - whether this person may. The approval
 * route is computed by the server (`IAccessDecisionService.CanApproveAsync`), and the
 * client does not reproduce it: a second implementation of the access rules would diverge from
 * the first and show a permission where the server refuses.
 *
 * ⚠ "Permission" here is both a functional permission (`permissions`, e.g.
 * `Calculation.Recalculate`) and a GRANT LEVEL on a resource (`grants`/`denies`):
 * the server closes the workflow precisely by level, not by a named permission - see
 * `effectiveGrant` below. The client reproduces exactly the part of the decision that
 * does NOT depend on the database (grants are already in `/api/v1/me`); the rest - the period state,
 * validation errors, the route step queue - stays with the server, and a button
 * that will be refused because of them shows the reason by the refusal, not by disappearing.
 */
export function SheetActions(props: SheetActionsProps): JSX.Element {
  const actions = useSheetActions(props);
  const periodLabel = usePeriodName();
  const { recalculate, submit, approve, reject, reopen, recall } = actions;
  const hasAnyAction =
    recalculate !== null || submit !== null || approve !== null || reject !== null || reopen !== null || recall.length > 0;
  // ✎ LIVE-STATUS: a stale state - the buttons are in place but disabled.
  const staleProps = actions.stale ? { 'data-disabled': true, 'aria-disabled': true } : {};

  return (
    <>
      {hasAnyAction && (
        // ⚠ A divider only when there is something TO divide: an empty `Divider` with
        // no button after it (a role without any workflow permission,
        // e.g. Auditor) would look like a broken end of the row.
        <Divider orientation="vertical" />
      )}
      {/*
       * ⛔ Gap 2 of the parity directive with the old system (Q-327 →
       * Q-331): before Q-331 the button stood on the screen of ONE sheet
       * (`SheetActions` receives `sheetDefId`), while `POST
       * /documents/{id}/recalculate` recalculated the WHOLE document - all
       * sheets for this period, not only the active one. Now `sheetDefId`
       * really goes in the request body, and the server narrows the WRITE to the tables of this
       * sheet. The hint stays (text updated), because the nuance still exists:
       * a formula of this sheet may read data of a neighbouring one, so the
       * recalculation still takes the whole document into account on INPUT, although it writes
       * only into this sheet. The button label stays the neutral "Recalculate"
       * (the same as on the project screen, `PeriodsPage.tsx`).
       */}
      {recalculate !== null && (
        // ⚠ `Hint`, not `Tooltip`: the button is focusable, but `Tooltip` did not
        // provide `aria-describedby`, so a reader did not hear the nuance about neighbouring sheets.
        <RecalculateButton recalculate={recalculate} />
      )}

      {recalculate?.runFull != null && (
        <Hint label={t('workflow.recalculateFullHint')}>
          <Button variant="default" loading={recalculate.loading} onClick={recalculate.runFull}>
            {t('workflow.recalculateFull')}
          </Button>
        </Hint>
      )}

      {recalculate?.queueText != null && (
        <Text size="xs" c="dimmed" role="status" data-recalc-queue="">
          {recalculate.queueText}
        </Text>
      )}

      {submit !== null && (
        // ✎ D-441: while the target is a stand-in answer of the previous sheet/period, the button is disabled with an explanation.
        // ⚠ `Hint` always (only `disabled`): a conditional wrapper would remount the button and lose focus.
        // ✎ D-6 (item 11): the server will reject the submission (the source month is not approved) - disabled with a reason.
        <Hint
          label={submit.blockedReason ?? t('common.loading')}
          disabled={!submit.checking && submit.blockedReason === null}
        >
          <Button
            loading={submit.loading}
            onClick={submit.run}
            data-disabled={submit.checking || submit.blockedReason !== null}
            aria-disabled={submit.checking || submit.blockedReason !== null || undefined}
            aria-busy={submit.checking || undefined}
          >
            {submitLabel(submit.periodKey, periodLabel)}
          </Button>
        </Hint>
      )}

      {/* ⛔ Approve and reject are a pair, and are shown together. An "Approve"
          button without "Reject" turns approval into a formality:
          the only way not to approve is to press nothing, and the sheet hangs
          in `Submitted` without any trace of the reason. */}
      {/* ⛔ `X-05`: `color="green"` gave white text on a fill with
          contrast 2.4:1 - the `statusSuccess` token is tuned to the `primaryShade`
          of this theme up to AA 4.5:1 (`theme.ts`, `contrast.test.ts`).
          ⛔ `X-25`: approval went with one click without confirmation, although
          "Reject" and "Return for edits" ask. Approved data goes into
          the regulator reporting - the decision has the same weight. */}
      {approve !== null && (
        // ✎ D-6: the server will reject the approval (the source month is not approved) - disabled with a reason.
        <Hint label={approve.blockedReason ?? ''} disabled={approve.blockedReason === null}>
          <Button
            color="statusSuccess"
            loading={approve.loading}
            onClick={approve.ask}
            {...staleProps}
            {...(approve.blockedReason !== null ? { 'data-disabled': true, 'aria-disabled': true } : {})}
          >
            {decisionLabel('approve', approve.periodKey, periodLabel)}
          </Button>
        </Hint>
      )}

      {/* ✎ 2026-10-06: in the actions panel - only variants with a border or a fill
          (`docs/design/ui-conventions.md`, "Buttons"): a `light` without a border
          next to outlined ones read as a button of a different size. */}
      {reject !== null && (
        <Button color="statusError" variant="outline" onClick={reject.ask} {...staleProps}>
          {decisionLabel('reject', reject.periodKey, periodLabel)}
        </Button>
      )}

      {reopen !== null && (
        <Button variant="default" onClick={reopen.ask} {...staleProps}>
          {t('workflow.reopen')}
        </Button>
      )}

      {recall.map((item) => (
        <Button key={String(item.periodKey ?? 'sheet')} variant="default" onClick={item.ask} {...staleProps}>
          {decisionLabel('recall', item.periodKey, periodLabel)}
        </Button>
      ))}

      {actions.dialogs}
    </>
  );
}

/** RC14-B: a submitted neighbouring sheet - the button stays, but `aria-disabled` + a reason instead of a hint. */
function RecalculateButton({
  recalculate,
}: {
  readonly recalculate: NonNullable<SheetActionsModel['recalculate']>;
}): JSX.Element {
  const button = (
    <Button
      variant="default"
      loading={recalculate.loading}
      onClick={recalculate.run}
      // `UI-41`: the reader announces the key; the button has a visible `F9`, like `kbd` in the mockup.
      aria-keyshortcuts="F9"
      rightSection={<RecalculateKbd />}
    >
      {recalculate.running ? t('workflow.recalcRunning') : t('workflow.recalculate')}
    </Button>
  );

  return recalculate.blockedReason !== null ? (
    <DisabledReason reason={recalculate.blockedReason}>{button}</DisabledReason>
  ) : (
    <Hint label={t('workflow.recalculateHint')}>{button}</Hint>
  );
}

/** `UI-41`: the visible `F9` key next to "Recalculate" - like `kbd` in the mockup (`screen-document.js`). */
export function RecalculateKbd(): JSX.Element {
  return (
    <Text span size="xs" ff="monospace" c="dimmed" aria-hidden="true" data-recalc-kbd="">
      F9
    </Text>
  );
}

/** ✎ D-441: "Submit: <period>" - the button names the period it will submit. */
export function submitLabel(periodKey: number, nameOf: PeriodName): string {
  return t('workflow.submitPeriod', { period: nameOf(periodKey) });
}

/** ✎ D-6: the month of the decision target, the list of months to choose from and the choice itself (yearly layout). */
export interface DecisionPeriod {
  readonly periodKey: number | null;
  readonly options: readonly number[];
  readonly pick: (periodKey: number) => void;
}

/** ✎ submitted-months AC-3: how often the yearly page rereads the states of all months (like the anchor polling, `SheetChangesPollMs`). */
export const YearMonthsPollMs = 30_000;

/**
 * ✎ D-6: a month of the yearly sheet - the state and the rights of THIS person over it (server, `submission-target.monthColumns`: the same
 * rule as the action). The right in the yearly sheet is its own for each month: the route step, the submission author.
 */
interface MonthState {
  readonly periodKey: number;
  readonly status: string;
  /** Approve / reject (month `Submitted`). */
  readonly canDecide: boolean;
  /** Recall one's own submission (month `Submitted`, first step not signed). */
  readonly canRecall: boolean;
  /** Return an approved month to work. */
  readonly canReturn: boolean;
  /** An HSE400 source month, not yet approved, because of which the server will reject the approval of this (submitted) month. */
  readonly unapprovedSource: UnapprovedSource | null;
}

/**
 * A job whose end the button waits for. Not a cascade from a source and not a calculation that is owed without a job (F199): the server refuses
 * these with words of its own (what waits, since when, what a person can do), and a disabled button would hide them.
 */
const isOwnCalculation = (job: { readonly kind: string }): boolean => job.kind !== 'cascade' && job.kind !== OwedKind;

/** The results of the month itself are old: the recalculation of this sheet helps. */
function isOwnResultsOld(finding: { readonly messageKey?: string | null } | null | undefined): boolean {
  return finding?.messageKey === 'err.ECR-SUB-4221.staleMethodologyResults';
}

/** A period of the source that is not approved, and what the periods of its project are: 202602 is February or the second quarter (J17). */
interface UnapprovedSource {
  readonly key: number;
  readonly kind: string | null;
}

const unapprovedSourceOf = (key: number | null | undefined, kind: string | null | undefined): UnapprovedSource | null =>
  key == null ? null : { key, kind: kind ?? null };

/** ✎ D-6: the states of the months of the yearly sheet in ascending order - from `monthColumns` (columns of different tables of one month are merged). */
function monthStatesOf(data: SubmissionTarget | undefined): readonly MonthState[] {
  if (data === undefined || !Array.isArray(data.monthColumns)) return [];

  const byKey = new Map<number, MonthState>();
  for (const column of data.monthColumns) {
    const seen = byKey.get(column.periodKey);
    // ⚠ The month rights are the same in all its columns; a missing field (an older server) means "not allowed".
    byKey.set(column.periodKey, {
      periodKey: column.periodKey,
      status: seen?.status ?? column.sheetStatus,
      canDecide: (seen?.canDecide ?? false) || column.canDecide === true,
      canRecall: (seen?.canRecall ?? false) || column.canRecall === true,
      canReturn: (seen?.canReturn ?? false) || column.canReturn === true,
      unapprovedSource: seen?.unapprovedSource ?? unapprovedSourceOf(column.unapprovedSourcePeriodKey, column.unapprovedSourcePeriodKind),
    });
  }

  return [...byKey.values()].sort((a, b) => a.periodKey - b.periodKey);
}

/**
 * ✎ Audit BL-1: the failure "the sheet changed since you opened it" (`409 approvalStateChanged`) - the state revision the
 * server compared against (`statusRevision`); `null` - a different failure.
 */
function changedSinceOpened(error: unknown): { readonly revision: string | null } | null {
  if (!(error instanceof EcrApiError) || error.problem.status !== 409) return null;
  const extensions = error.problem.extensions2;
  if (extensions?.['messageKey'] !== ApprovalStateChangedKey) return null;
  const revision = extensions['statusRevision'];

  return { revision: typeof revision === 'string' ? revision : null };
}

/** How many numbers came after the person had read the list of changes since the submission; `null` - another failure. */
function changedSinceSeen(error: unknown): number | null {
  if (!(error instanceof EcrApiError) || error.problem.status !== 409) return null;
  const extensions = error.problem.extensions2;

  return extensions?.['messageKey'] === 'err.ECR-DOC-0409.changedSinceSeen' ? Number(extensions['count'] ?? 1) : null;
}

/** The approval of out-of-date numbers was not confirmed, or what was confirmed is not true any more. */
function outOfDateRefusal(error: unknown): boolean {
  if (!(error instanceof EcrApiError) || error.problem.status !== 409) return false;
  const key = error.problem.extensions2?.['messageKey'];

  return (
    key === 'err.ECR-DOC-0409.approvalOutOfDate' ||
    key === 'err.ECR-DOC-0409.approvalOutOfDateChanged' ||
    key === 'err.ECR-DOC-0409.approvalMonthMoved'
  );
}

/** ✎ Audit BL-1: the failure key for approving/rejecting a sheet that changed after opening. */
const ApprovalStateChangedKey = 'err.ECR-DOC-0409.approvalStateChanged';

/** ✎ D-6: the failure "the state changed" (`409`) - the month states on screen are stale. */
function isConflict(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 409;
}

/** Month choice: explicit choice → month from the link → earliest; none fits - `null` (no action). */
function chooseMonth(options: readonly number[], picked: number | null, preferred: number | null): number | null {
  if (picked !== null && options.includes(picked)) return picked;
  if (preferred !== null && options.includes(preferred)) return preferred;

  return options[0] ?? null;
}

/** ✎ D-6: the decision label with the month - "Approve: April 2026"; without a month (not a yearly layout) - as before. */
export function decisionLabel(action: 'approve' | 'reject' | 'reopen' | 'recall', periodKey: number | null, nameOf: PeriodName): string {
  if (periodKey === null) {
    return action === 'approve'
      ? t('workflow.approve')
      : action === 'reject'
        ? t('workflow.reject')
        : action === 'reopen'
          ? t('workflow.reopen')
          : t('workflow.recall');
  }

  const period = nameOf(periodKey);

  return action === 'approve'
    ? t('workflow.approvePeriod', { period })
    : action === 'reject'
      ? t('workflow.rejectPeriod', { period })
      : action === 'reopen'
        ? t('workflow.reopenPeriod', { period })
        : t('workflow.recallPeriod', { period });
}

/** An action performed immediately (waiting for the typed input to be saved). */
export interface RunnableSheetAction {
  readonly loading: boolean;
  readonly run: () => void;
}

/**
 * What is allowed on a sheet and how to start it - without the button layout.
 *
 * ✎ UI-14 (mockup `docs/design/hybrid/screen-document.js`, `renderActions`):
 * the document page lays out the same actions differently - one primary action, ≤ 2
 * secondary, the rest in the "More" menu (KIT §1 item 2). The display rules (state, permission,
 * grant, simulation, `F-18`, A2-08) stay HERE and are not duplicated: `null` -
 * there is no action, and the layout does not draw it. `dialogs` are mounted outside the menu: the menu
 * unmounts its content as soon as it closes.
 */
export interface SheetActionsModel {
  /** `blockedReason` - why recalculation is impossible right now (a submitted neighbouring sheet); `null` - possible. */
  readonly recalculate:
    | (RunnableSheetAction & {
        readonly running: boolean;
        readonly blockedReason: string | null;
        /** "Full recalculation" (`full: true`): only with the `Calculation.Recalculate` permission and for a yearly document; otherwise `null`. */
        readonly runFull: (() => void) | null;
        /**
         * ✎ b29 (P-1202-RECALC-FULL-DOC): "Recalculate whole document" - `sheetDefId: null`, all sheets in dependency order
         * (for a yearly document - all open months of the year). Only with the `Calculation.Recalculate` permission; otherwise `null`.
         */
        readonly runWholeDocument: (() => void) | null;
        /** "Queued: position N …" - only when the server returned a queue position; otherwise `null`. */
        readonly queueText: string | null;
        /** ✎ DOCUX L4: this screen's own job is in the queue (not started yet). */
        readonly queued: boolean;
        /** ✎ DOCUX L4: this screen's own job failed - the "Recalculation failed · Retry" chip until the next run. */
        readonly failed: { readonly errorCode: string | null; readonly correlationId: string | null } | null;
      })
    | null;
  /**
   * ✎ D-441: `periodKey` - the period the button will submit; `options` - the unsubmitted open periods to choose from.
   * ✎ D-441 "skeleton flicker": `checking` - the sheet or period has just changed, and only the answer of the
   * PREVIOUS key is at hand (`isPlaceholderData`). The button stays in place (the same width - "More" does not move), but
   * `run` and `pick` do nothing: the target of another sheet/period is not submitted.
   */
  readonly submit:
    | (RunnableSheetAction & {
        readonly periodKey: number;
        readonly nextPeriodKey: number | null;
        /** ✎ fx-doc-workflow-ux (coord. 07.12): the earliest unsubmitted period is EARLIER than the one the button will submit; 
ull - there are no earlier ones. */
        readonly earlierPeriodKey: number | null;
        readonly options: readonly number[];
        readonly pick: (periodKey: number) => void;
        readonly checking: boolean;
        /**
         * ✎ D-6 (item 11): why the server will currently reject the submission of this period - the month of the HSE400 source document is not
         * approved (`submission-target.periods[].unapprovedSourcePeriodKey`, the same rule as the submission gate);
         * the button is disabled, `run` does nothing. `null` - no obstacle. Formula errors are not included here.
         */
        readonly blockedReason: string | null;
        /**
         * ✎ doc-head-a2 (mockup A″, defect 2): a SHORT reason next to the button ("Wait: recalculating 3 of 12") - the same
         * obstacle as `blockedReason`, in words for the actions row; `null` - no obstacle.
         */
        readonly waitText: string | null;
        /** The obstacle is that the sheet was never calculated, and `recalculate.run` of this person removes it. */
        readonly recalculateFirst: boolean;
      })
    | null;
  /**
   * ✎ D-441 CLS: the shape of the actions row is not yet known - the first `submission-target` answer is on its way, and the person MAY submit
   * (the "Submit" slot will appear). Without the submit permission (simulation, a grant below `Write`, an archived project) - `false`
   * at once: "Submit" will not exist under any answer, and the skeleton would only flicker.
   */
  readonly submitPending: boolean;
  /**
   * ✎ D-6 (item 5): yearly layout, the first answer with the month states and rights is still on its way - there are no decision actions yet
   * (we do not guess the month by the anchor), the row holds the skeleton.
   */
  readonly decisionPending: boolean;
  /**
   * ✎ D-6: `periodKey` - the month the button will decide (yearly layout: the earliest one over which this person MAY decide,
   * or the one chosen in ▾ / by the column mark / from the queue link); `null` - the page period, the label without a month. `options` -
   * the months over which the person may do this action, `pick` - the choice.
   */
  readonly approve:
    | (DecisionPeriod & {
        readonly loading: boolean;
        readonly ask: () => void;
        /**
         * ✎ D-6 (coordinator debt): why the server will currently reject the approval of the target - the month of the HSE400 source document is not
         * approved (`submission-target`: `monthColumns[]` / `periods[].unapprovedSourcePeriodKey`, the same rule
         * as the approval gate at any step); the button is disabled, `ask` does nothing. "Reject" is available.
         */
        readonly blockedReason: string | null;
        /** ✎ doc-head-a2: a short reason for the actions row (see `submit.waitText`). */
        readonly waitText: string | null;
      })
    | null;
  readonly reject: { readonly ask: () => void; readonly periodKey: number | null } | null;
  readonly reopen: (DecisionPeriod & { readonly ask: () => void; readonly askFor: (periodKey: number) => void }) | null;
  /**
   * ✎ D-6 (item 4): recall - separate from the "Approve" target: one item per each month this person can recall
   * (yearly layout, "Recall: <month>"); outside it - one item without a month (`periodKey: null`). Empty - nothing.
   */
  readonly recall: readonly { readonly ask: () => void; readonly periodKey: number | null }[];
  /**
   * ✎ LIVE-STATUS: the sheet state on screen is stale (someone else's transition, a new state on its way) - the workflow actions stay
   * in place but disabled (`aria-disabled`), and their `run`/`ask` do nothing.
   */
  readonly stale: boolean;
  /**
   * ✎ D-6: the month the yearly-layout state banner speaks about: the "Approve" target (the person decides), otherwise the "Return
   * for edits" target, otherwise the earliest submitted, otherwise the earliest approved. `canDecide` - this person decides this month
   * (the role step in the banner). `null` - there are no submitted/approved months or they are not known yet.
   */
  readonly monthBanner: { readonly periodKey: number; readonly state: DecisionKind; readonly canDecide: boolean } | null;
  /** ✎ submitted-months AC-2: the state of EACH month of the yearly sheet (`submission-target.monthColumns`); empty - not a "year" or not known yet. */
  readonly monthStates: readonly { readonly periodKey: number; readonly status: string }[];
  /**
   * ✎ doc-head-a2 (mockup A″, defect 4): the last SUCCESSFUL approval from this tab - the month (yearly layout; otherwise the page
   * period) and a counter (each new one is a new value); the header opens the next month that is waiting and states the summary.
   */
  readonly lastApproved: { readonly periodKey: number; readonly seq: number } | null;
  readonly dialogs: JSX.Element;
}

/**
 * ⛔ N3-01: the action address is `sheet × period`, TAKEN AT THE MOMENT OF THE CLICK. The button first waits for the typed input to be saved
 * (`settleAndFlushEdits`, up to 3 s), and if the tab is switched during that time, the mutation options are already from ANOTHER
 * sheet: something other than what the operator saw under the cursor would be submitted, and its permissions would not be rechecked.
 * So the address travels as a mutation VARIABLE and is not taken from props at execution time. `sheetName` is only for the failure
 * toast (it names the sheet the action is on).
 */
type SheetAddress = { readonly sheetDefId: number; readonly periodKey: number };
type ActionTarget = SheetAddress & { readonly sheetName: string | null; readonly sheetCopyId: number | null };

/** The `sheetCopyId` request field: only for a copy - the original does not send it (contract: without it - the original). */
function copyPart(sheetCopyId: number | null): { sheetCopyId?: number } {
  return sheetCopyId === null ? {} : { sheetCopyId };
}

/** The `confirmedImpact` request field: only when present - otherwise the request body is as it was before B80 N5. */
function impactPart(confirmed: ConfirmedImpact | undefined): {
  confirmedImpact?: { hash: string | null; reason: string | null; recalculateApproved: boolean };
} {
  return confirmed === undefined
    ? {}
    : {
        confirmedImpact: {
          hash: confirmed.hash,
          reason: confirmed.reason,
          recalculateApproved: confirmed.recalculateApproved ?? false,
        },
      };
}

/**
 * ✎ Audit BL-1: the `expectedStatusRevision` field - the state revision the approver saw; unknown (there is no live polling
 * of this sheet × month) - the field is absent, and the server does not compare.
 */
function revisionPart(revision: string | null): { expectedStatusRevision?: string } {
  return revision === null ? {} : { expectedStatusRevision: revision };
}

/** B80 N5: an impact awaiting the person's decision (the impact dialog); `proceed` performs the action itself with confirmation. */
interface ImpactAsk {
  readonly action: SourceImpactAction;
  readonly impact: SourceImpact;
  readonly proceed: (confirmed: ConfirmedImpact) => Promise<unknown>;
}

export function useSheetActions({
  documentId,
  sheetDefId,
  sheetCopyId = null,
  periodKey,
  state,
  sheetName = null,
  sheetCode = null,
  lock = null,
  yearLayout = false,
  decideMonth = null,
  onDecideConsumed,
}: SheetActionsProps): SheetActionsModel {
  const queryClient = useQueryClient();
  const session = useSession();
  const periodLabel = usePeriodName();
  // The source can belong to another project. Without its kind (an older server) only the same period is known to be of the same kind.
  const sourceLabel = ({ key, kind }: UnapprovedSource, own: number): string =>
    kind === null && key === own ? periodLabel(key) : periodNameOf(key, kind);

  // A snapshot of this render's address: what the operator sees at the moment of the click (N3-01).
  const here: ActionTarget = { sheetDefId, periodKey, sheetName, sheetCopyId };

  // Which action awaits a reason; `null` - the dialog is closed.
  // ✎ UAT-p3 №1: "Submit: <month>" also asks (like Approve / Return) - the target may not be the month shown on screen.
  const [asking, setAsking] = useState<'submit' | 'approve' | 'reject' | 'reopen' | 'recall' | null>(null);
  const closeSubmitConfirm = (): void => setAsking((now) => (now === 'submit' ? null : now));
  // The month in the confirmation text is state, not `askedAt` (we do not read a ref during render).
  const [askedPeriod, setAskedPeriod] = useState<number>(periodKey);

  // ⚠ The address the dialog was opened for: the confirmation applies to the sheet that was asked about, not to the one open
  // at the moment of confirmation (the tab can be switched even under the dialog - browser history, hotkeys).
  const askedAt = useRef<ActionTarget>(here);
  // Numbers that came while the person was reading the list in the approval dialog; the last approval was refused because of them.
  const [newerChanges, setNewerChanges] = useState<number | null>(null);
  // The last approval was refused because the numbers are out of date in another way than the person confirmed.
  const [readAgain, setReadAgain] = useState(false);
  // The sheet the list in that dialog belongs to (state, not `askedAt`: a ref isn't read during render).
  const [approving, setApproving] = useState<ActionTarget>(here);

  // ✎ B80 N5 (D-554): the impact of the action on dependent documents - a dialog awaiting confirmation; `null` - none.
  const [impactAsk, setImpactAsk] = useState<ImpactAsk | null>(null);
  // The impact request is in flight: the action dialog stays busy so that a double click does not fire the action twice.
  const [impactChecking, setImpactChecking] = useState(false);
  // ✎ doc-head-a2 (defect 4): the last successful approval - the header opens the next month that is waiting.
  const [lastApproved, setLastApproved] = useState<{ readonly periodKey: number; readonly seq: number } | null>(null);

  const ask = (action: 'approve' | 'reject' | 'reopen' | 'recall', targetPeriod: number): void => {
    // ✎ D-6: the address is the decision TARGET month, taken at the moment of the click (N3-01); outside the yearly layout this is the page `periodKey`.
    const at = { ...here, periodKey: targetPeriod };
    askedAt.current = at;
    setAskedPeriod(at.periodKey);
    setApproving(at);
    setNewerChanges(null);
    setReadAgain(false);
    setAsking(action);
  };

  /**
   * Rereads the document state after each workflow change - of THAT sheet and period on which the action was performed.
   * ✎ LIVE-STATUS: the list of keys is one (`refreshSheetWorkflow`), shared with the live polling of others' transitions.
   */
  const refresh = async (at: SheetAddress): Promise<void> => {
    // ✎ Audit BL-1: the own action shifted the state revision - what the screen saw will be told again by the live polling.
    forgetApprovalRevision(documentId, at.sheetDefId, at.periodKey, sheetCopyId);
    await refreshSheetWorkflow(queryClient, documentId, at);
    // ✎ D-6: the yearly page stands on the anchor, and the action was on another month - the page state (summary, buttons) must be reread too.
    if (yearLayout && at.periodKey !== periodKey) {
      await refreshSheetWorkflow(queryClient, documentId, { sheetDefId: at.sheetDefId, periodKey });
    }
  };

  /*
   * ✎ D-6 (item 10): the live polling watches only the anchor, while the decisions of the yearly page are over other months. The failure
   * "state changed" (`409`: someone managed to approve, recall, return) - reread the month states and rights so that the
   * buttons and marks become truthful; the person sees the failure itself as usual.
   */
  const refreshMonthsOnConflict = (error: unknown): void => {
    if (isConflict(error)) void queryClient.invalidateQueries({ queryKey: ['submission-target', documentId] });
  };

  // ✎ LIVE-STATUS: someone else has just changed the sheet state, and the new state is still on its way - an action against the old state is
  // unavailable (the buttons stay in place with `aria-disabled`, a click sends nothing).
  const statusStale = useStatusStale(documentId, periodKey);

  // FR-5.19: warnings the server asked to confirm; `null` - the dialog is closed.
  const [warnings, setWarnings] = useState<string[] | null>(null);
  // ⚠ The address of the submission the server asked to confirm the warning for: "Submit anyway" submits IT.
  const warnedAt = useRef<ActionTarget>(here);

  const submit = useMutation({
    mutationFn: ({
      sheetDefId: sheet,
      periodKey: period,
      sheetCopyId: copy,
      acknowledgeWarnings,
    }: ActionTarget & { acknowledgeWarnings: boolean }) =>
      apiFetch(`/api/v1/documents/${documentId}/submit`, {
        method: 'POST',
        body: JSON.stringify({
          sheetDefId: sheet,
          periodKey: period,
          ...copyPart(copy),
          acknowledgeWarnings,
        } satisfies SheetWorkflowRequest),
      }),
    onSuccess: async (_result, at) => {
      setWarnings(null);
      closeSubmitConfirm();
      withdrawNotice(SubmitWaitsRecalcNoticeId);
      await refresh(at);
      // ✎ D-441: the "next one is …" warning stands next to the button BEFORE submission (`SubmitPeriodPicker`); after
      // it the button itself moves to the next period.
      showDone(t('document.submitted'));
    },
    // ⚠ The reason is shown as is: Submit with orphaned rows
    // (`ECR-SUB-4221`) is not a "server error" but a list of what has to be
    // fixed. The exception is "a warning without confirmation" (FR-5.19): it is
    // a question, not a refusal, so instead of a toast - a dialog with the list.
    onError: (error, at) => {
      closeSubmitConfirm();
      refreshMonthsOnConflict(error);
      // ✎ submitted-months AC-3: another window submitted this month earlier - an understandable word instead of "only a draft…", and the states
      // (submission target, summary, slices) are reread by themselves, without F5.
      if (isSubmitWrongState(error)) {
        setWarnings(null);
        showWarning(t('workflow.submitAlreadySubmitted'));
        void refresh(at);
        return;
      }
      // ✎ DOCUX L9 (Q6): the server refused because of empty required inputs - not a toast, but a jump to the first cell with an explanation
      // (the table lists are reread: the server also knows rows the person did not edit, and tables not yet opened).
      // ✎ DOCUX (RC b18): the edits have just been saved, the quiet recalculation is still running - not a dead end and not an error toast: the message row
      // says the submission awaits recalculation (the chip shows the state), and gives "Submit again".
      if (isOwnRecalculationPending(error)) {
        void queryClient.invalidateQueries({ queryKey: calcStatusKey(documentId, at.periodKey) });
        showSubmitWaitsRecalc(() => void settled.run(() => submit.mutateAsync({ ...at, acknowledgeWarnings: false })));
        return;
      }
      if (isRequiredInputsRefusal(error)) {
        void refreshAllRequiredInputs(queryClient, documentId).then(() =>
          window.setTimeout(() => {
            if (!guardSubmitNeedsInput(yearLayout ? at.periodKey : null)) showSheetError(error, at.sheetName);
          }, 0),
        );
        return;
      }
      const pending = warningsToConfirm(error);
      if (pending === null) {
        setWarnings(null);
        showSheetError(error, at.sheetName);
        return;
      }
      warnedAt.current = at;
      setWarnings(pending);
    },
  });

  const decide = useMutation({
    mutationFn: (
      verdict: ActionTarget & {
        approved: boolean;
        reason: string | null;
        confirmedImpact?: ConfirmedImpact | undefined;
        /** Token of the list of changes since the submission the person read; the server refuses if anything came after it. */
        seenChanges?: string | null;
        /** Mark of the out-of-date numbers the person was told about and confirms. */
        confirmedOutOfDate?: string | null;
      },
    ) =>
      apiFetch(`/api/v1/documents/${documentId}/approve`, {
        method: 'POST',
        body: JSON.stringify({
          sheetDefId: verdict.sheetDefId,
          periodKey: verdict.periodKey,
          ...copyPart(verdict.sheetCopyId),
          approved: verdict.approved,
          reason: verdict.reason,
          ...impactPart(verdict.confirmedImpact),
          ...revisionPart(seenApprovalRevision(documentId, verdict.sheetDefId, verdict.periodKey, verdict.sheetCopyId)),
          ...(verdict.seenChanges == null ? {} : { seenChanges: verdict.seenChanges }),
          ...(verdict.confirmedOutOfDate == null ? {} : { confirmedOutOfDate: verdict.confirmedOutOfDate }),
        } satisfies ApproveSheetRequest),
      }),
    onSuccess: async (_result, verdict) => {
      await refresh(verdict);
      setAsking(null);
      setImpactAsk(null);
      showDone(verdict.approved ? t('workflow.approved') : t('workflow.rejected'));
      if (verdict.approved) setLastApproved((before) => ({ periodKey: verdict.periodKey, seq: (before?.seq ?? 0) + 1 }));
    },
    // ✎ B80 N5: a refusal because of the impact on dependents (the server requires confirmation or forbids) - the impact dialog on refusal.
    onError: (error, verdict) => {
      refreshMonthsOnConflict(error);
      // Numbers came after the person had read the list: not approved; the dialog stays (or comes back after the impact dialog)
      // with how many and the list read again.
      const newer = changedSinceSeen(error);
      const outOfDate = verdict.approved && outOfDateRefusal(error);
      if (newer !== null || outOfDate) {
        setImpactAsk(null);
        askedAt.current = verdict;
        setApproving(verdict);
        setNewerChanges(newer);
        setReadAgain(outOfDate);
        setAsking('approve');
        void queryClient.invalidateQueries({
          queryKey: changesSinceSubmissionKey(documentId, verdict.sheetDefId, verdict.periodKey, verdict.sheetCopyId),
        });
        return;
      }
      // ✎ Audit BL-1: the sheet changed since the approver opened it (recalled and resubmitted, another step…) - the decision
      // was not accepted; the dialog closes, the sheet state and data are reread, and only then the screen "sees" the new revision again.
      const changed = changedSinceOpened(error);
      if (changed !== null) {
        setAsking(null);
        setImpactAsk(null);
        showWarning(t('workflow.approvalStateChanged'));
        void refresh(verdict).then(() => {
          if (changed.revision !== null) {
            acknowledgeApprovalRevision(documentId, verdict.sheetDefId, verdict.periodKey, verdict.sheetCopyId, changed.revision);
          }
        });
        return;
      }
      if (verdict.approved && impactRefusal(error) !== null) {
        void askImpactAfterRefusal('approve', verdict, error, (confirmed) =>
          decide.mutateAsync({ ...verdict, confirmedImpact: confirmed }),
        );
        return;
      }
      showSheetError(error, verdict.sheetName);
    },
  });

  const reopen = useMutation({
    mutationFn: ({
      sheetDefId: sheet,
      periodKey: period,
      sheetCopyId: copy,
      reason,
      confirmedImpact,
    }: ActionTarget & { reason: string; confirmedImpact?: ConfirmedImpact | undefined }) =>
      apiFetch(`/api/v1/documents/${documentId}/reopen`, {
        method: 'POST',
        body: JSON.stringify({
          sheetDefId: sheet,
          periodKey: period,
          ...copyPart(copy),
          reason,
          ...impactPart(confirmedImpact),
        } satisfies ReopenDocumentRequest),
      }),
    onSuccess: async (_result, at) => {
      await refresh(at);
      setAsking(null);
      setImpactAsk(null);
      showDone(t('workflow.reopened'));
    },
    // ⚠ The most frequent refusal here is `ECR-PRD-4223`: the period is closed, and the
    // period must be opened first, which is a different permission (`D-67`). The text leads exactly there.
    // ✎ B80 N5: a refusal because of the impact on dependents - the impact dialog on refusal.
    onError: (error, at) => {
      refreshMonthsOnConflict(error);
      if (impactRefusal(error) !== null) {
        void askImpactAfterRefusal('reopen', at, error, (confirmed) =>
          reopen.mutateAsync({ ...at, confirmedImpact: confirmed }),
        );
        return;
      }
      showSheetError(error, at.sheetName);
    },
  });

  /**
   * ✎ B80 N5 (D-554): BEFORE an action that changes the source of dependent documents (final approval, return from
   * approved), it asks for the impact. No impact needed - the action goes at once; needed - the impact dialog opens, and the action
   * is performed by its confirmation (with the fingerprint the person saw, and a reason per the link policy).
   *
   * ⚠ A failure of the impact request does not block the action: the server requires confirmation anyway (`409`), and the dialog opens on the refusal.
   */
  async function guardImpact(
    action: SourceImpactAction,
    at: ActionTarget,
    proceed: (confirmed: ConfirmedImpact | undefined) => Promise<unknown>,
  ): Promise<unknown> {
    setImpactChecking(true);
    let impact: SourceImpact | null;
    try {
      impact = await fetchSourceImpact(documentId, at, action);
    } finally {
      setImpactChecking(false);
    }
    // ✎ Decision 19.11: through the UI the impact dialog ALWAYS appears when there is at least one dependent (the server requires confirmation only per policy).
    if (impact === null || impact.dependentCount === 0) return proceed(undefined);

    setAsking(null);
    setImpactAsk({ action, impact, proceed: (confirmed) => proceed(confirmed) });
    return undefined;
  }

  /** The impact dialog ON a server refusal (the confirmation is stale or was absent); the impact vanished - an ordinary refusal. */
  async function askImpactAfterRefusal(
    action: SourceImpactAction,
    at: ActionTarget,
    error: unknown,
    proceed: (confirmed: ConfirmedImpact) => Promise<unknown>,
  ): Promise<void> {
    const impact = await fetchSourceImpact(documentId, at, action);
    if (impact === null || impact.dependentCount === 0) {
      showSheetError(error, at.sheetName);
      return;
    }

    setAsking(null);
    setImpactAsk({ action, impact, proceed });
  }

  /*
   * ✎ D-6: the target month of decisions on the yearly page. The page stands on the anchor (January), while April may be the one submitted.
   * The month states AND THIS PERSON'S RIGHTS over each (approve/reject, recall, return) - `monthColumns`
   * of the `submission-target` response (the same request as submit's; one key): the right in the yearly sheet is its own for each
   * month (route step, submission author), so the target, ▾ and the column marks come only from months over which the person MAY act.
   * The default target is the earliest such month; then the choice by ▾ / a column mark / the month from the queue link.
   *
   * ⛔ While there is no answer (the first one or a stand-in - of another sheet, `keepPreviousData`) there are NO decision actions: "Approve" by
   * the anchor would decide the wrong month. A request failure or an answer without months - the old behaviour by the anchor state.
   */
  const submissionTarget = useSubmissionTarget(
    documentId,
    sheetDefId,
    periodKey,
    sheetCopyId,
    yearLayout ? YearMonthsPollMs : false,
  );
  const yearPending =
    yearLayout && !submissionTarget.isError && (submissionTarget.isLoading || submissionTarget.isPlaceholderData);
  const months = yearLayout && !yearPending ? monthStatesOf(submissionTarget.data) : [];
  const monthly = months.length > 0;
  // Anchor mode: an ordinary document, or a yearly one whose months are unknown (a failure, an answer without months).
  const anchorMode = !yearPending && !monthly;
  // The person's choice (▾ or the state mark in the column header) is in a shared store: the grid lives in another branch of the tree.
  const picks = useDecisionPicks(documentId, sheetDefId);
  const decideOptions = months.filter((m) => m.status === 'Submitted' && m.canDecide).map((m) => m.periodKey);
  const reopenOptions = months.filter((m) => m.status === 'Approved' && m.canReturn).map((m) => m.periodKey);
  const recallMonths = months.filter((m) => m.status === 'Submitted' && m.canRecall).map((m) => m.periodKey);
  const decideMonthKey = monthly ? chooseMonth(decideOptions, picks.decide, decideMonth) : null;
  const reopenMonthKey = monthly ? chooseMonth(reopenOptions, picks.reopen, null) : null;

  /*
   * ✎ D-6 (item 9): `?decide` applies once - as soon as the months are known, it becomes the person's choice (if the person can
   * decide that month) and disappears from the address; a sheet change removes it too. An ordinary document does not use the parameter - remove it too.
   */
  const decideConsumed = useRef(onDecideConsumed);
  decideConsumed.current = onDecideConsumed;
  const decideKnown = monthly || (!yearLayout && queryClient.getQueryData(['document', documentId, periodKey]) !== undefined);
  useEffect(() => {
    if (decideMonth === null || !decideKnown) return;
    if (monthly && decideOptions.includes(decideMonth)) pickDecisionMonth(documentId, sheetDefId, decideMonth, 'Submitted');
    decideConsumed.current?.();
  }, [decideMonth, decideKnown]);
  const decideSheet = useRef(sheetDefId);
  const decidePending = useRef(decideMonth);
  decidePending.current = decideMonth;
  useEffect(() => {
    if (decideSheet.current === sheetDefId) return;
    decideSheet.current = sheetDefId;
    if (decidePending.current !== null) decideConsumed.current?.();
  }, [sheetDefId]);

  /*
   * `BE-31`: recall of a submission by its author. ⛔ Whether to show the item is decided by the SERVER: "the submission author" and "no step
   * signed" cannot be derived from `/api/v1/me` and the sheet state. Anchor mode - `GET …/recall` (only on a submitted sheet;
   * until there is an answer - no item); yearly layout - `canRecall` of each month.
   */
  const recallAvailability = useRecallAvailability(
    documentId,
    sheetDefId,
    periodKey,
    anchorMode && isAllowed('recall', state),
    sheetCopyId,
  );
  const canRecall = anchorMode && isAllowed('recall', state) && recallAvailability.data?.canRecall === true;

  const recall = useMutation({
    mutationFn: ({ sheetDefId: sheet, periodKey: period, sheetCopyId: copy, reason }: ActionTarget & { reason: string }) =>
      apiFetch(`/api/v1/documents/${documentId}/recall`, {
        method: 'POST',
        body: JSON.stringify({ sheetDefId: sheet, periodKey: period, ...copyPart(copy), reason } satisfies RecallSheetRequest),
      }),
    onSuccess: async (_result, at) => {
      await refresh(at);
      setAsking(null);
      showDone(t('workflow.recalled'));
    },
    // ⚠ `409` here is not a failure: the approver managed to sign the step, and the text says exactly that.
    onError: (error, at) => {
      refreshMonthsOnConflict(error);
      showSheetError(error, at.sheetName);
    },
  });

  /**
   * Recalculation: queueing and **tracking it**.
   *
   * ⛔ There used to be a single notification "queued as `4f2c…`" - and that was
   * all (directive №09 `W8` item 7). The recalculation goes to the background, and there was no
   * feedback at all: the operator learned neither when the numbers were updated, nor that
   * the job failed. They saw a GUID and had nowhere to enter it - the same
   * defect the export already went through (`ExportButton.tsx`), fixed by the same
   * technique.
   *
   * ⚠ The grid is reread EXACTLY on completion, not on queueing:
   * refreshing it at once would show the old numbers under the caption
   * "recalculated".
   *
   * ── State: the job TOGETHER with the address it was queued for ───────────────
   *
   * ⛔ Audit 2026-09-16 §10.6: a lone `recalcJobId` lived here, and the completion
   * effect (below) closed over the CURRENT props `documentId`/`periodKey` -
   * not over those active at queueing. The component is not
   * remounted when the sheet/period is switched (`DocumentPage.tsx`
   * renders it without a `key`), so an operator who pressed "Recalculate"
   * on 202401 and moved to 202402 got three silent consequences:
   * (1) the button on 202402 spun on a job nobody had queued there, and
   * a repeated recalculation of that period was unavailable; (2) a toast
   * "recalculation completed" appeared over a FOREIGN period without any mention of
   * which one; (3) the cache `['document', id, 202402]` was invalidated instead of
   * `202401` - the period that was really recalculated stayed with the old numbers.
   *
   * ⚠ Tracking is NOT aborted on navigation (that would be a fourth consequence,
   * the opposite one): the job continues, and its completion must still update the cache
   * of ITS OWN period. Only the look of the BUTTON depends on the current screen.
   *
   * ⚠ There is ONE slot, and this is deliberate. An unlocked button on another period lets
   * the operator queue a second recalculation while the first is running - and then the client
   * stops tracking the first: its cache will update not on completion but by the
   * ordinary `staleTime` (30 s, `App.tsx`) on revisit. The price
   * is incommensurate with the earlier behaviour, where the button was locked on ALL
   * periods and a second recalculation was unreachable altogether; a job queue on the
   * client is a separate task, not this one.
   */
  const [recalc, setRecalc] = useState<{
    jobId: string;
    documentId: number;
    sheetDefId: number;
    periodKey: number;
  } | null>(null);

  const recalcJobId = recalc?.jobId ?? null;

  const recalculate = useMutation({
    mutationFn: ({ full, ...at }: ActionTarget & { readonly full?: boolean }) =>
      // ⛔ Q-331: `sheetDefId` now really narrows the recalculation to THIS
      // sheet (the parity directive with the old system, gap 2) - before
      // this package the button passed only `periodKey`, and the server
      // recalculated the whole document regardless of which sheet it
      // was pressed from.
      apiFetch<RecalcRequestOutcome>(`/api/v1/documents/${documentId}/recalculate`, {
        method: 'POST',
        body: JSON.stringify({
          periodKey: at.periodKey,
          sheetDefId: at.sheetDefId,
          full: full === true,
        } satisfies RecalculateDocumentRequest),
      }),
    onSuccess: (outcome, at) => {
      // ✎ UAT-recalc-ux: the sheet is approved - nothing to calculate; not an error but an explanation (the approved does not change).
      if (outcome.jobId === null || outcome.jobId === undefined) {
        showDone(t('recalc.nothingToRecalculate'));
        return;
      }

      const job = { jobId: outcome.jobId };
      // ⚠ The address is fixed EXACTLY HERE - at the moment the job got into the queue - and
      // does not change afterwards, however much the operator walks across periods.
      setRecalc({ jobId: job.jobId, documentId, sheetDefId: at.sheetDefId, periodKey: at.periodKey });
      // ⛔ B46(2): the TOAST has no job identifier at all (a person saw the raw `Recalculation-doc96-…`);
      // the `jobId` in the state - and hence in the polling request below - does not change.
      showSheetRecalcQueued(job.jobId, can(session.data, 'System.ViewHealth'));
    },
    onError: (error, at) => showSheetError(error, at.sheetName),
  });

  /**
   * ✎ b29 (P-1202-RECALC-FULL-DOC): "Recalculate whole document" - `sheetDefId: null`: the server queues ONE job for the whole
   * document, which calculates all unapproved sheets in dependency graph order (formulas - the template publication order across
   * sheets, methodologies - batches by result reads), rather than sheet by sheet by Id. A yearly document - `full: true` (all
   * open months of the year). The server skips approved sheets and returns them as a list - shown by `RecalcSkippedList`.
   */
  const [wholeOutcome, setWholeOutcome] = useState<RecalcRequestOutcome | null>(null);
  const recalculateWhole = useMutation({
    mutationFn: (at: ActionTarget) =>
      apiFetch<RecalcRequestOutcome>(`/api/v1/documents/${documentId}/recalculate`, {
        method: 'POST',
        body: JSON.stringify({
          periodKey: at.periodKey,
          sheetDefId: null,
          full: yearLayout,
        } satisfies RecalculateDocumentRequest),
      }),
    onSuccess: (outcome, at) => {
      if (outcome.jobId === null || outcome.jobId === undefined) {
        setWholeOutcome({ ...outcome, nothingToRecalculate: true });
        showDone(t('recalc.nothingToRecalculate'));
        return;
      }

      setRecalc({ jobId: outcome.jobId, documentId, sheetDefId: at.sheetDefId, periodKey: at.periodKey });
      showSheetRecalcQueued(outcome.jobId, can(session.data, 'System.ViewHealth'));
      if ((outcome.skipped?.length ?? 0) > 0) setWholeOutcome(outcome);
    },
    onError: (error, at) => showSheetError(error, at.sheetName),
  });

  /**
   * ⛔ The double-click guard is SYNCHRONOUS, not via `isPending`.
   * Mantine `Button` is disabled only together with `loading`, and that updates
   * only on the NEXT React render - a fast double click manages to
   * call `mutate()` twice BEFORE the first re-render.
   *
   * ✎ AN-28 P2-2: previously only Recalculate was guarded this way (`recalculateInFlight`);
   * Submit/Approve/Reject after L8-01 also had a window for saving the typed input, in
   * which the button did not show as busy. Now all sheet actions are one
   * single-flight over the whole path "save -> action -> response".
   */
  const narrow = useNarrowScreen();
  const settled = useSettledAction(
    submit.isPending || decide.isPending || recalculate.isPending || recalculateWhole.isPending,
  );

  /*
   * ✎ B80 N5 (D-554, human decision 19.11): the FIRST edit of a source sheet per session shows which of the dependents will be recalculated
   * and which will not (approved ones are skipped). It does not block the edit or the save - information only; "do not ask until the end of the session for
   * this sheet" is in the dialog itself. An administrator with the `Calculation.RecalculateApprovedDependents` permission can tick
   * "and approved" - then the recalculation of approved ones goes AFTER the edits are saved (an explicit request with a reason, everything in the log).
   */
  const pendingCount = usePendingCount();
  const previousPending = useRef(0);
  // ✎ D-5: the impact is asked for the MONTH(S) of the real edits (month = the edit column, `editedPeriods`), not for the anchor period
  // of the page: the yearly template shows months as columns, and the page always stands on January (the edit slice is anchor too). A month is asked once per screen lifetime.
  // F09: where the server gives no owner periods (a page of the whole year), a month not asked about yet is a new question of the same period; `null` - all months.
  const checkedEditPeriods = useRef(new Map<string, ReadonlySet<number> | null>());
  const editCheckRunning = useRef(false);
  const [editNotice, setEditNotice] = useState<readonly EditImpact[] | null>(null);
  // F09: edits whose approved readers nobody has asked to recalculate yet, by document, sheet and period: the next window names them too, there is no later press.
  // The page may go over to another document without being built anew, so the keys name the document as well.
  // An entry leaves only when the server has taken the request, and comes back when the period is edited again.
  const leftApproved = useRef(new Map<string, { readonly months: readonly number[] | undefined }>());
  /** Periods of the edits that approved numbers read. */
  const readByApproved = useRef(new Set<string>());
  const approvedRecalcRequests = useRef<
    { key: string; documentId: number; hash: string; reason: string; sheetDefId: number; periodKey: number; months: readonly number[] | undefined }[]
  >([]);
  const ownEdits = `${String(documentId)}:${String(sheetDefId)}:`;

  const runApprovedRecalc = async (): Promise<void> => {
    const requests = approvedRecalcRequests.current.map((request) => ({ ...request, left: leftApproved.current.get(request.key) }));
    approvedRecalcRequests.current = [];
    let queued: number | null = null;
    for (const { key, left, ...request } of requests) {
      try {
        const result = await recalculateApprovedDependents(request.documentId, request, request.hash, request.reason);
        queued = (queued ?? 0) + result.queued;
        // An edit made meanwhile has put another entry in its place: it isn't in this request.
        if (left !== undefined && leftApproved.current.get(key) === left && holdsMonths(request.months, left.months)) leftApproved.current.delete(key);
      } catch (error) {
        showApiError(error);
      }
    }
    if (queued !== null) showDone(t('sourceImpact.approved.queued', { queued }));
  };

  /** The impact of the edits of a period together with those saved before whose approved readers stay on the old number. */
  const readEditImpact = async (editedPeriod: number, months: readonly number[] | undefined): Promise<readonly EditImpact[]> => {
    const own = ownEdits;
    const asked = [...leftApproved.current].filter(([key]) => key.startsWith(own)).map(([key, { months: before }]) => ({ period: Number(key.slice(own.length)), before }));
    const same = asked.find((one) => one.period === editedPeriod);
    const read = async (period: number, wanted: readonly number[] | undefined): Promise<EditImpact | null> => {
      const impact = await fetchSourceImpact(documentId, { sheetDefId, periodKey: period, sheetCopyId, months: wanted }, 'edit');

      return impact === null || impact.dependentCount === 0 ? null : { periodKey: period, months: wanted, impact };
    };
    const now = await read(editedPeriod, same === undefined ? months : joinMonths(same.before, months));
    if (now === null) return [];
    const earlier = await Promise.all(asked.filter((one) => one !== same).map((one) => read(one.period, one.before)));
    if (now.impact.approvedCount > 0) {
      leftApproved.current.set(`${own}${String(editedPeriod)}`, { months: now.months });
      readByApproved.current.add(`${own}${String(editedPeriod)}`);
    }

    return [now, ...earlier.filter((one): one is EditImpact => one !== null && one.impact.approvedCount > 0)];
  };

  useEffect(() => {
    const was = previousPending.current;
    previousPending.current = pendingCount;

    const targetOfEdits = (): SubmissionTarget | undefined =>
      queryClient.getQueryData<SubmissionTarget>(submissionTargetKey(documentId, sheetDefId, periodKey, sheetCopyId));
    const periodsOfEdits = (): number[] => {
      const monthColumns = targetOfEdits()?.monthColumns;
      const edited = editedPeriods(pendingSlices(), Array.isArray(monthColumns) ? monthColumns : undefined);
      // Without slices (must not happen with pendingCount > 0) - the page period, as before D-5.
      return edited.length > 0 ? edited : [periodKey];
    };
    // ✎ The edit months (yearly HSE400: month = column): the server will show those consumer months that the cascade will calculate (D-572).
    const monthsOfEdits = (): number[] | undefined => editedMonths(pendingSlices(), targetOfEdits()?.monthColumnCodes);

    // F09: a period edited again after the request for its approved readers waits for the next one.
    if (pendingCount > 0 && sheetCopyId === null) {
      for (const p of periodsOfEdits()) {
        const key = `${ownEdits}${String(p)}`;
        if (!readByApproved.current.has(key)) continue;
        const left = leftApproved.current.get(key);
        leftApproved.current.set(key, { months: left === undefined ? monthsOfEdits() : joinMonths(left.months, monthsOfEdits()) });
      }
    }

    // There is an edit (a new value in the slice): ask the impact for every not-yet-asked month of edits, once per sheet during the screen
    // lifetime; show the first month with dependents. Sequentially, so as not to flood the server or open several dialogs.
    if (pendingCount > 0 && sheetCopyId === null && editNotice === null && !editCheckRunning.current && !isEditNoticeSuppressed(documentId, sheetDefId)) {
      const nextPeriod = (): number | undefined => {
        const byMonths = (targetOfEdits()?.monthColumns ?? []).length === 0;
        const months = monthsOfEdits();
        return periodsOfEdits().find((p) => {
          const checked = checkedEditPeriods.current.get(`${ownEdits}${String(p)}`);

          return checked === undefined || (byMonths && checked !== null && (months === undefined || months.some((month) => !checked.has(month))));
        });
      };
      if (nextPeriod() !== undefined) {
        editCheckRunning.current = true;
        void (async () => {
          try {
            for (let p = nextPeriod(); p !== undefined; p = nextPeriod()) {
              const months = monthsOfEdits();
              const key = `${ownEdits}${String(p)}`;
              checkedEditPeriods.current.set(key, months === undefined ? null : new Set([...(checkedEditPeriods.current.get(key) ?? []), ...months]));
              if (isEditNoticeSuppressed(documentId, sheetDefId)) break;
              const parts = await readEditImpact(p, months);
              if (parts.length > 0) {
                setEditNotice(parts);
                break;
              }
            }
          } finally {
            editCheckRunning.current = false;
          }
        })();
      }
    }

    // The edits are saved (there were some → none): perform the deferred recalculation of approved ones.
    if (was > 0 && pendingCount === 0 && approvedRecalcRequests.current.length > 0) {
      void runApprovedRecalc();
    }
  }, [pendingCount]);
  // ✎ UI-14: the actions became a model for the document panel - the spinner by the threshold
  // `FR-14.26`, not from the first frame (the `pendingSpinner.ratchet`).
  const submitLoading = usePendingLoading(submit.isPending);
  const decideLoading = usePendingLoading(decide.isPending);
  const recalculateLoading = usePendingLoading(recalculate.isPending || recalculateWhole.isPending);

  const recalcJob = useQuery({
    queryKey: ['job', recalcJobId],
    queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(recalcJobId ?? '')}`),
    enabled: recalcJobId !== null,

    // ⚠ The polling rule is in the pure module `jobFollow.ts`: it is precisely what
    // was missing, and precisely what must be tested separately from the component.
    // PERF-08: "Queued" back-off 2→4→8→15 s, "Running" ~1.5 s, ±20 %.
    refetchInterval: (query) => jobRefetchInterval(query),

    // ⚠ `retry: false` and a silent stop on failure: `GET /jobs/{id}` requires
    // a separate permission (`System.ViewHealth`, `Q-156`), and an operator without it must
    // stay with the queued job, not with a red notification about a permission
    // they did not ask for.
    retry: false,
  });

  /*
   * ⛔ A job state that COULD NOT BE READ is not "still running".
   * `GET /jobs/{id}` requires a separate permission (`System.ViewHealth`, `Q-156`), and
   * without it the button would spin forever: the operator would see "recalculating"
   * for a job whose state is simply not shown to them. So a read failure
   * stops the tracking silently - the job is queued, and that has already been said.
   */
  const outcome = recalcJobId === null
    ? null
    : outcomeOf(recalcJob.data?.state, recalcJob.isError, recalcJob.data?.effectiveState);

  // ⛔ §10.6: "running" is about THIS screen, not about any job in
  // the component memory. A button on another sheet/period must be ordinary
  // and clickable: nothing is queued there, and forbidding its recalculation
  // would show a locked button without any reason.
  const recalcIsHere =
    recalc !== null &&
    recalc.documentId === documentId &&
    recalc.sheetDefId === sheetDefId &&
    recalc.periodKey === periodKey;

  const recalcRunning = recalcIsHere && outcome === 'running';

  /*
   * ✎ debts-1216-perf: the end of the job is visible in `calc-status` (the chip polls it every second while the job runs), while the state of the job itself is
   * with the PERF-08 back-off (in the queue 2→4→8→15 s). A job that stood in the queue for a few seconds and finished showed
   * "Recalculating…" for up to 15 s more (live measurement: 12-14 s from the click to "Calculated" on a tiny document, POST - 0.3 s).
   * Now: a `calc-status` of the document fresher than the last job answer without this job among the active ones - re-ask
   * the job at once (the end is visible in ≈ 1 s). The job polling as such does not get more frequent.
   */
  const recalcJobAnsweredAt = recalcJob.dataUpdatedAt;
  useEffect(() => {
    if (recalc === null || outcome !== 'running' || recalcJobAnsweredAt === 0) return undefined;
    const { jobId, documentId: recalcDocumentId } = recalc;
    return queryClient.getQueryCache().subscribe((event) => {
      if (event.type !== 'updated' || event.action.type !== 'success') return;
      const { queryKey, state } = event.query;
      if (queryKey[0] !== 'document' || queryKey[1] !== recalcDocumentId || queryKey[3] !== 'calc-status') return;
      const status = state.data as { readonly activeJobs?: readonly { readonly jobId: string }[] } | undefined;
      if (!Array.isArray(status?.activeJobs) || state.dataUpdatedAt <= recalcJobAnsweredAt) return;
      if (status.activeJobs.some((job) => job.jobId === jobId)) return;
      void queryClient.refetchQueries({ queryKey: ['job', jobId], exact: true });
    });
  }, [recalc, outcome, recalcJobAnsweredAt, queryClient]);

  // ⛔ The END is announced exactly once per job: the polling continues
  // for several ticks after completion (React Query returns the same data from the cache), and
  // without this mark the operator would get a series of identical notifications.
  const reported = useRef<string | null>(null);

  useEffect(() => {
    if (recalc === null || outcome === null || outcome === 'running') return;

    // The state could not be read - stay silent: the job is queued, and that has
    // already been said; there is no point in notifying about a permission the operator did not ask for.
    if (outcome === 'unknown') return;
    if (reported.current === recalc.jobId) return;

    reported.current = recalc.jobId;

    if (outcome === 'succeeded') {
      // ⛔ §10.6: the period is IN THE TEXT of the toast. "Recalculation completed" shown
      // over another period (the operator moved on while the job ran) states
      // a falsehood about what the person is looking at. No new catalog row is
      // added here - the catalog lives in the DB seed, outside this package - so the period
      // is appended to the existing row with the same `·` that already signs
      // the dialogs (`UserAccessEditor.tsx`).
      // ✎ DOCUX L4 (ST-7): "figures are up to date" - only when the card after the reread really is not stale
      // (an edit during the run leaves the results stale - then the chip says so, not an "up to date" toast).
      const doneText = `${t('workflow.recalcDone')} · ${String(recalc.periodKey)}`;
      const cardKey = ['document', recalc.documentId, recalc.periodKey] as const;
      void queryClient.invalidateQueries({ queryKey: cardKey }).then(() => {
        if (queryClient.getQueryData<{ resultsStale?: boolean | null }>(cardKey)?.resultsStale !== true) showDone(doneText);
      });

      // ⚠ The grid is reread EXACTLY here: refreshing it on queueing
      // would show the old numbers under the caption "recalculated".
      //
      // ⛔ And precisely by the CAPTURED address, not by the current props: otherwise
      // the refresh goes to a period that was not recalculated, while the one that
      // was recalculated stays with the old numbers forever (until revisit).
      //
      // ⛔ `CL-02`: and precisely the slices of THIS sheet, not a prefix match on
      // `['table-slice']` - that covered every mounted slice (up to 91
      // per sheet), and all of them went at once as the system's heaviest request.
      // Slices outside the sheet are marked stale without a request.
      void invalidateSlices(queryClient, {
        documentId: recalc.documentId,
        periodKey: recalc.periodKey,
        sheetDefId: recalc.sheetDefId,
      });

      // The "Needs recalculation (N)" chip in the document list reads the period summary.
      void queryClient.invalidateQueries({ queryKey: ['documents', 'summary'] });

      return;
    }

    // ⛔ Q-234: `error`, not `message` - the same field mix-up as in
    // `PeriodsPage`/`ExportButton`. `Message` is the last progress
    // (`IJobProgress.ReportAsync`), on failure it stays what it was
    // before it; the failure reason is carried by `Error` (`FinishAsync`, `QuartzJobAdapter.cs`).
    // ⛔ `X-04`: the raw job `error` went here - a Ukrainian server sentence or
    // an SQL exception text on an English screen. To the person - the reason as a CODE via
    // the catalog (`JobFailure`: `err.<errorCode>`) and a correlation for support.
    notifications.show({
      color: 'statusError',
      title: t('workflow.recalcFailed'),
      message: (
        <JobFailure
          state="Failed"
          errorCode={recalcJob.data?.errorCode}
          correlationId={recalcJob.data?.correlationId}
        />
      ),
    });
  }, [recalc, outcome, recalcJob.data?.errorCode, recalcJob.data?.correlationId, queryClient]);

  const me = session.data;

  /*
   * ⛔ F9 (`docs/build/UI-WALKTHROUGH.md`). Before this, "Submit", "Approve" and
   * "Reject" were shown ONLY by the sheet state, while the neighbouring
   * "Recalculate" and "Return for edits" were also by permission. The consequence from the screenshot
   * `07-document-open.png`: an operator with a `Write` grant on the project saw a blue
   * "Submit" button, and the server answers it with `ECR-ACCS-0403`
   * (`EditRules.CanSubmit`: the `GrantLevel.Submit` threshold).
   *
   * ⚠ The project is taken from the ALREADY read cache, not by a new request: `DocumentPage`
   * holds `['document', id, periodKey]` (the same key that `refresh` above
   * invalidates) and renders this component only inside its own `AsyncBoundary`,
   * i.e. when `DocumentSummary` is already there. An empty cache is `null`, i.e.
   * `None`, i.e. no button: the refusal is closed, not open.
   */
  const summary = queryClient.getQueryData<DocumentSummary>([
    'document',
    documentId,
    periodKey,
  ]);

  // ✎ P-1129-ACCESS: owner mode - a role in SOMEONE ELSE'S document gives no rights (the card's `myAccess` is a server decision).
  // ✎ P-1130-ADMIN-ALL: the documents administrator (the card's decision) - Manage everywhere; narrowing to a sheet does not lower it.
  const grant =
    summary?.administersAll === true
      ? 'Manage'
      : summary !== undefined && !roleGrantsApply(summary)
        ? standInGrant(me, summary, sheetDefId)
        : effectiveGrant(me, summary?.projectId ?? null, sheetDefId, summary?.actsAsDeputy === true);

  /**
   * ✎ B139 (B75): a template version "without submission and approval" (`DocumentSummary.workflowMode = 'None'`) - submission,
   * approval, return and recall are not shown at all: the server would answer them with a refusal, and the value
   * is seen by reporting right after saving. Data protection in such a template is row locking, not the sheet state.
   * ⚠ "Reopen" stays by the sheet state: a document moved to such a version with submitted sheets would otherwise
   * have no way back to draft.
   */
  const workflowOff = summary?.workflowMode === 'None';

  /**
   * Whether the server will let this person's workflow action through.
   *
   * ⚠ Simulation refuses FIRST - just like on the server: `CanSubmit`,
   * `CanApprove` and `CanReopen` begin with `profile.IsSimulation` →
   * `SimulationReadOnly`. An administrator who looks with someone else's rights
   * (`FR-6.16a`) does not write on behalf of someone else.
   */
  /**
   * ✎ D-285 (variant B′, coordinator decision): the server allows submission with
   * level >= Submit OR >= Write together with the project permission `Document.Submit`.
   * The client does NOT check this permission: `/me` returns only global permissions, so
   * for a role with a project scope it is not visible. So "Submit" is active already from
   * the `Write` level, and the refusal without the permission is given by the SERVER (403 `submitDenied`,
   * `deny.InsufficientGrantLevel.Submit`) - shown by `showSheetError` (with the sheet name, A2-08).
   */
  const mayWorkflow = (action: 'submit' | 'approve' | 'reject'): boolean =>
    me !== undefined &&
    !me.isSimulation &&
    // ✎ P-1129-ACCESS: owner mode - the owner or a superuser approves, without the Approve threshold and route; a sheet
    // deny (Deny) is stronger here too.
    (action !== 'submit' && summary?.documentAccessMode === 'OwnerScoped' && summary.administersAll !== true
      ? summary.canApproveSheets === true &&
        ![`Project:${String(summary.projectId)}`, `Sheet:${String(sheetDefId)}`].some((scope) => (me.denies ?? []).includes(scope))
      : meetsGrant(grant, action === 'submit' ? 'Write' : RequiredGrant[action]));

  // ⛔ `F-18`: an archived project, a closed or not yet opened period - the server will reject submission and
  // recalculation anyway. A button that is guaranteed to give a refusal
  // is a promise the system will not keep; the banner states the reason.
  const dataLocked = locksDataActions(lock);

  /*
   * ⛔ D-441 (AN-128): "Submit" submits the EARLIEST unsubmitted period in the Open/Grace state (a server decision,
   * `GET …/submission-target`), not the one open on screen: in February with an unsubmitted January the button submits January.
   * The operator chooses another open period themselves (`pick`). While there is no answer - no button: otherwise a click
   * before the answer would submit the open period, i.e. exactly what D-441 cancels. A request failure - the old behaviour
   * (the period open on screen), so that the workflow does not stop because of an unavailable hint.
   */
  // ⚠ An answer without the period list (an older server, a proxy, an empty body) - the same unknown as a failure.
  const target = Array.isArray(submissionTarget.data?.periods) ? submissionTarget.data : undefined;
  const targetUnknown = submissionTarget.isError || (submissionTarget.isSuccess && target === undefined);
  const [picked, setPicked] = useState<{ readonly sheetDefId: number; readonly periodKey: number } | null>(null);
  const submittable = (target?.periods ?? [])
    .filter((period) => period.submittable)
    .map((period) => period.periodKey);
  const pickedHere = picked !== null && picked.sheetDefId === sheetDefId && submittable.includes(picked.periodKey)
    ? picked.periodKey
    : null;
  // ✎ fx-doc-workflow-ux AC-0 (A-04; coord. 07.12): the primary action goes by the SELECTED month. Not a yearly layout: the selected one is
  // the one open on screen (the period choice at the top); if it can be submitted (draft/rejected) - "Submit: <it>", not
  // the earliest unsubmitted (D-441 applies when there is nothing to submit in the open period). Yearly - `ActionMonthPicker`.
  const viewedRejected =
    !yearLayout && (target?.periods ?? []).some((period) => period.periodKey === periodKey && period.submittable);
  const computedSubmitPeriod: number | null =
    target !== undefined
      ? (pickedHere ?? (viewedRejected ? periodKey : null) ?? target.targetPeriodKey ?? null)
      : targetUnknown && !dataLocked && isAllowed('submit', state)
        ? periodKey
        : null;
  // ✎ b51 (e2e submissionTargetLive: "More" shifted during switching): while the new period's target is on its way, the answer is
  // a stand-in (keepPreviousData), while the "selected month" is already new: without this the button/hint momentarily became different (the width
  // of the right group, and with it "More", changed). So on stand-in data what the row showed BEFORE the switch stays.
  const confirmedSubmitPeriod = useRef<number | null>(null);
  if (!submissionTarget.isPlaceholderData) confirmedSubmitPeriod.current = computedSubmitPeriod;
  const submitPeriod: number | null =
    submissionTarget.isPlaceholderData && confirmedSubmitPeriod.current !== null ? confirmedSubmitPeriod.current : computedSubmitPeriod;
  const nextPeriodKey: number | null =
    submitPeriod === null || target === undefined
      ? null
      : submitPeriod === target.targetPeriodKey
        ? (target.nextPeriodKey ?? null)
        : (submittable.find((key) => key > submitPeriod) ?? null);

  // ⚠ An archived project blocks submission of any period; the state of the OPEN period (closed, not opened) -
  // does not: another period is submitted, and its state has already been taken into account by the server.
  const maySubmit = lock !== 'projectArchived' && mayWorkflow('submit');
  const canSubmit = submitPeriod !== null && maySubmit;
  // ✎ D-6 (item 11): the HSE400 source month for the submission TARGET (not for the open period) is not approved - the server will refuse.
  const submitTarget = submitPeriod === null ? undefined : target?.periods.find((period) => period.periodKey === submitPeriod);
  const unapprovedSource = unapprovedSourceOf(submitTarget?.unapprovedSourcePeriodKey, submitTarget?.unapprovedSourcePeriodKind);
  const earlierPeriodKey: number | null =
    submitPeriod === null ? null : (submittable.find((key) => key < submitPeriod) ?? null);
  // A subscription without its own request: the calculation state is read by the chip (`CalcStatusChip`), here - the same cache.
  const calcStatus = useQuery({ ...calcStatusQuery(documentId, periodKey), enabled: false });
  // ✎ fx-doc-workflow-ux AC-1: the same calculation-issues cache the "Calculated with issues" chip reads (makes no request).
  const issuesCache = useQuery({
    queryKey: yearLayout
      ? calculationIssuesYearKey(documentId, periodKey, sheetCopyId)
      : calculationIssuesKey(documentId, periodKey, sheetCopyId),
    queryFn: () => getCalculationIssues(documentId, periodKey, sheetCopyId, yearLayout),
    enabled: false,
  });
  // ✎ b47: the server refuses Submit/Approve (422 `ECR-SUB-4221 ownRecalculationPending`) while an own recalculation job is alive
  // (not a cascade from the source - it has its own refusal). The client already knows this from `calc-status`: the button is disabled with a reason
  // IN ADVANCE, and when the chip delivers "no jobs", it enables itself - without a reload.
  const ownRecalcPending =
    recalcRunning ||
    (Array.isArray(calcStatus.data?.activeJobs) && calcStatus.data.activeJobs.some(isOwnCalculation));
  // ✎ doc-head-a2 (defect 2): briefly next to the button - "Wait: recalculating 3 of 12" from the job step (`calc-status`), in the queue -
  // the position; no step yet - "Wait: recalculating". The same obstacle as `ownRecalcPending` (the server refusal `ownRecalculationPending`).
  const ownJob = Array.isArray(calcStatus.data?.activeJobs)
    ? (calcStatus.data.activeJobs.find((job) => isOwnCalculation(job) && job.state === 'Running') ??
      calcStatus.data.activeJobs.find(isOwnCalculation))
    : undefined;
  // The newest values of the source are on their way: the server refuses with `sourceRefreshPending` until they are written.
  const sourceRefreshing = refreshRuns(calcStatus.data?.sourceRefresh);
  const refreshReason = sourceRefreshing ? t('err.ECR-SUB-4221.sourceRefreshPending') : null;
  // F80: the month of the button is ready, and only other months are left. The server refuses all the same (its rule is the whole year), so
  // the reason is named: without it the person waits for a month that has been calculated.
  const ownJobs = Array.isArray(calcStatus.data?.activeJobs) ? calcStatus.data.activeJobs.filter(isOwnCalculation) : [];
  // F80: the formulas of the last edit run, and `calc-status` does not know the job yet, but the server already refuses. Apart from
  // `ownRecalcPending`: their end is not the end of a calculation, nothing is asked again because of it.
  const formulasRun = useJobFollowed(documentId);
  const waitsForNumbers = ownRecalcPending || formulasRun;
  const waitsForOthers = (month: number | null): boolean =>
    !recalcRunning && !formulasRun && calcStatus.data?.year == null && month !== null && onlyOtherMonths(ownJobs, month);
  const recalcWaitText = (month: number | null): string | null => {
    if (!waitsForNumbers) return null;
    if (waitsForOthers(month)) return t('document.head.waitOtherMonths');
    if (ownJob?.state === 'Queued' && ownJob.queuePosition != null) return t('document.head.waitQueued', { position: ownJob.queuePosition });
    return ownJob?.stepDone != null && ownJob.stepTotal != null
      ? t('document.head.waitRecalculating', { done: ownJob.stepDone, total: ownJob.stepTotal })
      : t('document.head.waitRecalculatingNoStep');
  };
  // The sentence of the line above the table (`RecalculatedLine`), so that the two places never say different things.
  const recalcWaitReason = (month: number | null): string | null => {
    if (!waitsForNumbers) return null;
    const what = formulasRun && !recalcRunning ? t('grid.recalculating') : afterFormulasText(waitsForOthers(month) ? 'otherMonths' : 'calculating');
    return t('document.notices.submitWaitsFor', { what });
  };

  /*
   * ✎ D-441 "skeleton flicker": `keepPreviousData` (`useSubmissionTarget`) holds the answer of the previous
   * sheet/period while the request for the new one runs. ⛔ Only a CONFIRMED target can be submitted: while the data are stand-in,
   * `confirmedPeriod === null` and `run` is empty, even if the button shows a period from the old answer.
   */
  // ✎ LIVE-STATUS: someone else's transition, a new state on its way - the same unavailability as a stand-in target.
  const checking = submissionTarget.isPlaceholderData || statusStale;
  const confirmedPeriod = checking ? null : submitPeriod;

  // The first answer on its way (without stand-in data) - only the FIRST attempt: a failure with retries does not hold the skeleton
  // (see `DocumentActionBar`). No profile yet - the permission is unknown, so the "Submit" slot is held.
  const submitPending =
    !workflowOff && submissionTarget.isLoading && submissionTarget.failureCount === 0 && (me === undefined || maySubmit);

  /*
   * ⚠ D-440: the four-eyes rule is cancelled - a submission author with the needed role
   * approves their own sheet, so Approve/Reject are NOT hidden on one's own submission
   * (until then the "author" marker was `canRecall`). Visibility - only state and rights.
   */
  /*
   * ✎ PB2-P2-2 (D-444 items 2-3): who approves a SUBMITTED sheet is known only by the server - the role of the current route step, a participant of the
   * document without a route with the Approve permission, a grant. A grant from `/me` does not see this: a participant without a route had no buttons
   * (the server lets them through), while the approver of ANOTHER step saw Approve/Reject and got a 403. Now the visibility is the answer of the
   * server `GET …/approver-edit` (`CanApproveOfAsync`, the same rule as `POST …/approve`); while it is absent or
   * failed - there are no buttons (the refusal is closed). The request is the same as in `DocumentPage` (the same key, one request).
   */
  // ✎ D-6: the yearly layout does not make this request - the right of each month is already in `monthColumns` (no flicker on the choice).
  const approverCheck = useApproverEditAvailability(
    documentId,
    sheetDefId,
    periodKey,
    anchorMode && editsDeferToServer(state),
    sheetCopyId,
  );
  const mayDecide = me !== undefined && !me.isSimulation && approverCheck.data?.canApproverEdit === true;
  const notSimulating = me !== undefined && !me.isSimulation;
  const canApprove = monthly ? decideMonthKey !== null && notSimulating : anchorMode && isAllowed('approve', state) && mayDecide;
  const canReject = monthly ? decideMonthKey !== null && notSimulating : anchorMode && isAllowed('reject', state) && mayDecide;
  // ✎ D-6 (coordinator debt): the HSE400 source month for the approval TARGET is not approved - the server will refuse (at any
  // route step); a reject - not. The target: the decision month (yearly layout) or the page period; data - only non-stand-in.
  const approveSource = monthly
    ? (months.find((m) => m.periodKey === decideMonthKey)?.unapprovedSource ?? null)
    : // ⛔ L2: the page period - also when it is closed (`periods[]` has only open ones): a separate answer field.
      anchorMode && !submissionTarget.isPlaceholderData && state === 'Submitted'
      ? unapprovedSourceOf(submissionTarget.data?.anchorUnapprovedSourcePeriodKey, submissionTarget.data?.anchorUnapprovedSourcePeriodKind)
      : null;
  const approveTargetPeriod = monthly ? decideMonthKey : periodKey;
  const approveBlockedReason =
    approveTargetPeriod === null
      ? null
      : approveSource !== null
        ? t('workflow.approveSourceNotApproved', { period: periodLabel(approveTargetPeriod), source: sourceLabel(approveSource, approveTargetPeriod) })
        : (refreshReason ?? recalcWaitReason(approveTargetPeriod));

  // ⛔ Stage 3 audit, lane "Documents core" (`lane3-workflow-buttons-not-grouped`,
  // a human finding with a screenshot): `DocumentPage.tsx` renders ONE
  // flat `Group` carrying Period/Validate/Import/Export and - before this
  // fix - the NESTED `<Group>` of this component (Recalculate/Submit/
  // Approve/Reject/Reopen). A nested Group in a flex container behaves
  // as ONE wrapping item, so the row broke unevenly depending on
  // how many buttons were shown (rights/sheet state differ for each
  // user) - "the buttons are not grouped and not in one row".
  //
  // ⚠ The fix - no Group HERE: the buttons are returned as DIRECT children of the fragment,
  // i.e. direct flex items of the PARENT `Group` (`DocumentPage.tsx`),
  // not a nested container. The `Divider` before them is a visible border between
  // "safe" actions (Period/Validate/Export/Import) and the "workflow"
  // (Recalculate/Submit/Approve/Reject/Reopen, the last three already coloured:
  // green/statusError) - the same separation of risk classes that the directive already
  // applied for lanes 1-7.
  // ✎ 2026-10-02: recalculation of ONE'S OWN document - by read permission (server: `RecalculateDocumentHandler`),
  // not by `Calculation.Recalculate` (that is the project/bulk recalculation).
  // ✎ `UI-42`: on a narrow screen the document is read-only - a recalculation that rewrites
  // computed cells is not allowed either (mockup: `Recalculate` is disabled when `readOnlyReason()`).
  // ✎ RC14-B: a submitted/approved NEIGHBOURING sheet does not hide the draft button, but disables it with
  // a reason (`DisabledReason`) - previously "Recalculate" (and F9) silently disappeared.
  const hasRecalculateRight = can(me, 'Document.View');
  const canRecalculate = !dataLocked && !narrow && hasRecalculateRight;
  // ✎ DOCUX L1 / ST-3 (confirmed by the server 26.11): a submitted sheet is recalculated (202 + a job); "nothing to calculate" -
  // only when EVERYTHING in scope is APPROVED (the original and each copy of the sheet); a yearly document does not refuse because of an approved
  // month. The disabled button - only then; the decision is `recalcBlockOf` (the server truth from `calc-status`, when there is one).
  // ✎ Coordinator Q3: the decision is one function (`recalcAvailability.ts`); the server field "can recalculate" (contract L3)
  // is taken as soon as the card returns it.
  // ✎ Contract doc-ux-server: "can recalculate" - from `calc-status` (`staleMonths[].recalculable / lockedReason`).
  const eligibility = serverEligibility(Array.isArray(calcStatus.data?.staleMonths) ? calcStatus.data.staleMonths : undefined);
  const recalcBlock = recalcBlockOf({
    yearLayout,
    state,
    sheetCode,
    sheetStates: summary?.sheetStates,
    serverCanRecalculate: eligibility.canRecalculate,
    serverLockedReason: eligibility.lockedReason,
  });
  const recalcBlockedReason =
    recalcBlock === 'sheetApproved'
      ? t('workflow.recalculateSheetApproved', { sheet: sheetName ?? String(sheetDefId) })
      : recalcBlock === 'allApproved'
        ? t('workflow.recalculateAllApproved', { period: periodLabel(periodKey) })
        : recalcBlock === 'locked'
          ? t('workflow.recalculateLocked')
          : null;
  // The sheet was never calculated for the month of the button: the server refuses with `neverCalculated`. Said before the click, with what
  // helps: the recalculation of what is on screen (a yearly layout calculates all its months), the other month when this one is closed or not
  // open, a wider screen, or, only without the right itself, whom to ask.
  const neverCalculated =
    submitPeriod !== null && target?.periods.find((period) => period.periodKey === submitPeriod)?.neverCalculated === true;
  const recalculatesTarget = submitPeriod === periodKey || (yearLayout && !dataLocked);
  // Why the button on this screen does not calculate the month to submit, and the way that does; `null` - it does.
  const otherWayToRecalculate =
    submitPeriod === null
      ? null
      : !hasRecalculateRight
        ? t('workflow.submitNeverCalculated.ask')
        : narrow
          ? t('workflow.submitNeverCalculated.narrow')
          : !recalculatesTarget
            ? t('workflow.submitNeverCalculated.open', { period: periodLabel(submitPeriod) })
            : dataLocked
              ? t('workflow.recalculateLocked')
              : recalcBlockedReason;
  // A number of the sheet is older than what it is made of: the text of the refusal comes with the target, already in the reader's language.
  // It says to press Recalculate, so it is not shown where that button calculates another month or is not there.
  const outOfDate = neverCalculated ? null : (target?.periods.find((period) => period.periodKey === submitPeriod)?.outOfDate ?? null);
  const ownResultsOld = isOwnResultsOld(outOfDate);
  // One rule for the hint of the button and for the warning after a click, which reads the answer of the server anew.
  const numbersReasonOf = (period: SubmissionTarget['periods'][number] | undefined): string | null => {
    if (period === undefined) return null;
    const label = { period: periodLabel(period.periodKey) };
    if (period.neverCalculated === true) {
      return `${t('workflow.submitNeverCalculated', label)} ${otherWayToRecalculate ?? t('workflow.submitNeverCalculated.recalculate')}`;
    }
    if (period.outOfDate == null) return null;

    return isOwnResultsOld(period.outOfDate) && otherWayToRecalculate !== null
      ? `${t('workflow.submitResultsOld', label)} ${otherWayToRecalculate}`
      : period.outOfDate.message;
  };
  const submitBlockedReason =
    submitPeriod === null
      ? null
      : unapprovedSource !== null
        ? t('workflow.submitSourceNotApproved', { period: periodLabel(submitPeriod), source: sourceLabel(unapprovedSource, submitPeriod) })
        : (refreshReason ?? recalcWaitReason(submitPeriod) ?? numbersReasonOf(target?.periods.find((period) => period.periodKey === submitPeriod)));
  const waitsOnlyForCalculation = unapprovedSource === null && refreshReason === null && !waitsForNumbers;
  const waitsForFirstCalculation = neverCalculated && waitsOnlyForCalculation;
  const waitsForOldNumber = outOfDate !== null && waitsOnlyForCalculation;

  // A calculation has ended, whoever started it: every sheet that still counts as never calculated or out of date is asked again, also one
  // of another tab (its answer would be taken from the cache). The old months are part of it: the number may come from another month.
  const oldMonths = Array.isArray(calcStatus.data?.staleMonths) ? calcStatus.data.staleMonths.map((month) => month.periodKey).join() : '';
  const calculatedState = `${String(ownRecalcPending)}/${calcStatus.data?.calculatedAt ?? ''}/${oldMonths}`;
  const seenCalculatedState = useRef(calculatedState);
  useEffect(() => {
    if (seenCalculatedState.current === calculatedState) return;
    seenCalculatedState.current = calculatedState;
    if (ownRecalcPending) return;
    void queryClient.invalidateQueries({
      queryKey: ['submission-target', documentId],
      predicate: ({ state: { data } }) =>
        ((data as Partial<SubmissionTarget> | null | undefined)?.periods ?? []).some((period) => period.neverCalculated || period.outOfDate != null),
    });
  }, [calculatedState, ownRecalcPending, queryClient, documentId]);
  const recalcBusy = recalculate.isPending || recalcRunning || settled.settling;

  /*
   * ✎ `UI-41` (mockup `screen-document.js`: F9 → `doRecalc`, "Recalculate" with `kbd: 'F9'`): F9
   * launches EXACTLY the same action as the button - `settled.run`, i.e. first save the typed input
   * (AN-28/L8-01). No button (state, rights, locking) - F9 does nothing.
   *
   * ⚠ Not from an input field, a cell editor or a dialog (`isTypingOrDialogTarget`): in the editor
   * the input is not yet committed (`keyCommitGate`), and an action behind a modal window would happen unnoticed.
   * ⚠ The handler is installed ONCE; it takes the current action from `f9` (updated after render).
   * ⚠ Batch-3 package: after `UI-14` this is the `useSheetActions` hook - on the page it is called by
   * one consumer (`DocumentActionBar`), so there is one handler.
   */
  const f9 = useRef<(() => void) | null>(null);
  useEffect(() => {
    f9.current = !canRecalculate || recalcBusy
      ? null
      : recalcBlockedReason !== null
        ? () => showWarning(recalcBlockedReason)
        : () => void settled.run(() => recalculate.mutateAsync(here));
  });
  useEffect(() => {
    const onKey = (event: KeyboardEvent): void => {
      if (!isRecalculateKey(event) || isTypingOrDialogTarget(event.target)) return;
      const run = f9.current;
      if (run === null) return;

      event.preventDefault();
      run();
    };

    window.addEventListener('keydown', onKey);

    return () => window.removeEventListener('keydown', onKey);
  }, []);

  /*
   * ⚠ Returning to work is a separate dangerous permission (`FR-6.12`): it
   * allows changing already submitted numbers. So the action is separate, and the reason
   * is mandatory.
   *
   * ✎ Permits P3: the server checks BOTH conditions (`ReopenDocumentHandler`:
   * `profile.Has("Document.Reopen")`, then `CanReopenAsync` → `EditRules.CanReopen`
   * with the `GrantLevel.Approve` threshold, and not in simulation). Previously the button stood only by
   * the permission, and a person with `Document.Reopen` but without an Approve grant on the sheet got
   * `403 reopenDenied`. Now, as for Approve/Reject, there is no button when the grant is
   * insufficient (`mayWorkflow('approve')`: not simulation + the Approve threshold).
   */
  /*
   * ✎ AU-13: on a SUBMITTED sheet the server also requires the role of the current route step (`CanReopenCoreAsync`, P2-4:
   * `EditRules.CanReopen(profile, context, requiredRoleId)` - the same step rule as `CanApprove`, D-444 item 2).
   * A grant from `/me` does not see the route: an approver outside the route saw "Return for edits" and got a 403 `reopenDenied`.
   * So for Submitted - the `approver-edit` server answer (`mayDecide`, step role + Approve grant) together with the
   * `Document.Reopen` permission. For Approved (the step is the last of the route) `approver-edit` does not answer - the grant remains.
   */
  // ✎ D-6: yearly layout - the month's `canReturn` (server: `Document.Reopen` or the owner + `CanReopenOfAsync`, like `POST …/reopen`).
  // Returning a SUBMITTED month there is "Reject" (a deliberate difference, D-559): "Return for edits" only over approved ones.
  const canReopen = monthly
    ? reopenMonthKey !== null && notSimulating
    : anchorMode &&
      isAllowed('reopen', state) &&
      // ✎ P-1129-ACCESS (AC-38), P-1201-OWNER-REOPEN: in owner mode the OWNER returns a submitted and approved sheet even without the permission.
      (can(me, 'Document.Reopen') ||
        summary?.administersAll === true ||
        // ✎ P-1201-DEPUTY: a deputy and a supervisor with a role ON THE PROJECT - the card's decision (`/me` does not show scope rights).
        (summary?.documentAccessMode === 'OwnerScoped' &&
          (summary.myAccess === 'Owner' || summary.canReopenSheets === true))) &&
      (editsDeferToServer(state) ? mayDecide : mayWorkflow('approve'));

  /*
   * ✎ D-6: to the grid - which months the person can make the target (the column state mark becomes a button) and which columns are targets
   * (highlighted): the "Approve/Reject" target and, separately, the "Return for edits" target (item 7: its own look and `aria-pressed`).
   * The rights are known in advance for all months, so the choice does not turn the button into text (item 2: focus stays on the mark).
   */
  const decideTarget = monthly && !workflowOff && canApprove ? decideMonthKey : null;
  const returnTarget = monthly && canReopen ? reopenMonthKey : null;
  const eligibleMonths = new Map<number, DecisionKind>();
  if (decideTarget !== null) decideOptions.forEach((key) => eligibleMonths.set(key, 'Submitted'));
  if (returnTarget !== null) reopenOptions.forEach((key) => eligibleMonths.set(key, 'Approved'));
  const viewSignature = `${String(decideTarget)}|${String(returnTarget)}|${[...eligibleMonths]
    .map(([key, kind]) => `${String(key)}${kind}`)
    .join(',')}`;
  useEffect(() => {
    publishDecisionView(documentId, sheetDefId, {
      eligible: eligibleMonths,
      targets: { Submitted: decideTarget, Approved: returnTarget },
    });
  }, [documentId, sheetDefId, viewSignature]);
  useEffect(() => () => clearDecisionTarget(documentId, sheetDefId), [documentId, sheetDefId]);

  // ✎ D-6: the yearly-layout banner speaks about a month - the person's target, otherwise the earliest submitted / approved.
  const firstSubmitted = months.find((m) => m.status === 'Submitted')?.periodKey ?? null;
  const firstApproved = months.find((m) => m.status === 'Approved')?.periodKey ?? null;
  const monthBanner: SheetActionsModel['monthBanner'] = !yearLayout
    ? null
    : monthly
      ? decideTarget !== null
        ? { periodKey: decideTarget, state: 'Submitted', canDecide: true }
        : returnTarget !== null
          ? { periodKey: returnTarget, state: 'Approved', canDecide: false }
          : firstSubmitted !== null
            ? { periodKey: firstSubmitted, state: 'Submitted', canDecide: false }
            : firstApproved !== null
              ? { periodKey: firstApproved, state: 'Approved', canDecide: false }
              : null
      : // Months unknown because of a failure - about the anchor, when it is itself submitted or approved (while loading - nothing).
        anchorMode && (state === 'Submitted' || state === 'Approved')
        ? { periodKey, state, canDecide: !workflowOff && (canApprove || canReject) }
        : null;

  /*
   * ✎ D-6 (UX): a rejected month of a CLOSED period cannot be edited and resubmitted by the author until the period is reopened
   * (`Period.Reopen`) - the reject dialog says this in advance (the behaviour is the same). Closed = a submitted period that is not among
   * the open ones (`periods[]`: Open/Grace with the "opened for the document" exception; a submitted month is never Scheduled).
   */
  const rejectPeriodClosed =
    asking === 'reject' && target !== undefined && !target.periods.some((period) => period.periodKey === askedPeriod);

  // ✎ LIVE-STATUS: the dialog does not open against a stale state.
  const askFresh = (action: 'approve' | 'reject' | 'reopen' | 'recall', targetPeriod: number): void => {
    if (!statusStale) ask(action, targetPeriod);
  };

  // ✎ fx-doc-workflow-ux AC-1 (A-05): "Calculated with issues" - the Submit/Approve dialogs say how many; not a block.
  const issueCount = issueWarningCount(issuesCache.data, yearLayout ? askedPeriod % 100 : null);
  const changedPeriods = sourceChangedPeriods(issuesCache.data, askedPeriod, yearLayout);
  const issueLines = [
    ...(issueCount > 0 ? [{ text: t('workflow.confirmIssues', { count: String(issueCount) }) }] : []),
    ...(changedPeriods.length > 0 ? [{ text: t('workflow.confirmSourceChanged', { periods: changedPeriods.map((key) => periodLabel(key)).join(', ') }) }] : []),
  ];
  const issueConsequences = issueLines.length > 0 ? issueLines : undefined;

  const dialogs = (
    <>
      {/* ✎ b29: "Recalculate whole document" skipped approved sheets - a list with links (AC-2). */}
      <Modal
        opened={wholeOutcome !== null}
        onClose={() => setWholeOutcome(null)}
        title={t('workflow.recalculateWholeDocument')}
        data-recalc-whole-outcome=""
      >
        {wholeOutcome !== null && <RecalcSkippedList outcome={wholeOutcome} />}
      </Modal>

      <LazyConfirmModal
        opened={warnings !== null}
        title={t('workflow.submitWarningsTitle')}
        text={t('workflow.submitWarningsHint')}
        consequences={warnings ?? []}
        verb={t('workflow.submitAnyway')}
        danger={false}
        isPending={submit.isPending || settled.settling}
        onConfirm={() => settled.run(() => submit.mutateAsync({ ...warnedAt.current, acknowledgeWarnings: true }))}
        onClose={() => setWarnings(null)}
      />

      <LazyConfirmModal
        opened={asking === 'submit'}
        title={t('workflow.submitConfirmTitle', { period: periodLabel(askedPeriod) })}
        text={t('workflow.submitConfirmHint', { period: periodLabel(askedPeriod) })}
        consequences={issueConsequences}
        verb={t('document.submit')}
        danger={false}
        isPending={submit.isPending || settled.settling}
        onConfirm={() => settled.run(() => submit.mutateAsync({ ...askedAt.current, acknowledgeWarnings: false }))}
        onClose={() => setAsking(null)}
      />

      <LazyApproveModal
        opened={asking === 'approve'}
        documentId={documentId}
        sheetDefId={approving.sheetDefId}
        periodKey={approving.periodKey}
        sheetCopyId={approving.sheetCopyId}
        sheetCode={sheetCode ?? ''}
        newerChanges={newerChanges}
        readAgain={readAgain}
        title={monthly || !yearLayout ? t('workflow.approvePeriodTitle', { period: periodLabel(askedPeriod) }) : t('workflow.approveTitle')}
        text={t('workflow.approveHint')}
        consequences={issueConsequences}
        isPending={decide.isPending || settled.settling || impactChecking}
        onConfirm={(seenChanges, confirmedOutOfDate) =>
          settled.run(() =>
            guardImpact('approve', askedAt.current, (confirmed) =>
              decide.mutateAsync({
                ...askedAt.current, approved: true, reason: null, confirmedImpact: confirmed, seenChanges, confirmedOutOfDate,
              }),
            ),
          )
        }
        onClose={() => setAsking(null)}
      />

      <LazyReasonModal
        opened={asking === 'recall'}
        title={monthly ? t('workflow.recallPeriodTitle', { period: periodLabel(askedPeriod) }) : t('workflow.recallTitle')}
        label={t('workflow.reason')}
        description={t('workflow.recallHint')}
        confirmLabel={t('workflow.recall')}
        isPending={recall.isPending}
        onConfirm={(reason) => recall.mutate({ ...askedAt.current, reason })}
        onClose={() => setAsking(null)}
      />

      <LazyReasonModal
        opened={asking === 'reject'}
        title={monthly || !yearLayout ? t('workflow.rejectPeriodTitle', { period: periodLabel(askedPeriod) }) : t('workflow.rejectTitle')}
        label={t('workflow.reason')}
        description={
          rejectPeriodClosed
            ? `${t('workflow.rejectHint')} ${t('workflow.rejectClosedPeriodNote', { period: periodLabel(askedPeriod) })}`
            : t('workflow.rejectHint')
        }
        confirmLabel={t('workflow.reject')}
        isPending={decide.isPending || settled.settling}
        onConfirm={(reason) => settled.run(() => decide.mutateAsync({ ...askedAt.current, approved: false, reason }))}
        onClose={() => setAsking(null)}
      />

      <LazyReasonModal
        opened={asking === 'reopen'}
        title={monthly ? t('workflow.reopenPeriodTitle', { period: periodLabel(askedPeriod) }) : t('workflow.reopenTitle')}
        label={t('workflow.reason')}
        description={t('workflow.reopenHint')}
        confirmLabel={t('workflow.reopen')}
        isPending={reopen.isPending || impactChecking}
        onConfirm={(reason) => {
          const at = askedAt.current;
          // ✎ B80 N5: the impact is asked only on returning FROM approved - otherwise the source of dependents does not change.
          // ✎ D-6: the yearly layout returns only approved months.
          if (!monthly && state !== 'Approved') {
            reopen.mutate({ ...at, reason });
            return;
          }
          void guardImpact('reopen', at, (confirmed) =>
            reopen.mutateAsync({ ...at, reason, confirmedImpact: confirmed }),
          ).catch(() => undefined);
        }}
        onClose={() => setAsking(null)}
      >
        {asking === 'reopen' && (
          <Suspense fallback={null}>
            <RetiredReadsNotice documentId={documentId} periodKey={askedPeriod} />
          </Suspense>
        )}
      </LazyReasonModal>

      <LazySourceImpactModal
        opened={editNotice !== null}
        action="edit"
        impact={editNotice === null ? null : joinedImpact(editNotice)}
        onConfirm={(confirmed, extras) => {
          if (extras.suppress) suppressEditNotice(documentId, sheetDefId);
          if (confirmed.recalculateApproved === true && confirmed.hash !== null) {
            // Each period is asked for with its own fingerprint; what waits for the same period since an earlier window is replaced.
            const asked = (editNotice ?? []).map((part) => ({
              key: `${ownEdits}${String(part.periodKey)}`,
              documentId,
              hash: part.impact.impactHash,
              reason: confirmed.reason ?? '',
              sheetDefId,
              periodKey: part.periodKey,
              months: part.months,
            }));
            approvedRecalcRequests.current = [
              ...approvedRecalcRequests.current.filter((old) => !asked.some((one) => one.key === old.key)),
              ...asked,
            ];
            // The edits are already saved - perform at once; if not - after saving (see the effect above).
            if (pendingCount === 0) void runApprovedRecalc();
          }
          setEditNotice(null);
        }}
        onClose={() => setEditNotice(null)}
      />

      <LazySourceImpactModal
        opened={impactAsk !== null}
        action={impactAsk?.action ?? 'approve'}
        impact={impactAsk?.impact ?? null}
        isPending={decide.isPending || reopen.isPending || settled.settling}
        onConfirm={(confirmed) => {
          if (impactAsk !== null) settled.run(() => impactAsk.proceed(confirmed));
        }}
        onClose={() => setImpactAsk(null)}
      />
    </>
  );

  return {
    recalculate: canRecalculate
      ? {
          loading: recalculateLoading || recalcRunning || settled.settling,
          running: recalcRunning,
          blockedReason: recalcBlockedReason,
          runFull:
            yearLayout && can(me, 'Calculation.Recalculate') && recalcBlockedReason === null
              ? () => void settled.run(() => recalculate.mutateAsync({ ...here, full: true }))
              : null,
          // ⚠ Without the `recalcBlockedReason` condition: it is about THIS sheet (a submitted neighbour etc.), while the whole document skips approved
          // sheets itself and says which ones (the boundary is on the server: the permission without narrowing, the period state).
          runWholeDocument: can(me, 'Calculation.Recalculate')
            ? () => void settled.run(() => recalculateWhole.mutateAsync(here))
            : null,
          queueText: recalcIsHere && outcome === 'running' && recalcJob.data?.state === 'Queued' ? queueText(recalcJob.data) : null,
          queued: recalcIsHere && outcome === 'running' && recalcJob.data?.state === 'Queued',
          failed:
            recalcIsHere && (outcome === 'failed' || outcome === 'partial')
              ? { errorCode: recalcJob.data?.errorCode ?? null, correlationId: recalcJob.data?.correlationId ?? null }
              : null,
          // AN-28/L8-01: first save the typed input; a save failure - no action.
          run: () =>
            recalcBlockedReason !== null ? showWarning(recalcBlockedReason) : settled.run(() => recalculate.mutateAsync(here)),
        }
      : null,
    submit: !workflowOff && canSubmit && submitPeriod !== null
      ? {
          loading: submitLoading || settled.settling,
          periodKey: submitPeriod,
          nextPeriodKey,
          earlierPeriodKey,
          options: submittable,
          checking,
          pick: (key: number) => {
            if (!checking) setPicked({ sheetDefId, periodKey: key });
          },
          // N3-01: the address was taken at the moment of the click; the period is the submission TARGET, not the one open on screen (D-441).
          // ⛔ Only a confirmed target (`confirmedPeriod`): while the data are stand-in, a click sends nothing.
          // UAT-p3 №1: the click only opens a confirmation with the month name; "Submit" in the dialog submits.
          blockedReason: submitBlockedReason,
          waitText:
            submitBlockedReason === null
              ? null
              : unapprovedSource !== null
                ? submitBlockedReason
                : waitsForFirstCalculation
                  ? t('document.head.neverCalculated')
                  : waitsForOldNumber
                    ? t('calcResults.outOfDateTitle')
                    : recalcWaitText(submitPeriod),
          recalculateFirst: (waitsForFirstCalculation || (waitsForOldNumber && ownResultsOld)) && canRecalculate && recalculatesTarget && recalcBlockedReason === null,
          run: () => {
            // The numbers may have been calculated where this page doesn't see it (another document): a click asks the server again.
            if (waitsForOldNumber || waitsForFirstCalculation) {
              void submissionTarget.refetch().then(({ data, isFetching }) => {
                // J08: a second click put another read in place of this one, and `data` is the old answer: the read that ends speaks.
                if (isFetching) return;
                const still = numbersReasonOf(data?.periods.find((period) => period.periodKey === submitPeriod));
                if (still !== null) showWarning(still);
              });
              return;
            }
            if (confirmedPeriod === null || submitBlockedReason !== null) return;
            // ✎ DOCUX L9 (Q6): empty required cells - no request, focus on the first, the explanation in the message row.
            if (guardSubmitNeedsInput(yearLayout ? confirmedPeriod : null)) return;
            askedAt.current = { ...here, periodKey: confirmedPeriod };
            setAskedPeriod(confirmedPeriod);
            setAsking('submit');
          },
        }
      : null,
    submitPending,
    decisionPending: yearLayout && !workflowOff && submissionTarget.isLoading && submissionTarget.failureCount === 0,
    // ✎ D-6: `periodKey` - the month the button will decide. F83: an ordinary document names the page period, as "Submit" does; `null` - a yearly
    // document whose months are not known: the page period there is only the anchor of the year.
    approve:
      !workflowOff && canApprove
        ? {
            loading: decideLoading || settled.settling,
            blockedReason: approveBlockedReason,
            waitText: approveBlockedReason === null ? null : approveSource !== null ? approveBlockedReason : recalcWaitText(approveTargetPeriod),
            ask: () => {
              if (approveBlockedReason === null) askFresh('approve', decideMonthKey ?? periodKey);
            },
            periodKey: monthly ? decideMonthKey : yearLayout ? null : periodKey,
            options: decideOptions,
            pick: (key: number) => pickDecisionMonth(documentId, sheetDefId, key, 'Submitted'),
          }
        : null,
    reject:
      !workflowOff && canReject
        ? { ask: () => askFresh('reject', decideMonthKey ?? periodKey), periodKey: monthly ? decideMonthKey : yearLayout ? null : periodKey }
        : null,
    reopen: canReopen
      ? {
          ask: () => askFresh('reopen', reopenMonthKey ?? periodKey),
          askFor: (key: number) => askFresh('reopen', key),
          periodKey: monthly ? reopenMonthKey : null,
          options: reopenOptions,
          pick: (key: number) => pickDecisionMonth(documentId, sheetDefId, key, 'Approved'),
        }
      : null,
    recall: workflowOff
      ? []
      : monthly
        ? recallMonths.map((key) => ({ ask: () => askFresh('recall', key), periodKey: key }))
        : canRecall
          ? [{ ask: () => askFresh('recall', periodKey), periodKey: null }]
          : [],
    stale: statusStale,
    monthBanner,
    monthStates: months,
    lastApproved,
    dialogs,
  };
}

/**
 * Warning texts from the "confirmation needed" refusal (FR-5.19):
 * `422 ECR-SUB-4221`, `messageKey = err.ECR-SUB-4221.warningsNeedConfirmation`,
 * the list in `messages[].message` (localized by the server). `null` - this is a different refusal.
 */
export function warningsToConfirm(error: unknown): string[] | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-SUB-4221') return null;

  const extensions = error.problem.extensions2;
  if (extensions?.['messageKey'] !== 'err.ECR-SUB-4221.warningsNeedConfirmation') return null;

  const messages = extensions['messages'];
  if (!Array.isArray(messages)) return [];

  return messages.map((m: { message?: unknown }) => String(m.message ?? ''));
}

// ✎ debt-1110: the edit rules are in `sheetEditability.ts` (the `DocumentPage` route budget); here - a re-export.
export { editsDeferToServer, isEditable };

export type { WorkflowAction };
