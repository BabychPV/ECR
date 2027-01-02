import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { showWarning } from '@/shared/ui/notify';
import { cancelAutosave } from '../autosave';
import { pendingSlice, resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
// The grid loads it when it mounts; here it must be ready at the first paste.
import '../pastePlan';

/**
 * F6-03: an Excel paste larger than the table is clipped, but the person is told
 * how many rows and columns did not fit. Until then it was silent: "pasted", and two
 * thirds of the data were not entered.
 */
vi.mock('@/features/grid/autosave', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/grid/autosave')>();

  return { ...actual, scheduleAutosave: (): void => undefined };
});

vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showWarning: vi.fn(),
}));

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => <div data-testid="revogrid-stub" />,
}));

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

function slice(closedColumn: string | null = null): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [column('C1', 0), column('C2', 1)].map((c) => ({ ...c, isReadOnly: c.code === closedColumn })),
    rows: ['r1', 'r2'].map((rowKey, ordinal) => ({
      cells: { C1: 1, C2: 2 },
      isOrphaned: false,
      label: null,
      ordinal,
      rowKey,
      rowKind: 'Item' as const,
      rowVersion: 'v1',
    })),
  };
}

function show(closedColumn: string | null = null): void {
  vi.stubGlobal(
    'fetch',
    // A save on its way: these tests look at what the paste put into the store, before the server has it.
    vi.fn((_url: string, init?: RequestInit) =>
      init?.method === 'PATCH' ? new Promise<Response>(() => undefined) :
      Promise.resolve(new Response(JSON.stringify(slice(closedColumn)), { status: 200, headers: { 'Content-Type': 'application/json' } })),
    ),
  );

  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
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

async function paste(text: string): Promise<void> {
  // ⚠ The anchor without selection is the corner of the table (`r1:C1`).
  await act(async () => {
    fireEvent.paste(screen.getByTestId('revogrid-stub'), { clipboardData: { getData: () => text } });
    await Promise.resolve();
  });
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  vi.mocked(showWarning).mockClear();
});

describe('DocumentGrid: вставка, більша за таблицю (F6-03)', () => {
  it('рядок і колонка не вмістилися — вставлено те, що влізло, і сказано, скільки відкинуто', async () => {
    show();
    await screen.findByTestId('revogrid-stub');
    // Wait for the slice: without it the paste has nowhere to land.
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 50));
    });

    await paste('1\t2\t3\n4\t5\t6\n7\t8\t9\n');

    expect([...pendingSlice(1, 202609).keys()].sort()).toEqual(['r1:C1', 'r1:C2', 'r2:C1', 'r2:C2']);
    // ⛔ Mutation: remove the warning in `onPaste` and there are no calls here.
    const shown = vi.mocked(showWarning).mock.calls.map(([message]) => String(message));
    expect(shown).toHaveLength(1);
    expect(shown[0]).toContain('grid.pasteClipped');
    expect(shown[0]).toContain('rows=1');
    expect(shown[0]).toContain('columns=1');
  });

  // F443: the refusal named only the closed cells; that a column lies outside the table came out at the next attempt.
  it.each([
    ['1\t2\t3\n', 'rows=0', 'columns=1'],
    ['1\t2\n3\t4\n5\t6\n', 'rows=1', 'columns=0'],
  ])('a refused paste (%j) also says what would not have fitted', async (text, rows, columns) => {
    show('C2');
    await screen.findByTestId('revogrid-stub');
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 50));
    });

    await paste(text);

    const note = await screen.findByText(/grid\.pasteClipped/);
    expect(note.textContent).toContain(rows);
    expect(note.textContent).toContain(columns);
    expect(pendingSlice(1, 202609).size).toBe(0);
  });

  it('усе вмістилося — без попередження', async () => {
    show();
    await screen.findByTestId('revogrid-stub');
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 50));
    });

    await paste('1\t2\n3\t4\n');

    expect(pendingSlice(1, 202609).size).toBe(4);
    expect(vi.mocked(showWarning)).not.toHaveBeenCalled();
  });
});
