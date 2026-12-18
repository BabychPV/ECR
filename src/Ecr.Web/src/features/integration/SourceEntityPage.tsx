import { Fragment, lazy, Suspense, useMemo, useState, type JSX } from 'react';
import { Anchor, Box, Button, Group, Paper, Skeleton, Stack, Table, Tabs, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, SourceEntityStatus } from '@/api/types';
import { fetchPiEventMaps, piEventMapsKey } from '@/features/piData/eventsApi';
import { presetWindow } from '@/features/piData/rangePresets';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { Hint } from '@/shared/ui/Hint';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { scheduleText, useStreamsBySourceEntity, writesTo } from './ConnectionCards';
import { listDataSources } from './dataSourceApi';
import { DataSourcesQueryKey } from './dataSourcesKey';
import { useLegacyConvertModal } from '@/features/piBinding/useLegacyConvertModal';
import { KindBadge } from './piWizard/KindBadge';
import { listCollectionSchedules } from './scheduleApi';
import { SourceEntitiesQueryKey } from './sourceEntityApi';
import { InactiveEntityChip, SourceEntityActiveToggle } from './SourceEntityActiveToggle';
import { sourceEntityKind, sourceEntityLabel } from './sourceEntityKind';

/**
 * Події сутності — та сама панель, що на сторінці «Дані PI» (збережені події + стан зв'язку з рядками). ⚠ Не
 * `source-events`: той перелік відмовляє вимкненій сутності (`404 sourceEntity`), а сторінка сутності відкривається й
 * для вимкненої. Окремий лінивий чанк (`D-132`).
 */
const PiEventsPanel = lazy(() => import('@/features/piData/PiEventsPanel'));

/** Вкладки сторінки сутності. */
type EntityTab = 'events' | 'reads';

/** Блок ланцюга «звідки → куди». */
interface ChainNode {
  readonly caption: string;
  readonly title: string;
  readonly note: string | null;
}

/**
 * Сторінка сутності збору (макет 11.12, екран 6): ланцюг «PI → атрибути → куди пишемо → методологія» вгорі, нижче —
 * повноширинна таблиця подій замість вузької бічної панелі. Відкривається з картки з'єднання (`?entity=<id>`).
 */
