import { useState, type JSX, type ReactNode } from 'react';
import { Anchor, Card, Drawer, Group, Progress, Stack, Text } from '@mantine/core';
import { useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import type { JobSummary } from '@/api/types';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';
import { jobKindLabel } from '@/features/workflow/jobLabel';
import { badgeStateOf } from '@/features/workflow/jobFollow';
import { RecalcFailedDocuments } from '@/features/recalc/RecalcFailedDocuments';
import { isProjectRecalculation, isRecalcActive, progressOf, recalcProgressText } from '@/features/recalc/recalcProgress';
import { JobAttempt, JobDocumentLink, JobFailure, JobResultLink, JobRetry } from './JobFacts';
import { MyTasksLimit } from './api';
import { queueText } from './queueEta';
import { isActiveJob, isShownInMyTasks, myTaskIssuesHref, myTaskMessage } from './myTasks';
import { MyTasksSection } from './MyTasksSection';

/**
 * The "My tasks" drawer — a list of the user's OWN background tasks from the header (`UI-07`).
 *
 * ⛔ This whole module is loaded only by a dynamic `import()` from
 * `MyTasksLauncher.tsx` — the same technique and the same reason as in
 * `features/search/SearchLauncher.tsx`: the shell is part of the budget of EVERY
 * route (`D-132`), while `Drawer`, `Progress`, `StatusBadge`, `Timestamp`,
 * `AsyncBoundary` and `JobFacts` are needed only by whoever opened the drawer.
 * The guard is `__tests__/MyTasksLauncher.test.tsx` ("the drawer module is not evaluated
 * before the first open").
 *
 * ⛔ This is NOT `shared/ui/DetailDrawer`, and the reason is not cosmetic: that one keeps its state
 * in `?panel=` (`DetailPanelParam`), shared across the whole application. The drawer from
 * the header lives ON TOP OF any page, so a shared parameter would mean that
 * opening "My tasks" silently closes the row drawer on the page beneath it — and
 * vice versa. The state here is local (`MyTasksLauncher`) and is not written to the URL.
 *
 * ⚠ For the same reason it stays MODAL (dimming, focus trap): the non-modal
 * form of `DetailDrawer` exists so that the page behind stays alive for working with
 * the same list. Here the page behind is any page, there is no link to it, and
 * the focus trap is the only thing that makes `Esc` and `Tab` predictable over someone else's
 * screen.
 */

/**
 * The address of the task's document.
 *
 * ⛔ A literal, not `generatePath(routes.documentDetail.path)`: `features` do not
 * import `app` (the same rule is already recorded in `JobFacts.tsx` and
 * implemented the same way in `features/search/searchRoute.ts`). A divergence from the
 * route registry is caught by the test `__tests__/myTasksDocumentHref.test.ts` —
 * it compares this string with `routes.documentDetail.path`.
 */
export function myTaskDocumentHref(documentId: number): string {
  return `/documents/${String(documentId)}`;
}

export interface MyTasksDrawerProps {
  readonly opened: boolean;
  readonly onClose: () => void;

  /** The closing animation has finished, the focus trap is released (RC15-E: focus returns here to the opener button). */
  readonly onExited?: () => void;

  /**
   * Own tasks IN THE ORDER in which the server returned them.
   *
   * ⚠ The server sorts by `UpdatedAt` descending (`JobProgressStore.cs:164`) —
   * i.e. the newest event on top. Re-sorting here would mean showing a
   * different order than `#/admin/jobs`, with the same response in the cache.
   */
  readonly jobs: readonly JobSummary[] | undefined;

  readonly isPending: boolean;
  readonly error: unknown;
  readonly onRetry: () => void;

  /** The "Need recalculation" block above the task list (`StaleDocumentsSection`); a separate slot so the drawer knows nothing about its requests. */
  readonly staleSection?: ReactNode;
}

export function MyTasksDrawer({
  opened,
  onClose,
  onExited,
  jobs,
  isPending,
  error,
  onRetry,
  staleSection,
}: MyTasksDrawerProps): JSX.Element {
  const more = (jobs?.length ?? 0) > MyTasksLimit;

  return (
    <Drawer
      opened={opened}
      onClose={onClose}
      {...(onExited === undefined ? {} : { onExitTransitionEnd: onExited })}
      position="right"
      size="md"
      returnFocus
      closeButtonProps={{ 'aria-label': t('jobs.myTasksClose') }}
      title={<Text fw={600}>{t('jobs.myTasks')}</Text>}
      data-my-tasks=""
    >
      {staleSection}
      {/*
       * ⛔ `emptyHint` is mandatory (`L10`): "empty" without explanation reads
       * as a failure. Here the emptiness has a specific and non-trivial reason — this
       * particular user has had no tasks yet, rather than "no permissions" or "the filter
       * found nothing"; both other states are drawn by the boundary itself separately
       * (`ForbiddenState`, `ErrorAlert`).
       */}
      <AsyncBoundary<readonly JobSummary[]>
        isPending={isPending}
        error={error}
        data={jobs?.slice(0, MyTasksLimit).filter(isShownInMyTasks)}
        isEmpty={(list) => list.length === 0}
        emptyTitle={t('jobs.recentEmpty')}
        emptyHint={t('jobs.myTasksHint')}
        onRetry={onRetry}
      >
        {(list) => (
          // ✎ UAT my-tasks-collapse: background tasks — the same collapsible block as the rest.
          <MyTasksSection id="my-tasks-jobs" title={t('myTasks.jobs.title')} count={more ? `${String(list.length)}+` : list.length}>
            {list.map((job) =>
              isProjectRecalculation(job) ? (
                <ProjectRecalcTaskRow key={job.jobId} job={job} onNavigate={onClose} />
              ) : (
                <MyTaskRow key={job.jobId} job={job} onNavigate={onClose} />
              ),
            )}
            <ListPartNote part={more ? { shown: list.length, total: null } : null} />
          </MyTasksSection>
        )}
      </AsyncBoundary>
    </Drawer>
  );
}

/**
 * ✎ UAT recalc-progress (a4): project recalculation — ONE "Project recalculation CODE" entry with the same
 * counters as the banner; failed documents (with Retry) are in the expanded entry, not 92 separate rows
 * (the server does not return children: `hideChildren=true`).
 */
function ProjectRecalcTaskRow({
  job,
  onNavigate,
}: {
  readonly job: JobSummary;
  readonly onNavigate: () => void;
}): JSX.Element {
  const [open, setOpen] = useState(false);
  const progress = progressOf(job);
  const active = isRecalcActive(progress);
  const percent =
    progress.total === null || progress.total === 0 ? 0 : Math.round((progress.done * 100) / progress.total);

  return (
    <Card withBorder padding="sm" data-my-task="" data-job-id={job.jobId} data-project-recalc-task={progress.phase}>
      <Stack gap="xs">
        <Group justify="space-between" wrap="nowrap">
          <Text size="sm" fw={500}>
            {t('recalcProgress.myTaskTitle', { project: progress.projectCode })}
          </Text>
          <StatusBadge kind="job" state={badgeStateOf(job)} />
        </Group>
        {active && <Progress value={percent} animated />}
        <Text size="sm" data-project-recalc-counts="">
          {recalcProgressText(progress)}
        </Text>
        {progress.failed > 0 && (
          <Anchor
            component="button"
            type="button"
            size="xs"
            ta="left"
            aria-expanded={open}
            onClick={() => setOpen((value) => !value)}
          >
            {t('recalcProgress.showFailed', { failed: progress.failed })}
          </Anchor>
        )}
        {open && <RecalcFailedDocuments parentJobId={job.jobId} onNavigate={onNavigate} />}
      </Stack>
    </Card>
  );
}

/**
 * One drawer row.
 *
 * ⛔ The task facts are drawn by the same components as the card and the list on
 * `#/admin/jobs` (`JobFacts.tsx`): attempt, failure with a catalogue code and
 * correlation, link to the document. A third copy of the rules "when to show
 * the attempt" and "what to do with `errorCode = null`" would diverge from the two existing ones
 * on the very first edit.
 */
function MyTaskRow({ job, onNavigate }: { readonly job: JobSummary; readonly onNavigate: () => void }): JSX.Element {
  const queryClient = useQueryClient();
  const active = isActiveJob(job.state);

  /*
 * ⚠ The moment is computed OUTSIDE the markup deliberately. `<Timestamp value={a ?? b} />`
 * is caught by guard `D15-09` (`eslint.config.js`): its selector sees the right-hand
 * part of `??` in a `JSXExpressionContainer` and does not distinguish whether that
 * container belongs to an attribute. Here this is a false positive, but working around the guard
 * by suppression for the sake of one line is worse than naming the value.
   *
 * ⚠ Enqueue time, not start: `createdAt` = `null` occurs only for scheduled
 * tasks, which a user's OWN list never contains; the fallback `startedAt` is for
 * a scheduler implementation that keeps no journal.
   */
  const queuedAt = job.createdAt ?? job.startedAt;
  const message = myTaskMessage(job);
  const queueLine = job.state === 'Queued' ? queueText(job) : null;
  const issuesHref = myTaskIssuesHref(job);

  return (
    <Card withBorder padding="sm" data-my-task="" data-job-id={job.jobId}>
      <Stack gap="xs">
        <Group justify="space-between" wrap="nowrap">
          <Text size="sm" fw={500}>
            {jobKindLabel(job.jobCode)}
          </Text>
          {/* ✎ AC-5: a derived state ("Succeeded with issues"), not the bare `state`: otherwise "Succeeded" above the text
              «110 rows not calculated». */}
          <StatusBadge kind="job" state={badgeStateOf(job)} />
        </Group>

        {/* ⚠ The bar only for active tasks: for a completed task "100 %" tells
            nothing, and for a failed one it outright lies about the result. */}
        {active && <Progress value={job.percent} animated={job.state === 'Running'} />}

        <JobAttempt attempt={job.attempt} maxAttempts={job.maxAttempts} />

        {/* ⛔ The text has already been translated by the server into the reader's language — shown as is.
            `t()` over it would give `⟦…⟧` instead of the message. The exception is the
            export file identifier (F-27, `myTaskMessage`). */}
        {queueLine !== null ? <Text size="sm">{queueLine}</Text> : message !== null && <Text size="sm">{message}</Text>}

        <JobFailure
          state={job.state}
          errorCode={job.errorCode}
          correlationId={job.correlationId}
        />

        {/*
         * ⛔ UX-09, directive No. 11, T10 #40. `isOwnJob` is always `true`: this
         * list comes with `mine=true` (`Q-156`, `useMyTasks`), i.e.
         * every drawer row is ALREADY own by construction — there is no point in separately checking
         * the `System.RunJob` permission for it (`hasRunJob`
         * below does not affect the result while `isOwnJob` is `true`; for details see
         * — `JobFacts.canRestartJob`).
         */}
        <Group gap="xs" wrap="nowrap">
          <JobRetry
            jobId={job.jobId}
            state={job.state}
            isOwnJob
            hasRunJob={false}
            onRestarted={() => void queryClient.invalidateQueries({ queryKey: ['jobs'] })}
          />
          <JobResultLink resultUrl={job.resultUrl} />
          {issuesHref !== null && (
            <Anchor component={Link} to={issuesHref} size="xs" onClick={onNavigate} data-job-issues="">
              {t('jobs.openIssues')}
            </Anchor>
          )}
        </Group>

        <Group gap="md" wrap="nowrap">
          <Text size="xs" c="dimmed">
            <Timestamp value={queuedAt} />
          </Text>
          <JobDocumentLink
            job={job}
            projectCode={job.projectCode}
            documentHrefOf={myTaskDocumentHref}
            onNavigate={onNavigate}
          />
        </Group>
      </Stack>
    </Card>
  );
}
