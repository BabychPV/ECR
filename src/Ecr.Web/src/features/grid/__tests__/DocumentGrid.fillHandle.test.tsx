import { type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { useDocumentPending } from '../documentPending';
import { pendingSlice, resetPending, subscribePending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * Dragging with the fill handle is saved, not merely
 * drawn.
 *
 * ⛔ What broke. On drag RevoGrid sends `afteredit` in RANGE form -
 * `onRangeEdit` in `revo-grid.entry.js` emits `{ data, models, type }`, where
 * `data` is `{ [row index]: { [column prop]: value } }` (built by
 * `ColumnService.getRangeData`), `models` is `{ [row index]: row model }`
 * (`collectModelsOfRange`), and there is NO `prop`, `model`, or `val`. The handler
 * read only the single form, got `columnCode = ''`, and `captureEdit`
 * silently refused. The grid showed the dragged values, while nothing went to the edit store or
 * PATCH - a silent data loss until the first reopen.
 *
 * ⚠ The stub sends exactly the form the library sends: the `data`/`models` keys are
 * string row indices (object keys), the values are raw values of the source
 * row's model (a number for `Int`).
 */

type RangeData = Record<string, Record<string, unknown>>;

/** Drags the stub "performs": what was copied and into which rows. */
const Fills: { id: string; data: RangeData; rows: Record<string, string> }[] = [
  // A 2×2 block from source row r3 (C1=5, C2=6) upward to r1, r2.
  { id: 'block', data: { 0: { C1: 5, C2: 6 }, 1: { C1: 5, C2: 6 } }, rows: { 0: 'r1', 1: 'r2' } },
  // Down to r2 and r3 across C1 and read-only C3; r3:C1 - without permission (`NoGrant`).
  { id: 'guarded', data: { 1: { C1: 9, C3: 9 }, 2: { C1: 9, C3: 9 } }, rows: { 1: 'r2', 2: 'r3' } },
];

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { onAfteredit?: (event: { detail: unknown }) => void }) => (
    <div data-testid="revogrid-stub">
      {Fills.map((fill) => (
        <button
          key={fill.id}
          type="button"
          onClick={() =>
            props.onAfteredit?.({
              detail: {
                data: fill.data,
                models: Object.fromEntries(
                  Object.entries(fill.rows).map(([index, rowKey]) => [index, { __rowKey: rowKey }]),
                ),
                type: 'rgRow',
              },
            })
          }
        >
          {`fill-${fill.id}`}
        </button>
      ))}
    </div>
  ),
}));

const DocumentId = 11;
const Table = 3;
const Period = 202609;

function column(code: string, ordinal: number, isReadOnly = false): ColumnDto {
  return {
    code,
    dataType: 'Int',
    defaultValue: null,
    displayFormat: null,
    header: code,
    id: ordinal + 1,
    isReadOnly,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal,
    unitId: null,
    unitSymbol: null,
  };
}

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: { 'r3:C1': 'NoGrant' },
    periodKey: Period,
    tableInstanceId: Table,
    columns: [column('C1', 0), column('C2', 1), column('C3', 2, true)],
    rows: ['r1', 'r2', 'r3'].map((rowKey, ordinal) => ({
      cells: rowKey === 'r3' ? { C1: 5, C2: 6, C3: 0 } : { C1: 1, C2: 2, C3: 0 },
      isOrphaned: false,
      label: null,
      ordinal,
      rowKey,
      rowKind: 'Item',
      rowVersion: 'v1',
    })),
  };
}

interface SentCell {
  rowKey: string;
  columnCode: string;
  value: unknown;
}

const patches: SentCell[][] = [];

