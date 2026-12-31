import { Suspense, useCallback, useEffect, useMemo, useState, type JSX } from 'react';
import { Button, Checkbox, Group, Modal, Progress, Stack, Text, UnstyledButton } from '@mantine/core';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, generatePath } from 'react-router-dom';
import type { JobSummary } from '@/api/types';
import { routes } from '@/app/routes';
import { InfiniteListFooter } from '@/features/common/infiniteList/InfiniteListFooter';
import { mergePages } from '@/features/common/infiniteList/mergePages';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { storedStateOf, useCancelJob } from '@/features/jobs/api';
import { useJobList } from '@/features/jobs/useJobList';
import { useJobStatus } from '@/features/jobs/useJobStatus';
import { myTaskMessage } from '@/features/jobs/myTasks';
import { projectsQuery } from '@/features/projects/allProjects';
import { isProjectRecalculation, progressOf, projectRecalcTitle, recalcProgressText } from '@/features/recalc/recalcProgress';
import { permissionLabel } from '@/features/security/permissionLabel';
import { useJobsSummary } from '@/features/jobs/useJobsSummary';
import { JobWindowsTab } from '@/features/jobs/windows/jobWindowsApi';
import {
  ForeignJobPermission,
  JobAttempt,
  JobResultLink,
  JobRetry,
  isOwnJobOf,
  jobAuthor,
  jobDocumentName,
} from '@/features/jobs/JobFacts';
import { badgeStateOf } from '@/features/workflow/jobFollow';
import { humanizeJobId, jobKindLabel, rawJobId } from '@/features/workflow/jobLabel';
import { formatDecimal } from '@/shared/format';
import { can, useSession } from '@/shared/session/useSession';
import { t } from '@/shared/i18n';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { useDetailPanel } from '@/shared/ui/DetailDrawer';
import { FilterBar, FilterInline, type FilterOption } from '@/shared/ui/FilterBar';
import { ListPage } from '@/shared/ui/ListPage';
import { ListTabs } from '@/shared/ui/ListTabs';
import type { StatItem, StatStripItems } from '@/shared/ui/StatStrip';
import { StatusBadge, statusKey } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/** Job drawer content — a lazy chunk: the drawer is closed by default (`L2`). */
const JobDetailBody = lazyPart(() => import('@/features/jobs/JobDetailBody'));

/** «Statistics» tab — a lazy chunk: it is opened less often than the log (`D-132`). */
const JobStatisticsPanel = lazyPart(() => import('@/features/jobs/statistics/JobStatisticsPanel'));

/** Value of the statistics tab's `?tab=`; the log — without a parameter. */
const StatisticsTab = 'stats';

/** ✎ integ-job-windows-screen: «Schedules» tab (time of background jobs) — a lazy chunk. */
const JobWindowsPanel = lazyPart(() => import('@/features/jobs/windows/JobWindowsPanel'));

/** «Find a job by id» dialog — a lazy chunk: needed rarely. */
const FindJobModal = lazyPart(() => import('@/features/jobs/FindJobModal'), DialogNotLoaded);

/** Job document address — from the route registry (`JobFacts` knows nothing about routes). */
function documentHrefOf(id: number): string {
  return generatePath(routes.documentDetail.path, { id: String(id) });
}

/**
 * States in which there is still something to cancel in a job.
 *
 * ⛔ The list is reconciled with the server, not invented: `CancelJobHandler.Active`
 * (`IntegrationHandlers.cs`) contains exactly `Queued` and `Running`, the rest
 * (`Succeeded`, `Failed`, `Cancelled`) are terminal and give `409`
 * (`ECR-JOB-0409`). A button shown for a terminal job is a confirmation
 * doomed in advance to a server refusal.
 */
const CancellableStates: readonly string[] = ['Queued', 'Running'];

/** Whether one can still ask the job to stop. */
export function isCancellable(state: string): boolean {
  return CancellableStates.includes(state);
}

