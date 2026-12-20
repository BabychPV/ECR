import { type CSSProperties, type JSX, type ReactNode } from 'react';
import { ActionIcon, Alert, Anchor, Button, Checkbox, Group, SegmentedControl, SimpleGrid, Stack, Table, Text, Title } from '@mantine/core';
import { Link } from 'react-router-dom';
import { jobAuthor, jobDocumentName } from '@/features/jobs/JobFacts';
import { formatDate, formatDateTime } from '@/shared/format';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import {
  WaitAlertMs,
  anchorOf,
  anchorParam,
  changePercent,
  durationText,
  findingsOf,
  groupByOf,
  groupName,
  heatRows,
  journalSearchOf,
  kindLabel,
  periodKindOf,
  periodLabel,
  periodWindow,
  shiftAnchor,
  signedPercent,
  type Finding,
  type GroupBy,
  type JobStatistics,
  type JobStatisticsGroup,
  type JobStatisticsSlowRun,
  type PeriodKind,
  type PeriodWindow,
} from './jobStatisticsModel';
import { useJobStatistics } from './useJobStatistics';
import './jobStatistics.css';

/** Change of p95 from which a group's trend is colored: worse — red, better — green; in between — neutral. */
const TrendWorsePercent = 25;
const TrendBetterPercent = -10;

/**
 * "Statistics" tab of the jobs screen: background job performance for a day, week or month.
 *
 * Read top to bottom as four answers: what got worse (conclusions), by how much (indicators compared with the
 * previous period), when (a "day × hour" map with the hours when jobs waited in the queue) and through whom (a table
 * of groups by type, project, document or author, and a list of the longest runs).
 *
 * ⚠ Period, grouping and "mine only" are in the address (`?period=`, `?at=`, `?group=`, `?mine=`): a link to "the week when
 * everything was slow" can be sent to a colleague, and "Back" returns the whole view.
 *
 * ⚠ The source is the history of COMPLETED runs, not the journal: a job that is still running will appear here after it finishes.
 *
 * @param now The current moment; a parameter so the test does not depend on the clock.
 */
export default function JobStatisticsPanel({ now = new Date() }: { readonly now?: Date | undefined }): JSX.Element {
  const setParams = useUrlParamsSetter();
  const [periodParam] = useUrlState('period');
  const [atParam] = useUrlState('at');
  const [groupParam] = useUrlState('group');
  const [mine, setMine] = useUrlState('mine');

  const period = periodKindOf(periodParam);
  const groupBy = groupByOf(groupParam);
  const mineOnly = mine === '1';
  const anchor = anchorOf(atParam, now);
  const window = periodWindow(period, anchor);
  const label = periodLabel(period, window);

  const stats = useJobStatistics(window, groupBy, mineOnly);

  const isCurrent = window.from <= now && now < window.to;
  const go = (steps: number): void => {
    const next = shiftAnchor(period, anchor, steps);
    const current = periodWindow(period, now);

    // The current period — without `?at=`: the "this week" link stays true next week too.
    setParams({ at: next.getTime() === current.from.getTime() ? null : anchorParam(next) });
  };

  return (
    <Stack gap="md" data-job-stats="">
      <Group gap="sm" wrap="wrap">
        <SegmentedControl
          size="xs"
          aria-label={t('jobStats.periodLabel')}
          value={period}
          onChange={(value) => setParams({ period: value === 'week' ? null : value, at: null })}
          data={[
            { value: 'day', label: t('jobStats.periodDay') },
            { value: 'week', label: t('jobStats.periodWeek') },
            { value: 'month', label: t('jobStats.periodMonth') },
          ]}
          data-job-stats-period=""
        />
        <Group gap="xs" wrap="nowrap">
          <ActionIcon variant="default" aria-label={t('period.previous')} onClick={() => go(-1)} data-job-stats-prev="">
            <span aria-hidden="true">‹</span>
          </ActionIcon>
          <Text size="sm" fw={500} aria-live="polite" data-job-stats-range="">
            {label}
          </Text>
          {/* A future period is empty by definition — there is no button to it. */}
          <ActionIcon variant="default" aria-label={t('period.next')} disabled={isCurrent || window.to > now} onClick={() => go(1)} data-job-stats-next="">
            <span aria-hidden="true">›</span>
          </ActionIcon>
          {!isCurrent && (
            <Button variant="default" size="xs" onClick={() => setParams({ at: null })} data-job-stats-current="">
              {t('jobStats.current')}
            </Button>
          )}
        </Group>
        <Checkbox
          ml="auto"
          label={t('jobs.mineOnly')}
          checked={mineOnly}
          onChange={(event) => setMine(event.currentTarget.checked ? '1' : null)}
          data-job-stats-mine=""
        />
      </Group>

      <AsyncBoundary<JobStatistics>
        isPending={stats.isPending}
        error={stats.error}
        data={stats.data}
        isEmpty={(data) => data.totals.runs === 0 && data.previous.runs === 0}
        emptyTitle={t('jobStats.emptyTitle')}
        emptyHint={t('jobStats.emptyHint')}
        skeleton="table"
        onRetry={() => void stats.refetch()}
      >
        {(data) => <Loaded stats={data} period={period} window={window} groupBy={groupBy} onGroupBy={(next) => setParams({ group: next === 'type' ? null : next })} />}
      </AsyncBoundary>
    </Stack>
  );
}

