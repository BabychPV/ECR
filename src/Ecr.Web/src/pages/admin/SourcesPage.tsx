import { Suspense, useEffect, useMemo, useState, type JSX } from 'react';
import { Button, Skeleton } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { SourceEntityStatus } from '@/api/types';
import { listDataSources } from '@/features/integration/dataSourceApi';
import { DataSourcesQueryKey } from '@/features/integration/dataSourcesKey';
import { DataSourceFormModal } from '@/features/integration/lazyDataSourceForm';
import { listCollectionSchedules } from '@/features/integration/scheduleApi';
import { SourceEntitiesQueryKey } from '@/features/integration/sourceEntityApi';
import { AllPane, OrphanPane } from '@/features/integration/sourcesPage/AllPane';
import { navConnections, needsAttention, type ReadListContext } from '@/features/integration/sourcesPage/model';
import { forgetPane } from '@/features/integration/sourcesPage/parts';
import { connectionOf } from '@/features/integration/sourcesPage/place';
import { answered, LoadingRows, type ReadsQuery } from '@/features/integration/sourcesPage/ReadsState';
import { SourcesNav } from '@/features/integration/sourcesPage/SourcesNav';
import { useCollect } from '@/features/integration/sourcesPage/useCollect';
import { dataSourceName } from '@/features/integration/dataSourceName';
import { collectionSchedulesKey } from '@/features/integration/useCollectionSchedules';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { keptRead } from '@/shared/ui/keptRead';
import { lazyPart, PanelNotLoaded } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';
import { useUrlParamsSetter } from '@/shared/ui/useUrlState';
import { useLocation } from 'react-router-dom';
import '@/features/integration/sourcesPage/sourcesPage.css';

// ⚠ Route budget (D-132): what is opened by a click is a chunk of its own; the connection's one is loaded in advance.
const loadDataSourcePage = () => import('@/features/integration/DataSourcePage');
const DataSourcePage = lazyPart(async () => ({ default: (await loadDataSourcePage()).DataSourcePage }), PanelNotLoaded);
const SourceEntityPage = lazyPart(
  async () => ({ default: (await import('@/features/integration/SourceEntityPage')).SourceEntityPage }),
  PanelNotLoaded,
);
const DeletedSourcesPanel = lazyPart(
  async () => ({ default: (await import('@/features/integration/DeletedSourcesPanel')).DeletedSourcesPanel }),
  PanelNotLoaded,
);

/**
 * Sources (F294, mock-up `sources-2812`): the connections on the left, on the right one thing at a time - everything, one connection, one
 * item, or the trash. What is chosen is in the address: `?panel=<code>`, `?entity=<id>`, `?view=trash`, the tab in `?tab=`.
 *
 * ⛔ There is no writing to an external source here and there will not be: PI AF is **exclusively a source** (D-44).
 *
 * ⛔ `U-09`: exactly ONE empty state is visible at a time, the one of the nearest obstacle. An item belongs to a connection and a read to an
 * item, so without connections there is only "No connections configured". Items without a connection in the list are still shown.
 */
