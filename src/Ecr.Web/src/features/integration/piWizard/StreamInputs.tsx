import { useState, type JSX } from 'react';
import { Button, Group, Paper, Stack, Table, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { SourceEntityStatus } from '@/api/types';
import type { CalcSubject } from '@/features/calcSubjects/api';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { Timestamp } from '@/shared/ui/Timestamp';
import { listDataSources } from '../dataSourceApi';
import { DataSourcesQueryKey } from '../dataSourcesKey';
import { SourceEntitiesQueryKey } from '../sourceEntityApi';
import { sourceEntityLabel } from '../sourceEntityKind';
import { chainIsEmpty, readPipeline, readStream, readSyncState, streamReadKeys } from '../streamReads';
import { LazyPiSourceWizard, supportsPiWizard } from './LazyPiSourceWizard';

/**
 * "Inputs" of an external calculation stream (layout 11.12, screen 7): where the stream gets PI data and "+ Add input from PI" —
 * the same wizard, step 3 preset on this stream. The link is two-way: from the source — the "Writes to" column.
 */
export function StreamInputs({ subject }: { readonly subject: CalcSubject }): JSX.Element | null {
  const session = useSession();
  // A stream input is a stream write: the same right as editing and syncing the stream (SRC-4: Integration.Manage and
  // Calculation.ManageSourceBinding); in the "on behalf of" mode — view only.
  const canManage =
    can(session.data, 'Integration.Manage') &&
    can(session.data, 'Calculation.ManageSourceBinding') &&
    session.data?.isSimulation !== true;
  const [adding, setAdding] = useState(false);

  // ⛔ `/stream` — only for a real stream (a non-empty chain): otherwise a 404 in the console (the chain cache is the same as in the drawer).
  const chain = useQuery({
    queryKey: streamReadKeys.pipeline(subject.id),
    queryFn: () => readPipeline(subject.id),
    retry: false,
  });
  const stream = useQuery({
    queryKey: streamReadKeys.stream(subject.id),
    queryFn: () => readStream(subject.id),
    retry: false,
    enabled: chain.data !== undefined && !chainIsEmpty(chain.data),
  });
  // ✎ fx-live-b72-meds (AC-3): the stream's "last read" — also the stream sync time, not only the entity's collection (lastRun is empty when
  // rows arrived by stream sync). The same key and address as in the stream drawer (`streamReads.test.ts` checks the keys).
  const syncState = useQuery({
    queryKey: streamReadKeys.syncState(subject.id),
    queryFn: () => readSyncState(subject.id),
    retry: false,
    enabled: stream.data !== undefined,
  });
  const entities = useQuery({
    queryKey: SourceEntitiesQueryKey,
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
    enabled: canManage,
  });
  const connections = useQuery({
    queryKey: DataSourcesQueryKey,
    queryFn: listDataSources,
    enabled: canManage,
  });

  if (stream.data === undefined) return null;
  const input = entities.data?.find((entity) => entity.id === stream.data.sourceEntityId);
  const connection = connections.data?.find((candidate) => candidate.id === stream.data.dataSourceId);
  const ranAt = input?.lastRun?.finishedAt ?? null;
  const lastRead = ranAt ?? input?.readElsewhereAt ?? syncState.data?.lastSyncAt ?? null;
  // F369: the synchronisation keeps one time, that of its last try, also when it failed.
  const failed =
    ranAt !== null
      ? input?.lastRun?.status === 'Failed'
      : input?.readElsewhereAt != null
        ? input.readElsewhereFailed === true
        : syncState.data?.lastStatus === 'Failed';

  return (
    <Paper withBorder radius="md" p="sm" mb="md" data-stream-inputs={subject.code}>
      <Stack gap="xs">
        <Title order={3} size="h5" fw={500}>
          {t('piWizard.inputs')}
        </Title>
        <Table verticalSpacing={4}>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('piWizard.inputsFrom')}</Table.Th>
              <Table.Th>{t('piWizard.inputsTemplate')}</Table.Th>
              <Table.Th>{t('sources.cards.colLastRead')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            <Table.Tr data-stream-input={input?.code ?? stream.data.sourceEntityId}>
              <Table.Td>
                <Text size="sm">{connection?.code ?? subject.dataSourceCode}</Text>
              </Table.Td>
              <Table.Td>
                <Text size="sm">{input === undefined ? String(stream.data.sourceEntityId) : sourceEntityLabel(input)}</Text>
              </Table.Td>
              <Table.Td>
                {lastRead === null ? (
                  <Text size="sm" c="dimmed">
                    {t('sources.never')}
                  </Text>
                ) : (
                  <Text size="sm">
                    <Timestamp value={lastRead} />
                    {failed && (
                      <Text span display="block" size="xs" c="statusError" data-stream-input-failed="">
                        {t('sources.page.lastFailed')}
                      </Text>
                    )}
                  </Text>
                )}
              </Table.Td>
            </Table.Tr>
          </Table.Tbody>
        </Table>
        {canManage && connection !== undefined && supportsPiWizard(connection.transport) && (
          <Group gap="sm">
            <Button size="xs" onClick={() => setAdding(true)} data-add-stream-input={subject.code}>
              {t('piWizard.addInput')}
            </Button>
            <Text size="xs" c="dimmed">
              {t('piWizard.addInputHint')}
            </Text>
          </Group>
        )}
      </Stack>
      {adding && connection !== undefined && (
        <LazyPiSourceWizard
          dataSourceId={connection.id}
          dataSourceCode={connection.code}
          existing={(entities.data ?? []).filter((entity) => entity.dataSourceId === connection.id)}
          presetStream={subject.id}
          onClose={() => setAdding(false)}
        />
      )}
    </Paper>
  );
}
