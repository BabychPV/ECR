import { Suspense, useMemo, useState, type JSX } from 'react';
import { Badge, Group, Text, UnstyledButton } from '@mantine/core';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { ConsistencyIssue, ConsistencyIssuePage } from '@/api/types';
import type { components } from '@/api/schema';
import { ChecksPerformed } from '@/features/consistency/ChecksPerformed';
import { consistencyFindingText } from '@/features/consistency/consistencyFindingText';
import { ConsistencyRuleCodes, ruleLabel } from '@/features/consistency/consistencyRules';
import { FindingLinks } from '@/features/consistency/FindingLinks';
import { useLastConsistencyCheck } from '@/features/consistency/lastCheck';
import {
  ConsistencyIssuesKey,
  RunConsistencyPermission,
  useConsistencyRun,
  type ConsistencyRun,
} from '@/features/jobs/useConsistencyRun';
import { can, useSession } from '@/shared/session/useSession';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { useDetailPanel } from '@/shared/ui/DetailDrawer';
import { ErrorAlert, TechnicalDetails } from '@/shared/ui/ErrorAlert';
import { FilterBar } from '@/shared/ui/FilterBar';
import { ListPage } from '@/shared/ui/ListPage';
import type { StatItem, StatStripItems } from '@/shared/ui/StatStrip';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { TwoLine } from '@/shared/ui/TwoLine';
import { InfiniteListFooter } from '@/features/common/infiniteList/InfiniteListFooter';
import { mergePages, nextCursorOf } from '@/features/common/infiniteList/mergePages';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/** Finding drawer - a lazy chunk: closed by default (`L2`). */
const ConsistencyIssueDetail = lazyPart(() => import('@/features/consistency/ConsistencyIssueDetail'));

/**
 * The "Run now" reason - a lazy chunk (D-132, route budget): `ReasonModal` pulls `Textarea` with
 * `react-textarea-autosize`, and it is needed only after a click.
 *
 * ⚠ The wrapper is mounted ALWAYS, like the static dialog before it: a closed Mantine `Modal` draws nothing, so the markup is the
 * same, and the chunk loads together with the page. Focus after closing is restored by the dialog's own `useRestoreFocus` - it
 * remembers the opener on the first open commit, i.e. also when the chunk arrived after the click (the button is still focused).
 *
 * ⚠ Not `features/projects/lazyPeriodsDialogs.tsx`: a shared import made that module a separate file and added
 * +0.4 KB to the `PeriodsPage` route (measured 2026-10-24).
 */
const ReasonModalChunk = lazyPart(async () => ({
  default: (await import('@/shared/ui/ReasonModal')).ReasonModal,
}), DialogNotLoaded);

/** Overall log counters (`GET /consistency/summary`). */
type ConsistencySummary = components['schemas']['ConsistencySummary'];

/** Severity in the address (`?severity=Error`) → server code (`ValidationSeverity`). */
const SeverityCodes: Readonly<Record<string, number>> = { Info: 1, Warning: 2, Error: 3 };

/** Value of `?panel=` for the finding drawer. */
export function issuePanelId(issueId: number): string {
  return `issue-${String(issueId)}`;
}

/**
 * Log of findings of the nightly consistency check (`aud.ConsistencyIssue`).
 *
 * ⛔ The screen did not exist, and this is not "did not get around to drawing it": rows of
 * `aud.ConsistencyIssue` were read by NO endpoint and NO screen. Only the
 * count was visible - the OpenTelemetry counter `ecr.consistency.issues` with the
 * `kind` label. That is, the administrator learned "there are 12 `BROKEN_FK` findings" and
 * had no way to find out WHICH rows are affected, other than querying
 * the database by hand. A counter without a list answers "how many", but one can act
 * only on the answer to "where".
 *
 * ⚠ The finding text (`message`) is an envelope of the catalog key `consistency.finding.*`, which is translated by
 * `consistencyFindingText` (live audit 12.11). Old findings (a ready-made Ukrainian sentence) are shown as is, and only
 * below them stays the label `consistency.messageLanguage`.
 *
 * ⚠ UI-20 (mockup `screens-ops.js` `/admin/consistency`, KIT.md §3): the list
 * template - explanation under the heading, main action "Run check now", strip by
 * severity, filter row (`FilterBar`), table, drawer `?panel=issue-<id>`.
 *
 * ⚠ The "unresolved only" filter is ON BY DEFAULT. The log accumulates
 * findings from every nightly run, and the administrator's question is almost always
 * "what is broken NOW", not "what was once found".
 */
