import { Fragment, Suspense, useMemo, useState, type JSX } from 'react';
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
import { lazyPart } from '@/shared/ui/lazyPart';

/**
 * Entity events — the same panel as on the "PI data" page (stored events + the state of the link to rows). ⚠ Not
 * `source-events`: that list refuses a disabled entity (`404 sourceEntity`), while the entity page also opens
 * for a disabled one. A separate lazy chunk (`D-132`).
 */
const PiEventsPanel = lazyPart(() => import('@/features/piData/PiEventsPanel'));

/** Entity page tabs. */
type EntityTab = 'events' | 'reads';

/** "From where → where to" chain block. */
interface ChainNode {
  readonly caption: string;
  readonly title: string;
  readonly note: string | null;
}

/**
 * The collection entity page (layout 11.12, screen 6): the chain "PI → attributes → where we write → methodology" on top, below —
 * a full-width event table instead of a narrow side panel. Opened from the connection card (`?entity=<id>`).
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
  // The event window — the last 30 days (like the default "PI data" range); fixed for the time the page is shown.
  const eventsWindow = useMemo(() => presetWindow('30d', new Date()), []);
  const streams = useStreamsBySourceEntity(canManage);
  // ✎ fx-live-b87-meds AC-1 (tester b87; idea #1313): "Events" — only when the entity has event mappings. The same query and cache
  // key as in the "Events" panel, so opening the tab does not pay twice.
  const eventMaps = useQuery({
    queryKey: piEventMapsKey(entityId, eventsWindow),
    queryFn: () => fetchPiEventMaps(entityId, eventsWindow),
  });
  // ✎ D-603 step 10: "Switch to binding…" — this entity's mappings to one cell become cell bindings to PI.
  const legacy = useLegacyConvertModal();
  // The person's choice; `null` — the default tab (depends on where the entity writes — see `showEvents` below).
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
  // ⛔ Human (Live): an external-calculation or registry entity always opened on "Events" with an empty "no
  // event mappings" — event mappings write into a document table, while such entities write into a calculation/registry.
  // "Events" — only for entities that do not go into a calculation or registry; the rest opens on "Readings".
  // ⚠ Calculation streams load separately: until they are there, the target is `None`; a tab that is gone falls back to "Readings".
  // ⚠ Mappings are not known yet (the request is running) or the request failed — there is no tab: "Readings" opens at once, "Events" appears as soon as they exist.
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
        {/* ux-sources-panel: the connection in the chain — a link to its page (`?panel=`), from where the entity was opened. */}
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
            // fx-source-entity-active-toggle: a disabled entity is not read — the button is unavailable, the reason is in the hint.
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
                    {/* A disabled entity is not collected — its gap is not a defect (as in source health). */}
                    {entity.oldestGap === null || !entity.isActive ? <Text size="sm">—</Text> : <Timestamp value={entity.oldestGap} />}
                  </Table.Td>
                </Table.Tr>
              </Table.Tbody>
            </Table>
            {/* The entity's read points — on the "PI data" page (`?entity=` — the same parameter PiDataPage reads). */}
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
