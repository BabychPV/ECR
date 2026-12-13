import { useEffect, useMemo, useState, type JSX } from 'react';
import { Badge, Button, Checkbox, Group, Select, Stack, Table, Text } from '@mantine/core';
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

/** Усі місяці діапазону `from`…`to` (`yyyy-MM`), від давнього до свіжого. */
function monthsBetween(from: string, to: string): string[] {
  const result: string[] = [];
  let year = Number(from.slice(0, 4));
  let month = Number(from.slice(5, 7));
  const last = Number(to.slice(0, 4)) * 12 + Number(to.slice(5, 7));
  while (year * 12 + month <= last && result.length < 24) {
    result.push(`${String(year)}-${String(month).padStart(2, '0')}`);
    month += 1;
    if (month > 12) {
      month = 1;
      year += 1;
    }
  }

  return result;
}

/** Місяці, з яких можна обрати одне пробне читання: від «історії з» (не далі за 12 місяців назад) до поточного. */
export function dryRunPickable(historyFrom: string | null, now = new Date()): string[] {
  const toMonth = monthOf(now);
  const earliest = monthOf(new Date(now.getFullYear(), now.getMonth() - (MaxMonths - 1), 1));
  const from = historyFrom === null || historyFrom.length < 7 || historyFrom.slice(0, 7) < earliest ? earliest : historyFrom.slice(0, 7);

  return monthsBetween(from > toMonth ? toMonth : from, toMonth);
}

/**
 * Типовий місяць пробного читання — ОДИН: останній закритий (попередній календарний), а коли його немає в доступних
 * (історія починається цього місяця) — поточний. Дванадцять місяців — лише явним вибором людини (читання PI дороге).
 */
export function defaultDryRunMonth(historyFrom: string | null, now = new Date()): string {
  const pickable = dryRunPickable(historyFrom, now);
  const lastClosed = monthOf(new Date(now.getFullYear(), now.getMonth() - 1, 1));

  return pickable.includes(lastClosed) ? lastClosed : (pickable.at(-1) ?? monthOf(now));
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
  const full = dryRunMonths(historyFrom);
  const months = useMemo(() => dryRunPickable(historyFrom), [historyFrom]);
  const [picked, setPicked] = useState<string | null>(null);
  const [wholeRange, setWholeRange] = useState(false);
  const month = picked !== null && months.includes(picked) ? picked : defaultDryRunMonth(historyFrom);
  const range = wholeRange ? full : { fromMonth: month, toMonth: month };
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
      <Group gap="sm" wrap="wrap" align="flex-end">
        <Select
          size="xs"
          miw={130}
          label={t('piWizard.testReadMonthPick')}
          data={months}
          value={month}
          allowDeselect={false}
          disabled={wholeRange}
          onChange={(value) => setPicked(value)}
          comboboxProps={{ withinPortal: true }}
          data-wizard-test-read-month-picker=""
        />
        <Checkbox
          size="xs"
          checked={wholeRange}
          onChange={(event) => setWholeRange(event.currentTarget.checked)}
          label={t('piWizard.testReadWhole', { from: full.fromMonth, to: full.toMonth })}
          data-wizard-test-read-whole=""
        />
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