/**
 * Whether to show «Cancel» (S-2 of the 2026-11 audit, `D-496`): the job is still active or is kept until a person decides (`waitsForPerson`), and it is either the user's own or the
 * user has `System.RunJob`. Someone else's job with only `System.ViewHealth` the server rejects with `403`
 * (`CancelJobHandler`) — there must be no button that does not work.
 */
export function canCancelJob(state: string, isOwnJob: boolean, hasRunJob: boolean, waitsForPerson = false): boolean {
  return (isCancellable(state) || waitsForPerson) && (isOwnJob || hasRunJob);
}

/**
 * States of the «States» filter.
 *
 * ⚠ Labels are `t(statusKey('job', '…'))` as LITERALS, not in a loop over a variable:
 * the catalog guard (`EndpointCoverageTests`) parses exactly a call with
 * a literal, and a composed key would stay invisible to it.
 */
function stateOptions(): readonly FilterOption[] {
  return [
    { value: 'Running', label: t(statusKey('job', 'Running')) },
    { value: 'Queued', label: t(statusKey('job', 'Queued')) },
    { value: 'Failed', label: t(statusKey('job', 'Failed')) },
    { value: 'Succeeded', label: t(statusKey('job', 'Succeeded')) },
    { value: 'SucceededWithErrors', label: t(statusKey('job', 'SucceededWithErrors')) },
    { value: 'SucceededWithIssues', label: t(statusKey('job', 'SucceededWithIssues')) },
    { value: 'FannedOut', label: t(statusKey('job', 'FannedOut')) },
    { value: 'Cancelled', label: t(statusKey('job', 'Cancelled')) },
  ];
}

/** The string the search field searches: name, identifier, author, document, message. */
function searchText(job: JobSummary): string {
  return [
    projectRecalcTitle(job) ?? jobKindLabel(job.jobCode),
    humanizeJobId(job.jobId),
    job.jobId,
    jobAuthor(job.createdByDisplayName),
    // ✎ AC-7: both the document name and «Document N» — one can search by either.
    jobDocumentName(job) ?? '',
    job.documentId === null || job.documentId === undefined ? '' : t('jobs.openDocument', { id: job.documentId }),
    myTaskMessage(job) ?? '',
  ]
    .join(' ')
    .toLocaleLowerCase();
}

/** Value of `?since=` for the «failed in 24 h» tile. */
const FailedWindow = '24h';

function isWithinLastDay(updatedAt: string): boolean {
  return Date.now() - Date.parse(updatedAt) <= 24 * 60 * 60 * 1000;
}

/**
 * Background job log (`/admin/jobs`).
 *
 * ⚠ UI-28 (mockup `screens-ops.js` `/admin/jobs`, `32-jobs.png`; KIT.md §3):
 * list template — explanation under the heading, strip «running / queued /
 * failed», filter row, table without buttons in the row, job drawer
 * `?panel=<jobId>` with failure reason, correlation and actions.
 *
 * ⛔ Before the template a job was tracked by a card above the log, and «Watch», «Cancel job»,
 * «Restart» and «Download» stood in EVERY row: the actions column took a third of the
 * width, and at 1280 px the table overflowed the edge (`X-22`). The actions moved to the
 * drawer footer — there they concern one, explicitly selected job.
 *
 * ⛔ The identifier of the open job is in the address (`?panel=`). It is exactly this link
 * that is sent to the administrator with the words «look at why it failed». Old
 * links `?id=<jobId>` (`SourcesPage`, `RegistryImpactPage`, emails)
 * are translated into `?panel=` — they still open the same job.
 */
