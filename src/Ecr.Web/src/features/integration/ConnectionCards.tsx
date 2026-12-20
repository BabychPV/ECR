import { useMemo, useState, type JSX } from 'react';
import { Anchor, Badge, Button, Group, Paper, Skeleton, Stack, Table, Text } from '@mantine/core';
import { useQueries, useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, SourceEntityStatus } from '@/api/types';
import type { CalcSubject } from '@/features/calcSubjects/api';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { Hint } from '@/shared/ui/Hint';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { useUrlState } from '@/shared/ui/useUrlState';
import { CredentialsStateBadge } from './CredentialsStateBadge';
import { listDataSources, type DataSource } from './dataSourceApi';
import { dataSourceName } from './dataSourceName';
import { DataSourcesQueryKey } from './dataSourcesKey';
import { KindBadge } from './piWizard/KindBadge';
import { LazyPiSourceWizard, supportsPiWizard } from './piWizard/LazyPiSourceWizard';
import { listCollectionSchedules, type CollectionSchedule } from './scheduleApi';
import { InactiveEntityChip } from './SourceEntityActiveToggle';
import { sourceEntityKind, sourceEntityLabel } from './sourceEntityKind';
import { chainIsEmpty, listStreams, readPipeline, readStream, streamReadKeys } from './streamReads';

/** Where an entity writes (the "Writes to" column). */
export interface WritesTo {
  readonly kind: 'Calc' | 'Registry' | 'None';
  readonly label: string;
  readonly detail: string | null;
}

/** "Writes to": external calculation stream (its `sourceEntityId`) → reference → not set. */
export function writesTo(
  entity: Pick<SourceEntityStatus, 'id' | 'registryDefId'>,
  streams: ReadonlyMap<number, CalcSubject>,
  registries: readonly RegistryDefDto[],
): WritesTo {
  const stream = streams.get(entity.id);
  if (stream !== undefined) {
    return {
      kind: 'Calc',
      label: stream.code,
      detail: stream.methodologyCode.length > 0 ? stream.methodologyCode : null,
    };
  }
  if (entity.registryDefId !== null && entity.registryDefId !== undefined) {
    const registry = registries.find((candidate) => candidate.id === entity.registryDefId);
    const name = registry === undefined ? String(entity.registryDefId) : localized(registry.nameL10n) || registry.code;

    return { kind: 'Registry', label: name, detail: null };
  }

  return { kind: 'None', label: '', detail: null };
}

/** Draft: the entity is created (e.g. by the wizard's probe read), but there is no schedule, reads or destination yet. */
export function isDraftEntity(
  entity: Pick<SourceEntityStatus, 'lastRun'>,
  target: WritesTo,
  schedule: CollectionSchedule | undefined,
): boolean {
  return entity.lastRun === null && target.kind === 'None' && schedule === undefined;
}

/** Schedule in human language; none — "manual only". */
export function scheduleText(schedule: CollectionSchedule | undefined): string {
  if (schedule === undefined) return t('piWizard.byHand');
  if (!schedule.isEnabled) return t('sources.cards.paused');
  if (schedule.cron === '0 0 * * * ?') return t('piWizard.everyHour');
  if (schedule.cron === '0 0 6 * * ?') return t('sources.cards.daily6');

  return schedule.cron;
}

/**
 * Connections as cards (layout 11.12, screen 1): under each — its entities with a "Writes to" column (where data is written),
 * the schedule, the last read and the state. "+ Add PI data" opens the wizard, "Edit connection" — the connection drawer
 * (`?panel=`), the entity name — its page (`?entity=`).
 */
