import { afterEach, describe, expect, it } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { GridFormulaBar } from '../GridFormulaBar';
import { publishFocus, resetFocus } from '../focusStore';

/**
 * Formula bar on screen (`UI-08`).
 *
 * ⛔ Focus comes from the STORE (`focusStore.ts`), not via a prop: this is exactly
 * what is verified — the component updates from a focus publication, with no
 * redraw of the grid around it.
 *
 * ⚠ The catalog is not loaded in the test (the same case as in
 * `gridColumns.requiredIndicator.test.ts`): `t()` returns the marked key, and
 * the assertions look at the key. The human text is carried by `09-seed.sql`.
 */

function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'C1',
    header: 'Викиди',
    dataType: 'Decimal',
    ordinal: 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    displayFormat: null,
    defaultValue: null,
    lookupRegistryDefId: null,
    unitId: null,
    unitSymbol: null,
    ...overrides,
  };
}

const Slice: TableSliceDto = {
  tableInstanceId: 7,
  periodKey: 202609,
  columns: [column({ id: 1, code: 'C1' }), column({ id: 2, code: 'F1', dataType: 'Formula' })],
  rows: [
    {
      rowKey: 'r1',
      ordinal: 1,
      rowKind: 'Item',
      label: 'Діоксид вуглецю',
      rowVersion: '0x01',
      cells: { C1: '5', F1: '12.5' },
      isOrphaned: false,
    },
  ],
  cellPermissions: {},
  cellConfirmations: {},
};

const GridColumns = [{ prop: 'C1' }, { prop: 'F1' }];
const GridRows = [{ __rowKey: 'r1', __rowLabel: 'Діоксид вуглецю', C1: '5', F1: '12.5' }];

function show(expressions?: ReadonlyMap<string, string>): void {
  render(
    <MantineProvider>
      <GridFormulaBar
        tableInstanceId={7}
        periodKey={202609}
        slice={Slice}
        columns={GridColumns}
        rows={GridRows}
        labelProp="__rowLabel"
        {...(expressions === undefined ? {} : { expressionByColumnCode: expressions })}
      />
    </MantineProvider>,
  );
}

function bar(): HTMLElement {
  const found = document.querySelector('[data-formula-bar]');
  if (found === null) throw new Error('Рядка формули немає в DOM');

  return found as HTMLElement;
}

afterEach(() => {
  // ⛔ The store is module-level and outlives the end of a test — just like
  // `pendingStore.resetPending`: one scenario's focus would otherwise leak into
  // the next.
  resetFocus();
});

describe('GridFormulaBar', () => {
  it('без фокуса — підказка «оберіть комірку», а не порожнє місце', () => {
    show();

    expect(bar().dataset['formulaBar']).toBe('empty');
    expect(bar().textContent).toContain('formulaBarEmpty');
  });

  it('публікація фокуса оновлює рядок без перемальовування сітки', () => {
    show();

    act(() => {
      publishFocus(7, 202609, { rowIndex: 0, columnIndex: 0 });
    });

    expect(bar().dataset['formulaBar']).toBe('cell');
    expect(bar().textContent).toContain('Діоксид вуглецю');
  });

  it('фокус ЧУЖОГО зрізу цей рядок не чіпає', () => {
    /*
     * ⛔ Several grids are mounted on a sheet at once (`SheetTables.tsx`).
     * The mutation this catches: a shared focus for the whole module — then a click in
     * one table would move the formula bar in all of them.
     */
    show();

    act(() => {
      publishFocus(999, 202609, { rowIndex: 0, columnIndex: 0 });
    });

    expect(bar().dataset['formulaBar']).toBe('empty');
  });

  it('обчислювана комірка з виразом показує САМ ВИРАЗ', () => {
    show(new Map([['F1', 'SUM(C1:C10)']]));

    act(() => {
      publishFocus(7, 202609, { rowIndex: 0, columnIndex: 1 });
    });

    /*
     * ⛔ Mutation proof of the "formula bar" requirement: remove the `expression` branch
     * from `GridFormulaBar` — and this node will not be in the DOM, the test fails with
     * `Рядка формули немає` / `expected null not to be null`.
     */
    const expression = bar().querySelector('[data-formula-bar-expression]');
    expect(expression?.textContent).toBe('SUM(C1:C10)');
    expect(bar().querySelector('[data-formula-bar-calculated]')).not.toBeNull();
  });

  it('обчислювана комірка без виразу КАЖЕ про це, а не мовчить', () => {
    // ⚠ An empty space here would read as "no formula"; the server does not yet return the
    // expression at all (`formulaBar.ts`), and this is said in words.
    show();

    act(() => {
      publishFocus(7, 202609, { rowIndex: 0, columnIndex: 1 });
    });

    expect(bar().querySelector('[data-formula-bar-expression]')).toBeNull();
    expect(bar().querySelector('[data-formula-bar-no-expression]')?.textContent).toContain(
      'formulaBarNoExpression',
    );
  });

  it('звичайна комірка не оголошується обчислюваною', () => {
    show(new Map([['F1', 'SUM(C1:C10)']]));

    act(() => {
      publishFocus(7, 202609, { rowIndex: 0, columnIndex: 0 });
    });

    expect(bar().querySelector('[data-formula-bar-calculated]')).toBeNull();
    expect(bar().querySelector('[data-formula-bar-expression]')).toBeNull();
    expect(bar().querySelector('[data-formula-bar-value]')?.textContent).toContain('value=5');
  });

  it('рядок формули має доступне ім\'я — читалка має назвати, що це за смуга', () => {
    show();

    expect(screen.getByRole('group', { name: /formulaBarLabel/ })).toBeTruthy();
  });
});
