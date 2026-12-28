import { type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnRegular } from '@revolist/revogrid';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { useDocumentPending } from '../documentPending';
import { pendingSlice, resetPending, subscribePending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
// The grid loads it when it mounts; here it must be ready at the first paste.
import '../pastePlan';

/**
 * Paste and Undo/Redo go the same way as an ordinary edit (continuation of `V-01`).
 *
 * ⛔ Until then both paths built the patch BYPASSING the edit store: a rejected paste
 * showed the reason but without the cell marker and "Retry save", and vanished on
 * reload; a failed undo vanished the same way. Now edits first
 * go into the store: success removes them, refusal keeps them (marker, Retry, does not
 * block others), a transient failure leaves them unsaved for retry.
 *
 * ⚠ The mock server is the same as in `DocumentGrid.rejectedCellBlocking.test.tsx`:
 * a non-numeric value in `C1` rejects the whole package.
 */

type CellProps = { class?: string; title?: string; 'data-cell-state'?: string };

const Cells = [
  { id: 'bad', rowKey: 'r1', column: 'C1', val: 'abc' },
  { id: 'fixed', rowKey: 'r1', column: 'C1', val: '42' },
  { id: 'good', rowKey: 'r1', column: 'C2', val: '7' },
  { id: 'other-row', rowKey: 'r2', column: 'C2', val: '8' },
  { id: 'revert', rowKey: 'r1', column: 'C1', val: '1' },
] as const;

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: {
    columns?: ColumnRegular[];
    source?: Record<string, unknown>[];
    onAfteredit?: (event: { detail: unknown }) => void;
  }) => {
    const mirror = (rowKey: string, code: string): CellProps => {
      const column = (props.columns ?? []).find((candidate) => candidate.prop === code);
      const cellProperties = column?.cellProperties as ((args: { model: unknown }) => CellProps) | undefined;

      return cellProperties?.({ model: { __rowKey: rowKey } }) ?? {};
    };

    return (
      <div data-testid="revogrid-stub">
        {Cells.map((cell) => (
          <button
            key={cell.id}
            type="button"
            onClick={() =>
              props.onAfteredit?.({
                detail: { prop: cell.column, model: { __rowKey: cell.rowKey }, val: cell.val },
              })
            }
          >
            {`edit-${cell.id}`}
          </button>
        ))}
        <span data-testid="shown-r1:C1">
          {String((props.source ?? []).find((row) => row['__rowKey'] === 'r1')?.['C1'] ?? '')}
        </span>
        {['r1:C1', 'r1:C2', 'r2:C2'].map((key) => {
          const [rowKey, code] = key.split(':') as [string, string];
          const properties = mirror(rowKey, code);

          return (
            <span key={key} data-testid={`cell-${key}`} data-class={properties.class ?? ''} title={properties.title ?? ''}>
              {properties['data-cell-state'] ?? 'none'}
            </span>
          );
        })}
      </div>
    );
  },
}));

const DocumentId = 9;
const Table = 1;
const Period = 202609;
const Refusal = 'Колонка «C1» очікує число.';

