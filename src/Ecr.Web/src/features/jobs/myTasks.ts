import type { JobSummary } from '@/api/types';
import { t } from '@/shared/i18n';
import { SucceededWithIssues } from '@/features/workflow/jobFollow';
import { monthQuery } from '@/shared/documentMonth';

/**
 * States in which the user's OWN task is still waiting for something.
 *
 * ⛔ The list is checked against the server, not invented: `CancelJobHandler.Active`
 * (`IntegrationHandlers.cs`) contains exactly `Queued` and `Running`; the rest
 * (`Succeeded`, `Failed`, `Cancelled`) are terminal. The same list
 * is repeated in `pages/admin/JobsPage.tsx` (`CancellableStates`) for a DIFFERENT
 * reason — "what is still worth cancelling"; merging them in one place would mean
 * conflating two different questions, so for now they coincide knowingly and by name.
 */
export const ActiveJobStates: readonly string[] = ['Queued', 'Running'];

/** Whether the task is still running or waiting in the queue. */
export function isActiveJob(state: string): boolean {
  return ActiveJobStates.includes(state);
}

/**
 * How many own tasks are still running — the number on the header badge.
 *
 * ⛔ Exactly the ACTIVE ones are counted, not all rows of the list. A badge "7" over tasks
 * of which six finished successfully yesterday tells an untruth: the indicator in the
 * header (`UX-09`) exists to say "something is still going on", not "the seventh row in the
 * list".
 *
 * ⚠ `undefined` (the list has not arrived yet) is 0, not "unknown": a badge
 * that flickers on every page load is worse than its absence.
 */
export function activeJobCount(jobs: readonly JobSummary[] | undefined): number {
  return (jobs ?? []).filter((job) => isActiveJob(job.state)).length;
}

/** Full name of the cascading formula recalculation marker (`QuartzJobScheduler` writes `FullName`). */
const FormulaRecalculationCode = 'Ecr.Application.Ports.IFormulaRecalculationJob';

/**
 * How many own tasks require FREQUENT header polling (P2-05).
 *
 * ⛔ A cascading formula recalculation is queued on every autosave, and the grid itself already watches it
 * (`recalc`). If it were counted here, the header would hold the 3-second pace while the operator types — a request
 * to the tab every 3 s for a task the header does not show as "its own". The badge on the button (`activeJobCount`)
 * is not changed by this: a running recalculation is still visible in the drawer.
 */
export function pollingJobCount(jobs: readonly JobSummary[] | undefined): number {
  // ✎ UAT recalc-progress (a4): a project recalculation whose documents are still being calculated (`FannedOut`) is also active,
  // although the parent's saved state is already `Succeeded`: the counters in the drawer must keep moving.
  return (jobs ?? []).filter(
    (job) =>
      (isActiveJob(job.state) || job.effectiveState === 'FannedOut') && job.jobCode !== FormulaRecalculationCode,
  ).length;
}

/** Full name of the document export marker. */
const ExportCode = 'Ecr.Application.Ports.IExcelExportJob';

/** Export file identifier: 32 hexadecimal characters (`ExportDocumentHandler`, `Guid("N")`). */
const ExportIdPattern = /^[0-9a-f]{32}$/i;

/**
 * Whether the row must be shown in "My tasks".
 *
 * ⛔ F-27 (UX-PASS, fourth round): every autosave queues a cascading
 * formula recalculation, and the drawer was overgrown with entries "Formula
 * recalculation — Recalculated cells: 0". The person did not order these tasks — they are
 * a consequence of their edit, the result of which they already see in the grid. So a successful
 * formula recalculation is not shown here; a failed one and one still running are
 * shown: there is something to say there.
 *
 * ⚠ ALL successful ones are hidden, not only "0 cells": the count arrives
 * as an already translated sentence, and parsing it back would mean depending on
 * the catalog text. The `#/admin/jobs` screen shows everything as is.
 *
 * ⚠ F4-01: the header already asks the server to cut this routine off BEFORE the ceiling (`myTasksUrl`,
 * `hideRoutine=true`) — a filter after the ceiling did not save an export displaced by 50 recalculations.
 * A safeguard remains here for the case of an older server.
 */
export function isShownInMyTasks(job: JobSummary): boolean {
  return !(job.jobCode === FormulaRecalculationCode && job.state === 'Succeeded');
}

/**
 * Message of a "My tasks" row.
 *
 * ⛔ F-27: the export task puts the file IDENTIFIER into the message — it is
 * read by the export client to fetch the workbook (`ExportButton`, `resultUrl`) —
 * and the drawer showed the person 32 hexadecimal characters. Here — human text;
 * the file link is drawn by `JobResultLink` alongside.
 */
export function myTaskMessage(job: JobSummary): string | null {
  return jobMessage(job.message, job.jobCode);
}

/**
 * The same for a job known by its state only (`GET /jobs/{id}` names no kind): there an id alone in the message of a job without a known kind
 * is a file of an export too, no other job writes one.
 */
export function jobMessage(raw: string | null | undefined, jobCode: string | undefined): string | null {
  const message = raw ?? '';

  if ((jobCode === undefined || jobCode === ExportCode) && ExportIdPattern.test(message)) {
    return t('jobs.exportReady');
  }

  return message === '' ? null : message;
}

/**
 * Document address FOR THE PERIOD in which results became stale.
 *
 * ⛔ `periodKey` is mandatory: staleness belongs to a period, and the document page without it opens on
 * the current one (`useProjectCurrentPeriodDefault`) - the person would not see the "Recalculate" banner.
 * A literal, not `generatePath`: `features` do not import `app` (like `myTaskDocumentHref`).
 */
export function staleDocumentHref(documentId: number, periodKey: number): string {
  return `/documents/${String(documentId)}?${monthQuery(periodKey)}`;
}

/**
 * ✎ AC-6: address of the document Issues (`?panel=issues` of the inspector) — for a recalculation task that finished "with problems".
 * `null` — show nothing: the task is not a document one or finished without uncalculated rows.
 *
 * ⛔ Row numbers in the task message are removed: they repeat between tables ("rows: 1, 2, 1, 1") and say nothing
 * without the table name. Where exactly the problem is — the document Issues show (table, row, column); here only the path there.
 * A literal, not `generatePath`: `features` do not import `app` (like `staleDocumentHref`).
 */
export function myTaskIssuesHref(job: Pick<JobSummary, 'documentId' | 'effectiveState'>): string | null {
  if (job.effectiveState !== SucceededWithIssues) return null;
  if (job.documentId === null || job.documentId === undefined) return null;

  return `/documents/${String(job.documentId)}?panel=issues`;
}
