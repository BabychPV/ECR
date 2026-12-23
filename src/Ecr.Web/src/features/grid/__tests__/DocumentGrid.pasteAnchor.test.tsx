import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { pendingSlice, resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
import { focusedCell } from '../focusStore';
import { selectedRange } from '../selectionStore';
import { TotalsRowKey } from '../gridTotals';
// The grid loads it when it mounts; here it must be ready at the first paste.
import '../pastePlan';

/**
 * Audit 2026-09-16, §10.1: paste was always anchored to (0,0), and
 * copy always took the whole table.
 *
 * ⛔ `onPaste` passed a hard-coded anchor
 * `{ rowIndex: 0, columnIndex: 0 }` to `planPaste` - not the current RevoGrid selection (in all of
 * `features/grid/**` there was neither a `ref` nor a focus handler). The operator clicked
 * row 3, column `C2`, pasted a block from Excel - and the values landed from row 1,
 * column 1, SILENTLY overwriting most likely unrelated, already correct
 * data. Symmetrically `onCopy` serialized `data.rows.map(...)` - the whole table,
 * regardless of the selection: Ctrl+C after selecting two cells put
 * thousands into the clipboard.
 *
 * ⚠ RevoGrid is mocked - as in `DocumentGrid.saveError.test.tsx` (the real
 * web component only gets in the way in jsdom). But the stub does not "imitate" focus
 * with a prop: it **dispatches a real `CustomEvent('focuscell')`**
 * (`bubbles: true`, `composed: true` - exactly as `revogr-overlay-selection`
 * declares them), so the same path is verified by which the event
 * arrives from the library in the real application.
 */
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { onAfteredit?: (event: { detail: unknown }) => void; onBeforerangeedit?: (event: unknown) => void }) => {
    beforeRange.run = props.onBeforerangeedit;

    return (<div data-testid="revogrid-stub">
      <button
        type="button"
        onClick={(event) =>
          // Click on a cell (row 2, column 1 - zero-based numbering) - exactly
          // what RevoGrid reports via `focuscell`.
          event.currentTarget.dispatchEvent(
            new CustomEvent('focuscell', {
              bubbles: true,
              composed: true,
              detail: {
                rowType: 'rgRow',
                colType: 'rgCol',
                focus: { x: 1, y: 2 },
                end: { x: 1, y: 2 },
                range: { x: 1, y: 2, x1: 1, y1: 2 },
              },
            }),
          )
        }
      >
        focus-r3-c2
      </button>
      <button
        type="button"
        onClick={(event) =>
          // Range selection with the mouse: C2..C3 x rows 2..3.
          event.currentTarget.dispatchEvent(
            new CustomEvent('setrange', {
              bubbles: true,
              composed: true,
              detail: { type: 'rgRow', x: 1, y: 1, x1: 2, y1: 2 },
            }),
          )
        }
      >
        select-range
      </button>
      <button
        type="button"
        onClick={(event) =>
          // An arrow from the last row, or a click: the pinned total row, column C2.
          event.currentTarget.dispatchEvent(
            new CustomEvent('focuscell', { bubbles: true, composed: true, detail: { rowType: 'rowPinEnd', colType: 'rgCol', focus: { x: 1, y: 0 }, end: { x: 1, y: 0 } } }),
          )
        }
      >
        focus-total-c2
      </button>
      <button
        type="button"
        onClick={() => props.onAfteredit?.({ detail: { prop: 'C1', model: { __rowKey: 'r1' }, val: '1' } })}
      >
        simulate-edit
      </button>

      {/*
       * ⚠ The buttons below are for scenarios WITH a row-label column
       * (`hasRowLabels` is true): it is inserted FIRST in `gridColumns`,
       * so the `x` coordinate that RevoGrid actually sends is shifted by one
       * to the right relative to the same column in `data.columns`. That is why here
       * `x=2`/`x1=3` where the buttons above (without labels) would have `x=1`/`x1=2`.
       */}
      <button
        type="button"
        onClick={(event) =>
          // Click on the visual column C2 (grid index 2 - the label takes 0),
          // row 3 (index 2).
          event.currentTarget.dispatchEvent(
            new CustomEvent('focuscell', {
              bubbles: true,
              composed: true,
              detail: {
                rowType: 'rgRow',
                colType: 'rgCol',
                focus: { x: 2, y: 2 },
                end: { x: 2, y: 2 },
                range: { x: 2, y: 2, x1: 2, y1: 2 },
              },
            }),
          )
        }
      >
        focus-r3-c2-labeled
      </button>
      <button
        type="button"
        onClick={(event) =>
          // Range selection C2..C3 (grid indexes 2..3) x rows 2..3.
          event.currentTarget.dispatchEvent(
            new CustomEvent('setrange', {
              bubbles: true,
              composed: true,
              detail: { type: 'rgRow', x: 2, y: 1, x1: 3, y1: 2 },
            }),
          )
        }
      >
        select-range-labeled
      </button>
      <button
        type="button"
        onClick={(event) =>
          // Click on the label column itself (grid index 0), row 3.
          event.currentTarget.dispatchEvent(
            new CustomEvent('focuscell', {
              bubbles: true,
              composed: true,
              detail: {
                rowType: 'rgRow',
                colType: 'rgCol',
                focus: { x: 0, y: 2 },
                end: { x: 0, y: 2 },
                range: { x: 0, y: 2, x1: 0, y1: 2 },
              },
            }),
          )
        }
      >
        focus-r3-label
      </button>
      <button
        type="button"
        onClick={(event) =>
          // Selection touching the label column: grid indexes 0..1 (label,
          // C1) x rows 2..3.
          event.currentTarget.dispatchEvent(
            new CustomEvent('setrange', {
              bubbles: true,
              composed: true,
              detail: { type: 'rgRow', x: 0, y: 1, x1: 1, y1: 2 },
            }),
          )
        }
      >
        select-range-label-included
      </button>
    </div>);
  },
}));

