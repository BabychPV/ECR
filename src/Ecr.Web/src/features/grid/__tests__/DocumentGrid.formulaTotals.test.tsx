import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { resetFocus } from '../focusStore';
import { TotalsRowKey } from '../gridTotals';
import { NoLocalFlags } from '../cellState';
import { DocumentGrid, gridColumns } from '../DocumentGrid';

/**
 * `UI-08`: wiring the formula bar and the totals row to the document grid.
 *
 * ⛔ The pure modules (`gridTotals.ts`, `formulaBar.ts`) have their own tests; here
 * we verify exactly what they cannot prove - that the grid really
 * RECEIVES the pinned row and that a focus event from the shadow tree reaches
 * the formula bar. Both connections are silent: without them the screen looks the same
 * as before this work.
 *
 * ⚠ RevoGrid is replaced - the same technique as in `DocumentGrid.saveError.test.tsx`
 * (the real web component only gets in the way in jsdom). The stub RETURNS what
 * it was given, and can raise `focuscell` by the same path as
 * `revogr-overlay-selection`: `bubbles: true, composed: true`.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { pinnedBottomSource?: unknown[] }) => (
    <div
      data-testid="revogrid-stub"
      data-pinned-bottom={JSON.stringify(props.pinnedBottomSource ?? null)}
      ref={(node) => {
        if (node !== null) stub = node;
      }}
    />
  ),
}));

let stub: HTMLElement | null = null;

/** Raises `focuscell` the way `revogr-overlay-selection` sends it. */
function focusCell(columnIndex: number, rowIndex: number): void {
  stub?.dispatchEvent(
    new CustomEvent('focuscell', {
      bubbles: true,
      composed: true,
      detail: {
        rowType: 'rgRow',
        colType: 'rgCol',
        focus: { x: columnIndex, y: rowIndex },
        end: { x: columnIndex, y: rowIndex },
      },
    }),
  );
}

function sliceFixture(): TableSliceDto {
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
        header: 'Викиди',
        id: 1,
        isReadOnly: false,
        isRequired: false,
        isRequiredByMethodology: false,
        lookupRegistryDefId: null,
        ordinal: 0,
        unitId: null,
        unitSymbol: 'т',
      },
      {
        code: 'F1',
        dataType: 'Formula',
        defaultValue: null,
        displayFormat: null,
        header: 'Разом',
        id: 2,
        isReadOnly: true,
        isRequired: false,
        isRequiredByMethodology: false,
        lookupRegistryDefId: null,
        ordinal: 1,
        unitId: null,
        unitSymbol: null,
      },
    ],
    rows: [
      {
        cells: { C1: '10', F1: '1.5' },
        isOrphaned: false,
        label: 'Діоксид вуглецю',
        ordinal: 0,
        rowKey: 'r1',
        rowKind: 'Item',
        rowVersion: 'v1',
      },
      {
        cells: { C1: '2.5' },
        isOrphaned: false,
        label: 'Метан',
        ordinal: 1,
        rowKey: 'r2',
        rowKind: 'Item',
        rowVersion: 'v2',
      },
    ],
  };
}