function Loaded({
  stats,
  period,
  window,
  groupBy,
  onGroupBy,
}: {
  readonly stats: JobStatistics;
  readonly period: PeriodKind;
  readonly window: PeriodWindow;
  readonly groupBy: GroupBy;
  readonly onGroupBy: (next: GroupBy) => void;
}): JSX.Element {
  const findings = findingsOf(stats);
  // The response of the previous request (`keepPreviousData`) could have a different grouping: row names are by WHAT arrived.
  const shownGroupBy = groupByOf(stats.groupBy);

  return (
    <Stack gap="lg">
      {stats.truncated && (
        <Alert color="statusWarning" data-job-stats-truncated="">
          {t('jobStats.truncated')}
        </Alert>
      )}

      {findings.length > 0 && (
        <Alert color="statusWarning" title={t('jobStats.findingsTitle')} data-job-stats-findings="">
          <ul className="ecr-jobstats-findings">
            {findings.map((finding) => (
              <li key={finding.kind} data-job-stats-finding={finding.kind}>
                <Text size="sm">{findingText(finding, shownGroupBy)}</Text>
              </li>
            ))}
          </ul>
        </Alert>
      )}

      <Tiles stats={stats} />

      <section aria-labelledby="job-stats-heat-title">
        <Title order={2} size="h5" id="job-stats-heat-title">
          {t('jobStats.heatTitle')}
        </Title>
        <Text size="xs" c="var(--ecr-muted)" mb="xs">
          {t('jobStats.heatHint')}
        </Text>
        <Heat stats={stats} period={period} window={window} />
      </section>

      <section aria-labelledby="job-stats-groups-title">
        <Group justify="space-between" mb="xs" wrap="wrap">
          <Title order={2} size="h5" id="job-stats-groups-title">
            {t('jobStats.groupsTitle')}
          </Title>
          <SegmentedControl
            size="xs"
            aria-label={t('jobStats.groupByLabel')}
            value={groupBy}
            onChange={(value) => onGroupBy(groupByOf(value))}
            data={[
              { value: 'type', label: t('jobStats.groupType') },
              { value: 'project', label: t('jobStats.groupProject') },
              { value: 'document', label: t('jobStats.groupDocument') },
              { value: 'author', label: t('jobStats.groupAuthor') },
            ]}
            data-job-stats-group=""
          />
        </Group>
        <Groups stats={stats} groupBy={shownGroupBy} />
        {stats.groupCount > stats.groups.length && (
          <Text size="xs" c="var(--ecr-muted)" mt="xs" data-job-stats-more="">
            {t('jobStats.groupsMore', { shown: stats.groups.length, total: stats.groupCount })}
          </Text>
        )}
      </section>

      {stats.slowest.length > 0 && (
        <section aria-labelledby="job-stats-slowest-title">
          <Title order={2} size="h5" id="job-stats-slowest-title" mb="xs">
            {t('jobStats.slowestTitle')}
          </Title>
          <Slowest runs={stats.slowest} />
        </section>
      )}
    </Stack>
  );
}

