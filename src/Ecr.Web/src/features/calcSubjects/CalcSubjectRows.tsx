import { useMemo, useState, type JSX } from 'react';
import { Group, Stack, Text, TextInput } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { formatDecimal } from '@/shared/format';
import { t } from '@/shared/i18n';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import type { CalcSubjectResults } from './api';
import { groupResultRows, type RowGroup } from './streamModel';

interface CalcSubjectRowsProps {
  readonly results: CalcSubjectResults | undefined;
  readonly isPending: boolean;
  readonly error: unknown;
  readonly onRetry: () => void;
  readonly caption: string;
  /** Чи віддає сервер рядки з входом і дозволом (PR integ-calc-pi-2b); доти колонки «Вхід» і «Дозвіл» — «ще недоступно». */
  readonly hasInputAndPermit?: boolean;
}

/**
 * Таблиця рядків «вхід | розраховане | дозвіл» (AC-5): результати прогону, зведені за ключем рядка джерела; фільтр за
 * ключем чи кодом виходу (з debounce — запиту немає, лише перелік у памʼяті), ліниве малювання DataTable, обрізання понад стелю.
 * Колонки «Вхід» і «Дозвіл» читаються з рядків, яких основний контракт ще не віддає: це видно в тексті, а не вигадується.
 */
export function CalcSubjectRows({ results, isPending, error, onRetry, caption, hasInputAndPermit = false }: CalcSubjectRowsProps): JSX.Element {
  const [text, setText] = useState('');
  const [query] = useDebouncedValue(text.trim().toLowerCase(), 300);
  const groups = useMemo(() => (results === undefined ? undefined : groupResultRows(results.items)), [results]);
  const shown = useMemo(
    () =>
      groups?.filter(
        (g) => query === '' || g.key.toLowerCase().includes(query) || g.outputs.some((o) => o.outputCode.toLowerCase().includes(query)),
      ),
    [groups, query],
  );

  const columns: readonly DataTableColumn<RowGroup>[] = useMemo(
    () => [
      { key: 'row', label: t('flaring.col.row'), mono: true, sortValue: (g) => g.key, render: (g) => g.key === '' ? '—' : g.key },
      {
        key: 'input',
        label: t('extcalc.rows.input'),
        sortable: false,
        render: () => (
          <Text span size="sm" c="dimmed" title={hasInputAndPermit ? undefined : t('extcalc.rows.notAvailable')}>
            —
          </Text>
        ),
      },
      {
        key: 'calculated',
        label: t('extcalc.rows.calculated'),
        sortable: false,
        render: (g) => (
          <Stack gap="xs">
            {g.outputs.map((o) => (
              <Text key={o.outputCode} size="sm" data-output={o.outputCode}>
                <Text span ff="monospace" size="sm">
                  {o.outputCode}
                </Text>
                {': '}
                {formatDecimal(o.value) ?? '—'}
                {o.unitCode === undefined || o.unitCode === '' ? '' : ` ${o.unitCode}`}
              </Text>
            ))}
          </Stack>
        ),
      },
      {
        key: 'permit',
        label: t('extcalc.rows.permit'),
        sortable: false,
        render: () => (
          <Text span size="sm" c="dimmed" title={hasInputAndPermit ? undefined : t('extcalc.rows.notAvailable')}>
            —
          </Text>
        ),
      },
    ],
    [hasInputAndPermit],
  );

  return (
    <Stack gap="xs" data-testid="extcalc-rows">
      <Group justify="space-between" align="flex-end" wrap="wrap">
        <TextInput
          label={t('extcalc.rows.filter')}
          placeholder={t('extcalc.rows.filterPlaceholder')}
          value={text}
          onChange={(e) => setText(e.currentTarget.value)}
          miw={280}
        />
        {!hasInputAndPermit && (
          <Text size="sm" c="dimmed" maw={420} data-testid="extcalc-rows-note">
            {t('extcalc.rows.notAvailable')}
          </Text>
        )}
      </Group>
      <DataTable<RowGroup>
        columns={columns}
        rows={shown}
        rowKey={(g) => g.key}
        defaultSort={{ key: 'row', direction: 'asc' }}
        isPending={isPending}
        error={error}
        onRetry={onRetry}
        emptyTitle={t('flaring.noResults')}
        filtered={query !== ''}
        noMatchTitle={t('extcalc.rows.noMatch')}
        onClearFilters={() => setText('')}
        clearFiltersLabel={t('filters.clear')}
        height={420}
        caption={caption}
        captionHidden
      />
    </Stack>
  );
}
