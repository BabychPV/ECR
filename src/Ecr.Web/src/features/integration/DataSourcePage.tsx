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

/** Назва з'єднання — у `dataSourceName.ts` (`D-132`); реекспорт, щоб наявні імпорти й тести не змінювались. */
export { dataSourceName };

/**
 * `409 dataSourceChanged` → чинна версія рядка з тіла відмови; `null` — відмова
 * не про версію (або сервер версії не назвав).
 *
 * ⚠ Тут, а не у формі: форма — окремий лінивий чанк і сама імпортує звідси.
 */
export function freshVersionOf(error: unknown): string | null {
  if (!(error instanceof EcrApiError) || error.problem.status !== 409) return null;
  if (error.problem.extensions2?.['messageKey'] !== 'err.ECR-JOB-0409.dataSourceChanged') return null;

  const rowVersion = error.problem.extensions2['rowVersion'];

  return typeof rowVersion === 'string' && rowVersion.length > 0 ? rowVersion : null;
}

/**
 * Пари «підпис → значення» вкладки Connection.
 *
 * ⛔ Поля секрету немає й не буде: сервер його не віддає, а сховище секретів
 * прибрано рішенням людини (Q15-06, службовий обліковий запис). `hasSecret`
 * — лише ознака, і лише коли `true`: `false` — це норма для службового
 * запису, а не «бракує налаштування», і рядок «секрету немає» читався б як
 * попередження, якого немає (`D15-06`).
 *
 * ⚠ `null` у `secondaryEndpoint`/`catalog` рядка не дає: `KeyValue` сам не
 * малює пару без значення.
 */
function connectionItems(source: DataSource): KeyValueItem[] {
  return [
    { label: t('sources.transport'), value: source.transport },
    { label: t('sources.endpoint'), value: source.endpoint, mono: true },
    { label: t('sources.secondaryEndpoint'), value: source.secondaryEndpoint, mono: true },
    { label: t('sources.catalog'), value: source.catalog, mono: true },
    // Для PiWebApi сервер віддає `Windows` без логіна — рядок «Authentication» мало що каже, тож лише для SQL-транспортів.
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


/** Підпис вкладки за її ключем. */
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
 * Сторінка з'єднання (директива №15 §3 `UI-09`; ux-sources-panel, людина 16.12: «це вікно … не зручне»).
 *
 * ⚠ Була правою шухлядою 520 px поверх затемненої сторінки: таблиця сутностей стискалась, «не прив'язана» займала
 * п'ять рядків у кожному рядку, колонки «State» і «If the element disappears in PI» потребували горизонтальної
 * прокрутки. Тепер — повноширинна сторінка за ТІЄЮ САМОЮ адресою `?panel=<code>` (як сторінка сутності `?entity=`):
 * посилання на з'єднання лишаються чинними, «← Sources» повертає до переліку. Вкладка — у `?tab=`.
 *
 * ⛔ Багатокрокової «Check configuration» із макета тут немає: сервер цих кроків не віддає, а елемент без даних не
 * малюється.
 */
export function DataSourcePage({
  source,
  onBack,
}: {
  readonly source: DataSource;
  /** До переліку з'єднань (і після видалення). */
  readonly onBack: () => void;
}): JSX.Element {
  const session = useSession();
  // ⛔ `Integration.Manage`: сутності й події читаються з цим правом; керування — лише поза симуляцією (L9-18:
  // сервер відхиляє КОЖЕН не-GET, а `can()` бачить права ЦІЛІ).
  const canView = can(session.data, 'Integration.Manage');
  const simulated = session.data?.isSimulation === true;
  const canManage = canView && !simulated;
  // ⛔ `Integration.EditSchedule`: сервер вимагає його й на ПЕРЕЛІК розкладів, тож без нього вкладки «Schedule» НЕМАЄ.
  const canSchedule = can(session.data, 'Integration.EditSchedule');
  const canEditSchedule = canSchedule && !simulated;

  const tabs = connectionTabs({ canView, canSchedule });
  const [tabParam, setTabParam] = useUrlState('tab');
  const tab = resolveConnectionTab(tabParam, tabs);

  // Лічильник у вкладці — з того самого кешу, що й таблиця сутностей (другого звернення немає).
  const entities = useQuery({
    queryKey: SourceEntitiesQueryKey,
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
    enabled: canView,
  });
  const entityCount = entities.data === undefined ? null : ownEntities(entities.data, source.id).length;

  // ⛔ Перевірка — без діалогу (source-test-hang): стан «йде» у модулі `sourceTest`, а не тут, тож закрита сторінка
  // не губить ні запит, ні сповіщення з результатом. Кнопка в стані loading — лише для ЦЬОГО з'єднання.
  const testing = useSourceTestRunning(source.code);
  const testLoading = usePendingLoading(testing);
  const [editing, setEditing] = useState(false);
  // ✎ integ-source-delete-cascade: видалення — діалог наслідків (кошик + блок), а не «заборона, якщо є сутності».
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

      {/* L9-18: під симуляцією сервер відхиляє кожну зміну — керування сховане, причина видима (як у переліку з'єднань). */}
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

      {/* ⚠ `keepMounted={false}`: розклади й події не читаються, доки вкладку не відкрили. */}
      <Tabs value={tab} onChange={(value) => setTabParam(value === tabs[0] ? null : value)} keepMounted={false}>
        <Tabs.List>
          {tabs.map((value) => (
            <Tabs.Tab key={value} value={value} data-connection-tab={value}>
              {tabLabel(value)}
              {value === 'entities' && entityCount !== null && (
                // Лічильник — лише візуально: назва вкладки для зчитувача лишається «Entities» (як у тестах і e2e).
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