export function ConsistencyIssuesPage(): JSX.Element {
  const [ruleCode] = useUrlState('ruleCode');

  const [severity, setSeverity] = useUrlState('severity');
  const setParams = useUrlParamsSetter();
  const [panel, setPanel] = useDetailPanel();

  // ⛔ Human decision 12.11: the log is a snapshot at the time of the check; a false finding is DELETED by the check, not
  // closed. The "unresolved only" toggle no longer distinguishes anything - removed, the request stays `openOnly=true`
  // (same contract; the task does not write closed rows).
  const openOnly = true;
  const lastCheck = useLastConsistencyCheck();
  // ✎ 24.11 (audit): the rule is a list of known codes (`consistencyRules.ts`), not free text: with zero findings
  // a person had no way to learn which rules exist. A choice from the list goes straight into the request, without typing pause.
  const appliedRule = ruleCode ?? '';
  // ✎ W-3c: the cursor is a `useInfiniteQuery` page parameter; the key is the applied filters (severity is also a SERVER filter, LS-E).

  // ⚠ The "check now" action only with the right the endpoint itself requires
  // (`System.RunJob`), not the one that opens the screen: otherwise the button would promise
  // an action to which the server will certainly answer `403`.
  const session = useSession();
  const runs = can(session.data, RunConsistencyPermission);
  const [asking, setAsking] = useState(false);
  const run = useConsistencyRun();

  const severityCode = severity === null ? null : SeverityCodes[severity];

  const listKey = [...ConsistencyIssuesKey, 'pages', appliedRule, openOnly, severityCode ?? null] as const;
  const issues = useInfiniteQuery({
    queryKey: listKey,
    queryFn: ({ pageParam }) =>
      apiFetch<ConsistencyIssuePage>(
        `/api/v1/consistency/issues?limit=100&openOnly=${String(openOnly)}` +
          (appliedRule.length === 0 ? '' : `&ruleCode=${encodeURIComponent(appliedRule)}`) +
          (severityCode === undefined || severityCode === null ? '' : `&severity=${String(severityCode)}`) +
          (pageParam === null ? '' : `&cursor=${encodeURIComponent(pageParam)}`),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last, _pages, lastParam) => nextCursorOf(last, lastParam),
    // ⚠ New findings are brought by "Run now" (invalidation of `ConsistencyIssuesKey`, `useConsistencyRun.ts:127`), not by tab focus.
    refetchOnWindowFocus: false,
  });

  /*
   * ⚠ The number in the header is the whole log by flag state (`GET /consistency/summary`),
   * not the page: the log is cursor-based.
   */
  const summary = useQuery({
    queryKey: [...ConsistencyIssuesKey, 'summary', openOnly],
    queryFn: () => apiFetch<ConsistencySummary>(`/api/v1/consistency/summary?openOnly=${String(openOnly)}`),
  });

  // Loaded pages as one (no duplicates by `id`); `totals`/`nextCursor` from the last, `totalCount` from the first.
  const page = useMemo(() => mergePages(issues.data?.pages, (issue) => issue.id), [issues.data]);
  const items = page?.items;

  /*
   * ⛔ The severity strip is from the SERVER `totals` (LS-E): the breakdown by filters without
   * severity over the whole log, not a count of the loaded hundred. Before UI-20 + LS-E
   * the strip was shown only above the full result, because the server did not
   * return totals. While there is no response - there is no strip (`D15-06`), not zeros.
   */
  const totals = page?.totals;
  const stats: StatStripItems | undefined =
    totals === undefined || totals === null
      ? undefined
      : ([
          { id: 'Error', label: t('consistency.statErrors'), tone: 'danger', value: totals.errors },
          { id: 'Warning', label: t('consistency.statWarnings'), tone: 'warning', value: totals.warnings },
          { id: 'Info', label: t('consistency.statInfo'), value: totals.info },
        ] satisfies readonly [StatItem, StatItem, StatItem]);

  const severityFilter = severityCode === undefined ? null : severity;
  const shown = items;
  const filtered = severityFilter !== null || appliedRule.length > 0;
  // Rules of the last completed run (server, `lastRun.checks`); no run yet - no block.
  const checks = summary.data?.lastRun?.checks ?? [];
  // ⚠ The snapshot moment is the end of the same run whose rules are shown in the block (maintenance log); job state
  // (`useLastConsistencyCheck`) is a fallback path until the server returns the summary. Otherwise "Last check" and the block could
  // speak about different runs (found on a live copy 24.11).
  const checkedAt = summary.data?.lastRun?.finishedAt ?? lastCheck;

  const openIssue = items?.find((issue) => issuePanelId(issue.id) === panel);

  const columns: readonly DataTableColumn<ConsistencyIssue>[] = [
    {
      key: 'severity',
      label: t('consistency.severity'),
      sortValue: (issue) => -issue.severity,
      render: (issue) => (
        <StatusBadge kind="severity" state={severityState(issue.severity)} />
      ),
    },
    {
      // ⚠ The main column of the screen: it answers the "where exactly" that the
      // counter did not give. The rule code is the second line (`KIT.md` §1 item 7) and
      // the drawer button (keyboard path; a row click does not have it).
      //
      // ⚠ `data-allow-dotted`: the rule code is DATA from the log, not a catalog
      // key; the exception sits on the data itself, not on the page.
      key: 'message',
      label: t('consistency.what'),
      sortable: false,
      render: (issue) => (
        <>
        <TwoLine
          primary={
            <UnstyledButton
              ta="left"
              fz="sm"
              data-issue-open={issue.id}
              onClick={(event) => {
                event.stopPropagation();
                setPanel(issuePanelId(issue.id));
              }}
            >
              {consistencyFindingText(issue.message).text}
            </UnstyledButton>
          }
          secondary={
            <>
              <span>{ruleLabel(issue.ruleCode)}</span>
              {' · '}
              <span data-allow-dotted>{issue.ruleCode}</span>
            </>
          }
          mono
        />
        {/* Link - in a regular font under the code line, not in the monospaced second line. */}
        <FindingLinks message={issue.message} />
        </>
      ),
    },
    {
      key: 'entity',
      label: t('consistency.entity'),
      sortValue: (issue) => [issue.entityType ?? '', issue.entityId ?? 0],
      render: (issue) => (
        <Text size="xs" data-allow-dotted>
          {issue.entityType ?? '—'}
          {issue.entityId === null ? '' : ` · ${String(issue.entityId)}`}
        </Text>
      ),
    },
    {
      // ⚠ The moment of the finding - with the hour: the nightly check runs once a day,
      // but a manual restart gives several a day.
      key: 'detectedAt',
      label: t('consistency.when'),
      render: (issue) => <Timestamp value={issue.detectedAt} />,
    },

  ];

  return (
    <ListPage
      header={{
        title: t('consistency.title'),
        count: summary.data?.total,
        // The page explanation INSTEAD of the route explanation, not a second line under it (batch-2-a, defect 3).
        description: t('consistency.description'),
        primary: runs
          ? { label: t('consistency.runNow'), onClick: () => setAsking(true), disabled: run.outcome === 'running' }
          : undefined,
      }}
      stats={
        stats === undefined
          ? undefined
          : { label: t('consistency.statsLabel'), items: stats, active: severityFilter, onSelect: setSeverity }
      }
      filters={
        <FilterBar
          /*
           * ⚠ Search is by rule code, on the SERVER (`ruleCode`): the log
           * is paged, and searching the loaded hundred would miss the rest.
           * The explanation is a hint in the empty field.
           */
          filters={[
            {
              id: 'ruleCode',
              label: t('consistency.rule'),
              placeholder: t('consistency.ruleHint'),
              options: ConsistencyRuleCodes.map((code) => ({ value: code, label: ruleLabel(code) })),
            },
          ]}
          clearLabel={t('filters.clear')}
        />
      }
      table={
        <>
          {/* ⛔ `L10`: a queueing failure is visible, with the server's code and text,
              not a toast that disappears. */}
          <ErrorAlert error={run.startError} />
          <RunStatus run={run} />
          {/* Snapshot - as of which moment (human decision 12.11). No successful run in the records - no row. */}
          {checkedAt !== null && (
            <Text size="xs" c="dimmed" mb="xs" data-last-check>
              {t('consistency.lastCheck')} <Timestamp value={checkedAt} />
            </Text>
          )}
          {checks.length > 0 && (
            <ChecksPerformed
              checks={checks}
              active={appliedRule.length === 0 ? null : appliedRule}
              onSelect={(code) => setParams({ ruleCode: code })}
            />
          )}

          <DataTable<ConsistencyIssue>
            columns={columns}
            rows={shown}
            rowKey={(issue) => String(issue.id)}
            isPending={issues.isPending}
            error={issues.isFetchNextPageError ? null : issues.error}
            onRetry={() => void issues.refetch()}
            // ⛔ Audit 24.11: an empty log said only "no remarks" - not WHAT was checked. With the run summary -
            // "The last check performed N checks - no findings"; without it (no run yet) - as before.
            emptyTitle={
              checks.length > 0
                ? t('consistency.emptyChecked', { count: String(checks.length) })
                : t('consistency.empty')
            }
            emptyHint={t('consistency.emptyHint')}
            filtered={filtered}
            noMatchTitle={t('consistency.noMatch')}
            // N4: ALL three filters that make the list empty are reset (severity, rule code, «unresolved only»), not just
            // severity: the button used to not appear with `?ruleCode=…`, and with severity it left the rest in place.
            onClearFilters={filtered ? () => setParams({ severity: null, ruleCode: null }) : undefined}
            clearFiltersLabel={t('filters.clear')}
            onRowClick={(issue) => setPanel(issuePanelId(issue.id))}
            selectedKey={openIssue === undefined ? undefined : String(openIssue.id)}
          />
        </>
      }
      detail={
        openIssue === undefined
          ? undefined
          : {
              panelId: issuePanelId(openIssue.id),
              title: ruleLabel(openIssue.ruleCode),
              subtitle: `#${String(openIssue.id)}`,
              badge: <StatusBadge kind="severity" state={severityState(openIssue.severity)} />,
              closeLabel: t('common.close'),
              children: (
                <Suspense fallback={<Text size="sm" c="dimmed">{t('common.loading')}</Text>}>
                  <ConsistencyIssueDetail issue={openIssue} />
                </Suspense>
              ),
            }
      }
    >
      {/* Language of the finding text — under the table, only while there are UNtranslated rows (written before the catalog). */}
      {items !== undefined && items.some((issue) => !consistencyFindingText(issue.message).translated) && (
        <Text size="xs" c="dimmed">
          {t('consistency.messageLanguage')}
        </Text>
      )}

      {/* ⚠ Cursor pagination: the log grows with every nightly run,
          and the ceiling of one pass is a thousand findings. */}
      {/* ✎ W-3c: pages are appended by scrolling; the counter in the header is `summary` (the whole log), in the footer — the loaded ones. */}
      {page !== undefined && (
        <InfiniteListFooter
          key={JSON.stringify(listKey)}
          pager={issues}
          shown={page.items.length}
          total={page.totalCount}
        />
      )}

      <Suspense fallback={null}>
        <ReasonModalChunk
          opened={asking}
          title={t('consistency.runNow')}
          label={t('workflow.reason')}
          description={t('consistency.runHint')}
          confirmLabel={t('consistency.runNow')}
          isPending={run.isStarting}
          onConfirm={(reason) => {
            setAsking(false);
            run.start(reason);
          }}
          onClose={() => setAsking(false)}
        />
      </Suspense>
    </ListPage>
  );
}

