import { type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnRegular } from '@revolist/revogrid';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { useDocumentPending } from '../documentPending';
import { pendingSlice, resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * `B-09`: a retry after a rejection carries the CURRENT row version, and a version conflict has
 * a way out — "Keep mine" / "Discard mine".
 *
 * ⛔ What broke, live on the stand. `baseVersion` was remembered at the moment of
 * input (`edits.captureEdit`) and travelled like that forever, and `buildRequest` took
 * it from the row's first edit. An edit that the server once rejected waited for a retry with the
 * OLD version, although a neighbouring cell of the same row had already been saved and
 * raised the version: "Retry save" got `409` — and so on every press.
 * And a real conflict (someone else's edit) had no way out at all: the panel showed
 * the foreign value, while the retry went with the same old version.
 *
 * ⚠ The mock server here CHECKS the version, unlike `conflictHold.test.tsx`:
 * without this the old version stayed unnoticed by any test.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: {
    source?: Record<string, unknown>[];
    columns?: ColumnRegular[];
    onAfteredit?: (event: { detail: unknown }) => void;
  }) => (
    <div data-testid="revogrid-stub">
      {[
        { id: 'c1-42', column: 'C1', val: '42' },
        { id: 'c2-7', column: 'C2', val: '7' },
      ].map((cell) => (
        <button
          key={cell.id}
          type="button"
          onClick={() =>
            props.onAfteredit?.({ detail: { prop: cell.column, model: { __rowKey: rowId }, val: cell.val } })
          }
        >
          {`edit-${cell.id}`}
        </button>
      ))}
      <span data-testid="shown-C1">
        {String((props.source ?? []).find((row) => row['__rowKey'] === rowId)?.['C1'] ?? '')}
      </span>
    </div>
  ),
}));

const DocumentId = 9;
const Table = 1;
const Period = 202609;

function column(code: string, ordinal: number): ColumnDto {
  return {
    code,
    dataType: 'Int',
    defaultValue: null,
    displayFormat: null,
    header: `Header ${code}`,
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

/** "Server" state: one version and the value of row `r1`. */
interface ServerRow {
  version: string;
  cells: Record<string, unknown>;
}

let server: ServerRow;

/** How many times to reject `C1` with a `422` value (temporary rejection). */
let refuseC1: number;

/** Key and label of the slice row (by default
1 / «Row one»). */
let rowId = 'r1';
let rowLabel: string | null = 'Row one';

const patches: { baseVersion: string | null; cells: string[]; status: number }[] = [];
let sliceReads = 0;

function sliceOf(row: ServerRow): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: Period,
    tableInstanceId: Table,
    columns: [column('C1', 0), column('C2', 1)],
    rows: [
      {
        cells: { ...row.cells },
        isOrphaned: false,
        label: rowLabel,
        ordinal: 0,
        rowKey: rowId,
        rowKind: 'Item',
        rowVersion: row.version,
      },
    ],
  };
}

function json(body: unknown, status: number): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