export function SourcesPage(): JSX.Element {
  const session = useSession();
  const { search } = useLocation();
  const params = useMemo(() => new URLSearchParams(search), [search]);
  const setUrl = useUrlParamsSetter();
  const [creating, setCreating] = useState(false);
  useEffect(() => forgetPane, []);

  // ⛔ L9-18: under simulation the server rejects every change, and `can()` sees the rights of the TARGET - so there are no buttons then.
  const canView = can(session.data, 'Integration.Manage');
  const simulated = session.data?.isSimulation === true;
  const canManage = canView && !simulated;
  // The server requires it for the list of schedules too.
  const canSchedule = can(session.data, 'Integration.EditSchedule');

  const connections = useQuery({ queryKey: DataSourcesQueryKey, queryFn: listDataSources });
  const readsQuery = useQuery({
    queryKey: SourceEntitiesQueryKey,
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });
  const { collect, collectingId } = useCollect(readsQuery.data);
  const schedules = useQuery({
    queryKey: collectionSchedulesKey(''),
    queryFn: () => listCollectionSchedules(),
    enabled: canSchedule,
    refetchOnWindowFocus: false,
  });

  // F322: a refusal takes the answer away from the whole page, a failure that may pass leaves it.
  const known = answered(connections);
  const scheduled = answered(schedules);
  const { error, isPending, dataUpdatedAt, refetch } = readsQuery;
  const reads: ReadsQuery = { data: answered(readsQuery), error, isPending, dataUpdatedAt, refetch };
  const connectionsRead = keptRead(connections);
  const schedulesRead = keptRead(schedules);

  const listed = known !== undefined;
  useEffect(() => {
    if (listed) preloadPart(loadDataSourcePage);
  }, [listed]);

  const context = useMemo<ReadListContext>(
    () => ({
      connectionNames: new Map((known ?? []).map((source) => [source.id, dataSourceName(source)])),
      schedules: new Map((scheduled ?? []).map((schedule) => [schedule.sourceEntityId, schedule])),
    }),
    [known, scheduled],
  );
  const nav = useMemo(() => navConnections(known ?? [], reads.data ?? []), [known, reads.data]);
  const attention = useMemo(() => (reads.data ?? []).filter(needsAttention).length, [reads.data]);

  const trash = params.get('view') === 'trash' && canView;
  const itemId = Number(params.get('entity') ?? Number.NaN);
  const item = Number.isInteger(itemId) ? reads.data?.find((entity) => entity.id === itemId) : undefined;
  const wanted = Number.isInteger(itemId) ? (item?.dataSourceCode ?? null) : connectionOf(params);
  const chosen = nav.find((entry) => entry.code === wanted);
  const orphan =
    chosen === undefined || chosen.source !== null ? undefined : reads.data?.find((entity) => entity.dataSourceCode === chosen.code);
  const nothing = known?.length === 0 && (reads.data?.length ?? 0) === 0 && !reads.isPending;
  const newConnection = (): void => setCreating(true);

  const pane = (): JSX.Element => {
    if (trash) return <DeletedSourcesPanel readOnly={simulated} />;

    if (Number.isInteger(itemId)) {
      if (reads.isPending) return <LoadingRows />;
      if (item !== undefined) {
        return (
          <SourceEntityPage
            key={item.id}
            entity={item}
            context={context}
            canManage={canManage}
            canSchedule={canSchedule}
            mayCollect={canManage}
            collecting={collectingId === item.id}
            onCollect={collect}
            onDeleted={() => setUrl({ entity: null, tab: null, panel: item.dataSourceCode })}
          />
        );
      }
      // A stale link: the list, and the reason above it.
    }

    // ⛔ Only a connection that is really in the list: a stale `?panel=` gives the whole list, not an empty page with a code as its title.
    if (wanted !== null && chosen === undefined && (connections.isPending || reads.isPending)) return <LoadingRows />;
    if (chosen !== undefined && chosen.source !== null) {
      return (
        // AN-40 / L9-27: another connection - another page (the state of its forms does not carry over).
        <DataSourcePage
          key={chosen.code}
          source={chosen.source}
          reads={reads}
          context={context}
          mayCollect={canManage}
          collectingId={collectingId}
          onCollect={collect}
          onOpenItem={(id) => setUrl({ entity: String(id), panel: null, connection: null, tab: null })}
          onDeleted={() => setUrl({ panel: null, connection: null, tab: null })}
        />
      );
    }
    if (orphan !== undefined) {
      return (
        <OrphanPane
          key={orphan.dataSourceCode}
          name={orphan.dataSourceCode}
          id={orphan.dataSourceId}
          reads={reads}
          context={context}
          canSchedule={canSchedule}
        />
      );
    }

    if (nothing) {
      return (
        <div className="ecr-src-empty" data-page="" data-no-connections="">
          <h2>{t('sources.connectionsEmpty')}</h2>
          <p>{t('sources.notConfiguredHint')}</p>
          {canManage && (
            <Button onClick={newConnection} data-new-connection="">
              {t('sources.newConnection')}
            </Button>
          )}
        </div>
      );
    }

    return (
      <AllPane
        reads={reads}
        connections={known ?? []}
        context={context}
        simulated={canView && simulated}
        canSchedule={canSchedule}
        mayCollect={canManage}
        collectingId={collectingId}
        onCollect={collect}
      />
    );
  };

  return (
    <div className="ecr-src">
      <SourcesNav
        connections={nav}
        current={
          trash
            ? { kind: 'trash' }
            : chosen === undefined
              ? { kind: 'all' }
              : { kind: 'connection', code: chosen.code }
        }
        attention={attention}
        itemsKnown={reads.data !== undefined}
        showTrash={canView}
        onNew={canManage && !nothing ? newConnection : null}
      />
      <div className="ecr-src-pane" data-sources-pane="">
        {connectionsRead.lost ?? connectionsRead.notice}
        {schedulesRead.lost ?? schedulesRead.notice}
        {/* The other panes say it above their list (`ReadsState`). */}
        {(item !== undefined || orphan !== undefined) && !trash && keptRead(reads).notice}
        {Number.isInteger(itemId) && reads.data !== undefined && item === undefined && (
          <p className="ecr-src-muted" role="status" data-item-not-found="">
            {t('sources.page.itemNotFound')}
          </p>
        )}
        <Suspense fallback={<Skeleton h={240} />}>{pane()}</Suspense>
      </div>
      {canManage && creating && (
        <Suspense fallback={null}>
          <DataSourceFormModal opened source={null} onClose={() => setCreating(false)} />
        </Suspense>
      )}
    </div>
  );
}
