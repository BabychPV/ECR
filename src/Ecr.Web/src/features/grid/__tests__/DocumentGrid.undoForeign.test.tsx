import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { seedSlice } from '../paging/__tests__/paging.fixtures';
import { showWarning } from '@/shared/ui/notify';
import { cancelAutosave } from '../autosave';
import { inFlightRowKeys } from '../inFlightEdits';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * `G1-05`: Undo reverts ITS OWN step, not what someone else has written since.
 * Until then the step went blindly with the fresh row version and without `before`, and the server
 * accepted the write over someone else's value that was already on screen.
 *
 * ⚠ Autosave is muted: the request order is set by the test (Ctrl+S, Ctrl+Z).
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
  RevoGrid: (props: { onAfteredit?: (event: { detail: unknown }) => void }) => (
    <div data-testid="revogrid-stub">
      <button
        type="button"
        onClick={() => props.onAfteredit?.({ detail: { prop: 'C1', model: { __rowKey: 'r1' }, val: '5' } })}
      >
        type-5
      </button>
    </div>
  ),
}));

function column(): ColumnDto {
  return {
    code: 'C1',
    dataType: 'Int',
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
  };
}

function slice(value: number, version: string): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [column()],
    rows: [
      {
        cells: { C1: value },
        isOrphaned: false,
        label: null,
        ordinal: 0,
        rowKey: 'r1',
        rowVersion: version,
        rowKind: 'Item' as const,
      },
    ],
  };
}

const patches: { cells: { columnCode: string; value: unknown }[] }[][] = [];

function mockServer(): void {
  patches.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn((_path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        patches.push((JSON.parse(String(init.body)) as { rows: { cells: { columnCode: string; value: unknown }[] }[] }).rows);

        return Promise.resolve(
          new Response(JSON.stringify({ appliedCells: 1, rowVersions: { r1: `v${String(patches.length + 1)}` }, validation: [] }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          }),
        );
      }

      return Promise.resolve(
        new Response(JSON.stringify(slice(1, 'v1')), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      );
    }),
  );
}

function show(): QueryClient {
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

  return client;
}

async function press(key: string, code: string): Promise<void> {
  await act(async () => {
    fireEvent.keyDown(screen.getByTestId('revogrid-stub'), { key, code, ctrlKey: true });
    await Promise.resolve();
  });
}

/** Step: C1 1 → 5, saved (the server bumped the version). */
async function editAndSave(): Promise<void> {
  await screen.findByTestId('revogrid-stub');
  fireEvent.click(screen.getByRole('button', { name: 'type-5' }));
  await press('s', 'KeyS');
  await waitFor(() => expect(patches).toHaveLength(1));
  // ⚠ The request being sent does not yet mean the response is applied: `Response.json`
  // is parsed over several ticks, and a late response would land in the cache (`C1 = 5`,
  // `applyPatchLocally`) ON TOP of the "foreign" slice that the test puts next — the foreign
  // edit would no longer be on screen. So the step is complete only when the request is out of the way.
  await waitFor(() => expect(inFlightRowKeys(1, 202609).size).toBe(0));
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  vi.mocked(showWarning).mockClear();
});

describe('DocumentGrid: Undo не затирає чужу правку (G1-05)', () => {
  it('комірку відтоді змінив хтось інший — Undo її не чіпає й каже про це', async () => {
    mockServer();
    const client = show();
    await editAndSave();

    // A colleague wrote 9; the slice refetch brought it to the screen.
    await act(async () => {
      // ✎ Paging: a re-read lands as frame + page (what the frame query's open request stores).
      seedSlice(client, slice(9, 'v9'));
      // ⚠ TanStack's `notifyManager` dispatches the change to observers via
      // `setTimeout(0)`: without a pause Ctrl+Z would go through the handler of the PREVIOUS render,
      // where the cell still holds its own 5 — and would legitimately roll back (the same trick
      // as `refetch` in `RulesMatrixPanel.unsaved.test.tsx`).
      await new Promise((resolve) => setTimeout(resolve, 50));
    });

    await press('z', 'KeyZ');

    // ⛔ Mutation: remove the check in `applyHistory` — here a second PATCH with C1=1.
    expect(patches).toHaveLength(1);
    expect(vi.mocked(showWarning)).toHaveBeenCalledWith('⟦grid.undoChangedSince (count=1)⟧');
  });

  it('контроль: у комірці досі значення кроку — Undo відкочує як завжди', async () => {
    mockServer();
    show();
    await editAndSave();

    await press('z', 'KeyZ');

    await waitFor(() => expect(patches).toHaveLength(2));
    expect(Number(patches[1]?.[0]?.cells[0]?.value)).toBe(1);
    expect(vi.mocked(showWarning)).not.toHaveBeenCalled();
  });
});