export function JobsPage(): JSX.Element {
  const queryClient = useQueryClient();
  const setParams = useUrlParamsSetter();

  const [panel, setPanel] = useDetailPanel();
  const [legacyId] = useUrlState('id');
  const [mine, setMine] = useUrlState('mine');
  const [tab] = useUrlState('tab');
  const [query] = useUrlState('q');
  const [type] = useUrlState('type');
  const [state] = useUrlState('state');
  // N4-03: the «failed in 24 h» tile sets `state=Failed` + `since=24h`, so that the list is counted by the same
  // predicate as the number on the tile. The state dropdown filter stays «all failed».
  const [since] = useUrlState('since');
  // ✎ UAT recalc-progress (a5): project and schedule parent are SERVER filters (up to the list ceiling), also in the address.
  const [projectParam] = useUrlState('project');
  const [parent] = useUrlState('parent');
  const projectFilter = projectParam === null || Number.isNaN(Number(projectParam)) ? null : Number(projectParam);
  const projects = useQuery({ ...projectsQuery });

  // ⚠ The old `?id=` link goes to `?panel=`, replacing history: «Back» must not
  // return to an address that is immediately rewritten again.
  useEffect(() => {
    if (legacyId !== null) setParams({ panel: rawJobId(legacyId), id: null });
  }, [legacyId, setParams]);

  // `since` only makes sense with `state=Failed`: otherwise (state changed/reset) the leftover must not «stick»
  // to the next manual choice of «Failed».
  useEffect(() => {
    if (since !== null && state !== 'Failed') setParams({ since: null });
  }, [since, state, setParams]);

  // ⛔ `BE-08`. «Only mine» is off by default — the screen opens only with
  // the `System.ViewHealth` right, and for its owner narrowing to their own would be
  // a surprise. ✎ UI-28: the flag is in the address (`?mine=1`), like the rest of
  // the row's filters: «Back» returns the whole view, not half.
  const mineOnly = mine === '1';
  const jobs = useJobList(mineOnly, { projectId: projectFilter, parentJobId: parent, state });
  const pages = jobs.data?.pages;
  const loaded = useMemo(() => mergePages(pages, (job) => job.jobId), [pages]);
  const all = loaded?.items;

  // The list is polled, and a plain "next page" asked during a poll is answered by that poll, without the page:
  // the person's request replaces it.
  const { fetchNextPage } = jobs;
  const loadNextPage = useCallback(() => fetchNextPage({ cancelRefetch: true }), [fetchNextPage]);

  const [finding, setFinding] = useState(false);

  // ⚠ The job being confirmed is held AS A WHOLE, not just its `jobId`: the dialog
  // «really cancel?» names WHAT exactly is being stopped.
  const [confirming, setConfirming] = useState<{ jobId: string } | null>(null);

  // ⚠ The response to cancellation is `202`, not a new state: the job sees the token and
  // closes as `Cancelled` at the nearest batch boundary. So BOTH keys are invalidated —
  // the list and the job state in the drawer: `['job', id]` is not a descendant of
  // `['jobs']`, and one invalidation would leave the open drawer with a stale `Running`.
  const cancel = useCancelJob(() => {
    const cancelled = confirming;

    setConfirming(null);
    void queryClient.invalidateQueries({ queryKey: ['jobs'] });
    void queryClient.invalidateQueries({ queryKey: ['jobs-summary'] });

    if (cancelled !== null) {
      void queryClient.invalidateQueries({ queryKey: ['job', cancelled.jobId] });
    }
  });

  // ⚠ `FR-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const cancelLoading = usePendingLoading(cancel.isPending);

  /*
   * ⛔ The strip is from `GET /jobs/summary` (LS-F), not from the list: the list is only
   * the latest jobs, and counting over it would pass itself off as the state of the whole queue.
   * «failed in 24 h» cannot be counted from the list at all. While there are no counters
   * (or a failure) — there is no strip (`D15-06`), not zeros.
   *
   * ⚠ The average start delay is a «queued» hint, not a fourth number:
   * a strip indicator is an integer, and seconds with tenths in it would lie by
   * rounding. `null` (nothing started in a day) — no hint.
   */
  const counters = useJobsSummary(mineOnly).data;
  const latency = counters?.avgStartLatencyMs;
  const stats: StatStripItems | undefined =
    counters === undefined || counters === null
      ? undefined
      : ([
          { id: 'Running', label: t('jobs.statRunning'), value: counters.running },
          {
            id: 'Queued',
            label: t('jobs.statQueued'),
            value: counters.queued,
            hint:
              latency === null || latency === undefined
                ? undefined
                : t('jobs.statLatency', { seconds: formatDecimal(String(Math.round(latency / 100) / 10)) ?? '' }),
          },
          { id: 'Failed', label: t('jobs.statFailed'), tone: 'danger', value: counters.failed24h },
        ] satisfies readonly [StatItem, StatItem, StatItem]);

  // ⚠ Types are only those present in the list: an option that shows nothing is noise.
  const typeOptions: FilterOption[] = [];
  for (const job of all ?? []) {
    if (!typeOptions.some((option) => option.value === job.jobCode)) {
      typeOptions.push({ value: job.jobCode, label: jobKindLabel(job.jobCode) });
    }
  }

  // Readable names — alphabetical, not in the order in which jobs appeared in the log.
  typeOptions.sort((a, b) => a.label.localeCompare(b.label));

  const selectStat = (id: string | null): void => setParams({ state: id, since: id === 'Failed' ? FailedWindow : null });

  const needle = (query ?? '').trim().toLocaleLowerCase();
  const shown = all?.filter(
    (job) =>
      (needle === '' || searchText(job).includes(needle)) &&
      (type === null || job.jobCode === type) &&
      (state === null || badgeStateOf(job) === state) &&
      (state !== 'Failed' || since !== FailedWindow || isWithinLastDay(job.updatedAt)),
  );

  // These look through the jobs received only; the other filters are the server's.
  const searchesReceived = needle !== '' || type !== null || (state !== null && storedStateOf(state) !== state);
  const lastDayOnly = state === 'Failed' && since === FailedWindow;
  // The list is newest first: past the first failure older than the window there is nothing more to find.
  const oldest = all?.at(-1);
  const hasMore = jobs.hasNextPage && !(lastDayOnly && oldest !== undefined && !isWithinLastDay(oldest.updatedAt));
  const newestOnly = searchesReceived && hasMore;

  const summary = panel === null ? undefined : all?.find((job) => job.jobId === panel);

  // ⚠ State for the drawer FOOTER — from `GET /jobs/{id}` (the same request that reads
  // the lazy content), and while it is in flight — from the list row. The drawer is also opened
  // for a job outside the latest list.
  const detail = useJobStatus(panel);
  const openState = detail.data?.state ?? summary?.state;
  const openBadge = detail.data ?? summary;
  const documentId = detail.data?.documentId ?? summary?.documentId ?? null;
  const resultUrl = detail.data?.resultUrl ?? summary?.resultUrl ?? null;

  // ⛔ S-2 (`D-496`): the screen is opened by `System.ViewHealth`, but this right is view-only. Cancel or retry
  // is allowed for one's own job or any job — with `System.RunJob`; the server checks the same (`403` on someone else's).
  const me = useSession().data;
  const hasRunJob = can(me, ForeignJobPermission);
  const ownJob = isOwnJobOf(detail.data?.createdByUserId ?? summary?.createdByUserId, me?.userId);

  const columns: readonly DataTableColumn<JobSummary>[] = [
    {
      // ⚠ The job name is the drawer button: a click on the row has no keyboard
      // path. The second line is the document and the server message (already
      // translated to the reader's language, shown as is).
      key: 'jobCode',
      label: t('jobs.recentCode'),
      sortValue: (job) => projectRecalcTitle(job) ?? jobKindLabel(job.jobCode),
      minWidth: 200,
      render: (job) => {
        const target = [
          job.projectCode ?? '',
          // ✎ AC-7: document name (as in the document list), not «Document 96».
          jobDocumentName(job) ?? '',
          // ✎ a5: a schedule child is named a part of the project recalculation; the parent — with child counters.
          job.fanOutParentJobId === null || job.fanOutParentJobId === undefined ? '' : t('jobs.partOfProjectRecalc'),
          // ⚠ Only the SCHEDULE parent (it has child counters); an old recalculation without children keeps its message.
          isProjectRecalculation(job) && job.fanOut !== null && job.fanOut !== undefined
            ? recalcProgressText(progressOf(job))
            : (myTaskMessage(job) ?? ''),
        ]
          .filter((part) => part !== '')
          .join(' · ');

        return (
          <TwoLine
            primary={
              <UnstyledButton
                ta="left"
                fz="sm"
                fw={500}
                data-job-open={job.jobId}
                onClick={(event) => {
                  event.stopPropagation();
                  setPanel(job.jobId);
                }}
              >
                {projectRecalcTitle(job) ?? jobKindLabel(job.jobCode)}
              </UnstyledButton>
            }
            // ⛔ `X-22`: a long message
            // is truncated with the full text in `title`, and does not stretch the table.
            secondary={
              target === '' ? undefined : (
                <span className="ecr-ellipsis" title={target} data-job-message="" style={{ maxWidth: 420, display: 'block' }}>
                  {target}
                </span>
              )
            }
          />
        );
      },
    },
    {
      key: 'createdByDisplayName',
      label: t('jobs.createdBy'),
      render: (job) => jobAuthor(job.createdByDisplayName),
      sortValue: (job) => jobAuthor(job.createdByDisplayName),
    },
    {
      /* ⚠ The moment of START, not of enqueueing: `JobProgress.Begin` overwrites this
         column at startup. ⛔ `Timestamp` holds the readable text and exactly
         the server string in `dateTime`/`title` — for cross-checking with the log. */
      key: 'startedAt',
      label: t('jobs.recentStarted'),
      render: (job) => <Timestamp value={job.startedAt} />,
    },
    {
      // ⚠ Progress — only while the job is running; a failed or cancelled one says where it
      // stopped. A finished one — empty (`D15-06`): 100 % adds nothing.
      key: 'percent',
      label: t('jobs.progress'),
      sortable: false,
      minWidth: 120,
      render: (job) =>
        job.state === 'Running' ? (
          <Progress value={job.percent} aria-label={`${jobKindLabel(job.jobCode)} · ${t('jobs.progress')}`} />
        ) : job.state === 'Failed' || job.state === 'Cancelled' ? (
          <Text size="xs" c="dimmed">
            {t('jobs.stoppedAt', { percent: job.percent })}
          </Text>
        ) : (
          ''
        ),
    },
    {
      key: 'state',
      label: t('jobs.recentState'),
      render: (job) => (
        <Stack gap="xs">
          <StatusBadge kind="job" state={badgeStateOf(job)} />
          {/* ⚠ "Attempt N of M" — only from the second attempt: a retry signal. */}
          <JobAttempt attempt={job.attempt} maxAttempts={job.maxAttempts} />
        </Stack>
      ),
    },
  ];

  const filtered = needle !== '' || type !== null || state !== null || projectFilter !== null || parent !== null;

  return (
    <ListPage
      header={{
        title: t('jobs.title'),
        // Page explanation INSTEAD OF the route explanation, not a second line under it (batch-2-a, defect 3).
        description: t('jobs.description'),
        secondary: [
          { label: t('jobs.refresh'), onClick: () => void jobs.refetch() },
          { label: t('jobs.findById'), onClick: () => setFinding(true) },
        ],
      }}
      wrapList={(list) => (
        <ListTabs
          value={tab === StatisticsTab || tab === JobWindowsTab ? tab : 'journal'}
          // ⚠ Parameters of ANOTHER tab are not carried over: log filters mean nothing for statistics, and vice versa —
          // its period and sorting must not "stick" to the log. `mine` is shared and stays.
          onChange={(next) =>
            setParams(
              next === StatisticsTab || next === JobWindowsTab
                ? { tab: next, q: null, type: null, state: null, since: null, project: null, parent: null, sort: null, ...(next === JobWindowsTab ? { period: null, at: null, group: null, gsort: null } : {}) }
                : { tab: null, period: null, at: null, group: null, gsort: null },
            )
          }
          list={{ value: 'journal', label: t('jobs.tabJournal') }}
          others={[
            {
              value: StatisticsTab,
              label: t('jobs.tabStatistics'),
              content: (
                <Suspense fallback={<Text size="sm" c="dimmed">{t('common.loading')}</Text>}>
                  <JobStatisticsPanel />
                </Suspense>
              ),
            },
            {
              value: JobWindowsTab,
              label: t('jobs.tabWindows'),
              content: (
                <Suspense fallback={<Text size="sm" c="dimmed">{t('common.loading')}</Text>}>
                  <JobWindowsPanel />
                </Suspense>
              ),
            },
          ]}
        >
          {list}
        </ListTabs>
      )}
      stats={stats === undefined ? undefined : { label: t('jobs.statsLabel'), items: stats, active: state === 'Failed' && since !== FailedWindow ? null : state, onSelect: selectStat }}
      filters={
        <>
        <FilterBar
          search={{ label: t('jobs.search'), placeholder: t('jobs.searchPlaceholder') }}
          filters={[
            { id: 'type', label: t('jobs.filterType'), options: typeOptions },
            { id: 'state', label: t('jobs.filterState'), options: stateOptions() },
            {
              id: 'project',
              label: t('jobs.filterProject'),
              options: (projects.data?.items ?? []).map((p) => ({ value: String(p.id), label: p.code })),
            },
          ]}
          clearLabel={t('filters.clear')}
          right={
            /* ⚠ Hint next to it, not in the label: an unchecked flag shows OTHERS'
               jobs, and without an explanation a 403 refusal for someone without the right
               reads as a screen failure, not as an access boundary. */
            /* ✎ UAT (P3): checkbox without a label above it — `FilterInline` (field height, centered), like "Clear";
               long hint — a line BELOW the filters (and `aria-describedby`), not beside, where it wrapped and
               pushed the checkbox below the fields. */
            <FilterInline>
              <Checkbox
                label={t('jobs.mineOnly')}
                checked={mineOnly}
                aria-describedby="jobs-mine-only-hint"
                onChange={(event) => setMine(event.currentTarget.checked ? '1' : null)}
                data-jobs-mine-only=""
              />
            </FilterInline>
          }
        />
        <Text
          id="jobs-mine-only-hint"
          size="xs"
          c="dimmed"
          mb="md"
          // Under the filter row (which has its own `mb="md"`): pull the hint up to the checkbox.
          mt={-10}
        >
          {/* ✎ Acceptance 08.11, a5: human-readable permission name (`permission.System.ViewHealth`), not the raw code. */}
          {t('jobs.mineOnlyHint', { permission: permissionLabel('System.ViewHealth') })}
        </Text>
        {newestOnly && (
          <Text size="sm" c="dimmed" mb="xs" role="status">
            {t('jobs.newestOnly', { count: all?.length ?? 0 })}
          </Text>
        )}
        </>
      }
      table={
        <>
        <DataTable<JobSummary>
          columns={columns}
          rows={shown}
          rowKey={(job) => job.jobId}
          urlSortParam="sort"
          isPending={jobs.isPending}
          error={jobs.isFetchNextPageError ? null : jobs.error}
          onRetry={() => void jobs.refetch()}
          emptyTitle={t('jobs.recentEmpty')}
          filtered={filtered}
          noMatchTitle={t('jobs.noMatch')}
          onClearFilters={() => setParams({ q: null, type: null, state: null, project: null, parent: null })}
          clearFiltersLabel={t('filters.clear')}
          onRowClick={(job) => setPanel(job.jobId)}
          selectedKey={panel ?? undefined}
        />
        {all !== undefined && all.length > 0 && (
          <InfiniteListFooter
            key={JSON.stringify([mineOnly, projectFilter, parent, state, since, type, needle])}
            pager={{
              hasNextPage: hasMore,
              isFetching: jobs.isFetching,
              isFetchingNextPage: jobs.isFetchingNextPage,
              isFetchNextPageError: jobs.isFetchNextPageError,
              error: jobs.error,
              fetchNextPage: loadNextPage,
            }}
            shown={all.length}
            total={loaded?.totalCount}
            found={
              searchesReceived || lastDayOnly
                ? t('jobs.foundInLoaded', { found: shown?.length ?? 0, count: all.length })
                : undefined
            }
          />
        )}
        </>
      }
      detail={
        panel === null
          ? undefined
          : {
              panelId: panel,
              title:
                summary === undefined
                  ? humanizeJobId(panel)
                  : (projectRecalcTitle(summary) ?? jobKindLabel(summary.jobCode)),
              subtitle: summary === undefined ? undefined : humanizeJobId(summary.jobId),
              badge: openBadge === undefined ? undefined : <StatusBadge kind="job" state={badgeStateOf(openBadge)} />,
              closeLabel: t('common.close'),
              size: 'lg',
              footer:
                openState === undefined ? undefined : (
                  <>
                    {documentId !== null && (
                      <Button component={Link} to={documentHrefOf(documentId)} variant="default" mr="auto">
                        {(summary === undefined ? null : jobDocumentName({ ...summary, documentId })) ??
                          t('audit.documentGone', { id: documentId })}
                      </Button>
                    )}
                    <JobResultLink resultUrl={resultUrl} />
                    {/* ⛔ Only `Queued`/`Running`, or a job that waits for a person: there is nothing to cancel for any other,
                        and the server would answer `409` (`ECR-JOB-0409`). Someone else's — only
                        with `System.RunJob` (S-2): otherwise `403`. */}
                    {canCancelJob(openState, ownJob, hasRunJob, detail.data?.waitsForPerson === true) && (
                      <Button variant="outline" color="statusError" onClick={() => setConfirming({ jobId: panel })}>
                        {t('jobs.cancel')}
                      </Button>
                    )}
                    {/*
                     * ⛔ S-2 (`D-496`): `System.ViewHealth`, which opens the route
                     * `/admin/jobs`, no longer allows retrying someone else's job — `System.RunJob`
                     * is required. Ownership — by comparing the author with the session
                     * (`isOwnJobOf`); the server checks the same itself (`403`).
                     */}
                    <JobRetry
                      jobId={panel}
                      state={openState}
                      isOwnJob={ownJob}
                      hasRunJob={hasRunJob}
                      onRestarted={() => {
                        void queryClient.invalidateQueries({ queryKey: ['jobs'] });
                        void queryClient.invalidateQueries({ queryKey: ['jobs-summary'] });
                        void queryClient.invalidateQueries({ queryKey: ['job', panel] });
                      }}
                    />
                  </>
                ),
              children: (
                <Suspense fallback={<Text size="sm" c="dimmed">{t('common.loading')}</Text>}>
                  <JobDetailBody jobId={panel} summary={summary} />
                </Suspense>
              ),
            }
      }
    >
      {finding && (
        <Suspense fallback={null}>
          <FindJobModal
            onClose={() => setFinding(false)}
            onPick={(jobId) => {
              setFinding(false);
              setPanel(jobId);
            }}
          />
        </Suspense>
      )}

      <Modal opened={confirming !== null} onClose={() => setConfirming(null)} title={t('jobs.cancel')}>
        <Text size="sm" mb="sm">
          {t('jobs.cancelConfirm')}
        </Text>

        {confirming !== null && (
          <Text size="sm" fw={600} mb="sm">
            {humanizeJobId(confirming.jobId)}
          </Text>
        )}

        <Group justify="flex-end" mt="md">
          <Button variant="default" onClick={() => setConfirming(null)}>
            {t('common.cancel')}
          </Button>
          <Button
            color="statusError"
            loading={cancelLoading}
            onClick={() => {
              // ⛔ L9-37: the spinner appears only after 100 ms — before that the button
              // is active, and a double click/Enter sent two cancellations.
              if (cancel.isPending) return;
              if (confirming !== null) cancel.mutate(confirming.jobId);
            }}
          >
            {cancel.isPending ? t('jobs.cancelling') : t('jobs.cancel')}
          </Button>
        </Group>
      </Modal>
    </ListPage>
  );
}