function column(code: string, ordinal: number): ColumnDto {
  return {
    code,
    dataType: 'Int',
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

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: Period,
    tableInstanceId: Table,
    columns: [column('C1', 0), column('C2', 1)],
    rows: ['r1', 'r2'].map((rowKey, ordinal) => ({
      cells: { C1: 1, C2: 2 },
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

/** Each PATCH: what it contained and what the "server" answered. */
const patches: { cells: SentCell[]; status: number }[] = [];

/** Forced responses for the next PATCH (5xx is a transient failure). */
const forced: number[] = [];

function cellsOf(body: string): SentCell[] {
  const request = JSON.parse(body) as {
    rows: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[];
  };

  return request.rows.flatMap((row) =>
    row.cells.map((cell) => ({ rowKey: row.rowKey, columnCode: cell.columnCode, value: cell.value })),
  );
}

function mockServer(): void {
  patches.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        const cells = cellsOf(String(init.body));

        const failure = forced.shift();
        if (failure !== undefined) {
          patches.push({ cells, status: failure });

          return new Response(
            JSON.stringify({ title: 'збій', status: failure, detail: 'Сервер недоступний.', errorCode: 'ECR-SYS-0500', correlationId: 'c2' }),
            { status: failure, headers: { 'Content-Type': 'application/problem+json' } },
          );
        }

        // ⛔ Like the real `CellValueReader`: a non-numeric value in `Int` rejects the WHOLE
        // package, with no partial application.
        const bad = cells.find((cell) => cell.columnCode === 'C1' && typeof cell.value !== 'number');
        if (bad !== undefined) {
          patches.push({ cells, status: 422 });

          return new Response(
            JSON.stringify({
              title: 'Помилка валідації',
              status: 422,
              detail: Refusal,
              errorCode: 'ECR-CELL-0422',
              correlationId: 'c1',
              columnCode: 'C1',
            }),
            { status: 422, headers: { 'Content-Type': 'application/problem+json' } },
          );
        }

        patches.push({ cells, status: 200 });
        const rowVersions = Object.fromEntries(cells.map((cell) => [cell.rowKey, 'v2']));

        return new Response(JSON.stringify({ appliedCells: cells.length, rowVersions, validation: [] }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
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

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentHost />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

async function wait(ms: number): Promise<void> {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, ms));
  });
}

/** Debounce of 500 ms + a round trip to the mock server. */
const passDebounce = (): Promise<void> => wait(900);


afterEach(() => {
  forced.length = 0;
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

function paste(text: string): void {
  // ⚠ The paste anchor without selection is the corner of the table, i.e. `r1:C1`.
  fireEvent.paste(screen.getByTestId('revogrid-stub'), {
    clipboardData: { getData: () => text },
  });
}

describe('вставка й Undo/Redo зберігаються через сховище правок', () => {
  it('відхилена вставка лишається незбереженою: маркер, причина, Retry — і не блокує інших', async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');

    paste('abc');
    await wait(300);

    expect(patches).toHaveLength(1);
    expect(patches[0]?.status).toBe(422);
    expect([...pendingSlice(Table, Period).keys()]).toEqual(['r1:C1']);
    await waitFor(() => expect(screen.getByTestId('cell-r1:C1').dataset['class']).toContain('ecr-cell-save-error'));
    expect(screen.getByRole('button', { name: /grid\.retrySave/ })).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'edit-good' }));
    await passDebounce();

    expect(patches[1]?.cells).toEqual([{ rowKey: 'r1', columnCode: 'C2', value: 7 }]);
    expect(patches[1]?.status).toBe(200);
    expect([...pendingSlice(Table, Period).keys()]).toEqual(['r1:C1']);
  });

  it('вставка блоку лягає в сховище ОДНИМ записом, а не комірка за коміркою', async () => {
    // ⛔ Per-item `putPendingEdit` in `saveThroughStore` copied the whole slice and
    // notified subscribers for EACH cell: 30,000 cells from Excel meant
    // quadratic work in the synchronous `onPaste`. We count notifications exactly for
    // the paste itself: a 2×2 block must give one, not four.
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');

    let notified = 0;
    const unsubscribe = subscribePending(() => {
      notified += 1;
    });
    paste('1\t2\n3\t4');
    unsubscribe();

    expect([...pendingSlice(Table, Period).keys()].sort()).toEqual(['r1:C1', 'r1:C2', 'r2:C1', 'r2:C2']);
    expect(notified).toBe(1);
    await wait(300);
  });

  it('прийнята вставка не лишає по собі незбережених правок', async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');

    paste('42');
    await wait(300);

    expect(patches[0]?.status).toBe(200);
    expect(pendingSlice(Table, Period).size).toBe(0);
  });

  it('undo, що не дійшов через збій сервера, лишається незбереженим і повторюваним', async () => {
    mockServer();
    show();
    const grid = await screen.findByTestId('revogrid-stub');

    fireEvent.click(screen.getByRole('button', { name: 'edit-good' }));
    await passDebounce();
    expect(patches[0]?.status).toBe(200);

    forced.push(500);
    fireEvent.keyDown(grid, { key: 'z', ctrlKey: true });
    await wait(300);

    expect(patches[1]?.status).toBe(500);
    expect(patches[1]?.cells).toEqual([{ rowKey: 'r1', columnCode: 'C2', value: 2 }]);

    // ⛔ Until then this was empty: the cancellation vanished without a trace.
    expect(pendingSlice(Table, Period).get('r1:C2')?.value).toBe(2);

    fireEvent.click(await screen.findByRole('button', { name: /grid\.retrySave/ }));
    await wait(300);

    expect(patches[2]?.cells).toEqual([{ rowKey: 'r1', columnCode: 'C2', value: 2 }]);
    expect(patches[2]?.status).toBe(200);
    expect(pendingSlice(Table, Period).size).toBe(0);
  });

  it('undo перекриває незбережену клавіатурну правку тієї самої комірки, а не навпаки', async () => {
    mockServer();
    show();
    const grid = await screen.findByTestId('revogrid-stub');

    fireEvent.click(screen.getByRole('button', { name: 'edit-good' }));
    await passDebounce();

    // Another edit of C2 and immediately Ctrl+Z, before the debounce fires.
    fireEvent.click(screen.getByRole('button', { name: 'edit-other-row' }));
    fireEvent.keyDown(grid, { key: 'z', ctrlKey: true });
    await passDebounce();

    // ⛔ Until then the unsaved `r2:C2 = 8` stayed in the store and went with the next
    // autosave on top of the cancellation. Now the store carries the undo value.
    const last = patches.at(-1);
    expect(last?.cells).toEqual([{ rowKey: 'r2', columnCode: 'C2', value: 2 }]);
    expect(pendingSlice(Table, Period).size).toBe(0);
  });
});