export function SourceEntityPage({
  entityId,
  canManage,
  canSchedule,
  mayCollect,
  collecting,
  onCollect,
  onBack,
}: {
  readonly entityId: number;
  readonly canManage: boolean;
  readonly canSchedule: boolean;
  readonly mayCollect: boolean;
  readonly collecting: boolean;
  readonly onCollect: (id: number) => void;
  readonly onBack: () => void;
}): JSX.Element {
  const entities = useQuery({
    queryKey: SourceEntitiesQueryKey,
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });
  const connections = useQuery({
    queryKey: DataSourcesQueryKey,
    queryFn: listDataSources,
  });
  const registries = useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
    enabled: canManage,
  });
  const schedules = useQuery({
    queryKey: ['collection-schedules', ''] as const,
    queryFn: () => listCollectionSchedules(),
    enabled: canSchedule,
  });
  // Вікно подій — останні 30 днів (як типовий діапазон «Дані PI»); фіксується на час показу сторінки.
  const eventsWindow = useMemo(() => presetWindow('30d', new Date()), []);
  const streams = useStreamsBySourceEntity(canManage);
  // ✎ fx-live-b87-meds AC-1 (тестер b87; задум #1313): «Події» — лише коли в сутності є зіставлення подій. Той самий запит і ключ
  // кешу, що в панелі «Події», тож відкриття вкладки не платить удруге.
  const eventMaps = useQuery({
    queryKey: piEventMapsKey(entityId, eventsWindow),
    queryFn: () => fetchPiEventMaps(entityId, eventsWindow),
  });
  // ✎ D-603 крок 10: «Перевести на прив'язку…» — мапінги цієї сутності на одну комірку стають прив'язками комірок до PI.
  const legacy = useLegacyConvertModal();
  // Вибір людини; `null` — типова вкладка (залежить від того, куди пише сутність, — див. `showEvents` нижче).
  const [pickedTab, setPickedTab] = useState<EntityTab | null>(null);

  if (entities.isError) return <ErrorAlert error={entities.error} onRetry={() => void entities.refetch()} />;
  if (entities.isPending) return <Skeleton h={240} />;

  const entity = entities.data.find((candidate) => candidate.id === entityId);
  if (entity === undefined) {
    return (
      <Stack gap="sm" data-source-entity-missing="">
        <Text size="sm" c="dimmed">
          {t('sources.entityPage.missing')}
        </Text>
        <Anchor component="button" type="button" size="sm" onClick={onBack}>
          {t('sources.entityPage.back')}
        </Anchor>
      </Stack>
    );
  }

  const connection = connections.data?.find((candidate) => candidate.id === entity.dataSourceId);
  const kind = sourceEntityKind(entity);
  const target = writesTo(entity, streams, registries.data ?? []);
  const schedule = schedules.data?.find((candidate) => candidate.sourceEntityId === entity.id);
  // ⛔ Людина (Live): сутність зовнішнього розрахунку чи реєстру завжди відкривалась на «Подіях» з порожнім «немає
  // зіставлень подій» — зіставлення подій пишуть у таблицю документа, а такі сутності пишуть у розрахунок/реєстр.
  // «Події» — лише для сутностей, що не йдуть у розрахунок чи реєстр; решта відкривається на «Читаннях».
  // ⚠ Потоки розрахунків вантажаться окремо: поки їх немає, ціль — `None`; вкладка, якої вже немає, падає на «Читання».
  // ⚠ Зіставлень ще не знаємо (запит іде) чи запит не вдався — вкладки немає: «Читання» відкриваються одразу, «Події» з'являються, щойно вони є.
  const hasEventMaps = (eventMaps.data?.maps.length ?? 0) > 0;
  const showEvents = target.kind !== 'Calc' && target.kind !== 'Registry' && hasEventMaps;
  const activeTab: EntityTab = pickedTab === 'events' && !showEvents ? 'reads' : (pickedTab ?? (showEvents ? 'events' : 'reads'));

  const chain: ChainNode[] = [
    {
      caption: t('sources.entityPage.chainPi'),
      title: connection?.code ?? entity.dataSourceCode,
      note: entity.code,
    },
    {
      caption: t('sources.entityPage.chainKey'),
      title: entity.keyAttribute ?? t('piflow.keyAttributeByPiId'),
      note: kind === 'TemplateView' || kind === 'EventTemplate' ? t('sources.entityPage.monthByStart') : null,
    },
  ];
  if (target.kind === 'Calc') {
    chain.push({
      caption: t('sources.cards.writesCalc'),
      title: target.label,
      note: null,
    });
    if (target.detail !== null)
      chain.push({
        caption: t('sources.entityPage.chainMethodology'),
        title: target.detail,
        note: null,
      });
  } else if (target.kind === 'Registry') {
    chain.push({
      caption: t('sources.cards.writesRegistry'),
      title: target.label,
      note: null,
    });
  } else {
    chain.push({
      caption: t('sources.cards.colWritesTo'),
      title: t('sources.cards.writesNothing'),
      note: null,
    });
  }

  return (
    <Stack gap="md" data-source-entity-page={entity.code}>
      <Text size="sm" c="dimmed">
        <Anchor component="button" type="button" size="sm" onClick={onBack} data-source-entity-back="">
          {t('sources.title')}
        </Anchor>
        {' › '}
        {/* ux-sources-panel: з'єднання в ланцюжку — посилання на його сторінку (`?panel=`), звідки сутність і відкрили. */}
        <Anchor component={Link} to={`?panel=${encodeURIComponent(connection?.code ?? entity.dataSourceCode)}`} size="sm" data-source-entity-connection="">
          {connection?.code ?? entity.dataSourceCode}
        </Anchor>
        {` › ${entity.code}`}
      </Text>
      <Group justify="space-between" wrap="nowrap">
        <Group gap="sm" wrap="nowrap" miw={0}>
          <Title order={1} size="h3" fw={500}>
            {sourceEntityLabel(entity)}
          </Title>
          {kind !== null && <KindBadge kind={kind} />}
          {!entity.isActive && <InactiveEntityChip code={entity.code} />}
        </Group>
        <Group gap="xs" wrap="nowrap">
          {canManage && (
            <SourceEntityActiveToggle
              entity={entity}
              calcLabel={target.kind === 'Calc' ? target.label : null}
              compact={false}
            />
          )}
          {mayCollect && (
            // fx-source-entity-active-toggle: вимкнена сутність не читається — кнопка недоступна, причина в підказці.
            <Hint label={t('sources.entityActive.collectDisabled')} disabled={entity.isActive} focusable={!entity.isActive}>
              <span>
                <Button
                  variant="default"
                  loading={collecting}
                  disabled={!entity.isActive}
                  onClick={() => onCollect(entity.id)}
                  data-source-entity-read=""
                >
                  {t('sources.entityPage.readNow')}
                </Button>
              </span>
            </Hint>
          )}
        </Group>
      </Group>

      <Group gap="xs" wrap="wrap" align="stretch" data-source-entity-chain="">
        {chain.map((node, index) => (
          <Fragment key={`${node.caption}:${String(index)}`}>
            {index > 0 && (
              <Text c="dimmed" size="lg" style={{ alignSelf: 'center' }} aria-hidden>
                →
              </Text>
            )}
            <Paper
              withBorder
              radius="md"
              px="sm"
              py="xs"
              miw={160}
              bg="var(--mantine-color-default-hover)"
              data-chain-node={index}
            >
              <Text size="xs" c="dimmed">
                {node.caption}
              </Text>
              <Text size="sm" fw={500}>
                {node.title}
              </Text>
              {node.note !== null && (
                <Text size="xs" c="dimmed">
                  {node.note}
                </Text>
              )}
            </Paper>
          </Fragment>
        ))}
      </Group>

      <Tabs
        value={activeTab}
        onChange={(value) => setPickedTab(value === 'events' || value === 'reads' ? value : null)}
        keepMounted={false}
      >
        <Tabs.List>
          {showEvents && (
            <Tabs.Tab value="events" data-source-entity-tab="events">
              {t('sources.entityPage.tabEvents')}
            </Tabs.Tab>
          )}
          <Tabs.Tab value="reads" data-source-entity-tab="reads">
            {t('sources.entityPage.tabReads')}
          </Tabs.Tab>
        </Tabs.List>
        {showEvents && (
          <Tabs.Panel value="events" pt="sm">
            <Box data-source-entity-events="">
              <Suspense fallback={<Skeleton h={320} />}>
                <PiEventsPanel entityId={entity.id} window={eventsWindow} />
              </Suspense>
            </Box>
          </Tabs.Panel>
        )}
        <Tabs.Panel value="reads" pt="sm">
          <Stack gap="sm">
            <Table variant="vertical" withRowBorders={false} layout="fixed" maw={640} data-source-entity-reads="">
              <Table.Tbody>
                <Table.Tr>
                  <Table.Th w={200} bg="transparent">
                    <Text size="sm" c="dimmed">
                      {t('sources.cards.colSchedule')}
                    </Text>
                  </Table.Th>
                  <Table.Td>
                    <Text size="sm">{canSchedule ? scheduleText(schedule) : '—'}</Text>
                  </Table.Td>
                </Table.Tr>
                <Table.Tr>
                  <Table.Th bg="transparent">
                    <Text size="sm" c="dimmed">
                      {t('sources.cards.colLastRead')}
                    </Text>
                  </Table.Th>
                  <Table.Td>
                    {entity.lastRun === null ? (
                      <Text size="sm" c="dimmed">
                        {t('sources.never')}
                      </Text>
                    ) : (
                      <Group gap="xs">
                        <StatusBadge kind="collectionRun" state={entity.lastRun.status} />
                        <Text size="sm">
                          <Timestamp value={entity.lastRun.finishedAt} />
                          {` · ${String(entity.lastRun.pointsRetrieved)}`}
                        </Text>
                      </Group>
                    )}
                  </Table.Td>
                </Table.Tr>
                <Table.Tr>
                  <Table.Th bg="transparent">
                    <Text size="sm" c="dimmed">
                      {t('sources.gap')}
                    </Text>
                  </Table.Th>
                  <Table.Td>
                    {/* Вимкнена сутність не збирається — її прогалина не дефект (як і в здоров'ї джерел). */}
                    {entity.oldestGap === null || !entity.isActive ? <Text size="sm">—</Text> : <Timestamp value={entity.oldestGap} />}
                  </Table.Td>
                </Table.Tr>
              </Table.Tbody>
            </Table>
            {/* Прочитані точки сутності — на сторінці «Дані PI» (`?entity=` — той самий параметр, що читає PiDataPage). */}
            <Text size="sm">
              <Anchor
                component={Link}
                to={`/admin/pi-data?entity=${String(entity.id)}`}
                size="sm"
                data-source-entity-pi-data=""
              >
                {t('sources.entityPage.openPiData')}
              </Anchor>
            </Text>
            {canManage && (
              <Group>
                <Button
                  size="xs"
                  variant="default"
                  onClick={() => legacy.open({ scope: { sourceEntityId: entity.id } })}
                  data-source-entity-convert-legacy=""
                >
                  {t('piBinding.legacy.open')}
                </Button>
              </Group>
            )}
            {legacy.modal}
          </Stack>
        </Tabs.Panel>
      </Tabs>
    </Stack>
  );
}
