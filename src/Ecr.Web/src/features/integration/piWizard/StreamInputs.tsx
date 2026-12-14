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
 * «Inputs» потоку зовнішнього розрахунку (макет 11.12, екран 7): звідки потік бере дані PI і «+ Add input from PI» —
 * той самий майстер, крок 3 заздалегідь на цьому потоці. Зв'язок двосторонній: з джерела — колонка «Writes to».
 */
export function StreamInputs({ subject }: { readonly subject: CalcSubject }): JSX.Element | null {
  const session = useSession();
  // Вхід потоку — запис потоку: те саме право, що й редагування й синк потоку (SRC-4: Integration.Manage і
  // Calculation.ManageSourceBinding); у режимі «від імені» — лише перегляд.
  const canManage =
    can(session.data, 'Integration.Manage') &&
    can(session.data, 'Calculation.ManageSourceBinding') &&
    session.data?.isSimulation !== true;
  const [adding, setAdding] = useState(false);

  // ⛔ `/stream` — лише для справжнього потоку (непорожній ланцюг): інакше 404 у консолі (кеш ланцюга — той самий, що в шторці).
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
  // ✎ fx-live-b72-meds (AC-3): «останнє читання» потоку — і час синку потоку, а не лише збору сутності (lastRun порожній, коли
  // рядки прийшли синком потоку). Ті самі ключ і адреса, що в шторці потоку (`streamReads.test.ts` звіряє ключі).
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
  const lastRead = input?.lastRun?.finishedAt ?? syncState.data?.lastSyncAt ?? null;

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