function findingText(finding: Finding, groupBy: GroupBy): string {
  switch (finding.kind) {
    case 'slower':
      return t('jobStats.findingSlower', {
        name: groupName(finding.group, groupBy).primary,
        now: durationText(finding.group.p95Ms),
        before: durationText(finding.group.previousP95Ms ?? 0),
        ratio: finding.ratio.toFixed(1),
      });
    case 'waited':
      return t('jobStats.findingWaited', {
        wait: durationText(finding.hour.maxWaitMs),
        when: formatDateTime(finding.hour.start, { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }),
        hours: finding.hours,
      });
    case 'failedTime':
      return t('jobStats.findingFailedTime', { time: durationText(finding.failedMs), count: finding.failed });
  }
}

function Tile({ id, label, value, hint, tone }: { readonly id: string; readonly label: string; readonly value: ReactNode; readonly hint: string | null; readonly tone?: 'worse' | undefined }): JSX.Element {
  return (
    <div className="ecr-jobstats-tile" data-job-stats-tile={id}>
      <Text size="xs" c="var(--ecr-muted)">
        {label}
      </Text>
      <Text size="xl" fw={500}>
        {value}
      </Text>
      {hint !== null && (
        <Text size="xs" c={tone === 'worse' ? 'statusError' : 'var(--ecr-muted)'} data-job-stats-tile-hint="">
          {hint}
        </Text>
      )}
    </div>
  );
}

function Tiles({ stats }: { readonly stats: JobStatistics }): JSX.Element {
  const { totals, previous } = stats;
  const versus = (now: number, before: number | null | undefined): string | null => {
    const change = changePercent(now, before);

    return change === null ? null : t('jobStats.versusPrevious', { change: signedPercent(change) });
  };
  const p95Change = changePercent(totals.p95Ms ?? 0, previous.p95Ms);

  return (
    <SimpleGrid cols={{ base: 2, md: 4 }} spacing="sm" role="group" aria-label={t('jobStats.tilesLabel')}>
      <Tile
        id="runs"
        label={t('jobStats.tileRuns')}
        value={totals.runs}
        hint={
          totals.failed > 0
            ? t('jobStats.tileRunsFailed', { failed: totals.failed, change: versus(totals.runs, previous.runs) ?? '—' })
            : versus(totals.runs, previous.runs)
        }
        tone={totals.failed > 0 ? 'worse' : undefined}
      />
      <Tile id="total" label={t('jobStats.tileTotal')} value={durationText(totals.totalMs)} hint={versus(totals.totalMs, previous.totalMs)} />
      <Tile
        id="duration"
        label={t('jobStats.tileDuration')}
        value={totals.medianMs === null || totals.p95Ms === null ? '—' : `${durationText(totals.medianMs)} · ${durationText(totals.p95Ms)}`}
        hint={p95Change === null ? null : t('jobStats.tileDurationChange', { change: signedPercent(p95Change) })}
        tone={p95Change !== null && p95Change >= TrendWorsePercent ? 'worse' : undefined}
      />
      <Tile
        id="wait"
        label={t('jobStats.tileWait')}
        value={totals.avgWaitMs === null ? '—' : durationText(totals.avgWaitMs)}
        hint={previous.avgWaitMs === null ? null : t('jobStats.wasBefore', { value: durationText(previous.avgWaitMs) })}
        tone={totals.avgWaitMs !== null && totals.avgWaitMs >= WaitAlertMs ? 'worse' : undefined}
      />
    </SimpleGrid>
  );
}

function Heat({ stats, period, window }: { readonly stats: JobStatistics; readonly period: PeriodKind; readonly window: PeriodWindow }): JSX.Element {
  const rows = heatRows(stats.hours, window);
  const dayLabel = (day: Date): string =>
    period === 'month' ? formatDate(day, { day: 'numeric', month: 'short' }) : formatDate(day, { weekday: 'short', day: 'numeric' });

  return (
    // The grid is a picture for the eye; for a screen reader — one summary, and the exact numbers of every hour are in the cell's `title`.
    <div className="ecr-jobstats-heat" role="img" aria-label={heatSummary(stats)} data-job-stats-heat="">
      <span />
      {Array.from({ length: 24 }, (_, hour) => (
        <span key={hour} className="ecr-jobstats-heat-hour" aria-hidden="true">
          {hour % 3 === 0 ? String(hour) : ''}
        </span>
      ))}
      {rows.map((row) => (
        <HeatRowCells key={row.day.getTime()} label={dayLabel(row.day)} row={row} />
      ))}
    </div>
  );
}

