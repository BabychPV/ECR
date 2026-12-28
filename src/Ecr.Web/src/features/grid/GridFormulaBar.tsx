import { useEffect, type JSX } from 'react';
import { Badge, Group, Text } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { CodeText } from '@/shared/ui/CodeText';
import { t } from '@/shared/i18n';
import { publishInspectedCell } from '@/features/documents/inspector/inspectedCell';
import { cellDisplayMemo } from './cellValue';
import { atLineStart } from './rowKeyText';
import { sinceSubmissionCellKey, type SinceSubmissionCells } from './sinceSubmissionMarks';
import { useFocusedCell, useIsLastFocusedSlice } from './focusStore';
import { formulaBarModel } from './formulaBar';
import type { TotalsEdit } from './gridTotals';
import type { MonthOfColumn } from './monthColumnStatus';

/**
 * Formula bar above the document grid (`UI-08`, `DIRECTIVE-15-FRONTEND.md` §3).
 *
 * ⛔ READ-ONLY. The template expression is edited where it is defined: in the template
 * version (`TemplateVersionPage`, formulas tab) and in the methodology; an input field
 * here would promise editing that this screen does not do and must not do
 * (`decide()` returns such a cell as `CalculatedCell`).
 *
 * ⛔ The component reads focus FROM THE STORE (`focusStore.ts`), not from a state prop:
 * otherwise every cursor move would repaint `DocumentGrid`, and with it the whole
 * column description on a 500×60 table. Only stable references arrive here:
 * slice, columns, row models, so exactly this line is repainted.
 *
 * ⚠ Why the expression text may be missing is explained in the `formulaBar.ts` comment:
 * the server does not return it in the slice. The formula bar says this in words instead of showing
 * an empty space that reads as "there is no formula".
 */
export interface GridFormulaBarProps {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly slice: TableSliceDto;
  /** Columns the grid received (with the label column, if present). */
  readonly columns: readonly { readonly prop?: string | number }[];
  /** Row models the grid received. */
  readonly rows: readonly Record<string, unknown>[];
  /** Name of the model property under which the row label lies. */
  readonly labelProp: string;
  /** Unsaved edits of the slice, key is `rowKey:columnCode`. */
  readonly pending?: ReadonlyMap<string, TotalsEdit>;
  /** Expression texts by column code; empty while the server does not return them. */
  readonly expressionByColumnCode?: ReadonlyMap<string, string>;
  /**
   * ✎ LAND-YEAR L7b (plan item 3): the month of each monthly column of the table (`useMonthColumnMonths`: `monthNumber` and the period
   * of the column from `submission-target`, the same cache as the header marks). A cell of such a column is published with
   * `ownerPeriodKey` = the period of its month; another column gives `null`. Not set means `null` for all (as before).
   */
  readonly columnMonths?: ReadonlyMap<string, MonthOfColumn>;
  /** The rows belong to the month `periodKey` whatever their columns (a table of source events). */
  readonly ownMonth?: boolean;
  /** ✎ DOCUX: value display by the same rule as the cell (`Lookup` shows the record name, not the id). */
  readonly displayOf?: (columnCode: string, value: unknown) => string | null;
  /** Cells of a submitted month whose value isn't the submitted one any more. */
  readonly changedSince?: SinceSubmissionCells | undefined;
}

