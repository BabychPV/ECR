import { describe, expect, it } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import { NoLocalFlags } from '../cellState';
import { gridColumns } from '../DocumentGrid';

/**
 * The row label is visible in the document grid.
 *
 * ⛔ The defect this closes: the server COMPUTES AND LOCALIZES the label
 * (`GetTableSliceHandler`: `Label: r.Def?.LabelL10n.Get(language)`) and puts
 * it into the contract (`TableSliceDto.Label`) — while the document grid never read it
 * EVEN ONCE (`git grep "\.label"` over `features/grid` found nothing).
 * For a government form with fixed rows this means a table where rows
 * differ in nothing: a column of numbers and no sign of which is emissions
 * and which is fuel consumption. Only the template-version administrative screen showed the label —
 * one the operator never visits.
 *
 * ⚠ `gridColumns` is verified, not a mounted grid: this function
 * decides what goes into the markup, and an assertion about it does not depend on
 * whether jsdom can lay out a virtualized table.
 */

/** A slice with two rows; labels are set by the caller. */
function slice(labels: (string | null)[]): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [
      {
        code: 'C1',
        dataType: 'Decimal',
        defaultValue: null,
        displayFormat: null,
        header: 'C1',
        id: 1,
        isReadOnly: false,
        isRequired: false,
        isRequiredByMethodology: false,
        lookupRegistryDefId: null,
        ordinal: 0,
        unitId: null,
        unitSymbol: null,
      },
    ],
    rows: labels.map((label, index) => ({
      cells: { C1: index },
      isOrphaned: false,
      label,
      ordinal: index,
      rowKey: `r${index + 1}`,
      rowKind: 'Item',
      rowVersion: 'v1',
    })),
  };
}

/** A call with defaults, as the component itself does it. */
function columnsOf(dto: TableSliceDto) {
  return gridColumns(dto, false, NoLocalFlags, {}, { blocked: new Map(), warning: new Map() });
}

describe('підпис рядка в сітці', () => {
  it('фіксовані рядки дістають ПЕРШУ колонку з підписом', () => {
    const columns = columnsOf(slice(['Валові викиди', 'Витрата палива']));

    // ⛔ Specifically first: the label identifies the row, and the identifier belongs where the
    // eye starts reading. After it — the data columns, in their own order.
    expect(columns[0]?.prop).toBe('__rowLabel');
    expect(columns[1]?.prop).toBe('C1');
  });

  it('колонка підпису тільки для читання', () => {
    const columns = columnsOf(slice(['Валові викиди', null]));

    // ⚠ This is not document data but a structure description: the label can be edited exactly
    // where it is defined — in the template version.
    expect(columns[0]?.readonly).toBe(true);
  });

  it('таблиця без жодного підпису колонки не дістає', () => {
    const columns = columnsOf(slice([null, null]));

    // ⛔ Dynamic rows have no labels by construction. A column of purely
    // technical keys would take width from the data while explaining nothing.
    expect(columns).toHaveLength(1);
    expect(columns[0]?.prop).toBe('C1');
  });
});