export function ConnectionCards({
  entities,
  canManage,
  canSchedule,
  mayCollect,
  collectingId,
  onCollect,
}: {
  readonly entities: readonly SourceEntityStatus[];
  readonly canManage: boolean;
  readonly canSchedule: boolean;
  readonly mayCollect: boolean;
  readonly collectingId: number | null;
  readonly onCollect: (id: number) => void;
}): JSX.Element {
  const [, setPanel] = useUrlState('panel');
  const [, setEntity] = useUrlState('entity');
  const [wizardFor, setWizardFor] = useState<DataSource | null>(null);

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
  const streams = useStreamsBySourceEntity(canManage);

  if (connections.isPending) return <Skeleton h={160} />;
  const groups = connectionGroups(connections.data ?? [], entities);

  return (
    <Stack gap="md" data-connection-cards="">
      {connections.isError && <ErrorAlert error={connections.error} onRetry={() => void connections.refetch()} />}
      {groups.map(({ connection, own }) => {
        return (
          <Paper
            key={`${connection.code}:${String(connection.id)}`}
            withBorder
            radius="md"
            p="md"
            data-connection-card={connection.code}
          >
            <Group justify="space-between" wrap="nowrap" align="flex-start">
              <Group gap="xs" wrap="wrap" miw={0}>
                <Text fw={600} size="md">
                  {connection.id < 0 ? connection.code : dataSourceName(connection)}
                </Text>
                {connection.id > 0 && (
                  <>
                    <Badge variant="light" color="gray" tt="none">
                      {connection.transport}
                    </Badge>
                    {connection.isActive ? (
                      <Badge variant="light" color="statusSuccess" tt="none">
                        {t('sources.active')}
                      </Badge>
                    ) : (
                      <Badge variant="outline" color="gray" tt="none">
                        {t('sources.inactive')}
                      </Badge>
                    )}
                    <CredentialsStateBadge source={connection} />
                    <Text size="xs" c="dimmed" truncate="end" maw={420} title={connection.endpoint}>
                      {connection.catalog === null ? connection.endpoint : `${connection.endpoint} · ${connection.catalog}`}
                    </Text>
                  </>
                )}
              </Group>
              <Group gap="xs" wrap="nowrap">
                {connection.id > 0 && (
                  <Button
                    variant="default"
                    size="xs"
                    onClick={() => setPanel(connection.code)}
                    data-connection-edit={connection.code}
                  >
                    {t('sources.cards.edit')}
                  </Button>
                )}
                {canManage && supportsPiWizard(connection.transport) && (
                  <Button size="xs" onClick={() => setWizardFor(connection)} data-add-pi-data={connection.code}>
                    {t('piWizard.addPiData')}
                  </Button>
                )}
              </Group>
            </Group>

            {own.length === 0 ? (
              <Text size="sm" c="dimmed" mt="sm" data-connection-empty={connection.code}>
                {supportsPiWizard(connection.transport) ? t('sources.cards.emptyPi') : t('sources.cards.empty')}
              </Text>
            ) : (
              <Table.ScrollContainer minWidth={820} type="native" mt="sm">
                <Table verticalSpacing={6} data-connection-entities={connection.code}>
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>{t('sources.cards.colPi')}</Table.Th>
                      <Table.Th>{t('sources.cards.colWritesTo')}</Table.Th>
                      {canSchedule && <Table.Th w={150}>{t('sources.cards.colSchedule')}</Table.Th>}
                      <Table.Th w={200}>{t('sources.cards.colLastRead')}</Table.Th>
                      <Table.Th w={150}>{t('sources.cards.colState')}</Table.Th>
                      <Table.Th w={170}>{t('sources.gap')}</Table.Th>
                      <Table.Th w={100} />
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {own.map((entity) => {
                      const kind = sourceEntityKind(entity);
                      const target = writesTo(entity, streams, registries.data ?? []);
                      const schedule = schedules.data?.find((candidate) => candidate.sourceEntityId === entity.id);

                      return (
                        <Table.Tr
                          key={entity.id}
                          data-connection-entity={entity.code}
                          // ⛔ A screen reader does not see a grey badge as "disabled": an inactive row has a name with a word.
                          aria-label={
                            entity.isActive ? undefined : `${entity.displayName ?? entity.code} — ${t('sources.inactive')}`
                          }
                        >
                          <Table.Td>
                            {/* wrap: in a narrow column badges (draft, "Inactive") wrap instead of shrinking to "I…". */}
                            <Group gap="xs" wrap="wrap">
                              {kind !== null && <KindBadge kind={kind} size="xs" />}
                              {/* A link, not a button: the entity page is an address (`?entity=`), it can be opened in a new tab. */}
                              <Anchor
                                component={Link}
                                to={`?entity=${String(entity.id)}`}
                                size="sm"
                                data-entity-open={entity.code}
                              >
                                {sourceEntityLabel(entity)}
                              </Anchor>
                              {isDraftEntity(entity, target, schedule) && (
                                <Badge size="xs" variant="light" color="statusWarning" tt="none" data-entity-draft={entity.code}>
                                  {t('sources.cards.draft')}
                                </Badge>
                              )}
                              {!entity.isActive && <InactiveEntityChip code={entity.code} />}
                            </Group>
                          </Table.Td>
                          <Table.Td data-writes-to={target.kind}>
                            {target.kind === 'None' ? (
                              <Text size="sm" c="dimmed">
                                {t('sources.cards.writesNothing')}
                              </Text>
                            ) : (
                              <Text size="sm">
                                {target.kind === 'Calc' ? t('sources.cards.writesCalc') : t('sources.cards.writesRegistry')}{' '}
                                <Text span fw={600}>
                                  {target.label}
                                </Text>
                                {target.detail !== null && (
                                  <Text span c="dimmed">{` → ${t('sources.cards.methodology', { code: target.detail })}`}</Text>
                                )}
                              </Text>
                            )}
                          </Table.Td>
                          {canSchedule && (
                            <Table.Td>
                              <Text size="sm">{scheduleText(schedule)}</Text>
                            </Table.Td>
                          )}
                          <Table.Td>
                            {entity.lastRun === null ? (
                              <Text size="sm" c="dimmed">
                                {t('sources.never')}
                              </Text>
                            ) : (
                              <Text size="sm">
                                <Timestamp value={entity.lastRun.finishedAt} />
                                {` · ${String(entity.lastRun.pointsRetrieved)}`}
                              </Text>
                            )}
                          </Table.Td>
                          <Table.Td>
                            {entity.lastRun === null ? (
                              <Badge variant="light" color="statusWarning" tt="none">
                                {t('sources.cards.notReadYet')}
                              </Badge>
                            ) : (
                              <StatusBadge kind="collectionRun" state={entity.lastRun.status} />
                            )}
                          </Table.Td>
                          <Table.Td>
                            {/* A disabled entity is not collected — its gap is not a defect (as in source health). */}
                            {entity.oldestGap === null || !entity.isActive ? (
                              <Text size="sm" c="dimmed">
                                —
                              </Text>
                            ) : (
                              // ⚠ The hour is needed (not `dateOnly`): the freshest gap starts today.
                              <Badge color="statusError" variant="light" miw="fit-content" tt="none">
                                <Timestamp value={entity.oldestGap} />
                              </Badge>
                            )}
                          </Table.Td>
                          <Table.Td>
                            {mayCollect && (
                              // fx-source-entity-active-toggle: a disabled entity is not collected — the button is unavailable with a reason.
                              <Hint
                                label={t('sources.entityActive.collectDisabled')}
                                disabled={entity.isActive}
                                focusable={!entity.isActive}
                              >
                                <span>
                                  <Button
                                    size="xs"
                                    variant="default"
                                    loading={collectingId === entity.id}
                                    disabled={!entity.isActive}
                                    onClick={() => onCollect(entity.id)}
                                    data-entity-collect={entity.code}
                                  >
                                    {t('sources.collect')}
                                  </Button>
                                </span>
                              </Hint>
                            )}
                          </Table.Td>
                        </Table.Tr>
                      );
                    })}
                  </Table.Tbody>
                </Table>
              </Table.ScrollContainer>
            )}
          </Paper>
        );
      })}

      {wizardFor !== null && (
        <LazyPiSourceWizard
          dataSourceId={wizardFor.id}
          dataSourceCode={wizardFor.code}
          existing={entities.filter((entity) => entity.dataSourceId === wizardFor.id)}
          onClose={() => setWizardFor(null)}
          onCreated={(id) => setEntity(String(id))}
        />
      )}
    </Stack>
  );
}