function mockServer(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(
      async () =>
        new Response(JSON.stringify(sliceFixture()), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
    ),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid
          documentId={1}
          tableInstanceId={1}
          tableDefId={1}
          periodKey={202609}
          readOnly={false}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function pinnedBottom(): Record<string, unknown>[] {
  const attribute = screen.getByTestId('revogrid-stub').dataset['pinnedBottom'] ?? 'null';

  return JSON.parse(attribute) as Record<string, unknown>[];
}

function bar(): HTMLElement {
  const found = document.querySelector('[data-formula-bar]');
  if (found === null) throw new Error('Рядка формули немає в DOM');

  return found as HTMLElement;
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  resetFocus();
  stub = null;
  vi.unstubAllGlobals();
});

describe('DocumentGrid: рядок підсумків (UI-08)', () => {
  it('сітка отримує ЗАКРІПЛЕНИЙ знизу рядок із сумами колонок', async () => {
    /*
     * ⛔ Mutation proof: remove `pinnedBottomSource` from `<RevoGrid>` - and
     * the test fails with `expected [] to have a length of 1`. A computed total
     * that is passed nowhere is not visible on screen at all.
     *
     * ⛔ And it is a PINNED row, not an extra row in `source`: added to the
     * data, it would go into paste, copy and `PATCH` like a regular one.
     */
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');

    await waitFor(() => expect(pinnedBottom()).toHaveLength(1));

    const totals = pinnedBottom()[0] ?? {};

    expect(totals['__rowKey']).toBe(TotalsRowKey);
    expect(totals['C1']).toBe('12.5');
    expect(totals['F1']).toBe('1.5');
  });

  it('підпис підсумку лягає в колонку підпису рядків, яка в цій таблиці є', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(pinnedBottom()).toHaveLength(1));

    expect(String(pinnedBottom()[0]?.['__rowLabel'])).toContain('totalsRowLabel');
  });

  it('комірка підсумку — лише для читання, хоч документ і відкритий на запис', async () => {
    /*
     * ⛔ `decide()` on an unknown row of a regular column honestly returns
     * "allowed": there are no denials in `cellPermissions` for it. Without the
     * `isTotalsRow` check RevoGrid would open an editor on a total, and `captureEdit`
     * would silently discard the input - an edit that looks done and never
     * arrives anywhere.
     */
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(pinnedBottom()).toHaveLength(1));

    const columns = gridColumns(sliceFixture(), false, NoLocalFlags, {}, {
      blocked: new Map(),
      warning: new Map(),
    });

    const dataColumn = columns.find((c) => c.prop === 'C1');
    const readonly = dataColumn?.readonly as (p: { model: unknown }) => boolean;

    expect(readonly({ model: { __rowKey: TotalsRowKey } })).toBe(true);

    // ⚠ Control: a regular row of the same column stays editable -
    // otherwise the assertion above would only prove that the grid was locked entirely.
    expect(readonly({ model: { __rowKey: 'r1' } })).toBe(false);
  });
});

describe('DocumentGrid: рядок формули (UI-08)', () => {
  it('подія фокуса з тіньового дерева доходить до рядка формули', async () => {
    /*
     * ⛔ Mutation proof: remove `trackFocusedCell` from `gridContainerRef` -
     * and the formula bar stays forever in the "select a cell" state, because focus
     * never reaches the store.
     */
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(pinnedBottom()).toHaveLength(1));

    expect(bar().dataset['formulaBar']).toBe('empty');

    focusCell(1, 0);

    await waitFor(() => expect(bar().dataset['formulaBar']).toBe('cell'));

    // ⚠ Index 0 is the row label column (it exists in this table), so
    // index 1 must give the FIRST slice column with its unit.
    expect(bar().textContent).toContain('Діоксид вуглецю');
    expect(bar().textContent).toContain('Викиди, т');
  });

  it('фокус на обчислюваній колонці оголошує комірку обчислюваною', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(pinnedBottom()).toHaveLength(1));

    focusCell(2, 0);

    await waitFor(() =>
      expect(bar().querySelector('[data-formula-bar-calculated]')).not.toBeNull(),
    );

    // ⚠ The server does not return the expression in the slice (`formulaBar.ts`) - and the formula bar
    // says so in words rather than staying silent.
    expect(bar().querySelector('[data-formula-bar-no-expression]')).not.toBeNull();
  });

  it('подія закріпленої секції фокус НЕ рухає — індекси там від своєї секції', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(pinnedBottom()).toHaveLength(1));

    stub?.dispatchEvent(
      new CustomEvent('focuscell', {
        bubbles: true,
        composed: true,
        detail: { rowType: 'rowPinEnd', colType: 'rgCol', focus: { x: 1, y: 0 } },
      }),
    );

    // ⛔ A click on the totals row itself must not substitute the address in the formula
    // bar: the pinned section has its own numbering, and row 0 there is the
    // total, not the first table row.
    expect(bar().dataset['formulaBar']).toBe('empty');
  });
});