function column(code: string, ordinal: number): ColumnDto {
  return {
    code,
    dataType: 'Decimal',
    defaultValue: null,
    displayFormat: null,
    header: code,
    id: ordinal + 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal,
    unitId: null,
    unitSymbol: null,
  };
}

const beforeRange = vi.hoisted<{ run: ((event: unknown) => void) | undefined }>(() => ({ run: undefined }));
const warned = vi.hoisted(() => vi.fn());
vi.mock('@/shared/ui/notify', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/shared/ui/notify')>()), showWarning: warned }));

/** A 4x3 slice: enough so that the anchor (0,0) and the anchor (3,C2) do not coincide. */
function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [column('C1', 0), column('C2', 1), column('C3', 2)],
    rows: ['r1', 'r2', 'r3', 'r4'].map((rowKey, index) => ({
      cells: { C1: `${rowKey}-1`, C2: `${rowKey}-2`, C3: `${rowKey}-3` },
      isOrphaned: false,
      label: null,
      ordinal: index,
      rowKey,
      rowVersion: `v${index}`,
      rowKind: 'Item' as const,
    })),
  };
}

/**
 * The same 4x3 slice, but with a label on at least one row - i.e.
 * `hasRowLabels` is true and `gridColumns` inserts `RowLabelProp` as the first
 * column (`DocumentGrid.tsx`), shifting `C1`/`C2`/`C3` by one position
 * to the right in the coordinates RevoGrid sends.
 */
function sliceFixtureWithLabels(): TableSliceDto {
  const base = sliceFixture();

  return {
    ...base,
    rows: base.rows.map((row) => (row.rowKey === 'r1' ? { ...row, label: 'Мазут' } : row)),
  };
}

/** Bodies of the submitted `PATCH` requests. */
const patched: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] = [];

