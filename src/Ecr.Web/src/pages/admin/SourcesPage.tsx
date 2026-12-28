import { Suspense, type JSX } from 'react';
import { Anchor, Box, Skeleton, Stack, Text, Title } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useNavigate } from 'react-router-dom';
import { useMutation, useQuery } from '@tanstack/react-query';
import { apiEnqueue, apiFetch } from '@/api/client';
import { notificationCloseButtonProps, showApiError, showDone } from '@/shared/ui/notify';
import { CollectionRunsPanel } from '@/features/integration/CollectionRunsPanel';
import { CoverageEventsPanel } from '@/features/integration/CoverageEventsPanel';
import { DataSourcesTable, loadDataSourcePage } from '@/features/integration/DataSourcesTable';
import { listDataSources } from '@/features/integration/dataSourceApi';
import { DataSourcesQueryKey } from '@/features/integration/dataSourcesKey';
import type { CollectRequest, SourceEntityStatus } from '@/api/types';
import { can, useSession } from '@/shared/session/useSession';
import { ListPage } from '@/shared/ui/ListPage';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { humanizeJobId } from '@/features/workflow/jobLabel';
import { lazyPart, PanelNotLoaded } from '@/shared/ui/lazyPart';

// ⚠ Route budget (D-132, 250 KB gzip): connection cards pull in calculation streams (`calcSubjects`) — as a separate chunk.
const ConnectionCards = lazyPart(async () => ({ default: (await import('@/features/integration/ConnectionCards')).ConnectionCards }));
const SourceEntityPage = lazyPart(async () => ({ default: (await import('@/features/integration/SourceEntityPage')).SourceEntityPage }));
const DataSourcePage = lazyPart(async () => ({ default: (await loadDataSourcePage()).DataSourcePage }));
// ✎ integ-source-delete-cascade: the sources trash — as a separate chunk (route budget, D-132).
const DeletedSourcesPanel = lazyPart(async () => ({ default: (await import('@/features/integration/DeletedSourcesPanel')).DeletedSourcesPanel }), PanelNotLoaded);

// ✎ Human-readable form of `jobId` for the collection toast — static: the lazy variant (~0.8 KB gain) kept the "Collect" spinner
// until the chunk loaded, i.e. it changed behavior. The route is under the target anyway (≈237.4 KB at the 250 limit, `D-132`).

/**
 * Source configurator and manual collection run.
 *
 * ⛔ There is no writing to an external source here and there will not be: PI AF is **exclusively
 * a source** (D-44).
 *
 * ⚠ The "gap" column is more important than the "last run" column. The sign of
 * integration health is the coverage log, not silence: a source that returns zero points
 * successfully every night and a source that returns data look
 * the same from outside (INT-3.3).
 */
