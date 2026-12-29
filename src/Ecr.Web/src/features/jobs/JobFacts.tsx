import { Suspense, type JSX } from 'react';
import { Anchor, Button, Group, Stack, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { localized, type LocalizedText } from '@/shared/i18n/localized';
import { useRestartJob } from './api';

/*
 * Background-job fields that came with `BE-08`: attempt, failure reason,
 * correlation, document, author. One module for the job card and the list — two
 * copies of the "when to show the attempt" rule would drift apart at the first edit.
 */

// ⚠ Lazy import — for the same reason as in `AsyncBoundary`: `CopyButton`
// is needed only by failures, and a static import would add it to every render.
const CorrelationCopy = lazyPart(() => import('@/shared/ui/CorrelationCopy'), InlineNotLoaded);

/**
 * Attempt label, or `null` when there is nothing to show.
 *
 * ⛔ The first attempt (and `null` — the job has not started yet) is the norm, not an event:
 * "attempt 1 of 4" on every row would turn a retry signal into noise.
 * `maxAttempts` = `null` (the state is not from the journal, and the list has no such field at all) —
 * "attempt N" without "of M": an invented limit is worse than a missing one.
 */
export function attemptText(
  attempt: number | null | undefined,
  maxAttempts: number | null | undefined,
): string | null {
  if (attempt === null || attempt === undefined || attempt < 2) return null;

  return maxAttempts === null || maxAttempts === undefined
    ? t('jobs.attempt', { n: attempt })
    : t('jobs.attemptOf', { n: attempt, max: maxAttempts });
}

export function JobAttempt({
  attempt,
  maxAttempts,
}: {
  readonly attempt?: number | null | undefined;
  readonly maxAttempts?: number | null | undefined;
}): JSX.Element | null {
  const text = attemptText(attempt, maxAttempts);

  if (text === null) return null;

  return (
    <Text size="xs" c="dimmed" data-job-attempt="">
      {text}
    </Text>
  );
}

/** Catalog key for an error code — the same form as in `problemText`. */
function errorKey(code: string): string {
  return `err.${code}`;
}

/**
 * Failure reason: the code via the catalog and the correlation with a copy button.
 *
 * ⚠ `errorCode` = `null` in a failure does not mean "no error" but "cleanup at
 * startup marked the job Failed, the reason was not recorded". Emptiness here
 * would read as a screen malfunction.
 */
export function JobFailure({
  state,
  errorCode,
  correlationId,
  error,
}: {
  readonly state: string;
  readonly errorCode?: string | null | undefined;
  readonly correlationId?: string | null | undefined;
  /**
   * ✎ C-02b: the text of `itg.JobProgress.Error` (cleanup at startup writes a reason WITHOUT a code). "Reason not recorded" is shown
   * only when both the code and the text are empty. The field exists only in `JobStatus`; the list (`JobSummary`) does not carry it.
   */
  readonly error?: string | null | undefined;
}): JSX.Element | null {
  if (state !== 'Failed') return null;

  const hasCode = errorCode !== null && errorCode !== undefined && errorCode !== '';
  const hasError = error !== null && error !== undefined && error.trim() !== '';
  const hasCorrelation =
    correlationId !== null && correlationId !== undefined && correlationId !== '';

  return (
    <Stack gap="xs" data-job-failure="">
      <Text size="sm" c="statusError">
        {hasCode ? t(errorKey(errorCode)) : hasError ? error : t('jobs.failureUnrecorded')}
      </Text>

      {hasCorrelation && (
        <Group gap="xs" wrap="nowrap">
          <Text size="xs" c="dimmed" ff="monospace">
            {correlationId}
          </Text>
          <Suspense fallback={null}>
            <CorrelationCopy value={correlationId} label={t('jobs.copyCorrelation')} />
          </Suspense>
        </Group>
      )}
    </Stack>
  );
}

/** Job fields from which its document name is composed (`JobSummary`; `JobStatus` does not carry the name). */
export interface JobDocumentFields {
  readonly documentId?: number | null | undefined;
  readonly documentKey?: string | null | undefined;
  readonly documentNameL10n?: LocalizedText | null | undefined;
}

/**
 * ✎ AC-7: the job's document name — same as in the document list: the human name, otherwise the business key.
 * "Document 96" (`jobs.openDocument`) stays only as a fallback: an old server or a deleted document.
 * `null` — the job is not a document job.
 */
export function jobDocumentName(job: JobDocumentFields): string | null {
  if (job.documentId === null || job.documentId === undefined) return null;

  const name = localized(job.documentNameL10n);
  if (name.length > 0) return name;

  const key = job.documentKey ?? '';

  // ✎ fx-admin-polish-2 AC-5: with no name and no key the document is deleted - the same label as in Audit («Document #N (deleted)»).
  return key.length > 0 ? key : t('audit.documentGone', { id: job.documentId });
}

/**
 * Link to the job's document.
 *
 * ⛔ The address is built by the caller (the `pages` layer): `features` do not import `app`, so
 * the route registry does not reach here — only an id → address function.
 *
 * ✎ AC-7: the label is the document name (`jobDocumentName`), preceded by the project code when it is known
 * («LAND-TEST · P1-V9-0001»), not «Document 96».
 */
export function JobDocumentLink({
  job,
  projectCode,
  documentHrefOf,
  onNavigate,
}: {
  readonly job: JobDocumentFields;
  readonly projectCode?: string | null | undefined;
  readonly documentHrefOf: (id: number) => string;
  /** Navigation to the document (the "My tasks" drawer closes). */
  readonly onNavigate?: (() => void) | undefined;
}): JSX.Element | null {
  const name = jobDocumentName(job);
  if (name === null || job.documentId === null || job.documentId === undefined) return null;

  const label = projectCode === null || projectCode === undefined || projectCode === '' ? name : `${projectCode} · ${name}`;

  return (
    <Anchor component={Link} to={documentHrefOf(job.documentId)} size="xs" onClick={onNavigate} data-job-document="">
      {label}
    </Anchor>
  );
}

/** Who queued the job; `null` — a system one (schedule, cleanup). */
export function jobAuthor(name: string | null | undefined): string {
  return name === null || name === undefined || name === '' ? t('jobs.system') : name;
}

/**
 * The right to cancel or retry SOMEONE ELSE'S or a system job (S-2 of the 2026-11 audit, `D-496`) — the same as
 * `CancelJobHandler.ForeignJobPermission` on the server. `System.ViewHealth` gives view-only access.
 */
export const ForeignJobPermission = 'System.RunJob';

/**
 * Whether the job is this user's own. A system one (`createdByUserId` — `null`) is nobody's own;
 * an unknown user (the profile is still in flight) — likewise: the button will appear when the profile arrives.
 */
export function isOwnJobOf(
  createdByUserId: number | null | undefined,
  userId: number | undefined,
): boolean {
  return createdByUserId !== null && createdByUserId !== undefined && createdByUserId === userId;
}

/**
 * Whether to show "Retry" (UX-09, directive No. 11, T10 #40): only `Failed`,
 * and only to the owner of their OWN job OR to a holder of the `System.RunJob` right (S-2, `D-496`).
 *
 * ⛔ A pure function, separate from the component, precisely for the mutation proof:
 * "someone else's job without RunJob" and "a non-Failed state" are checked without mounting
 * the tree and without a network stub under `/restart`.
 */
export function canRestartJob(
  state: string,
  isOwnJob: boolean,
  hasRunJob: boolean,
): boolean {
  return state === 'Failed' && (isOwnJob || hasRunJob);
}

/**
 * "Retry" button for a failed job (UX-09, directive No. 11, T10 #40).
 *
 * ⛔ The display does not compare `createdByUserId` with the session — but no longer because
 * the field is missing: in commit `a08ac58b` (22.09.2026) `createdByUserId` was added to both
 * `JobStatus` and `JobSummary` (the server says so in the contract: "visibility is the
 * same as `createdByDisplayName` — the client decides the display of „Retry“").
 * The comparison was left to the CALLER deliberately, not because of a technical impossibility:
 * both existing call sites already know ownership from their own context
 * without comparing ids — in the "My tasks" drawer the list is narrowed by the server to
 * `mine=true` (`Q-156`) and says for each row whether its author may repeat it (`canRepeat`,
 * passed as `isOwnJob`), while `/admin/jobs` shows other people's jobs too, so it compares by itself
 * (`isOwnJobOf` with the session) and passes `hasRunJob` from the profile: after S-2
 * (`D-496`) `System.ViewHealth` on this screen gives view-only access. The server
 * (`RestartJobHandler`) re-checks the owner anyway during the request —
 * `403` (`err.ECR-AUTH-0403.jobNotYours`) if a call (or a future third
 * caller that passes the flag incorrectly) gets it wrong.
 *
 * ⚠ No confirmation is asked: the server itself rejects a non-failed job
 * with `409` (order 404 → 403 → 409), and a second question "really retry?"
 * after a button that already says "retry" would be a needless step.
 */
export function JobRetry({
  jobId,
  state,
  isOwnJob,
  hasRunJob,
  onRestarted,
}: {
  readonly jobId: string;
  readonly state: string;
  readonly isOwnJob: boolean;
  /** Whether the user has `System.RunJob` — the right to someone else's or a system job (S-2). */
  readonly hasRunJob: boolean;
  readonly onRestarted?: () => void;
}): JSX.Element | null {
  const restart = useRestartJob(onRestarted);

  if (!canRestartJob(state, isOwnJob, hasRunJob)) return null;

  return (
    <Button
      variant="default"
      loading={restart.isPending}
      onClick={() => restart.mutate(jobId)}
      data-job-retry=""
    >
      {restart.isPending ? t('jobs.restarting') : t('jobs.restart')}
    </Button>
  );
}

/**
 * Link to the job's result file (UX-09).
 *
 * ⛔ `resultUrl` is already a READY relative API path
 * (`GET /api/v1/documents/{id}/export/{exportId}`), NOT a value from which
 * anything is assembled here out of `message` or other fields: the server fills it only
 * for a completed document export for a reader with `Document.Export`
 * (`JobStatus.ResultUrl`/`JobSummary.ResultUrl`), otherwise — `null`. Building
 * the address ourselves would mean repeating this check on the client and diverging
 * from it at the first change of the response format.
 *
 * ⚠ A plain `<a href>` (via `Anchor`), not react-router's `Link` and not
 * `fetch`+`blob`: the same reason as in `ExportButton` — authentication is by
 * cookie, and same-origin navigation carries it by itself.
 *
 * ✎ `V-10`: the text is `jobs.resultDownload` («Download the file»), not
 * `document.exportReady` («Download the workbook»). An export result
 * may also be a ZIP archive of CSV, or JSON, and the format is not visible here (only the ready
 * address is), so the label must not promise an Excel workbook.
 */
export function JobResultLink({
  resultUrl,
}: {
  readonly resultUrl?: string | null | undefined;
}): JSX.Element | null {
  if (resultUrl === null || resultUrl === undefined || resultUrl === '') return null;

  return (
    <Anchor href={resultUrl} size="xs" download data-job-result="">
      {t('jobs.resultDownload')}
    </Anchor>
  );
}