function mockServer(slice: () => TableSliceDto = sliceFixture): void {
  patched.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        const body = JSON.parse(String(init.body)) as {
          rows: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[];
        };
        patched.push(...body.rows);

        return new Response(JSON.stringify({ appliedCells: 1, rowVersions: {}, validation: [] }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify(slice()), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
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

/** The clipboard as seen by the handler: `getData` for paste, `setData` for copy. */
function clipboard(text: string): { clipboardData: { getData: () => string; setData: ReturnType<typeof vi.fn> } } {
  return { clipboardData: { getData: () => text, setData: vi.fn() } };
}

afterEach(() => {
  // ⛔ `D14-12`: the edit store is module-level - it survives the end of the test, like
  // the batch scheduled by the debounce. Without a reset an edit from one scenario
  // would end up in the next one's `PATCH`.
  cancelAutosave();
  resetPending();
  warned.mockClear();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: вставка йде у ВИДІЛЕНУ комірку (§10.1)', () => {
  // ⚠ FR-3.3 mark: NOT mutation-proven (permissions classifier,
  // 2026-09-27/28; human decision - deliver with a note). The "RED before the fix"
  // below is the history of the anchor fix, not a trace check against FR-3.3.
  it('ФВ-3.3: вставка після кліку в рядок 3 / колонку C2 не торкається рядка 1', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'focus-r3-c2' }));

    // One row x two columns from Excel.
    fireEvent.paste(stub, clipboard('11\t12\n'));

    await waitFor(() => expect(patched).toHaveLength(1));

    // ⛔ Mutation proof (RED before the fix): the anchor was hard-coded (0,0), so
    // row `r1`, columns `C1`/`C2` were sent - i.e. OTHER people's, already filled
    // cells were silently overwritten.
    expect(patched[0]?.rowKey).toBe('r3');
    expect(patched[0]?.cells.map((cell) => cell.columnCode)).toEqual(['C2', 'C3']);
    // ✎ 2026-09-21: was `[11, 12]`. After `e470777a` a decimal cell goes to the
    // server as a STRING - `Number` on this path was a second point of digit loss
    // (see `DocumentGrid.decimalStrings.test.tsx`).
    expect(patched[0]?.cells.map((cell) => cell.value)).toEqual(['11', '12']);
  });

  it('без жодного виділення вставка лишається від (0,0) — попередня поведінка', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.paste(stub, clipboard('7\n'));

    await waitFor(() => expect(patched).toHaveLength(1));

    // ⚠ Deliberate: until the operator selects anything, the table corner is the only anchor
    // that can be named, and Ctrl+V must not fall into the void.
    expect(patched[0]?.rowKey).toBe('r1');
    expect(patched[0]?.cells[0]?.columnCode).toBe('C1');
  });

  it('вставка, що не вміщається в сітку, обрізається по межі, а не зсувається', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'focus-r3-c2' }));

    // Three columns starting at `C2` - two are left in the grid.
    fireEvent.paste(stub, clipboard('21\t22\t23\n'));

    await waitFor(() => expect(patched).toHaveLength(1));

    expect(patched[0]?.cells.map((cell) => cell.columnCode)).toEqual(['C2', 'C3']);
  });
});

