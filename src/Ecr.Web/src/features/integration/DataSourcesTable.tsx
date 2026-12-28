import { Suspense, useEffect, useState, type JSX, type MouseEvent } from 'react';
import { Alert, Anchor, Badge, Button, Group, Stack, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { DataTable } from '@/shared/ui/DataTable';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlState } from '@/shared/ui/useUrlState';
import { dataSourceName } from './dataSourceName';
import { DataSourceFormModal } from './lazyDataSourceForm';
import { listDataSources, type DataSource } from './dataSourceApi';
import { CredentialsStateBadge } from './CredentialsStateBadge';
import { DataSourcesQueryKey } from './dataSourcesKey';
import { preloadPart } from '@/shared/ui/partFailures';

/**
 * The connection page — as a separate chunk (`D-132`; shown by `SourcesPage` at `?panel=<code>`). Loads in advance,
 * as soon as the list arrived (see `useEffect` below): the first click opens it without waiting for the network.
 */
export const loadDataSourcePage = () => import('./DataSourcePage');

/**
 * The list of CONNECTIONS (data sources, `FR-14.3`) on the `/admin/sources` screen
 * (directive №15 §3 `UI-09`).
 *
 * ⛔ Do not confuse with the table above it: that one has collection ENTITIES (`/api/v1/sources`),
 * i.e. what exactly is collected; this one — from where and through what. An entity belongs to
 * one connection, so the `sourceEntities` counter is the bridge between the two tables.
 *
 * ⚠ Row details — on the connection page at `?panel=<code>` (`useUrlState('panel')`), not in
 * local state: a link to a connection can be sent to a colleague.
 */
export function DataSourcesTable(): JSX.Element {
  const session = useSession();
  // ⚠ `?panel=` — via `useUrlState`, not `useDetailPanel` from `DetailDrawer`: that pulled the Mantine `Drawer` into
  // the route. The key is the same — `panel`; the connection page for it is shown by `SourcesPage`.
  const [panel, setPanel] = useUrlState('panel');
  const [creating, setCreating] = useState(false);

  // ⛔ `Integration.Manage`: without it the edit buttons are ABSENT, not disabled —
  // the server would answer `403` to each.
  //
  // ⛔ L9-18: under simulation "through the user's eyes" the server rejects EVERY non-GET
  // (`ECR-SIM-0403`), and `can()` sees the rights of the TARGET. So viewing (the tabs
  // of entities and events, read with the same right) stays under `canView`,
  // and management — only outside simulation. The same rule as `SheetActions.tsx`.
  const canView = can(session.data, 'Integration.Manage');
  const simulated = session.data?.isSimulation === true;
  const canManage = canView && !simulated;

  const sources = useQuery({ queryKey: DataSourcesQueryKey, queryFn: listDataSources });

  // The connection page chunk — in advance, as soon as there is a list: the first click opens it without waiting for the network.
  const listed = sources.data !== undefined;
  useEffect(() => {
    if (listed) preloadPart(loadDataSourcePage);
  }, [listed]);

  const open = (source: DataSource): void => {
    setPanel(source.code);
  };

  return (
    <Stack gap="sm" data-data-sources="">
      <Group justify="space-between" gap="sm">
        <Title order={2} size="h4">
          {t('sources.connections')}
        </Title>

        {/* ⚠ The only primary button in `main`: "Collect" in rows is `default`. */}
        {canManage && (
          <Button onClick={() => setCreating(true)} data-new-connection="">
            {t('sources.newConnection')}
          </Button>
        )}
      </Group>

      {canView && simulated && (
        <Alert color="statusWarning" data-sources-simulation-read-only="">
          {t('deny.SimulationReadOnly')}
        </Alert>
      )}

      <DataTable<DataSource>
        columns={[
          {
            key: 'name',
            label: t('sources.connection'),
            minWidth: 220,
            sortValue: dataSourceName,
            render: (source) => (
              <TwoLine
                primary={
                  /*
                   * ⛔ A button, not only a click on `<tr>`: a table row is not
                   * focusable, so without it the drawer is unreachable from the keyboard.
                   *
                   * ⚠ `stopPropagation` is not cosmetic: otherwise the same click
                   * would reach `onRowClick`, and two synchronous writes of
                   * `?panel=` in a row both get lost (`useUrlState.ts`).
                   */
                  <Anchor
                    component="button"
                    type="button"
                    size="sm"
                    onClick={(event: MouseEvent) => {
                      event.stopPropagation();
                      open(source);
                    }}
                  >
                    {dataSourceName(source)}
                  </Anchor>
                }
                secondary={source.code}
                mono
              />
            ),
          },
          {
            key: 'transport',
            label: t('sources.transport'),
            render: (source) => <Badge variant="light">{source.transport}</Badge>,
          },
          {
            key: 'isActive',
            label: t('sources.state'),
            render: (source) =>
              (
                <Group gap="xs" wrap="nowrap">
                  {source.isActive ? (
                    <Badge variant="light" color="statusSuccess">
                      {t('sources.active')}
                    </Badge>
                  ) : (
                    <Badge variant="outline" color="gray">
                      {t('sources.inactive')}
                    </Badge>
                  )}
                  <CredentialsStateBadge source={source} />
                </Group>
              ),
          },
          // Counters are numbers by nature, so digit grouping
          // of `DataTable` is appropriate here.
          { key: 'sourceEntities', label: t('sources.entities'), num: true },
          { key: 'collectionSchedules', label: t('sources.schedules'), num: true },
        ]}
        rows={sources.data}
        rowKey={(source) => source.code}
        isPending={sources.isPending}
        error={sources.error}
        onRetry={() => void sources.refetch()}
        emptyTitle={t('sources.connectionsEmpty')}
        // ⚠ What to do and where to read (`docs/admin/admin-guide.md`, item 5) — in one
        // line with the explanation: a tester without PI sees the reason, not emptiness.
        emptyHint={`${t('sources.connectionsEmptyHint')} ${t('sources.notConfiguredHint')}`}
        onRowClick={open}
        selectedKey={panel ?? undefined}
        rowLabel={(source) =>
          source.isActive ? null : `${dataSourceName(source)} — ${t('sources.inactive')}`
        }
      />

      {canManage && creating && (
        <Suspense fallback={null}>
          <DataSourceFormModal opened source={null} onClose={() => setCreating(false)} />
        </Suspense>
      )}
    </Stack>
  );
}