function HeatRowCells({ label, row }: { readonly label: string; readonly row: ReturnType<typeof heatRows>[number] }): JSX.Element {
  return (
    <>
      <span className="ecr-jobstats-heat-day" aria-hidden="true">
        {label}
      </span>
      {row.cells.map((cell) => {
        const when = `${label}, ${String(cell.hour).padStart(2, '0')}:00`;
        const title =
          cell.busyMs === 0 && cell.runs === 0
            ? when
            : cell.maxWaitMs >= WaitAlertMs
              ? t('jobStats.heatCellWaited', { when, busy: durationText(cell.busyMs), runs: cell.runs, wait: durationText(cell.maxWaitMs) })
              : t('jobStats.heatCell', { when, busy: durationText(cell.busyMs), runs: cell.runs });

        return (
          <span
            key={cell.hour}
            className="ecr-jobstats-heat-cell"
            title={title}
            style={{ '--heat': cell.level.toFixed(3) } as CSSProperties}
            data-waited={cell.maxWaitMs >= WaitAlertMs ? '' : undefined}
            data-heat-hour={cell.hour}
          />
        );
      })}
    </>
  );
}

function heatSummary(stats: JobStatistics): string {
  const peak = stats.hours.reduce<JobStatistics['hours'][number] | null>((top, hour) => (top === null || hour.busyMs > top.busyMs ? hour : top), null);

  return peak === null
    ? t('jobStats.heatSummaryEmpty')
    : t('jobStats.heatSummary', {
        when: formatDateTime(peak.start, { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }),
        busy: durationText(peak.busyMs),
      });
}

function Groups({ stats, groupBy }: { readonly stats: JobStatistics; readonly groupBy: GroupBy }): JSX.Element {
  const total = stats.totals.totalMs;
  const trendOf = (group: JobStatisticsGroup): number | null => changePercent(group.p95Ms, group.previousP95Ms);

  const columns: readonly DataTableColumn<JobStatisticsGroup>[] = [
    {
      key: 'name',
      label: groupColumnLabel(groupBy),
      minWidth: 200,
      sortValue: (group) => groupName(group, groupBy).primary,
      render: (group) => {
        const name = groupName(group, groupBy);
        const search = journalSearchOf(group, groupBy);

        return (
          <TwoLine
            primary={
              search === null ? (
                name.primary
              ) : (
                // The row leads to the job journal of this group: "who is this" in one click, and from the keyboard too.
                <Anchor component={Link} to={{ search }} size="sm" fw={500} data-job-stats-open={group.key}>
                  {name.primary}
                </Anchor>
              )
            }
            secondary={name.secondary ?? undefined}
          />
        );
      },
    },
    {
      key: 'runs',
      label: t('jobStats.colRuns'),
      num: true,
      sortValue: (group) => group.runs,
      // Failures — the second line of the same cell: a separate column does not fit into the limit of seven (`KIT.md` §1.7).
      render: (group) => (
        <div>
          {String(group.runs)}
          {group.failed > 0 && (
            <Text size="xs" c="statusError" data-job-stats-failed={group.key}>
              {t('jobStats.failedCount', { failed: group.failed })}
            </Text>
          )}
        </div>
      ),
    },
    {
      key: 'total',
      label: t('jobStats.colTotal'),
      num: true,
      minWidth: 140,
      sortValue: (group) => group.totalMs,
      render: (group) => {
        const share = total <= 0 ? 0 : Math.round((group.totalMs / total) * 100);

        return (
          <div>
            {t('jobStats.totalWithShare', { time: durationText(group.totalMs), share })}
            <div className="ecr-jobstats-bar" style={{ width: `${String(Math.max(2, share))}%` }} aria-hidden="true" />
          </div>
        );
      },
    },
    { key: 'median', label: t('jobStats.colMedian'), title: t('jobStats.colMedianTitle'), num: true, sortValue: (group) => group.medianMs, render: (group) => durationText(group.medianMs) },
    { key: 'p95', label: t('jobStats.colP95'), title: t('jobStats.colP95Title'), num: true, sortValue: (group) => group.p95Ms, render: (group) => durationText(group.p95Ms) },
    { key: 'max', label: t('jobStats.colLongest'), num: true, sortValue: (group) => group.maxMs, render: (group) => durationText(group.maxMs) },
    {
      key: 'trend',
      label: t('jobStats.colTrend'),
      title: t('jobStats.colTrendTitle'),
      num: true,
      // Groups without a previous period — at the end in either direction would be impossible; we place them as "unchanged".
      sortValue: (group) => trendOf(group) ?? 0,
      render: (group) => {
        const trend = trendOf(group);

        if (trend === null) {
          return (
            <Text size="sm" c="var(--ecr-muted)">
              {group.previousRuns === 0 ? t('jobStats.trendNew') : '—'}
            </Text>
          );
        }

        return (
          <Text size="sm" c={trend >= TrendWorsePercent ? 'statusError' : trend <= TrendBetterPercent ? 'statusSuccess' : 'var(--ecr-muted)'} data-job-stats-trend={group.key}>
            {signedPercent(trend)}
          </Text>
        );
      },
    },
  ];

  return (
    <DataTable<JobStatisticsGroup>
      columns={columns}
      rows={stats.groups}
      rowKey={(group) => group.key}
      urlSortParam="gsort"
      emptyTitle={t('jobStats.groupsEmpty')}
    />
  );
}

