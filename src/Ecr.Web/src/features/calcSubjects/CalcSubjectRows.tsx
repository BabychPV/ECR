import { useMemo, useState, type JSX } from 'react';
import { Anchor, Group, Stack, Text, TextInput } from '@mantine/core';
import { Link } from 'react-router-dom';
import { useDebouncedValue } from '@mantine/hooks';
import { formatDecimal } from '@/shared/format';
import { t } from '@/shared/i18n';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import type { CalcSubjectResults } from './api';
import { displayUnit, groupResultRows, type RowGroup } from './streamModel';

/** Скільки згрупованих рядків малюється за раз (до 5 000 у періоді; решта — «Показати ще»). */
export const PageSize = 200;

interface CalcSubjectRowsProps {
  readonly results: CalcSubjectResults | undefined;
  readonly isPending: boolean;
  readonly error: unknown;
  readonly onRetry: () => void;
  readonly caption: string;
  /** Куди веде «Рядки у Звітних наборах»: вхід і дозвіл рядка показує вʼюха `rpt.cs_<Код>` звітного набору, не цей екран. */
  readonly reportDatasetsHref: string;
}

/**
 * Таблиця «ключ рядка | розраховане» (AC-5; вхід і дозвіл рядка — у Звітних наборах, див. посилання): результати прогону, зведені за ключем рядка джерела; фільтр за
 * ключем чи кодом виходу (з debounce — запиту немає, лише перелік у памʼяті), ліниве малювання DataTable, обрізання понад стелю.
 */
export function CalcSubjectRows({ results, isPending, error, onRetry, caption, reportDatasetsHref }: CalcSubjectRowsProps): JSX.Element {
  const [text, setText] = useState('');
  const [query] = useDebouncedValue(text.trim().toLowerCase(), 300);
  // ⛔ Сортування ОДИН раз при отриманні результатів (а не в таблиці на кожен набраний символ); таблиця малює лише порцію.
  const groups = useMemo(
    () =>
      results === undefined ? undefined : [...groupResultRows(results.items)].sort((a, b) => (a.key < b.key ? -1 : a.key > b.key ? 1 : 0)),
    [results],
  );
  const [limit, setLimit] = useState(PageSize);
  const shown = useMemo(
    () =>
      groups?.filter(
        (g) => query === '' || g.key.toLowerCase().includes(query) || g.outputs.some((o) => o.outputCode.toLowerCase().includes(query)),
      ),
    [groups, query],
  );
  const visible = useMemo(() => shown?.slice(0, limit), [shown, limit]);

  const columns: readonly DataTableColumn<RowGroup>[] = useMemo(
    () => [
      {
        key: 'row',
        label: t('flaring.col.row'),
        mono: true,
        sortable: false,
        render: (g) => (g.key === '' ? '—' : g.key),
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
                {displayUnit(o.unitCode) === '' ? '' : ` ${displayUnit(o.unitCode)}`}
              </Text>
            ))}
          </Stack>
        ),
      },
    ],
    [],
  );

  return (
    <Stack gap="xs" data-testid="extcalc-rows">
      <Group justify="space-between" align="flex-end" wrap="wrap">
        <TextInput
          label={t('extcalc.rows.filter')}
          placeholder={t('extcalc.rows.filterPlaceholder')}
          value={text}
          onChange={(e) => {
            setText(e.currentTarget.value);
            setLimit(PageSize);
          }}
          miw={280}
        />
        <Anchor component={Link} to={reportDatasetsHref} size="sm" data-testid="extcalc-rows-datasets">
          {t('extcalc.rows.inReportDatasets')}
        </Anchor>
      </Group>
      <DataTable<RowGroup>
        columns={columns}
        rows={visible}
        total={shown?.length}
        onShowMore={() => setLimit((n) => n + PageSize)}
        showMoreLabel={t('extcalc.rows.showMore')}
        rowKey={(g) => g.key}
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