export function SourcesPage(): JSX.Element {
  const session = useSession();
  const navigate = useNavigate();
  const [entityParam, setEntityParam] = useUrlState('entity');
  const [panelParam] = useUrlState('panel');
  // Back to the list — both ?panel= and the connection page tab (?tab=) with one URL change.
  const setUrl = useUrlParamsSetter();

  /*
   * ⚠ Connections (`UI-09`) — as a SECTION under the entities, not a `?tab=` tab:
   * both lists are needed together (the entity counter in a connection is read
   * next to the entities themselves), and a tab would hide one of them.
   *
   * ⚠ The section reads `?panel=`, i.e. it needs a router. In the app it
   * is always there; tests that render this page wrap it in
   * `MemoryRouter`.
   */

  const sources = useQuery({
    queryKey: ['sources'],
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });

  /*
   * ⛔ `U-09`, the same rule established in `U-08`: exactly ONE empty state
   * is visible on screen at a time — the one explaining the nearest obstacle.
   *
   * On a clean database this page showed THREE in a row: "No collection sources
   * configured", "No connections configured", "No collection runs". The causal
   * order between them is strict and reverse to the visual one: a collection entity
   * belongs to a CONNECTION, a run belongs to an entity. So the nearest obstacle is
   * "no connections", and its section (the only one with its own action "New
   * connection") stays on screen alone; the two subordinate ones are silent.
   *
   * ⚠ The same query key as in `DataSourcesTable` — react-query returns
   * the same cache, there is no second server call here.
   *
   * ⚠ "Data arrived AND not empty": while the connection list is in flight or
   * failed, the state is shown by the connections section itself, not three placeholders in a row.
   */
  const connections = useQuery({ queryKey: DataSourcesQueryKey, queryFn: listDataSources });

  const hasConnections = connections.data !== undefined && connections.data.length > 0;

  /*
   * ⛔ A subordinate section is silent only when it has NOTHING of its OWN to
   * show. The first edition of this rule hid entities behind the mere
   * absence of connections — and together with the placeholder it hid REAL rows when
   * the server returned entities with an empty connection list (that is how
   * the world of `SourcesPage.perRowCollect/inactiveA11y/runStatusTone` is built). The obstacle
   * "no connections" is nearest only for an EMPTY section; a section with data
   * shows the data, whatever the neighbor says.
   */
  const hasEntities = sources.data !== undefined && sources.data.length > 0;

  const showSubordinate = hasConnections || hasEntities;

  // L9-18: under simulation the server will reject collection (POST) anyway — so there are no "Collect" buttons then.
  const mayCollect = can(session.data, 'Integration.Manage') && session.data?.isSimulation !== true;

  const collect = useMutation({
    mutationFn: (id: number) => {
      const to = new Date();
      const from = new Date(to.getTime() - 7 * 24 * 60 * 60 * 1000);

      return apiEnqueue(`/api/v1/sources/${id}/collect`, {
        fromUtc: from.toISOString(),
        toUtc: to.toISOString(),
      } satisfies CollectRequest);
    },
    onSuccess: (job) => {
      // ⚠ 202 with jobId: collection goes over the network to someone else's system, and its
      // duration is determined not by our code.
      // ⛔ Audit pass 8, lane6, item 8: human-readable form in the toast, not the `jobId` itself.
      const message = t('sources.queued', { job: humanizeJobId(job.jobId) });

      // P3 of the live pass: a toast without a path to the task — the person did not see how the collection ended.
      // ⚠ Toasts live OUTSIDE `RouterProvider` (`App.tsx`), so `Link` there has no context —
      // navigation goes through this page's `navigate`. Without `System.ViewHealth` the link is a path to a 403.
      if (!can(session.data, 'System.ViewHealth')) {
        showDone(message);
        return;
      }

      const to = `/admin/jobs?id=${encodeURIComponent(job.jobId)}`;
      const id = notifications.show({
        color: 'statusSuccess',
        closeButtonProps: notificationCloseButtonProps,
        message: (
          <Stack gap="xs">
            <Text size="sm">{message}</Text>
            <Anchor
              href={to}
              size="sm"
              onClick={(event) => {
                event.preventDefault();
                notifications.hide(id);
                navigate(to);
              }}
            >
              {t('registries.impact.openJob')}
            </Anchor>
          </Stack>
        ),
      });
    },
    // ⛔ `X-08`: here stood `error.message` — the server's raw `detail`
    // (in Ukrainian without `messageKey`). The same handling as everywhere.
    onError: showApiError,
  });

  // ✎ integ-pi-wizard-6 (mockup 11.12, screen 6): entity page — `?entity=<id>` of this route (the link can be
  // sent to a colleague); as a separate chunk, since it is needed only after a click.
  if (entityParam !== null && Number.isInteger(Number(entityParam))) {
    return (
      <Suspense fallback={<Skeleton h={240} />}>
        <SourceEntityPage
          entityId={Number(entityParam)}
          canManage={can(session.data, 'Integration.Manage')}
          canSchedule={can(session.data, 'Integration.EditSchedule')}
          mayCollect={mayCollect}
          collecting={collect.isPending && collect.variables === Number(entityParam)}
          onCollect={(id) => collect.mutate(id)}
          onBack={() => setEntityParam(null)}
        />
      </Suspense>
    );
  }

  /*
   * ✎ ux-sources-panel (human 16.12: "this window ... is inconvenient"): a connection is a full-width page at the same address
   * `?panel=<code>`, not a 520 px drawer. ⛔ Only for a connection that is really in the list: a stale `?panel=` gives
   * the list, not an empty page with a code as its title.
   */
  if (panelParam !== null) {
    if (connections.isPending) return <Skeleton h={240} />;
    const opened = connections.data?.find((connection) => connection.code === panelParam);
    if (opened !== undefined) {
      return (
        <Suspense fallback={<Skeleton h={240} />}>
          {/* AN-40 / L9-27: another connection — another page (tab and form state do not carry over). */}
          <DataSourcePage key={opened.code} source={opened} onBack={() => setUrl({ panel: null, tab: null })} />
        </Suspense>
      );
    }
  }

  return (
    <ListPage
      header={{ title: t('sources.title') }}
      table={
        !showSubordinate ? null : (
        <Stack gap="sm" data-source-entities="">
        {/* ⛔ `U-09`: the section had neither its own heading nor an action — unlike
            "Connections" next to it, so three tables in a row read
            as one broken one. A heading of the same level as in the neighboring sections
            (`DataSourcesTable`, `CollectionRunsPanel`): `order={2}`
            `size="h4"`.

            ⚠ The same catalog string that already labels the entity
            counter in the connection list (`sources.entities`) — one term
            for one thing; a new key for the same word would introduce a second. */}
        <Title order={2} size="h4">
          {t('sources.entities')}
        </Title>

        {/* ✎ integ-pi-wizard-6 (mockup 11.12, screen 1): connections — cards, under each its entities with a "Writes to" column
            (where data is written); "+ Add PI data" — a wizard, the entity name — its page (`?entity=`). The section state is the
            same `data-table-state` that the entities table had (right denied, error, "No entities to collect yet"). */}
        <div data-table-state={sources.isPending ? 'loading' : (sources.data?.length ?? 0) > 0 ? 'data' : 'empty'}>
          <AsyncBoundary<readonly SourceEntityStatus[]>
            isPending={sources.isPending}
            error={sources.error}
            data={sources.data}
            isEmpty={(rows) => rows.length === 0}
            emptyTitle={t('sources.entitiesEmpty')}
            emptyHint={t('sources.entitiesEmptyHint')}
            skeleton="table"
            onRetry={() => void sources.refetch()}
          >
            {(rows) => (
              <Suspense fallback={<Skeleton h={240} />}>
                <ConnectionCards
                  entities={rows}
                  canManage={can(session.data, 'Integration.Manage') && session.data?.isSimulation !== true}
                  canSchedule={can(session.data, 'Integration.EditSchedule')}
                  mayCollect={mayCollect}
                  collectingId={collect.isPending ? (collect.variables ?? null) : null}
                  onCollect={(id) => collect.mutate(id)}
                />
              </Suspense>
            )}
          </AsyncBoundary>
        </div>
        </Stack>
        )
      }
    >
      <DataSourcesTable />

      {can(session.data, 'Integration.Manage') && (
        <Suspense fallback={null}>
          <DeletedSourcesPanel />
        </Suspense>
      )}

      {/*
       * ⚠ The run log (FR-5.23) — as a section here, not its own route:
       * the right is the same that already opens this page (`Integration.View` OR
       * `Integration.Manage`), and a separate route would introduce a new `labelKey` in
       * `routes.ts`, which has nowhere to be added in the guard
       * `EndpointCoverageTests.RouteLabelKeys` (detail — `CollectionRunsPanel.tsx`).
       */}
      {/* ⛔ `U-09`: the run log is subordinate to connections twice —
          a run does not exist without an entity, an entity does not exist without a connection. While
          there are no connections, it shows no empty state of its own. */}
      {/* ✎ fx-admin-polish-2 AC-2 (B-17): the connections table is not flush against the run log heading - spacing above the section. */}
      {showSubordinate && (
        <Box mt="lg" data-collection-runs-section="">
          <CollectionRunsPanel />
        </Box>
      )}

      {/* INT-3.3, D-118: collected data that did not land in cells. Subject to the same
          conditions as the run log: there is no event without an entity. */}
      {showSubordinate && <CoverageEventsPanel />}
    </ListPage>
  );
}