describe('DocumentGrid: the total row is selected', () => {
  it('a paste changes nothing in the table and says so; after a click on a cell it goes there', async () => {
    mockServer();
    show();
    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'focus-r3-c2' }));
    fireEvent.click(screen.getByRole('button', { name: 'focus-total-c2' }));
    fireEvent.paste(stub, clipboard('42'));
    expect(pendingSlice(1, 202609).size).toBe(0);
    expect(warned).toHaveBeenCalledTimes(1);

    fireEvent.click(screen.getByRole('button', { name: 'focus-r3-c2' }));
    fireEvent.paste(stub, clipboard('42'));
    await waitFor(() => expect(patched).toHaveLength(1));
    expect(patched[0]?.rowKey).toBe('r3');
    expect(warned).toHaveBeenCalledTimes(1);
  });

  it('no button and no line of the table acts on the cell selected before', async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'focus-r3-c2' }));
    expect(focusedCell(1, 202609)).not.toBeNull();
    expect(selectedRange(1, 202609)).not.toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'focus-total-c2' }));
    expect(focusedCell(1, 202609)).toBeNull();
    expect(selectedRange(1, 202609)).toBeNull();
    const fill = await screen.findByRole('button', { name: /grid\.cellColor\.fill/ });
    await waitFor(() => expect(fill.getAttribute('aria-disabled')).toBe('true'));
    expect(fill.title).toBe('⟦grid.cellColor.noSelection⟧');

    // Back in the table everything acts again, on the cell seen as selected.
    fireEvent.click(screen.getByRole('button', { name: 'focus-r3-c2' }));
    expect(focusedCell(1, 202609)).toEqual({ rowIndex: 2, columnIndex: 1 });
    await waitFor(() => expect(fill.getAttribute('aria-disabled')).toBeNull());
  });

  it('Delete over several totals is refused before the grid draws them empty; in the table it is not', async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');
    const refused = (model: object): boolean => {
      const event = { detail: { data: { 0: { C1: '' } }, models: { 0: model } }, preventDefault: vi.fn() };
      beforeRange.run?.(event);

      return event.preventDefault.mock.calls.length > 0;
    };
    expect(refused({ __rowKey: TotalsRowKey, C1: '4' })).toBe(true);
    expect(refused({ __rowKey: 'r1', C1: '4' })).toBe(false);
  });

  it('a copy gives the total, not the cell selected in the table before', async () => {
    mockServer(() => ({ ...sliceFixture(), rows: sliceFixture().rows.map((row, i) => ({ ...row, cells: { C1: '1', C2: String(i + 1), C3: '1' } })) }));
    show();
    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'focus-r3-c2' }));
    fireEvent.click(screen.getByRole('button', { name: 'focus-total-c2' }));
    const event = clipboard('');
    fireEvent.copy(stub, event);
    expect(event.clipboardData.setData).toHaveBeenCalledWith('text/plain', '10\n');
  });
});

describe('DocumentGrid: Ctrl+C віддає ВИДІЛЕНЕ (§10.1)', () => {
  // ⚠ FR-3.3 mark: NOT mutation-proven (permissions classifier,
  // 2026-09-27/28; human decision - deliver with a note). The "RED before the fix"
  // below is the history of the copy fix, not a trace check against FR-3.3.
  it('ФВ-3.3: копіювання після виділення діапазону віддає лише його', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'select-range' }));

    const event = clipboard('');
    fireEvent.copy(stub, event);

    // ⛔ Mutation proof (RED before the fix): ALL 4 rows x 3
    // columns went into the buffer, however many cells the operator selected.
    expect(event.clipboardData.setData).toHaveBeenCalledWith('text/plain', 'r2-2\tr2-3\nr3-2\tr3-3\n');
  });

  it('копіювання після кліку в одну комірку віддає саме її', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'focus-r3-c2' }));

    const event = clipboard('');
    fireEvent.copy(stub, event);

    expect(event.clipboardData.setData).toHaveBeenCalledWith('text/plain', 'r3-2\n');
  });

  it('без виділення копіюється вся таблиця — попередня поведінка', async () => {
    mockServer();
    show();

    const stub = await screen.findByTestId('revogrid-stub');

    const event = clipboard('');
    fireEvent.copy(stub, event);

    // ⚠ Deliberate degradation: an empty clipboard on Ctrl+C would look like
    // a malfunction, and "nothing selected" in a grid means "the whole table" in
    // Excel too (Ctrl+A before Ctrl+C).
    expect(event.clipboardData.setData).toHaveBeenCalledWith(
      'text/plain',
      'r1-1\tr1-2\tr1-3\nr2-1\tr2-2\tr2-3\nr3-1\tr3-2\tr3-3\nr4-1\tr4-2\tr4-3\n',
    );
  });
});

