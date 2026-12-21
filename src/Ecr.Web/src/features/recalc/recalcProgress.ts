import type { JobSummary } from '@/api/types';
import { FannedOut, SucceededWithErrors } from '@/features/workflow/jobFollow';
import { formatCount } from '@/shared/format/plural';
import { t } from '@/shared/i18n';

/**
 * ✎ UAT recalc-progress (human 08.11: "how do I understand that the recalculation has finished?"): the state of a PROJECT recalculation from
 * the job list row (`GET /jobs?kind=projectRecalculation`) — the schedule parent and the counters of its children.
 *
 * ⛔ The parent keeps `Succeeded` as soon as it has FANNED OUT the documents; "finished" — only when the server says the children have finished
 * (`effectiveState` ≠ `FannedOut`). Before that the toast "finished: figures up to date" appeared a second after
 * fan-out, while 92 documents were still being calculated.
 */
export type RecalcPhase = 'queued' | 'running' | 'finished' | 'finishedWithErrors' | 'failed';

/** Project recalculation state for the banner, "My tasks" and the job list. */
export interface RecalcProgress {
  readonly jobId: string;
  readonly projectId: number | null;
  readonly projectCode: string;
  readonly phase: RecalcPhase;
  /** Documents fanned out; `null` — fan-out has not happened yet. */
  readonly total: number | null;
  /** Documents processed (done + failed). */
  readonly done: number;
  /** Approved sheets skipped (their numbers are unchanged). */
  readonly skipped: number;
  /** Documents failed or cancelled. */
  readonly failed: number;
  /** Documents recalculated successfully. */
  readonly recalculated: number;
  readonly updatedAt: string;
}

/** Full name of the recalculation marker (`JobListKinds.RecalculationJobCode`). */
export const RecalculationJobCode = 'Ecr.Application.Ports.IRecalculationJob';

/** Whether a list row is a recalculation of the WHOLE project (the schedule parent, without a document). */
export function isProjectRecalculation(job: JobSummary): boolean {
  return job.jobCode === RecalculationJobCode && (job.documentId === null || job.documentId === undefined);
}

/** Project recalculation state from a list row. */
export function progressOf(job: JobSummary): RecalcProgress {
  const fan = job.fanOut ?? null;
  const effective = job.effectiveState ?? job.state;

  let phase: RecalcPhase;
  if (job.state === 'Queued' || job.state === 'Running') {
    phase = 'queued';
  } else if (job.state !== 'Succeeded') {
    phase = 'failed';
  } else if (effective === FannedOut) {
    phase = 'running';
  } else if (effective === SucceededWithErrors) {
    phase = 'finishedWithErrors';
  } else {
    phase = 'finished';
  }

  const succeeded = fan?.succeeded ?? 0;
  const failed = fan?.failed ?? 0;

  return {
    jobId: job.jobId,
    projectId: job.projectId ?? null,
    projectCode: job.projectCode ?? (job.projectId === null || job.projectId === undefined ? '' : String(job.projectId)),
    phase,
    // ✎ a1 (live stand 09.11): while the parent is still fanning out (Queued/Running), `fanOut.total` is only the children already queued
    // ("Queued 1 documents" for three); N is unknown until fan-out finishes (the banner takes `withExpectedTotal`).
    total: fan === null || phase === 'queued' ? null : fan.total,
    done: succeeded + failed,
    skipped: fan?.skippedSheets ?? 0,
    failed,
    recalculated: succeeded,
    updatedAt: job.updatedAt,
  };
}

/** Whether the recalculation is still running (keep polling). */
export function isRecalcActive(progress: RecalcProgress): boolean {
  return progress.phase === 'queued' || progress.phase === 'running';
}

/**
 * ✎ debt-1109 x1: "N documents" in an agreed form (`.one/.few/.many/.other`) — never "1 documents".
 * An unknown count (`null`) — "— documents" (the `.other` form).
 */
export function documentCountText(count: number | null): string {
  return count === null ? t('recalcProgress.documentCount.other', { count: '—' }) : formatCount(count, 'recalcProgress.documentCount');
}

/**
 * The state line in the interface language — the same in the banner, "My tasks" and on the jobs page.
 *
 * ⛔ Texts — from the acceptance scenario (a1–a3, a6): "Queued N documents", "Recalculating X: k of N documents, m skipped,
 * f failed", "Finished: N recalculated, m skipped (approved), f failed", "finished with errors". The word "finished" does not appear anywhere until
 * ALL children have finished.
 */
export function recalcProgressText(progress: RecalcProgress): string {
  const project = progress.projectCode;

  switch (progress.phase) {
    case 'queued':
      return progress.total === null
        ? t('recalcProgress.queuedProject', { project })
        : t('recalcProgress.queuedDocuments', { project, total: progress.total, documentCount: documentCountText(progress.total) });
    case 'running':
      return progress.done === 0
        ? t('recalcProgress.queuedDocuments', { project, total: progress.total ?? 0, documentCount: documentCountText(progress.total ?? 0) })
        : t('recalcProgress.running', {
            project,
            done: progress.done,
            total: progress.total ?? 0,
            documentCount: documentCountText(progress.total ?? 0),
            skipped: progress.skipped,
            failed: progress.failed,
          });
    case 'finished':
      return t('recalcProgress.finished', {
        project,
        recalculated: progress.recalculated,
        skipped: progress.skipped,
        failed: progress.failed,
      });
    case 'finishedWithErrors':
      return t('recalcProgress.finishedWithErrors', {
        project,
        recalculated: progress.recalculated,
        skipped: progress.skipped,
        failed: progress.failed,
      });
    default:
      return t('recalcProgress.failed', { project });
  }
}

/**
 * ✎ a5 (acceptance 08.11, P3): the name of a PROJECT recalculation row — "Project recalculation <CODE>", as in "My tasks";
 * in the job list the parent was called "Recalculation", the same as its document children. `null` — not a schedule parent.
 */
export function projectRecalcTitle(job: JobSummary): string | null {
  return isProjectRecalculation(job) ? t('recalcProgress.myTaskTitle', { project: progressOf(job).projectCode }) : null;
}

/** How many hours a finished recalculation stays on the banner (after that — only in "My tasks"). */
export const FinishedVisibleHours = 24;

/** Whether a finished recalculation is still worth showing in the banner. */
export function isRecentlyFinished(progress: RecalcProgress, now: number): boolean {
  const at = Date.parse(progress.updatedAt);

  return !Number.isNaN(at) && now - at <= FinishedVisibleHours * 60 * 60 * 1000;
}

/**
 * ✎ Acceptance 08.11, g2: recalculations of only the listed projects; `undefined` — all (document page, Periods).
 *
 * ⛔ The document list without a selected project reads the latest own recalculations of ANY project, and "Finished: …"
 * of project 2026 stood above the 2024 list it has nothing to do with. A recalculation without a project (`projectId: null`)
 * does not pass the filter: there is nowhere to attribute it.
 */
export function inProjects(items: readonly RecalcProgress[], onlyProjects: readonly number[] | undefined): readonly RecalcProgress[] {
  return onlyProjects === undefined
    ? items
    : items.filter((item) => item.projectId !== null && onlyProjects.includes(item.projectId));
}
