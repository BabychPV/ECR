import { useEffect, type JSX } from 'react';
import { t } from '@/shared/i18n';
import { EcrApiError } from '@/api/client';
import { NoticeRow } from '@/features/documents/notices/NoticeRow';
import { publishNotice, withdrawNotice } from '@/features/documents/notices/noticeStore';
import { requestIssuesTab } from '@/features/documents/notices/useOpenStatus';
import {
  emphasizeNeedsInput,
  goToFirstNeedsInput,
  needsInputSummary,
  stepNeedsInput,
  useNeedsInputSummary,
} from '@/features/grid/needsInputStore';

/** Identifier of the "Cannot submit…" message in the message row. */
export const CannotSubmitNoticeId = 'cannot-submit';

/**
 * ✎ DOCUX L9 (§4.5 of the plan, human's decision Q6): "Submit" with empty required cells (template and methodology inputs)
 * does NOT send the request: focus goes to the first empty one, a 2 px border on all of them, and the message row shows "Cannot submit: N required cells
 * empty · Go to next (F8)". The message clears itself as soon as everything is filled.
 *
 * ⚠ Only mounted sheet grids are visible (`needsInputStore`); for tables not yet opened the row says so directly ("N tables not
 * opened yet…"); the final word belongs to the server (Submit checks it, L6).
 * ⚠ Yearly layout (`month`): only the cells of the month being submitted, and columns without a month.
 *
 * @returns `true` means submission was stopped (there is something to fill in), `false` means it can be submitted.
 */
export function guardSubmitNeedsInput(month: number | null = null): boolean {
  if (needsInputSummary(month).count === 0) return false;

  goToFirstNeedsInput(month);
  emphasizeNeedsInput(true);
  publishNotice({ id: CannotSubmitNoticeId, priority: 4, blocking: true, render: () => <CannotSubmitNotice month={month} /> });

  return true;
}

function CannotSubmitNotice({ month }: { readonly month: number | null }): JSX.Element | null {
  const { count, unmountedTables } = useNeedsInputSummary(month);

  useEffect(() => {
    if (count > 0) return;
    // Everything is filled: the message and the highlighting are cleared (the next attempt will show them again).
    emphasizeNeedsInput(false);
    withdrawNotice(CannotSubmitNoticeId);
  }, [count]);

  if (count === 0) return null;

  return (
    <NoticeRow
      tone="error"
      text={
        unmountedTables > 0
          ? `${t('document.notices.cannotSubmitRequired', { count })} · ${t('grid.needsInput.otherTables', { count: unmountedTables })}`
          : t('document.notices.cannotSubmitRequired', { count })
      }
      testId="notice-cannot-submit"
      actions={[
        { label: t('document.notices.goToNext'), keys: 'F8', run: () => void stepNeedsInput(1), testId: 'notice-cannot-submit-next' },
        // ✎ D-584: the full list of what prevents submission is in Issues (the same as on the button above the grid).
        { label: t('document.notices.showIssues'), run: requestIssuesTab, testId: 'notice-cannot-submit-issues' },
      ]}
      onDismiss={() => {
        emphasizeNeedsInput(false);
        withdrawNotice(CannotSubmitNoticeId);
      }}
    />
  );
}

/** Identifier of the message "submission is waiting for its own recalculation". */
export const SubmitWaitsRecalcNoticeId = 'submit-waits-recalc';

/** ✎ submitted-months AC-3: submission refused because the month is no longer a draft (another window submitted earlier): `ECR-DOC-0409` submitWrongState. */
export function isSubmitWrongState(error: unknown): boolean {
  if (!(error instanceof EcrApiError)) return false;
  const extensions = error.problem.extensions2;
  if (extensions?.['messageKey'] === 'err.ECR-DOC-0409.submitWrongState') return true;

  // ⛔ The same is heard by a submission AFTER someone else's submission that has already committed: the permission gate (`CanSubmit`) sees a submitted/approved
  // sheet earlier than the domain and refuses `403 submitDenied` with a state reason; `409 submitWrongState` only on a race.
  // Other `submitDenied` reasons (grant, period) remain an ordinary refusal.
  const reason = extensions?.['reason'];
  return (
    extensions?.['messageKey'] === 'err.ECR-ACCS-0403.submitDenied' && (reason === 'DocumentSubmitted' || reason === 'DocumentApproved')
  );
}

/** Submission refusal because the own recalculation after edits is still running (`ECR-SUB-4221` ownRecalculationPending, gate Q2). */
export function isOwnRecalculationPending(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.extensions2?.['messageKey'] === 'err.ECR-SUB-4221.ownRecalculationPending';
}

/**
 * ✎ DOCUX (RC b18): a person edited and submits at once: the server deliberately waits for the quiet recalculation of their edits (Q2). This is not a dead end and
 * not an error: the message row says what is happening (the chip shows "Queued / Recalculating") and offers "Submit again";
 * it clears after a successful submission or with the cross.
 */
export function showSubmitWaitsRecalc(retry: () => void): void {
  publishNotice({
    id: SubmitWaitsRecalcNoticeId,
    priority: 4,
    blocking: true,
    render: () => (
      <NoticeRow
        tone="info"
        text={t('document.notices.submitWaitsRecalc')}
        testId="notice-submit-waits-recalc"
        actions={[{ label: t('document.notices.submitAgain'), run: retry, testId: 'notice-submit-again' }]}
        onDismiss={() => withdrawNotice(SubmitWaitsRecalcNoticeId)}
      />
    ),
  });
}