export function GridFormulaBar(props: GridFormulaBarProps): JSX.Element {
  const focus = useFocusedCell(props.tableInstanceId, props.periodKey);
  const isLastFocused = useIsLastFocusedSlice(props.tableInstanceId, props.periodKey);

  const model = formulaBarModel({
    slice: props.slice,
    columns: props.columns,
    rows: props.rows,
    labelProp: props.labelProp,
    focus,
    ...(props.pending === undefined ? {} : { pending: props.pending }),
    ...(props.expressionByColumnCode === undefined
      ? {}
      : { expressionByColumnCode: props.expressionByColumnCode }),
    ...(props.displayOf === undefined ? {} : { displayOf: props.displayOf }),
  });

  // `UI-25`: the same cell goes to the History/Info tabs of the document
  // inspector (`inspectedCell.ts`). Publishing only; an empty focus does NOT reset the cell:
  // a click in the inspector takes focus from the grid, and the tab must not go dark because of this.
  //
  // ⛔ N3-02: ONLY the grid where the cursor was placed last publishes
  // (`useIsLastFocusedSlice`). An effect without dependencies runs in EVERY mounted
  // grid on every render, and after recalculation the "last" one was the one that
  // painted later, so the inspector jumped to a hidden table.
  const column = model === null ? undefined : props.slice.columns.find((c) => c.code === model.columnCode);
  useEffect(() => {
    if (!isLastFocused || model === null || column === undefined) return;
    publishInspectedCell({
      tableInstanceId: props.tableInstanceId,
      periodKey: props.periodKey,
      ownerPeriodKey: props.columnMonths?.get(model.columnCode)?.periodKey ?? (props.ownMonth === true ? props.periodKey : null),
      rowKey: model.rowKey,
      rowLabel: model.rowLabel,
      columnCode: model.columnCode,
      columnDefId: column.id,
      columnHeader: model.columnHeader,
      unitSymbol: model.unitSymbol,
      dataType: column.dataType,
      scale: column.scale ?? null,
      isCalculated: model.isCalculated,
      isReadOnly: column.isReadOnly,
      value: model.value,
      valueLabel: model.valueLabel,
      // ✎ DOCUX: "Calculated by / Read by": the origin of the column from the slice (D-577).
      provenance: { calculatedBy: column.calculatedBy ?? null, readBy: column.readBy ?? null },
    });
  });

  // The line is one row high (`gridToolbar.css`): what does not fit is in the `title`.
  const address =
    model === null
      ? ''
      : t('grid.formulaBarAddress', {
          row: atLineStart(model.rowLabel),
          column: model.unitSymbol === null ? model.columnHeader : `${model.columnHeader}, ${model.unitSymbol}`,
        });
  const value =
    model === null ? '' : model.value.length === 0 ? t('grid.formulaBarNoValue') : t('grid.formulaBarValue', { value: model.valueLabel ?? model.value });

  // The hint of the cell needs a mouse; the keyboard and touch read the submitted value here.
  const changed = model === null ? undefined : props.changedSince?.get(sinceSubmissionCellKey(model.rowKey, model.columnCode));
  const submitted =
    model === null || column === undefined
      ? undefined
      : changed?.submitted((value) => props.displayOf?.(model.columnCode, value) ?? cellDisplayMemo(column)(value));

  return (
    <Group
      gap="xs"
      wrap="nowrap"
      role="group"
      aria-label={t('grid.formulaBarLabel')}
      data-formula-bar={model === null ? 'empty' : 'cell'}
    >
      {model === null ? (
        <Text size="xs" c="dimmed">
          {t('grid.formulaBarEmpty')}
        </Text>
      ) : (
        <>
          {/* Cell address: the same "where am I" as the name box to the left of the
              Excel formula bar: row label plus column header.
              ✎ DOCUX: capitalized at the start ("Row 18", not "row 18"). */}
          <Text size="xs" c="dimmed" data-formula-bar-address="" title={address}>
            {address}
          </Text>

          {model.isCalculated && (
            <Badge size="xs" variant="light" data-formula-bar-calculated="">
              {t('grid.formulaBarCalculated')}
            </Badge>
          )}

          {/*
            ⛔ Three different statements, and none replaces another:
              - there is an expression: show it;
              - the cell is calculated and there is no expression: say that the
                server does not return it (`formulaBar.ts`), rather than stay silent;
              - an ordinary cell: show the value, like the Excel input field.
          */}
          {model.expression !== null ? (
            <span data-formula-bar-expression="" title={model.expression}>
              <CodeText>{model.expression}</CodeText>
            </span>
          ) : model.isCalculated ? (
            <Text size="xs" c="dimmed" data-formula-bar-no-expression="">
              {t('grid.formulaBarNoExpression')}
            </Text>
          ) : null}

          <Text size="xs" data-formula-bar-value="" title={value}>
            {value}
          </Text>

          {submitted !== undefined && (
            <Text size="xs" fw={600} data-formula-bar-submitted="" title={submitted}>
              {submitted}
            </Text>
          )}
        </>
      )}
    </Group>
  );
}