function mockServer(initial: ServerRow, shown: ServerRow = initial): void {
  server = initial;
  patches.length = 0;
  sliceReads = 0;

  // ⚠ The first slice is what the screen saw; then — what is on the "server".
  let firstRead = true;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) => {
      if (init?.method !== 'PATCH') {
        sliceReads += 1;
        const row = firstRead ? shown : server;
        firstRead = false;

        return json(sliceOf(row), 200);
      }

      const request = JSON.parse(String(init.body)) as {
        rows: { rowKey: string; baseVersion: string | null; cells: { columnCode: string; value: unknown }[] }[];
      };
      const [row] = request.rows;
      const cells = row?.cells.map((cell) => cell.columnCode) ?? [];

      if (row?.baseVersion !== server.version) {
        patches.push({ baseVersion: row?.baseVersion ?? null, cells, status: 409 });

        return json(
          {
            title: 'Conflict',
            status: 409,
            detail: 'stale',
            errorCode: 'ECR-CELL-0409',
            correlationId: 'c1',
            conflicts: (row?.cells ?? []).map((cell) => ({
              rowKey: rowId,
              columnCode: cell.columnCode,
              yourValue: cell.value,
              theirValue: server.cells[cell.columnCode] ?? null,
              theirUser: 'A. Serikbayev',
              theirOrigin: 'UserEdit',
              theirChangedAt: null,
              currentVersion: server.version,
            })),
          },
          409,
        );
      }

      if (cells.includes('C1') && refuseC1 > 0) {
        refuseC1 -= 1;
        patches.push({ baseVersion: row.baseVersion, cells, status: 422 });

        return json(
          { title: 'Invalid', status: 422, detail: 'C1 refused', errorCode: 'ECR-CELL-0422', correlationId: 'c2', columnCode: 'C1' },
          422,
        );
      }

      patches.push({ baseVersion: row.baseVersion, cells, status: 200 });
      for (const cell of row.cells) server.cells[cell.columnCode] = cell.value;
      server.version = `${server.version}+`;

      return json({ appliedCells: cells.length, rowVersions: { [rowId]: server.version }, validation: [] }, 200);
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
  refuseC1 = 0;
  rowId = 'r1';
  rowLabel = 'Row one';
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('B-09: повтор після відмови — з чинною версією рядка', () => {
  it('відхилена правка, повторена після збереження сусідньої комірки, їде з НОВОЮ версією і приймається', async () => {
    refuseC1 = 1;
    mockServer({ version: 'v1', cells: { C1: 1, C2: 2 } });
    show();
    await screen.findByTestId('revogrid-stub');

    fireEvent.click(screen.getByRole('button', { name: 'edit-c1-42' }));
    await passDebounce();
    expect(patches[0]).toEqual({ baseVersion: 'v1', cells: ['C1'], status: 422 });

    // A neighbouring cell of the same row is saved and raises the version.
    fireEvent.click(screen.getByRole('button', { name: 'edit-c2-7' }));
    await passDebounce();
    expect(patches[1]).toEqual({ baseVersion: 'v1', cells: ['C2'], status: 200 });

    fireEvent.click(await screen.findByTestId('grid-retry-save'));
    await wait(300);

    // ⛔ Before the fix `v1` went here and the server answered `409` — every time.
    expect(patches[2]).toEqual({ baseVersion: 'v1+', cells: ['C1'], status: 200 });
    expect(pendingSlice(Table, Period).size).toBe(0);
  });
});

describe('B-09: справжній конфлікт — моє проти чинного, і два виходи', () => {
  it('панель показує обидва значення; «Keep mine» повторює з версією від сервера й перечитує зріз', async () => {
    // The screen saw `v1`, but someone had already written 99 → `v5`.
    mockServer({ version: 'v5', cells: { C1: 99, C2: 2 } }, { version: 'v1', cells: { C1: 1, C2: 2 } });
    show();
    await screen.findByTestId('revogrid-stub');

    fireEvent.click(screen.getByRole('button', { name: 'edit-c1-42' }));
    await passDebounce();
    expect(patches[0]?.status).toBe(409);

    const panel = await screen.findByTestId('grid-conflict');

    // ⚠ The catalog is empty in the tests: `t()` returns `⟦key (parameters)⟧`, so the
    // value is visible exactly as the label's parameters.
    expect(panel.textContent).toContain('yours=42');
    expect(panel.textContent).toContain('value=99');
    // AC-1: the row key is not shown; the label "Row one" comes from the slice data.
    expect(panel.textContent).toContain('row=Row one');
    expect(panel.textContent).toContain('column=Header C1');

    const readsBefore = sliceReads;
    fireEvent.click(screen.getByTestId('grid-conflict-keep'));
    await wait(300);

    expect(patches[1]).toEqual({ baseVersion: 'v5', cells: ['C1'], status: 200 });
    expect(pendingSlice(Table, Period).size).toBe(0);
    expect(sliceReads).toBeGreaterThan(readsBefore);
    expect(screen.queryByTestId('grid-conflict')).toBeNull();
  });

  it('«Discard mine» нічого не шле, знімає мою правку й показує чинне значення', async () => {
    mockServer({ version: 'v5', cells: { C1: 99, C2: 2 } }, { version: 'v1', cells: { C1: 1, C2: 2 } });
    show();
    await screen.findByTestId('revogrid-stub');

    fireEvent.click(screen.getByRole('button', { name: 'edit-c1-42' }));
    await passDebounce();

    // AC-2 (doc-flow-ui-polish): a conflict rejection shows the "not saved" banner until the person decides.
    expect(await screen.findByText('⟦grid.saveError⟧')).toBeTruthy();
    fireEvent.click(await screen.findByTestId('grid-conflict-discard'));
    await wait(300);

    // …and after "Discard mine" there is no edit, so the rejection banner ("The server rejected / NOT SAVED") disappears too.
    expect(screen.queryByText('⟦grid.saveError⟧')).toBeNull();
    // fx-discard-chip: and the "Not saved" chip above the grid goes out too — no unsaved cells remain.
    expect(screen.queryByText('⟦grid.saveFailedMark⟧')).toBeNull();
    expect(document.querySelector('[data-save-status="error"]')).toBeNull();
    expect(patches).toHaveLength(1);
    expect(pendingSlice(Table, Period).size).toBe(0);
    expect(screen.getByTestId('shown-C1').textContent).toBe('99');
    expect(screen.queryByTestId('grid-conflict')).toBeNull();
  });

  it('панель не гасне від збереження ІНШОЇ комірки, доки конфліктна не розв\'язана', async () => {
    mockServer({ version: 'v5', cells: { C1: 99, C2: 2 } }, { version: 'v1', cells: { C1: 1, C2: 2 } });
    show();
    await screen.findByTestId('revogrid-stub');

    fireEvent.click(screen.getByRole('button', { name: 'edit-c1-42' }));
    await passDebounce();
    await screen.findByTestId('grid-conflict');

    fireEvent.click(screen.getByRole('button', { name: 'edit-c2-7' }));
    await passDebounce();

    expect(screen.getByTestId('grid-conflict')).toBeTruthy();
  });
});

describe('doc-flow-ui-polish: підписи й пояснення', () => {
  it('AC-1: рядок без підпису з ключем-GUID у конфлікті показується як «Row N», а не 32 hex', async () => {
    rowId = '3f2a9c1b7d4e48a6b5c0d1e2f3a4b5c6';
    rowLabel = null;
    mockServer({ version: 'v5', cells: { C1: 99, C2: 2 } }, { version: 'v1', cells: { C1: 1, C2: 2 } });
    show();
    await screen.findByTestId('revogrid-stub');

    fireEvent.click(screen.getByRole('button', { name: 'edit-c1-42' }));
    await passDebounce();

    const panel = await screen.findByTestId('grid-conflict');
    expect(panel.textContent).not.toContain(rowId);
    // «Row» каже саме речення («Row {row}, column …») — тут лише номер, інакше «Row Row 1».
    expect(panel.textContent).toMatch(/row=1\b/);
  });

  it('AC-5: Undo/Redo без історії вимкнені й пояснюють чому', async () => {
    mockServer({ version: 'v1', cells: { C1: 1, C2: 2 } });
    show();
    await screen.findByTestId('revogrid-stub');

    expect(screen.getByText('⟦grid.undo⟧').closest('button')?.getAttribute('title')).toBe('⟦grid.undo.empty⟧');
    expect(screen.getByText('⟦grid.redo⟧').closest('button')?.getAttribute('title')).toBe('⟦grid.redo.empty⟧');
  });
});