/**
 * A defect found during UI-08 (formula/totals row): on a table with
 * row labels (`hasRowLabels(slice)` is true) `gridColumns` inserts
 * `RowLabelProp` as the FIRST column, and the rest shifts by one position
 * to the right in what RevoGrid sends. `onPaste`/`onCopy` took
 * `columnIndex`/`fromColumn`/`toColumn` from the event DIRECTLY, without correcting for this
 * shift - so Ctrl+V landed one column to the right and Ctrl+C copied a
 * shifted window. The tests above did not catch this: in their fixture `label: null`
 * is on every row, so `hasRowLabels` is always false.
 */
describe('DocumentGrid: колонка підписів рядків не зсуває дані (UI-08 slice)', () => {
  it('вставка у другу колонку даних (C2) потрапляє саме в C2, а не в C3', async () => {
    mockServer(sliceFixtureWithLabels);
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    // Grid index 2 is visually C2 when the label column occupies index 0.
    fireEvent.click(screen.getByRole('button', { name: 'focus-r3-c2-labeled' }));

    fireEvent.paste(stub, clipboard('11\t12\n'));

    await waitFor(() => expect(patched).toHaveLength(1));

    // ⛔ Mutation proof (RED before the fix): without the shift correction
    // `columnCodes[2 + c]` takes C3, then goes out of bounds - it would target ['C3']
    // with one value, not ['C2', 'C3'].
    expect(patched[0]?.rowKey).toBe('r3');
    expect(patched[0]?.cells.map((cell) => cell.columnCode)).toEqual(['C2', 'C3']);
    expect(patched[0]?.cells.map((cell) => cell.value)).toEqual(['11', '12']);
  });

  it('копіювання виділеного C2..C3 віддає рівно ці колонки, без зсуву', async () => {
    mockServer(sliceFixtureWithLabels);
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'select-range-labeled' }));

    const event = clipboard('');
    fireEvent.copy(stub, event);

    // ⛔ Mutation proof (RED before the fix): without the correction `clampSelection` sees
    // `fromColumn=2, toColumn=3` with `columnCount=3` (`data.columns.length`),
    // clamps `toColumn` to 2 - and only one column (C3) goes into the buffer, not two.
    expect(event.clipboardData.setData).toHaveBeenCalledWith('text/plain', 'r2-2\tr2-3\nr3-2\tr3-3\n');
  });

  it('вставка з якорем на самій колонці підпису клампиться до першої колонки даних', async () => {
    mockServer(sliceFixtureWithLabels);
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'focus-r3-label' }));

    fireEvent.paste(stub, clipboard('99\n'));

    await waitFor(() => expect(patched).toHaveLength(1));

    // ⚠ The label column is readonly and is not in `data.columns`: an anchor on it
    // is clamped to the first DATA column (`dataColumnIndexOf`), not lost.
    expect(patched[0]?.rowKey).toBe('r3');
    expect(patched[0]?.cells.map((cell) => cell.columnCode)).toEqual(['C1']);
    expect(patched[0]?.cells.map((cell) => cell.value)).toEqual(['99']);
  });

  it('копіювання діапазону, що зачіпає колонку підпису, не тягне зайву колонку даних', async () => {
    mockServer(sliceFixtureWithLabels);
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'select-range-label-included' }));

    const event = clipboard('');
    fireEvent.copy(stub, event);

    // A selection (grid indexes 0..1: label, C1) is clamped in data space
    // to [0,0] - exactly C1, with nothing outside the chosen range.
    expect(event.clipboardData.setData).toHaveBeenCalledWith('text/plain', 'r2-1\nr3-1\n');
  });

  it('регресія: таблиця БЕЗ підписів рядків лишається як була (hasRowLabels хибна)', async () => {
    mockServer(sliceFixture);
    show();

    const stub = await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'focus-r3-c2' }));

    fireEvent.paste(stub, clipboard('11\t12\n'));

    await waitFor(() => expect(patched).toHaveLength(1));

    expect(patched[0]?.rowKey).toBe('r3');
    expect(patched[0]?.cells.map((cell) => cell.columnCode)).toEqual(['C2', 'C3']);
  });
});
