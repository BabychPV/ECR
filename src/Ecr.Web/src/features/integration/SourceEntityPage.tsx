import { Fragment, type JSX } from 'react';
import { Anchor, Box, Button, Group, Paper, Skeleton, Stack, Table, Tabs, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, SourceEntityStatus } from '@/api/types';
import { fetchSourceEventMaps } from '@/features/sources/sourceEventsApi';
import { fetchDocuments, SourceEventsKeys } from '@/features/sources/sourceEventsData';
import { SourceEventsTable } from '@/features/sources/SourceEventsTable';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { scheduleText, useStreamsBySourceEntity, writesTo } from './ConnectionCards';
import { listDataSources } from './dataSourceApi';
import { DataSourcesQueryKey } from './dataSourcesKey';
import { KindBadge } from './piWizard/KindBadge';
import { listCollectionSchedules } from './scheduleApi';
import { SourceEntitiesQueryKey } from './sourceEntityApi';
import { sourceEntityKind, sourceEntityLabel } from './sourceEntityKind';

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
  const maps = useQuery({
    queryKey: SourceEventsKeys.maps(entityId),
    queryFn: () => fetchSourceEventMaps(entityId),
  });
  const documents = useQuery({
    queryKey: SourceEventsKeys.documents,
    queryFn: fetchDocuments,
  });
  const streams = useStreamsBySourceEntity(canManage);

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
        {` › ${connection?.code ?? entity.dataSourceCode} › ${entity.code}`}
      </Text>
      <Group justify="space-between" wrap="nowrap">
        <Group gap="sm" wrap="nowrap" miw={0}>
          <Title order={1} size="h3" fw={500}>
            {sourceEntityLabel(entity)}
          </Title>
          {kind !== null && <KindBadge kind={kind} />}
        </Group>
        {mayCollect && (
          <Button variant="default" loading={collecting} onClick={() => onCollect(entity.id)} data-source-entity-read="">
            {t('sources.entityPage.readNow')}
          </Button>
        )}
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

      <Tabs defaultValue="events" keepMounted={false}>
        <Tabs.List>
          <Tabs.Tab value="events">{t('sources.entityPage.tabEvents')}</Tabs.Tab>
          <Tabs.Tab value="reads">{t('sources.entityPage.tabReads')}</Tabs.Tab>
        </Tabs.List>
        <Tabs.Panel value="events" pt="sm">
          {maps.isError && <ErrorAlert error={maps.error} onRetry={() => void maps.refetch()} />}
          <Box data-source-entity-events="">
            <SourceEventsTable
              sourceEntityId={entity.id}
              maps={maps.data ?? []}
              documents={documents.data?.items ?? []}
              canManage={false}
              onCreateMap={() => undefined}
            />
          </Box>
        </Tabs.Panel>
        <Tabs.Panel value="reads" pt="sm">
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
                  {entity.oldestGap === null ? <Text size="sm">—</Text> : <Timestamp value={entity.oldestGap} />}
                </Table.Td>
              </Table.Tr>
            </Table.Tbody>
          </Table>
        </Tabs.Panel>
      </Tabs>
    </Stack>
  );
}
