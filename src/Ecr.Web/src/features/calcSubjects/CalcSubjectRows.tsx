import { useMemo, useState, type JSX } from 'react';
import { Anchor, Group, Stack, Text, TextInput } from '@mantine/core';
import { Link } from 'react-router-dom';
import { useDebouncedValue } from '@mantine/hooks';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { UnitRef } from '@/api/types';
import { formatDecimal } from '@/shared/format';
import { t } from '@/shared/i18n';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import type { CalcSubjectResults } from './api';
import { displayUnit, groupResultRows, type RowGroup } from './streamModel';

/** How many grouped rows are rendered at a time (up to 5 000 in a period; the rest — «Show more»). */
export const PageSize = 200;

interface CalcSubjectRowsProps {
  readonly results: CalcSubjectResults | undefined;
  readonly isPending: boolean;
  readonly error: unknown;
  readonly onRetry: () => void;
  readonly caption: string;
  /** Where «Rows in Report sets» leads: the row input and permit are shown by the report-set view `rpt.cs_<Code>`, not by this screen. */
  readonly reportDatasetsHref: string;
}

/**
 * Table «row key | calculated» (AC-5; the row input and permit are in Report sets, see the link): run results grouped by the source row key; filter by
 * key or output code (debounced — no request, just a list in memory), lazy DataTable rendering, truncation above the ceiling.
 */
export function CalcSubjectRows({ results, isPending, error, onRetry, caption, reportDatasetsHref }: CalcSubjectRowsProps): JSX.Element {
  const [text, setText] = useState('');
  const [query] = useDebouncedValue(text.trim().toLowerCase(), 300);
  // ⛔ Sort ONCE when results arrive (not in the table on every typed character); the table renders only a portion.
  const groups = useMemo(
    () =>
      results === undefined ? undefined : [...groupResultRows(results.items)].sort((a, b) => (a.key < b.key ? -1 : a.key > b.key ? 1 : 0)),
    [results],
  );
  const [limit, setLimit] = useState(PageSize);
  const units = useQuery({ queryKey: queryKeys.units.all(), queryFn: () => apiFetch<UnitRef[]>('/api/v1/units') }).data;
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
            {g.outputs.map((o) => {
              const unit = displayUnit(o.unitCode, units ?? []);

              return (
                <Text key={o.outputCode} size="sm" data-output={o.outputCode}>
                  <Text span ff="monospace" size="sm">
                    {o.outputCode}
                  </Text>
                  {': '}
                  {formatDecimal(o.value) ?? '—'}
                  {unit === '' ? '' : ` ${unit}`}
                </Text>
              );
            })}
          </Stack>
        ),
      },
    ],
    [units],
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
