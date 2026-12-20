import { Suspense, useState, type JSX } from 'react';
import { Alert, Anchor, Badge, Button, Group, Loader, Stack, Tabs, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import type { SourceEntityStatus } from '@/api/types';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { KeyValue, type KeyValueItem } from '@/shared/ui/KeyValue';
import { useUrlState } from '@/shared/ui/useUrlState';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { DataSourceFormModal, DataSourceScheduleTab, SourceEntitiesTab, SourceEventsTab } from './lazyDataSourceForm';
import { CredentialsStateBadge, credentialsStateKeyOf } from './CredentialsStateBadge';
import { runSourceTest, useSourceTestRunning } from './sourceTest';
import { testDataSource, type DataSource } from './dataSourceApi';
import { dataSourceName } from './dataSourceName';
import { connectionTabs, ownEntities, resolveConnectionTab, type ConnectionTab } from './connectionPageModel';
import { SourceEntitiesQueryKey } from './sourceEntityApi';
import { SourceDeleteDialog } from './SourceDeleteDialog';

/** The connection name is in `dataSourceName.ts` (`D-132`); re-exported so existing imports and tests do not change. */
export { dataSourceName };

/**
 * `409 dataSourceChanged` → the current row version from the refusal body; `null` — the refusal
 * is not about the version (or the server did not name a version).
 *
 * ⚠ Here, not in the form: the form is a separate lazy chunk and imports from here itself.
 */
export function freshVersionOf(error: unknown): string | null {
  if (!(error instanceof EcrApiError) || error.problem.status !== 409) return null;
  if (error.problem.extensions2?.['messageKey'] !== 'err.ECR-JOB-0409.dataSourceChanged') return null;

  const rowVersion = error.problem.extensions2['rowVersion'];

  return typeof rowVersion === 'string' && rowVersion.length > 0 ? rowVersion : null;
}

/**
 * "label → value" pairs of the Connection tab.
 *
 * ⛔ There is no secret field and will not be: the server does not return it, and the secret store
 * was removed by a human decision (Q15-06, service account). `hasSecret`
 * is only a flag, and only when `true`: `false` is the norm for a service
 * account, not "a setting is missing", and a "no secret" row would read as
 * a warning that does not exist (`D15-06`).
 *
 * ⚠ `null` in `secondaryEndpoint`/`catalog` gives no row: `KeyValue` itself
 * does not draw a pair without a value.
 */
function connectionItems(source: DataSource): KeyValueItem[] {
  return [
    { label: t('sources.transport'), value: source.transport },
    { label: t('sources.endpoint'), value: source.endpoint, mono: true },
    { label: t('sources.secondaryEndpoint'), value: source.secondaryEndpoint, mono: true },
    { label: t('sources.catalog'), value: source.catalog, mono: true },
    // For PiWebApi the server returns `Windows` without a login — an "Authentication" row says little, so only for SQL transports.
    ...(source.transport === 'PiWebApi'
      ? []
      : [
          { label: t('sources.authMode'), value: t(source.authMode === 'UserPassword' ? 'sources.authMode.UserPassword' : 'sources.authMode.Windows') },
          { label: t('sources.userName'), value: source.userName, mono: true },
          { label: t('sources.password'), value: source.hasPassword ? t('sources.passwordSet') : null },
        ]),
    { label: t('sources.maxParallel'), value: formatNumber(source.maxParallel) },
    { label: t('sources.entities'), value: formatNumber(source.sourceEntities) },
    { label: t('sources.schedules'), value: formatNumber(source.collectionSchedules) },
    { label: t('sources.hasSecret'), value: source.hasSecret ? t('sources.hasSecretYes') : null },
  ];
}


/** Tab label by its key. */
function tabLabel(tab: ConnectionTab): string {
  switch (tab) {
    case 'entities':
      return t('sources.tabEntities');
    case 'connection':
      return t('sources.connection');
    case 'schedule':
      return t('sources.tabSchedule');
    case 'events':
      return t('sourceEvents.tab');
  }
}

/**
 * The connection page (directive №15 §3 `UI-09`; ux-sources-panel, human 16.12: "this window … is not convenient").
 *
 * ⚠ It used to be a right-hand 520 px drawer over a dimmed page: the entity table was squeezed, "not bound" took
 * five lines in every row, the "State" and "If the element disappears in PI" columns needed horizontal
 * scrolling. Now it is a full-width page at the SAME address `?panel=<code>` (like the entity page `?entity=`):
 * links to the connection stay valid, "← Sources" returns to the list. The tab is in `?tab=`.
 *
 * ⛔ The multi-step "Check configuration" of the layout is not here: the server does not return those steps, and an element without data is not
 * drawn.
 */
export function DataSourcePage({
  source,
  onBack,
}: {
  readonly source: DataSource;
  /** Back to the connection list (and after deletion). */
  readonly onBack: () => void;
}): JSX.Element {
  const session = useSession();
  // ⛔ `Integration.Manage`: entities and events are read with this right; management — only outside simulation (L9-18:
  // the server rejects EVERY non-GET, and `can()` sees the rights of the TARGET).
  const canView = can(session.data, 'Integration.Manage');
  const simulated = session.data?.isSimulation === true;
  const canManage = canView && !simulated;
  // ⛔ `Integration.EditSchedule`: the server requires it also for the schedule LIST, so without it there is NO "Schedule" tab.
  const canSchedule = can(session.data, 'Integration.EditSchedule');
  const canEditSchedule = canSchedule && !simulated;

  const tabs = connectionTabs({ canView, canSchedule });
  const [tabParam, setTabParam] = useUrlState('tab');
  const tab = resolveConnectionTab(tabParam, tabs);

  // The counter in the tab — from the same cache as the entity table (no second request).
  const entities = useQuery({
    queryKey: SourceEntitiesQueryKey,
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
    enabled: canView,
  });
  const entityCount = entities.data === undefined ? null : ownEntities(entities.data, source.id).length;

  // ⛔ The check — without a dialog (source-test-hang): the "running" state is in the `sourceTest` module, not here, so a closed page
  // loses neither the request nor the notification with the result. The button in the loading state — only for THIS connection.
  const testing = useSourceTestRunning(source.code);
  const testLoading = usePendingLoading(testing);
  const [editing, setEditing] = useState(false);
  // ✎ integ-source-delete-cascade: deletion — a consequences dialog (trash + block), not "forbidden if there are entities".
  const [deleting, setDeleting] = useState(false);
  return (
    <Stack gap="md" data-panel={source.code} data-connection-page={source.code}>
      <Text size="sm" c="dimmed">
        <Anchor component="button" type="button" size="sm" onClick={onBack} data-connection-back="">
          {`← ${t('sources.title')}`}
        </Anchor>
      </Text>

      <Group justify="space-between" wrap="nowrap" align="flex-start" gap="md">
        <Group gap="xs" wrap="wrap" miw={0} align="baseline">
          <Title order={1} size="h3" fw={600}>
            {dataSourceName(source)}
          </Title>
          <Text size="xs" c="dimmed" ff="monospace">
            {source.code}
          </Text>
          <Badge variant="light" color="gray" tt="none">
            {source.transport}
          </Badge>
          {source.isActive ? (
            <Badge variant="light" color="statusSuccess" tt="none">
              {t('sources.active')}
            </Badge>
          ) : (
            <Badge variant="outline" color="gray" tt="none">
              {t('sources.inactive')}
            </Badge>
          )}
          <CredentialsStateBadge source={source} />
          <Text size="xs" c="dimmed" ff="monospace" truncate="end" maw={420} title={source.endpoint}>
            {source.catalog === null ? source.endpoint : `${source.endpoint} · ${source.catalog}`}
          </Text>
        </Group>

        {canManage && (
          <Group gap="xs" wrap="nowrap">
            <Button variant="subtle" color="statusError" onClick={() => setDeleting(true)} data-delete-connection="">
              {t('sources.deleteConnection')}
            </Button>
            <Button variant="default" onClick={() => setEditing(true)} data-edit-connection="">
              {t('sources.editConnection')}
            </Button>
            <Button
              variant="default"
              disabled={testing}
              loading={testLoading}
              onClick={() => {
                void runSourceTest({
                  code: source.code,
                  name: dataSourceName(source),
                  request: (signal) => testDataSource(source.id, signal),
                  onEnterPassword: () => setEditing(true),
                });
              }}
              data-test-connection=""
            >
              {t('sources.testConnection')}
            </Button>
          </Group>
        )}
      </Group>

      {/* L9-18: under simulation the server rejects every change — management is hidden, the reason is visible (as in the connection list). */}
      {canView && simulated && (
        <Alert color="statusWarning" data-sources-simulation-read-only="">
          {t('deny.SimulationReadOnly')}
        </Alert>
      )}

      {credentialsStateKeyOf(source) !== null && (
        <Alert color="statusError" data-credentials-state={source.credentialsState}>
          <Stack gap="xs" align="flex-start">
            <Text size="sm">{t(source.credentialsState === 'Rejected' ? 'sources.credentialsRejected' : 'sources.credentialsUnreadable')}</Text>
            {canManage && (
              <Button variant="default" size="xs" onClick={() => setEditing(true)} data-enter-password="">
                {t('sources.changePassword')}
              </Button>
            )}
          </Stack>
        </Alert>
      )}

      {/* ⚠ `keepMounted={false}`: schedules and events are not read until the tab is opened. */}
      <Tabs value={tab} onChange={(value) => setTabParam(value === tabs[0] ? null : value)} keepMounted={false}>
        <Tabs.List>
          {tabs.map((value) => (
            <Tabs.Tab key={value} value={value} data-connection-tab={value}>
              {tabLabel(value)}
              {value === 'entities' && entityCount !== null && (
                // The counter is visual only: the tab name for the screen reader stays "Entities" (as in tests and e2e).
                <Text span size="sm" c="dimmed" aria-hidden data-connection-entity-count="">{` · ${formatNumber(entityCount)}`}</Text>
              )}
            </Tabs.Tab>
          ))}
        </Tabs.List>

        {canView && (
          <Tabs.Panel value="entities" pt="sm">
            <Suspense fallback={<Loader size="sm" />}>
              <SourceEntitiesTab source={source} readOnly={!canManage} />
            </Suspense>
          </Tabs.Panel>
        )}

        <Tabs.Panel value="connection" pt="sm" maw={760}>
          <KeyValue items={connectionItems(source)} />
        </Tabs.Panel>

        {canSchedule && (
          <Tabs.Panel value="schedule" pt="sm">
            <Suspense fallback={<Loader size="sm" />}>
              <DataSourceScheduleTab source={source} readOnly={!canEditSchedule} />
            </Suspense>
          </Tabs.Panel>
        )}

        {canView && (
          <Tabs.Panel value="events" pt="sm">
            <Suspense fallback={<Loader size="sm" />}>
              <SourceEventsTab source={source} canManage={canManage} canEditSchedule={canEditSchedule} />
            </Suspense>
          </Tabs.Panel>
        )}
      </Tabs>

      {canManage && (
        <>
          {editing && (
            <Suspense fallback={null}>
              <DataSourceFormModal opened source={source} onClose={() => setEditing(false)} />
            </Suspense>
          )}

          {deleting && (
            <SourceDeleteDialog
              kind="DataSource"
              id={source.id}
              name={source.code}
              opened
              onClose={() => setDeleting(false)}
              onDeleted={onBack}
              onDeactivate={() => setEditing(true)}
            />
          )}        </>
      )}
    </Stack>
  );
}