function groupColumnLabel(groupBy: GroupBy): string {
  switch (groupBy) {
    case 'type':
      return t('jobStats.groupType');
    case 'project':
      return t('jobStats.groupProject');
    case 'document':
      return t('jobStats.groupDocument');
    case 'author':
      return t('jobStats.groupAuthor');
  }
}

function Slowest({ runs }: { readonly runs: readonly JobStatisticsSlowRun[] }): JSX.Element {
  return (
    <Table.ScrollContainer minWidth={640}>
      <Table data-job-stats-slowest="">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('jobStats.colJob')}</Table.Th>
            <Table.Th>{t('jobStats.colTarget')}</Table.Th>
            <Table.Th>{t('jobs.recentStarted')}</Table.Th>
            <Table.Th ta="right">{t('jobStats.colDuration')}</Table.Th>
            <Table.Th ta="right" title={t('jobStats.colVsTypicalTitle')}>
              {t('jobStats.colVsTypical')}
            </Table.Th>
            <Table.Th>{t('jobs.recentState')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {runs.map((run) => {
            const target = [run.projectCode ?? '', jobDocumentName(run) ?? '', jobAuthor(run.createdByDisplayName)].filter((part) => part !== '').join(' · ');
            const ratio = run.typicalMs > 0 ? run.durationMs / run.typicalMs : null;

            return (
              <Table.Tr key={`${run.jobId}@${run.startedAt}`}>
                <Table.Td>
                  {/* The journal job may have already disappeared or been overwritten by the next run: the drawer will say so itself. */}
                  <Anchor component={Link} to={{ search: `?panel=${encodeURIComponent(run.jobId)}` }} size="sm" fw={500} data-job-stats-run={run.jobId}>
                    {kindLabel(run.jobCode, run.kind)}
                  </Anchor>
                </Table.Td>
                <Table.Td>{target}</Table.Td>
                <Table.Td>
                  <Timestamp value={run.startedAt} />
                </Table.Td>
                <Table.Td ta="right">{durationText(run.durationMs)}</Table.Td>
                <Table.Td ta="right">{ratio === null || ratio < 1.5 ? '—' : t('jobStats.timesTypical', { ratio: ratio >= 10 ? Math.round(ratio) : ratio.toFixed(1) })}</Table.Td>
                <Table.Td>
                  <StatusBadge kind="job" state={run.state} />
                </Table.Td>
              </Table.Tr>
            );
          })}
        </Table.Tbody>
      </Table>
    </Table.ScrollContainer>
  );
}