function mockServer(): void {
  patches.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        const request = JSON.parse(String(init.body)) as {
          rows: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[];
        };
        const cells = request.rows.flatMap((row) =>
          row.cells.map((cell) => ({ rowKey: row.rowKey, columnCode: cell.columnCode, value: cell.value })),
        );
        patches.push(cells);

        return new Response(
          JSON.stringify({
            appliedCells: cells.length,
            rowVersions: Object.fromEntries(cells.map((cell) => [cell.rowKey, 'v2'])),
            validation: [],
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      return new Response(JSON.stringify(sliceFixture()), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

function DocumentHost(): JSX.Element {
  useDocumentPending(DocumentId);

  return (
    <DocumentGrid
      documentId={DocumentId}
      tableInstanceId={Table}
      tableDefId={1}
      periodKey={Period}
      readOnly={false}
      allowsDynamicRows={false}
      maxDynamicRows={null}
    />
  );
}

async function show(): Promise<HTMLElement> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentHost />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return screen.findByTestId('revogrid-stub');
}

async function wait(ms: number): Promise<void> {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, ms));
  });
}

const sorted = (cells: readonly SentCell[] | undefined): SentCell[] =>
  [...(cells ?? [])].sort((a, b) => `${a.rowKey}:${a.columnCode}`.localeCompare(`${b.rowKey}:${b.columnCode}`));

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('протягування маркером заповнення', () => {
  it('ФВ-3.3: діапазонна форма afteredit доходить до сховища правок і до PATCH', async () => {
    mockServer();
    await show();

    fireEvent.click(screen.getByRole('button', { name: 'fill-block' }));

    // ⛔ Before the fix this was empty: the grid showed the value, the store did not.
    expect([...pendingSlice(Table, Period).keys()].sort()).toEqual(['r1:C1', 'r1:C2', 'r2:C1', 'r2:C2']);

    await wait(300);

    expect(patches).toHaveLength(1);
    expect(sorted(patches[0])).toEqual([
      { rowKey: 'r1', columnCode: 'C1', value: 5 },
      { rowKey: 'r1', columnCode: 'C2', value: 6 },
      { rowKey: 'r2', columnCode: 'C1', value: 5 },
      { rowKey: 'r2', columnCode: 'C2', value: 6 },
    ]);
  });

  it('read-only колонка й комірка без права в PATCH не потрапляють', async () => {
    mockServer();
    await show();

    fireEvent.click(screen.getByRole('button', { name: 'fill-guarded' }));
    await wait(300);

    // ⚠ Only r2:C1: C3 is a read-only column, r3:C1 is `NoGrant`. The library itself
    // filters read-only (`isReadOnly` in `getRangeData`), but permissions could
    // change between render and drag - the check here is the same as for
    // manual input and paste (`decide`).
    expect(patches).toEqual([[{ rowKey: 'r2', columnCode: 'C1', value: 9 }]]);
    expect([...pendingSlice(Table, Period).keys()]).toEqual([]);
  });

  it('діапазон лягає в сховище ОДНИМ записом, а не комірка за коміркою', async () => {
    mockServer();
    await show();

    let notified = 0;
    const unsubscribe = subscribePending(() => {
      notified += 1;
    });
    fireEvent.click(screen.getByRole('button', { name: 'fill-block' }));
    unsubscribe();

    expect(pendingSlice(Table, Period).size).toBe(4);
    expect(notified).toBe(1);
    await wait(300);
  });

  it('ФВ-14.4: Ctrl+Z відкочує протягування одним кроком', async () => {
    mockServer();
    const grid = await show();

    fireEvent.click(screen.getByRole('button', { name: 'fill-block' }));
    await wait(300);
    expect(patches).toHaveLength(1);

    fireEvent.keyDown(grid, { key: 'z', ctrlKey: true });
    await wait(300);

    expect(patches).toHaveLength(2);
    expect(sorted(patches[1])).toEqual([
      { rowKey: 'r1', columnCode: 'C1', value: 1 },
      { rowKey: 'r1', columnCode: 'C2', value: 2 },
      { rowKey: 'r2', columnCode: 'C1', value: 1 },
      { rowKey: 'r2', columnCode: 'C2', value: 2 },
    ]);
  });
});