/**
 * State of the manual run — as the server reports it.
 *
 * ⛔ Four states, and `unknown` is separate: «state could not be read» (lack of
 * `System.ViewHealth` on `GET /jobs/{id}`) is not read as «running».
 * Otherwise the «checking…» row would hang forever over a job whose state is simply
 * not shown.
 */
function RunStatus({ run }: { run: ConsistencyRun }): JSX.Element | null {
  if (run.outcome === null) return null;

  // ⚠ Keys as literals, not composed from a string: the catalog guards look for exactly
  // the `t('…')` call and would not see a composed key.
  const tone = {
    running: { color: 'gray', label: t('consistency.runRunning') },
    succeeded: { color: 'statusSuccess', label: t('consistency.runSucceeded') },
    failed: { color: 'statusError', label: t('consistency.runFailed') },
    unknown: { color: 'statusWarning', label: t('consistency.runUnknown') },
  }[run.outcome];

  return (
    <Group gap="xs" mb="xs" role="status" data-outcome={run.outcome}>
      <Badge size="sm" variant="light" color={tone.color}>
        {tone.label}
      </Badge>
      {/* ⚠ The server answered «check already running» and named the job: we follow it,
          and the person must know that it was not their click that started the run. */}
      {run.joined && (
        <Text size="sm" c="dimmed">
          {t('consistency.runJoined')}
        </Text>
      )}
      {/* ⛔ `X-04`: `failure` is the raw `ex.Message` of the job (in Ukrainian or
          in the DB language), and used to stand here as a visible line next to the localized
          «Check failed». The hook does not return the error code, so the person gets a badge, and
          the raw text only collapsed: the screen is administrative, and it is the
          administrator who expands it when investigating a failure. */}
      {run.failure !== null && run.failure !== '' && (
        <TechnicalDetails label={t('common.technicalDetails')}>{run.failure}</TechnicalDetails>
      )}
    </Group>
  );
}

/**
 * Finding severity via the `ValidationSeverity` dictionary (`StatusBadge` `severity`).
 *
 * ⚠ A bare number (1/2/3) means nothing on screen: the job sets the severity, and
 * the scale lives in its code. An unknown number is `Error`: degrade toward attention.
 */
export function severityState(severity: ConsistencyIssue['severity']): 'Info' | 'Warning' | 'Error' {
  switch (severity) {
    case 1:
      return 'Info';
    case 2:
      return 'Warning';
    default:
      return 'Error';
  }
}
