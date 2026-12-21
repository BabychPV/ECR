import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '@/features/grid/autosave';
import { resetPending } from '@/features/grid/pendingStore';
import { DocumentGrid } from '@/features/grid/DocumentGrid';
import { publishSelection } from '@/features/grid/selectionStore';
import { submissionTargetKey } from '@/features/workflow/api';
import { MeQueryKey } from '@/shared/session/useSession';

/**
 * ✎ D-603: "Bind to PI…" from the document grid. The panel button — only with the `Integration.Manage` right and only for ONE
 * selected monthly cell without a binding; the click opens a (lazy) dialog with this cell's target — table, row,
 * column and all monthly columns; after writing, the slice is re-read.
 *
 * ⛔ Mutations (by hand): remove the right check — "without the right there is no button" turns red; take the column without the selection
 * offset — the target (`columnDefId`) turns red; do not pass `onSaved` — "after writing the slice was re-read" turns red.
 */

vi.mock('@/features/piBinding/BindingModal', () => ({
  BindingModal: (props: { target: unknown; onSaved?: () => void }) => (
    <div data-testid="binding-modal-stub" data-target={JSON.stringify(props.target)}>
      <button type="button" onClick={() => props.onSaved?.()}>
        saved
      </button>
    </div>
  ),
}));

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => <div data-testid="revogrid-stub" />,
}));

const DocumentId = 1;
const TableInstanceId = 7;
const TableDefId = 3;
const SheetDefId = 5;
const PeriodKey = 202601;

function column(code: string, dataType: string, id: number, expression: string | null = null): Record<string, unknown> {
  return {
    code,
    dataType,
    defaultValue: null,
    displayFormat: null,
    expression,
    header: code,
    id,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal: id,
    unitId: null,
    unitSymbol: null,
  };
}

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: PeriodKey,
    tableInstanceId: TableInstanceId,
    // Grid order: NAME (0), M2 (1), M1 (2), TOTAL (3) — months out of order, to check sorting.
    columns: [column('NAME', 'Text', 10), column('M2', 'Decimal', 22), column('M1', 'Decimal', 21), column('TOTAL', 'Decimal', 30, 'M1 + M2')],
    rows: ['r1', 'r2'].map((rowKey, ordinal) => ({
      cells: { NAME: rowKey, M1: '1', M2: '2', TOTAL: '3' },
      isOrphaned: false,
      label: null,
      ordinal,
      rowKey,
      rowKind: 'Item',
      rowVersion: 'v1',
    })),
    // r2:M2 already takes its value from PI — its binding is edited in the constructor, there is no action from the grid.
    sourceCells: { 'r2:M2': { bindingId: 9 } },
  } as unknown as TableSliceDto;
}

function monthColumn(columnCode: string, monthNumber: number): Record<string, unknown> {
  return { tableDefId: TableDefId, columnCode, monthNumber, periodKey: 202600 + monthNumber };
}

function sliceFetches(): number {
  return vi.mocked(fetch).mock.calls.filter(([url]) => String(url).includes('/tables/')).length;
}

async function show(permissions: string[]): Promise<void> {
  vi.stubGlobal(
    'fetch',
    vi.fn(
      async () =>
        new Response(JSON.stringify(sliceFixture()), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    ),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  // The profile is in the cache, as after the app shell (the grid itself does not read `/me`).
  client.setQueryData(MeQueryKey, { permissions });
  client.setQueryData(submissionTargetKey(DocumentId, SheetDefId, PeriodKey), {
    monthColumns: [monthColumn('M1', 1), monthColumn('M2', 2)],
  });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid
          documentId={DocumentId}
          tableInstanceId={TableInstanceId}
          tableDefId={TableDefId}
          sheetDefId={SheetDefId}
          periodKey={PeriodKey}
          readOnly={false}
          allowsDynamicRows
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findByTestId('revogrid-stub');
}

function select(row: number, column: number, toColumn = column): void {
  act(() => publishSelection(TableInstanceId, PeriodKey, { fromRow: row, toRow: row, fromColumn: column, toColumn }));
}

const bindButton = (): HTMLElement | null => document.querySelector('[data-pi-bind-cell]');

afterEach(() => {
  act(() => publishSelection(TableInstanceId, PeriodKey, null));
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid · «Прив\'язати до PI…» (D-603)', () => {
  it('з правом Integration.Manage: кнопка для місячної комірки; клік — діалог з ціллю комірки; запис — зріз перечитано', async () => {
    await show(['Integration.Manage']);
    select(0, 2);

    const button = await waitFor(() => {
      const found = bindButton();
      expect(found).not.toBeNull();
      return found as HTMLElement;
    });
    expect(button.textContent).toBe('⟦piBinding.bindRow⟧');
    expect(screen.queryByTestId('binding-modal-stub')).toBeNull();

    fireEvent.click(button);
    const modal = await screen.findByTestId('binding-modal-stub');
    expect(JSON.parse(modal.getAttribute('data-target') ?? 'null')).toEqual({
      tableDefId: TableDefId,
      rowKey: 'r1',
      rowLabel: expect.any(String),
      columnDefId: 21,
      monthColumns: [
        { id: 21, code: 'M1', monthNumber: 1, isFormula: false, isNumeric: true },
        { id: 22, code: 'M2', monthNumber: 2, isFormula: false, isNumeric: true },
      ],
    });

    const before = sliceFetches();
    fireEvent.click(screen.getByRole('button', { name: 'saved' }));
    await waitFor(() => expect(sliceFetches()).toBeGreaterThan(before));
  });

  it('без права Integration.Manage кнопки немає', async () => {
    await show(['Document.Edit', 'Integration.View']);
    select(0, 2);
    // The selection reached the grid (the same event shows "Return…"/color) — but there is no binding button.
    await act(async () => {
      await Promise.resolve();
    });

    expect(bindButton()).toBeNull();
  });

  it('не місячна колонка, кілька комірок чи комірка вже з PI — кнопки немає', async () => {
    await show(['Integration.Manage']);

    select(0, 2);
    await waitFor(() => expect(bindButton()).not.toBeNull());

    select(0, 0);
    await waitFor(() => expect(bindButton()).toBeNull());

    select(0, 3);
    await waitFor(() => expect(bindButton()).toBeNull());

    select(0, 1, 2);
    await waitFor(() => expect(bindButton()).toBeNull());

    select(1, 1);
    await waitFor(() => expect(bindButton()).toBeNull());

    select(1, 2);
    await waitFor(() => expect(bindButton()).not.toBeNull());
  });
});
