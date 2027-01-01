import { Suspense, useEffect, type JSX, type MouseEvent } from 'react';
import { Button, Select, UnstyledButton, VisuallyHidden } from '@mantine/core';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { formatDate, formatDateOnly, formatDateTime, formatNumber, parseDateOnly } from '@/shared/format';
import type { SourceEntityStatus } from '@/api/types';
import { CollectionRunStateBadge, runStateLabel } from './CollectionRunStateBadge';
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
import { SourceEntitiesQueryKey } from './sourceEntityApi';
import { RunPanelPrefix } from './sourcesPage/place';
import { Everything, type ReadScope } from './sourcesPage/scope';
import { DataTable } from '@/shared/ui/DataTable';
import { FilterRow } from '@/shared/ui/FilterBar';
import { useUrlNumber, useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { DrawerNotLoaded } from '@/shared/ui/drawerNotLoaded';
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

/**
 * "Read history" (the collection run log, FR-5.23) - a tab of the Sources page for everything, for one connection and for one item (F294).
 *
 * ⛔ NOT a route of its own: the right is the one that opens `/admin/sources` (`Integration.View` OR `Integration.Manage`).
 *
 * ⛔ F294: the filter by item writes `?item=`, not `?entity=`: that one is the address of the item's page, so choosing an item in the filter
 * threw the person out of the list.
 *
 * ⚠ The drawer's `?panel=run:<id>` shares the parameter with the code of a connection; inside a connection the code moves to `?connection=`
 * for as long as the run is open (`connectionOf`).
 */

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

function runPanelId(id: number): string {
  return `${RunPanelPrefix}${id}`;
}

export function CollectionRunsPanel({ scope = Everything }: { readonly scope?: ReadScope }): JSX.Element {
  const [dataSourceParam, setDataSource] = useUrlNumber('dataSource');
  const [itemParam, setItem] = useUrlNumber('item');
  const [state, setState] = useUrlState('state');
  const [fromDate, setFromDate] = useUrlState('from');
  const [toDate, setToDate] = useUrlState('to');
  // ⚠ `?panel=` — via `useUrlState`, not `useDetailPanel` from `DetailDrawer`: that pulled the Mantine `Drawer` into
  // the route even though the drawer is lazy. The key is the same — `panel`.
  const [panel] = useUrlState('panel');
  const setParams = useUrlParamsSetter();

  // On an item only its own reads; on a connection only its own, narrowed by an item.
  const dataSource = scope.entityId !== null ? null : (scope.connection?.id ?? dataSourceParam);
  const entity = scope.entityId ?? itemParam;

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
  const filtered = state !== null || fromDate !== null || toDate !== null || (scope.entityId === null && itemParam !== null) || (scope.connection === null && dataSourceParam !== null);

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
    // ⚠ `last?.nextCursor ?? null`: tests of other consumers of the page answer `null` to addresses they do not check.
    getNextPageParam: (last) => last?.nextCursor ?? null,
  });

  const rows: readonly CollectionRunView[] = (runs.data?.pages ?? []).flatMap((page) => page?.items ?? []);

  // The run drawer chunk — in advance, as soon as there are rows: the first click opens it without waiting for the network.
  const hasRows = rows.length > 0;
  useEffect(() => {
    if (hasRows) preloadPart(loadRunDetailDrawer);
  }, [hasRows]);

  const connectionNames = new Map((sources.data ?? []).map((source) => [source.code, dataSourceName(source)]));
  // ⚠ The name WITH THE CODE: two sources can have one name, and the name alone already stands in the list on the left.
  const dataSourceOptions = (sources.data ?? []).map((source) => ({
    value: String(source.id),
    label: `${dataSourceName(source)} (${source.code})`,
  }));
  const entityOptions = (entities.data ?? [])
    // ⚠ Narrowed by the chosen connection: an item of another one would give an empty list.
    .filter((candidate) => dataSource === null || candidate.dataSourceId === dataSource)
    .map((candidate) => ({
      value: String(candidate.id),
      label: `${candidate.displayName ?? candidate.code} (${candidate.code})`,
    }));
  // F359: the log knows only collection runs; events, registries and streams are read past it.
  const elsewhere = (entities.data ?? [])
    .filter((candidate) => (entity !== null ? candidate.id === entity : dataSource === null || candidate.dataSourceId === dataSource))
    .reduce<{ readonly at: string; readonly failed: boolean } | null>(
      (last, { readElsewhereAt: at, readElsewhereFailed: failed }) => (at != null && (last === null || at > last.at) ? { at, failed: failed === true } : last),
      null,
    );
  const stateOptions = CollectionRunStates.map((value) => ({ value, label: stateFilterLabel(value) }));

  const openId = panel?.startsWith(RunPanelPrefix) === true ? Number(panel.slice(RunPanelPrefix.length)) : null;

  // ⚠ The drawer opens only for a run that is in the shown part of the log: a stale `?panel=` gives no empty drawer.
  const openRun = openId === null ? undefined : rows.find((run) => run.id === openId);
  const open = (run: CollectionRunView): void =>
    setParams({
      panel: runPanelId(run.id),
      connection: scope.entityId === null ? (scope.connection?.code ?? null) : null,
      // Without it the closed drawer would leave the address of another tab.
      tab: 'runs',
    });

  const clearProps = { clearable: true, clearButtonProps: { 'aria-label': t('filters.clear') } } as const;

  return (
    <div data-collection-runs-panel="">
      <FilterRow mb="xs">
        {scope.connection === null && (
          <Select
            size="xs"
            miw={200}
            aria-label={t('collectionRuns.filterDataSource')}
            placeholder={t('sources.page.all')}
            data={dataSourceOptions}
            value={dataSourceParam === null ? null : String(dataSourceParam)}
            // The chosen item may belong to another connection.
            onChange={(value) => (value === null ? setDataSource(null) : setParams({ dataSource: value, item: null }))}
            searchable
            {...clearProps}
            data-runs-filter="dataSource"
          />
        )}
        {scope.entityId === null && (
          <Select
            size="xs"
            miw={220}
            aria-label={t('sources.page.whatWasRead')}
            placeholder={t('sources.page.everythingRead')}
            data={entityOptions}
            value={itemParam === null ? null : String(itemParam)}
            onChange={(value) => setItem(value === null ? null : Number(value))}
            searchable
            {...clearProps}
            data-runs-filter="item"
          />
        )}
        <Select
          size="xs"
          miw={170}
          aria-label={t('collectionRuns.filterState')}
          placeholder={t('sources.page.allStates')}
          data={stateOptions}
          value={state}
          onChange={setState}
          {...clearProps}
          data-runs-filter="state"
        />
        <Suspense fallback={null}>
          <DateInput
            size="xs"
            w={140}
            aria-label={t('collectionRuns.filterFrom')}
            placeholder={t('collectionRuns.filterFrom')}
            clearable
            value={parseDateOnly(fromDate)}
            onChange={(next) => setFromDate(formatDateOnly(next))}
          />
          <DateInput
            size="xs"
            w={140}
            aria-label={t('collectionRuns.filterTo')}
            placeholder={t('collectionRuns.filterTo')}
            clearable
            value={parseDateOnly(toDate)}
            onChange={(next) => setToDate(formatDateOnly(next))}
          />
        </Suspense>
      </FilterRow>

      <DataTable<CollectionRunView>
        columns={[
          ...(scope.entityId !== null
            ? []
            : [
                {
                  key: 'entity',
                  label: t('sources.page.whatWasRead'),
                  minWidth: 180,
                  sortValue: (run: CollectionRunView) => run.sourceEntityName ?? run.sourceEntityCode,
                  render: (run: CollectionRunView) => (
                    <>
                      <span className="ecr-src-wrap">{run.sourceEntityName ?? run.sourceEntityCode}</span>
                      <span className="ecr-src-two">{connectionNames.get(run.dataSourceCode) ?? run.dataSourceCode}</span>
                    </>
                  ),
                },
              ]),
          {
            key: 'status',
            label: t('collectionRuns.state'),
            render: (run) => (
              // ⛔ A button, not only a click on the row: a table row cannot be reached from the keyboard.
              <UnstyledButton
                onClick={(event: MouseEvent) => {
                  event.stopPropagation();
                  open(run);
                }}
                aria-label={`${runStateLabel(run.status)}: ${t('sources.page.openRead')}`}
                data-run-open={run.id}
              >
                <CollectionRunStateBadge state={run.status} />
              </UnstyledButton>
            ),
          },
          {
            key: 'startedAt',
            label: t('sources.page.started'),
            render: (run) => (
              <>
                <span className="ecr-src-nowrap">
                  <ShortTime value={run.startedAt} time={isThisYear(run.startedAt)} />
                </span>
                <span className="ecr-src-two" title={t('collectionRuns.duration')}>
                  {isThisYear(run.startedAt) ? '' : `${formatDate(run.startedAt, { hour: '2-digit', minute: '2-digit' })} · `}
                  <VisuallyHidden>{t('collectionRuns.duration')}: </VisuallyHidden>
                  {formatDurationMs(run.durationMs)}
                </span>
              </>
            ),
          },
          {
            key: 'rangeFrom',
            label: t('collectionRuns.range'),
            render: (run) => (
              <>
                {/* A date of another year has its year: two such dates in one line take the place of the last column at 1366. */}
                <span className="ecr-src-nowrap">
                  <ShortTime value={run.rangeFrom} /> –{' '}
                  {isThisYear(run.rangeFrom) && isThisYear(run.rangeTo) ? null : <br />}
                  <ShortTime value={run.rangeTo} />
                </span>
                {run.isCatchUp && <span className="ecr-src-two">{t('collectionRuns.catchUp')}</span>}
              </>
            ),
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
                <span className="ecr-src-muted">{t('collectionRuns.system')}</span>
              ) : (
                t('sources.page.user', { id: String(run.triggeredByUserId) })
              ),
          },
        ]}
        rows={rows}
        rowKey={(run) => String(run.id)}
        isPending={runs.isPending}
        error={runs.error}
        onRetry={() => void runs.refetch()}
        emptyTitle={elsewhere === null ? t('collectionRuns.empty') : t('collectionRuns.emptyElsewhere')}
        emptyHint={
          elsewhere === null
            ? t('collectionRuns.emptyHint')
            : t(elsewhere.failed ? 'collectionRuns.emptyElsewhereFailedHint' : 'collectionRuns.emptyElsewhereHint', { time: formatDateTime(elsewhere.at) })
        }
        filtered={filtered}
        noMatchTitle={t('sources.page.nothingMatches')}
        noMatchHint={t('sources.page.nothingMatchesHint')}
        clearFiltersLabel={t('sources.page.clearFilters')}
        onClearFilters={() => setParams({ dataSource: null, item: null, state: null, from: null, to: null })}
        onRowClick={open}
        selectedKey={openId === null ? undefined : String(openId)}
      />

      {/* ⚠ The button lives exactly as long as the server gives a cursor — a button that
          reads nothing more promises rows that do not exist. */}
      {runs.hasNextPage && (
        <div className="ecr-src-more">
          <Button
            variant="default"
            loading={runs.isFetchingNextPage}
            onClick={() => void runs.fetchNextPage()}
            data-collection-runs-more=""
          >
            {t('collectionRuns.more')}
          </Button>
        </div>
      )}

      {openRun !== undefined && (
        <Suspense fallback={null}>
          <CollectionRunDetailDrawer run={openRun} panelId={runPanelId(openRun.id)} />
        </Suspense>
      )}
    </div>
  );
}

const isThisYear = (value: string): boolean => new Date(value).getFullYear() === new Date().getFullYear();

/** A date without the year while it is this year's: the seven things of a read must stand in a row at 1366. The hint has it whole. */
function ShortTime({ value, time = false }: { readonly value: string; readonly time?: boolean }): JSX.Element {
  const whole = time ? formatDateTime(value) : formatDate(value);
  if (!isThisYear(value)) {
    return <time dateTime={value}>{whole === '' ? value : whole}</time>;
  }
  const options: Intl.DateTimeFormatOptions = { day: 'numeric', month: 'short', ...(time ? { hour: '2-digit', minute: '2-digit' } : {}) };

  return (
    <time dateTime={value} title={whole}>
      {formatDate(value, options)}
    </time>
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
