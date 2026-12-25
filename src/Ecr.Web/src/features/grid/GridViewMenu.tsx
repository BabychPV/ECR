import { useEffect, useMemo, useRef, type JSX, type RefObject } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ActionIcon, Badge, Button, Group, Stack } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showApiError } from '@/shared/ui/notify';
import { columnTitles, titleText } from './columnTitle';
import { FrozenColumnsSelect } from './FrozenColumnsSelect';
import { manualIndexOf } from './manualIndex';
import { stepLocal, stepManual, type ManualCell } from './paging/manualCells';
import { manualCountOptions } from './paging/manualCount';

/*
 * ⛔ Grid chunk budget (`check-bundle-budget.mjs`): the content of the "View ▾" menu (column pinning, "manual
 * values only", reset widths — ✎ AC-5 item 3) is a LAZY module: the dropdown draws it only when open.
 */
export interface GridViewMenuProps {
  /** The columns of the grid as they stand, the row names first when there are any. */
  readonly columns: readonly { readonly prop: unknown; readonly name?: unknown }[];
  /** Their groups and months: told beside a name in the choice of frozen columns. */
  readonly titlesOf: Pick<TableSliceDto, 'columns' | 'headerGroups'> | undefined;
  readonly months: ReadonlyMap<string, { readonly monthNumber: number }>;
  readonly frozenOverride: number | undefined;
  readonly onFrozenChange: (override: number | undefined) => void;
  /** ✎ D-461: the manual-values filter — only for tables with column/cell formulas (`formulaOverride`). */
  readonly manualFilter: boolean;
  readonly filteringManual: boolean;
  readonly manualOnly: boolean;
  /** A table of one page: its manual cells are all here; `null` - a longer one: the server counts them and finds the next. */
  readonly slice: TableSliceDto | null | undefined;
  readonly table: { readonly documentId: number; readonly tableInstanceId: number; readonly periodKey: number };
  /** The cell the steps stand on; the menu is mounted only while open. */
  readonly manualCursor: RefObject<ManualCell | null>;
  readonly onToggleManual: () => void;
  readonly onGoTo: (cell: { readonly rowKey: string; readonly columnCode: string; readonly position?: number }) => void;
  readonly canResetWidths: boolean;
  readonly onResetWidths: () => void;
}

export default function GridViewMenu({
  columns,
  titlesOf,
  months,
  frozenOverride,
  onFrozenChange,
  manualFilter,
  filteringManual,
  manualOnly,
  slice,
  table,
  manualCursor,
  onToggleManual,
  onGoTo,
  canResetWidths,
  onResetWidths,
}: GridViewMenuProps): JSX.Element {
  const client = useQueryClient();
  const columnNames = useMemo(() => {
    const titles = columnTitles(titlesOf?.columns ?? [], titlesOf?.headerGroups, months);

    return columns.map((column) => titleText(titles.get(String(column.prop))) || String(column.name ?? ''));
  }, [columns, titlesOf, months]);
  const manualCells = useMemo(() => (slice === null ? null : manualIndexOf(slice).cells), [slice]);
  const { documentId, tableInstanceId, periodKey } = table;
  const counted = useQuery({ ...manualCountOptions(documentId, tableInstanceId, periodKey), enabled: manualFilter && manualCells === null });
  const manualCount = manualCells?.length ?? counted.data?.count ?? 0;
  const { error } = counted;
  useEffect(() => {
    if (error !== null) showApiError(error);
  }, [error]);

  // One step after another: two quick clicks are two steps, each from where the one before it arrived.
  const last = useRef<Promise<void>>(Promise.resolve());
  const onStepManual = (step: 1 | -1): void => {
    last.current = last.current
      .then(async () => {
        const from = manualCursor.current;
        const cell = manualCells === null ? await stepManual(client, documentId, { tableInstanceId, periodKey }, step, from) : stepLocal(manualCells, step, from);
        if (cell === null) return;
        manualCursor.current = cell;
        onGoTo({ rowKey: cell.rowKey, columnCode: cell.columnCode, ...(cell.position === undefined ? {} : { position: cell.position }) });
      })
      .catch(showApiError);
  };

  return (
    <Stack gap="xs" align="flex-start">
      <FrozenColumnsSelect columnNames={columnNames} override={frozenOverride} onChange={onFrozenChange} />
      {/* ✎ D-461: the "Only rows with manual values" filter with a counter and navigation between manual cells. */}
      {manualFilter && (
        <Group gap="xs" wrap="nowrap" data-manual-filter="">
          <Button
            variant={filteringManual ? 'filled' : 'default'}
            aria-pressed={filteringManual}
            disabled={manualCount === 0 && !manualOnly}
            onClick={onToggleManual}
            rightSection={
              <Badge size="sm" variant={filteringManual ? 'white' : 'light'} data-manual-count={manualCount}>
                {t('grid.formulaOverride.manualCount', { count: manualCount })}
              </Badge>
            }
            data-manual-only-toggle=""
          >
            {t('grid.formulaOverride.filterManual')}
          </Button>
          {manualCount > 0 && (
            <>
              <ActionIcon variant="default" aria-label={t('grid.formulaOverride.previousManual')} title={t('grid.formulaOverride.previousManual')} onClick={() => onStepManual(-1)} data-manual-prev="">
                ‹
              </ActionIcon>
              <ActionIcon variant="default" aria-label={t('grid.formulaOverride.nextManual')} title={t('grid.formulaOverride.nextManual')} onClick={() => onStepManual(1)} data-manual-next="">
                ›
              </ActionIcon>
            </>
          )}
        </Group>
      )}
      {canResetWidths && (
        <Button variant="default" onClick={onResetWidths}>
          {t('grid.columnWidths.reset')}
        </Button>
      )}
    </Stack>
  );
}
