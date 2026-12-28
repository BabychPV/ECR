import { Suspense, useEffect, type JSX } from 'react';
import { Badge, Button, Group, Stack, Text, Title } from '@mantine/core';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { formatDateOnly, formatNumber, parseDateOnly } from '@/shared/format';
import type { SourceEntityStatus } from '@/api/types';
import { CollectionRunStateBadge } from './CollectionRunStateBadge';
import {
  CollectionRunStates,
  collectionRunsQueryKey,
  listCollectionRuns,
  type CollectionRunFilters,
  type CollectionRunView,
} from './collectionRunsApi';
import { dataSourceName } from './dataSourceName';
import { listDataSources } from './dataSourceApi';
import { DataSourcesQueryKey } from './dataSourcesKey';
import { DataTable } from '@/shared/ui/DataTable';
import { FilterBar, type FilterOption, FilterRow } from '@/shared/ui/FilterBar';
import { Timestamp } from '@/shared/ui/Timestamp';
import { useUrlNumber, useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { DrawerNotLoaded } from '@/shared/ui/drawerNotLoaded';
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

/**
 * Collection run log (FR-5.23) — a section of the `/admin/sources` page.
 *
 * ⛔ NOT a separate route: the right is the same as already opens `/admin/sources`
 * (`Integration.View` OR `Integration.Manage`, `routes.ts:adminSources`,
 * mirrors `ListCollectionRunsHandler`/`ListDataSourcesHandler` on the
 * server), and a new route would introduce a NEW `labelKey` in `routes.ts` that
 * cannot be added to the static list `EndpointCoverageTests.RouteLabelKeys`
 * (`tests/Ecr.Architecture.Tests`, a file outside this task's allowed list).
 * A section on the existing route has no such restriction: the page does NOT add
 * any new `t('nav.…')` call from `routes.ts`.
 *
 * ⚠ The details drawer does NOT use the shared `useDetailPanel()`/`?panel=`
 * directly with its `run.id`: the same address parameter is already taken by
 * `DataSourcesTable` on this same page (the connection code). `panelId`
 * here is `run:<id>`, a prefix: the numeric string `"5"` (a run drawer) and the code
 * of a connection (a string, usually not purely numeric) differ by construction, and
 * the prefix removes even a theoretical match.
 */

/** Size of the entity list in the filter — the same request `SourcesPage` already makes. */
const SourceEntitiesQueryKey = ['sources'] as const;

/** Start of the day `value` in UTC — the `from` boundary (inclusive, like the contract). */
function startOfDayUtc(value: string): string | null {
  const [year, month, day] = value.split('-').map(Number);
  if (year === undefined || month === undefined || day === undefined) return null;

  return new Date(Date.UTC(year, month - 1, day)).toISOString();
}

/** Start of the day AFTER `value` in UTC — the `to` boundary (exclusive, like the contract). */
function startOfNextDayUtc(value: string): string | null {
  const [year, month, day] = value.split('-').map(Number);
  if (year === undefined || month === undefined || day === undefined) return null;

  return new Date(Date.UTC(year, month - 1, day + 1)).toISOString();
}

/**
 * Run duration — seconds with one decimal place.
 *
 * ⚠ `null` — the run is still executing (the same contract as `finishedAt`):
 * a dash here would read as "zero seconds", not "not yet known".
 */
function formatDurationMs(durationMs: number | null): string {
  if (durationMs === null) return '—';

  // ✎ U-7 (audit 2026-11, UX-11/D15-09): the number in the interface language ("12,3" in ru/kz), not `toFixed` with a dot.
  return t('collectionRuns.durationSeconds', {
    value: formatNumber(durationMs / 1000, { minimumFractionDigits: 1, maximumFractionDigits: 1 }),
  });
}

/**
 * `@mantine/dates` — behind `import()`: heavy enough to count against the
 * route budget (`D-132`), and the date filter is opened not by everyone who comes to
 * `/admin/sources` (the same technique as `SnapshotsPage.tsx`).
 */
const DateInput = lazyPart(async () => {
  const module = await import('@/shared/dates/DateInputWithStyles');

  return { default: module.DateInput };
}, InlineNotLoaded);

/**
 * The run drawer — as a separate chunk (`D-132`): it is opened by a click on a log row, and it pulled Mantine
 * `Drawer` and `DetailDrawer` into the route. It loads in advance as soon as the log has rows (see `useEffect` below).
 */
const loadRunDetailDrawer = () => import('./CollectionRunDetailDrawer');
const CollectionRunDetailDrawer = lazyPart(async () => ({
  default: (await loadRunDetailDrawer()).CollectionRunDetailDrawer,
}), DrawerNotLoaded);

/** Prefix of the run drawer's `panelId` — see the comment at the top of the file. */
const RunPanelPrefix = 'run:';

function runPanelId(id: number): string {
  return `${RunPanelPrefix}${id}`;
}

export function CollectionRunsPanel(): JSX.Element {
  const [dataSource] = useUrlNumber('dataSource');
  const [entity] = useUrlNumber('entity');
  const [state] = useUrlState('state');
  const [fromDate, setFromDate] = useUrlState('from');
  const [toDate, setToDate] = useUrlState('to');
  // ⚠ `?panel=` — via `useUrlState`, not `useDetailPanel` from `DetailDrawer`: that pulled the Mantine `Drawer` into
  // the route even though the drawer is lazy. The key is the same — `panel`.
  const [panel, setPanel] = useUrlState('panel');

  const sources = useQuery({ queryKey: DataSourcesQueryKey, queryFn: listDataSources });
  const entities = useQuery({
    queryKey: SourceEntitiesQueryKey,
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });

  const filters: CollectionRunFilters = {
    dataSource,
    entity,
    state,
    from: fromDate === null ? null : startOfDayUtc(fromDate),
    to: toDate === null ? null : startOfNextDayUtc(toDate),
  };

  /*
   * ⚠ `useInfiniteQuery`, not `useQuery` with its own cursor in state: the log
   * is READ ON by the "show more" button, not paged through — a row
   * the person just saw must not vanish from under their eyes (the same argument
   * as in `DeliveriesPanel.tsx`). A filter change changes the KEY (the cursor is not
   * in it — `collectionRunsQueryKey`), i.e. starts a new independent set
   * of pages instead of reading on the old one.
   */
  const runs = useInfiniteQuery({
    queryKey: collectionRunsQueryKey(filters),
    queryFn: ({ pageParam }: { pageParam: string | null }) => listCollectionRuns(filters, pageParam),
    initialPageParam: null as string | null,
    // ⚠ `last?.nextCursor ?? null`, not a bare `last.nextCursor`: tests of other
    // consumers of `/admin/sources` (for example `DataSourcesTable.test.tsx`)
    // that know nothing about this endpoint mock fetch with a single fallback
    // `json(null)` for any address outside their interest — the page must not
    // crash entirely because of a `null` response to a request that test does not
    // check.
    getNextPageParam: (last) => last?.nextCursor ?? null,
  });

  const rows: readonly CollectionRunView[] = (runs.data?.pages ?? []).flatMap((page) => page?.items ?? []);

  // The run drawer chunk — in advance, as soon as there are rows: the first click opens it without waiting for the network.
  const hasRows = rows.length > 0;
  useEffect(() => {
    if (hasRows) preloadPart(loadRunDetailDrawer);
  }, [hasRows]);

  /*
   * ⚠ The variant label is the NAME WITH THE CODE in one text node, not the
   * name alone. The reason is not cosmetic: this page already shows the same name
   * as a separate element in the connection list (`DataSourcesTable`), and the Mantine
   * `Combobox` (`FilterBar` does not let us control its `keepMounted`) keeps
   * the variants in the DOM always, only visually hidden. Without the code in the label
   * `getByText('Main PI server')` in tests that mount the whole page
   * (`DataSourcesTable.test.tsx`) would find TWO nodes — the visible list row
   * and the hidden variant of this filter — and fail with
   * `Found multiple elements`. The code makes the text node unique and as a
   * side effect distinguishes sources with the same name.
   */
  const dataSourceOptions: readonly FilterOption[] = (sources.data ?? [])
    .map((source) => ({ value: String(source.id), label: `${dataSourceName(source)} (${source.code})` }));

  const entityOptions: readonly FilterOption[] = (entities.data ?? [])
    // ⚠ Narrowed by the chosen connection — when there is one: an entity without a connection does not
    // exist, and the full list would confuse with a choice the state filter cannot give.
    .filter((candidate) => dataSource === null || candidate.dataSourceId === dataSource)
    .map((candidate) => ({
      value: String(candidate.id),
      label: `${candidate.displayName ?? candidate.code} (${candidate.code})`,
    }));

  const stateOptions: readonly FilterOption[] = CollectionRunStates.map((value) => ({
    value,
    label: stateFilterLabel(value),
  }));

  const openId = panel?.startsWith(RunPanelPrefix) === true ? Number(panel.slice(RunPanelPrefix.length)) : null;

  // ⚠ The drawer opens only for a run that actually exists in the visible
  // log page (the same technique as `DataSourcesTable.tsx`): a stale
  // `?panel=` does not give an empty drawer with a bare number instead of a heading.
  const openRun = openId === null ? undefined : rows.find((run) => run.id === openId);

  return (
    <Stack gap="sm" data-collection-runs-panel="">
      <Title order={2} size="h4">
        {t('collectionRuns.title')}
      </Title>

      <FilterBar
        filters={[
          { id: 'dataSource', label: t('collectionRuns.filterDataSource'), options: dataSourceOptions },
          { id: 'entity', label: t('collectionRuns.filterEntity'), options: entityOptions },
          { id: 'state', label: t('collectionRuns.filterState'), options: stateOptions },
        ]}
        right={
          <Suspense fallback={null}>
            <FilterRow size="sm">
              <DateInput
                size="sm"
                miw={160}
                label={t('collectionRuns.filterFrom')}
                clearable
                value={parseDateOnly(fromDate)}
                onChange={(next) => setFromDate(formatDateOnly(next))}
              />
              <DateInput
                size="sm"
                miw={160}
                label={t('collectionRuns.filterTo')}
                clearable
                value={parseDateOnly(toDate)}
                onChange={(next) => setToDate(formatDateOnly(next))}
              />
            </FilterRow>
          </Suspense>
        }
      />

      <DataTable<CollectionRunView>
        columns={[
          {
            key: 'entity',
            label: t('collectionRuns.entity'),
            minWidth: 200,
            sortValue: (run) => run.sourceEntityName ?? run.sourceEntityCode,
            render: (run) => (
              <Stack gap="xs">
                <Text size="sm">{run.sourceEntityName ?? run.sourceEntityCode}</Text>
                <Text size="xs" c="dimmed" ff="monospace">
                  {run.dataSourceCode}
                </Text>
              </Stack>
            ),
          },
          {
            key: 'status',
            label: t('collectionRuns.state'),
            render: (run) => (
              <Stack gap="xs">
                <CollectionRunStateBadge state={run.status} />
                {run.hasError && (
                  <Text size="xs" c="statusError">
                    {t('collectionRuns.hasError')}
                  </Text>
                )}
              </Stack>
            ),
          },
          {
            key: 'startedAt',
            label: t('collectionRuns.range'),
            render: (run) => (
              <Stack gap="xs">
                <Timestamp value={run.startedAt} />
                <Text size="xs" c="dimmed">
                  <Timestamp value={run.rangeFrom} dateOnly /> – <Timestamp value={run.rangeTo} dateOnly />
                </Text>
                {run.isCatchUp && (
                  <Badge size="xs" variant="outline" color="gray" miw="fit-content">
                    {t('collectionRuns.catchUp')}
                  </Badge>
                )}
              </Stack>
            ),
          },
          {
            key: 'durationMs',
            label: t('collectionRuns.duration'),
            sortable: false,
            render: (run) => formatDurationMs(run.durationMs),
          },
          {
            key: 'pointsRetrieved',
            label: t('collectionRuns.points'),
            num: true,
          },
          {
            key: 'triggeredByUserId',
            label: t('collectionRuns.triggeredBy'),
            render: (run) =>
              run.triggeredByUserId === null ? (
                <Text c="dimmed">{t('collectionRuns.system')}</Text>
              ) : (
                <Text ff="monospace">{run.triggeredByUserId}</Text>
              ),
          },
        ]}
        rows={rows}
        rowKey={(run) => String(run.id)}
        isPending={runs.isPending}
        error={runs.error}
        onRetry={() => void runs.refetch()}
        emptyTitle={t('collectionRuns.empty')}
        emptyHint={t('collectionRuns.emptyHint')}
        onRowClick={(run) => setPanel(runPanelId(run.id))}
        selectedKey={openId === null ? undefined : runPanelId(openId)}
      />

      {/* ⚠ The button lives exactly as long as the server gives a cursor — a button that
          reads nothing more promises rows that do not exist. */}
      {runs.hasNextPage && (
        <Group justify="center">
          <Button
            variant="default"
            loading={runs.isFetchingNextPage}
            onClick={() => void runs.fetchNextPage()}
            data-collection-runs-more=""
          >
            {t('collectionRuns.more')}
          </Button>
        </Group>
      )}

      {openRun !== undefined && (
        <Suspense fallback={null}>
          <CollectionRunDetailDrawer run={openRun} panelId={runPanelId(openRun.id)} />
        </Suspense>
      )}
    </Stack>
  );
}

/**
 * Label of a state filter variant — literal `t(...)`, as in
 * `CollectionRunStateBadge.stateLabel` (the same `EndpointCoverageTests` guard,
 * the same reason: a key from a variable would require an entry in `DynamicKeySites`).
 */
function stateFilterLabel(state: (typeof CollectionRunStates)[number]): string {
  switch (state) {
    case 'Running':
      return t('collectionRuns.stateRunning');
    case 'Succeeded':
      return t('collectionRuns.stateSucceeded');
    case 'Degraded':
      return t('collectionRuns.stateDegraded');
    case 'Failed':
      return t('collectionRuns.stateFailed');
    default:
      return state;
  }
}