/** A card without a connection in the list (no right to see connections, or it is deleted): `id` is negative. */
interface ConnectionGroup {
  readonly connection: DataSource;
  readonly own: readonly SourceEntityStatus[];
}

/** Connections with their entities; entities whose connection is not in the list — separate cards by code. */
export function connectionGroups(connections: readonly DataSource[], entities: readonly SourceEntityStatus[]): ConnectionGroup[] {
  const known = new Set(connections.map((connection) => connection.id));
  const groups: ConnectionGroup[] = connections.map((connection) => ({
    connection,
    own: entities.filter((entity) => entity.dataSourceId === connection.id),
  }));
  const orphans = new Map<number, SourceEntityStatus[]>();
  for (const entity of entities) {
    if (known.has(entity.dataSourceId)) continue;
    orphans.set(entity.dataSourceId, [...(orphans.get(entity.dataSourceId) ?? []), entity]);
  }
  for (const [id, own] of orphans) {
    const code = own[0]?.dataSourceCode ?? String(id);
    groups.push({ connection: orphanConnection(id, code), own });
  }

  return groups;
}

function orphanConnection(id: number, code: string): DataSource {
  return {
    id: -Math.abs(id) - 1,
    code,
    transport: '',
    isActive: true,
    endpoint: '',
    catalog: null,
  } as unknown as DataSource;
}

/** External calculation streams by input entity (`CalcSubjectStream.sourceEntityId`). */
export function useStreamsBySourceEntity(enabled: boolean): ReadonlyMap<number, CalcSubject> {
  const list = useQuery({
    queryKey: queryKeys.calcSubjects.list(),
    queryFn: listStreams,
    enabled,
  });
  const subjects = list.data?.items ?? [];
  // ⛔ Only real streams: `/stream` of a calculation without a stream — 404/empty (ExternalCalculationsPage keeps the same rule).
  // The chains — the same cache as the mini-chain in the external calculations list.
  const chains = useQueries({
    queries: subjects.map((subject) => ({
      queryKey: streamReadKeys.pipeline(subject.id),
      queryFn: () => readPipeline(subject.id),
      enabled,
      retry: false,
      staleTime: 300_000,
    })),
  });
  const streams = useQueries({
    queries: subjects.map((subject, index) => ({
      queryKey: streamReadKeys.stream(subject.id),
      queryFn: () => readStream(subject.id),
      enabled: enabled && chains[index]?.data !== undefined && !chainIsEmpty(chains[index]?.data),
      retry: false,
      staleTime: 300_000,
    })),
    combine: (results) => results.map((result) => result.data?.sourceEntityId ?? null),
  });

  return useMemo(() => {
    const result = new Map<number, CalcSubject>();
    streams.forEach((sourceEntityId, index) => {
      const subject = subjects[index];
      if (sourceEntityId !== null && subject !== undefined) result.set(sourceEntityId, subject);
    });

    return result;
  }, [subjects, streams]);
}
