import { useEffect, type JSX } from 'react';
import { Badge, Button, Group, Stack, Table, Text } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { SourceReadError } from './SourceReadError';
import { dryRunPiSource, type PiDryRun } from '../piWizardApi';
import { prepareEntity, type CreateEntity, type EntityInput, type SaveProgress } from './wizardSave';

/** Найбільше місяців за одне пробне читання (стеля сервера — 12). */
const MaxMonths = 12;

/** `yyyy-MM` місяця дати. */
function monthOf(date: Date): string {
  return `${String(date.getFullYear())}-${String(date.getMonth() + 1).padStart(2, '0')}`;
}

/**
 * Місяці пробного читання: від «історії з» до поточного, але не більше 12 останніх (стеля сервера). Без історії —
 * поточний місяць.
 */
export function dryRunMonths(historyFrom: string | null, now = new Date()): { readonly fromMonth: string; readonly toMonth: string } {
  const toMonth = monthOf(now);
  const earliest = monthOf(new Date(now.getFullYear(), now.getMonth() - (MaxMonths - 1), 1));
  const wanted = historyFrom === null || historyFrom.length < 7 ? toMonth : historyFrom.slice(0, 7);
  const fromMonth = wanted < earliest ? earliest : wanted > toMonth ? toMonth : wanted;

  return { fromMonth, toMonth };
}

/**
 * Пробне читання по місяцях (екран 5, AC-4): подій за місяць, суми колонок Value, незіставлені значення. Читання йде на
 * сервері по ВЖЕ заведеній сутності (`POST sources/{id}/dry-run`), тож кнопка спершу заводить сутність із колонками —
 * «Create» потім лише доробляє решту (той самий облік кроків). Прочитане не зберігається.
 */
export function TestReadPanel({
  input,
  historyFrom,
  progress,
  onProgress,
  createEntity,
  blocked,
  onPendingChange,
}: {
  readonly input: EntityInput;
  readonly historyFrom: string | null;
  readonly progress: SaveProgress;
  readonly onProgress: (progress: SaveProgress) => void;
  /** Спільне з «Create» заведення сутності (одна обіцянка на майстер). */
  readonly createEntity: CreateEntity;
  /** «Create» іде — читання чекає: обидва заводять ту саму сутність. */
  readonly blocked: boolean;
  readonly onPendingChange: (pending: boolean) => void;
}): JSX.Element {
  const range = dryRunMonths(historyFrom);
  const read = useMutation({
    meta: { handled: true },
    mutationFn: async (): Promise<PiDryRun> => {
      const entityId = await prepareEntity(input, progress, onProgress, createEntity);

      return dryRunPiSource(entityId, range);
    },
  });
  const loading = usePendingLoading(read.isPending);
  useEffect(() => {
    onPendingChange(read.isPending);
  }, [read.isPending, onPendingChange]);
  useEffect(() => () => onPendingChange(false), [onPendingChange]);

  return (
    <Stack gap="xs" data-wizard-test-read-panel="">
      <Group gap="sm" wrap="wrap">
        <Button
          size="xs"
          variant="default"
          loading={loading}
          disabled={blocked}
          onClick={() => {
            if (!read.isPending && !blocked) read.mutate();
          }}
          data-wizard-test-read-run=""
        >
          {t('piWizard.testReadRun')}
        </Button>
        <Text size="xs" c="dimmed">
          {t('piWizard.testReadRange', { from: range.fromMonth, to: range.toMonth })}
        </Text>
      </Group>
      {read.error !== null && <SourceReadError error={read.error} onRetry={() => read.mutate()} />}
      {read.data !== undefined && <DryRunTable result={read.data} />}
      {read.data === undefined && read.error === null && (
        <Text size="xs" c="dimmed">
          {t('piWizard.testReadHint')}
        </Text>
      )}
    </Stack>
  );
}

function DryRunTable({ result }: { readonly result: PiDryRun }): JSX.Element {
  return (
    <Stack gap="xs" data-wizard-test-read-result={result.sourceEntityId}>
      <Table.ScrollContainer minWidth={480} type="native">
        <Table verticalSpacing={4} withTableBorder>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('piWizard.testReadMonth')}</Table.Th>
              <Table.Th ta="right">{t('piWizard.testReadEvents')}</Table.Th>
              <Table.Th>{t('piWizard.testReadSums')}</Table.Th>
              <Table.Th>{t('piWizard.testReadUnmatched')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {result.months.map((month) => (
              <Table.Tr key={month.month} data-wizard-test-read-month={month.month}>
                <Table.Td>
                  <Text size="sm">{month.month}</Text>
                </Table.Td>
                <Table.Td ta="right">
                  <Group gap="xs" justify="flex-end" wrap="nowrap">
                    <Text size="sm">{formatNumber(month.events)}</Text>
                    {month.truncated && (
                      <Badge size="xs" variant="light" color="statusWarning" tt="none">
                        {t('piWizard.testReadTruncated', { max: formatNumber(result.maxEventsPerMonth) })}
                      </Badge>
                    )}
                  </Group>
                </Table.Td>
                <Table.Td>
                  <Text size="sm">
                    {month.sums.length === 0 ? '—' : month.sums.map((sum) => `${sum.ecrName}: ${sum.sum}`).join(' · ')}
                  </Text>
                </Table.Td>
                <Table.Td>
                  {month.unmatched.length === 0 ? (
                    <Text size="sm" c="dimmed">
                      —
                    </Text>
                  ) : (
                    <Text size="sm" c="statusWarning">
                      {month.unmatched
                        .map((item) => `${item.ecrName}: ${item.values.slice(0, 3).join(', ')}${item.values.length > 3 ? '…' : ''}`)
                        .join(' · ')}
                    </Text>
                  )}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
      <Text size="xs" c="dimmed">
        {t('piWizard.testReadMeta', { ms: formatNumber(result.elapsedMs), zone: result.timeZoneId })}
      </Text>
    </Stack>
  );
}
