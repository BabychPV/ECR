import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { showWarning } from '@/shared/ui/notify';
import { cancelAutosave } from '../autosave';
import { inFlightRowKeys } from '../inFlightEdits';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * `X2-01`: two edits of one cell before saving (or return to
 * the saved value per `V-01`). The step's "was" was taken from the CACHE, not from what is shown:
 * "10 -> 20 -> 25" gave step `{10->25}`: Undo wrote 10, which was not on screen,
 * and the next Undo falsely said "changed after the step" (`grid.undoChangedSince`).
 *
 * ⚠ Autosave is muted: the order of requests is set by the test (Ctrl+S, Ctrl+Z).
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
      {['20', '25', '10'].map((val) => (
        <button
          key={val}
          type="button"
          onClick={() => props.onAfteredit?.({ detail: { prop: 'C1', model: { __rowKey: 'r1' }, val } })}
        >
          {`type-${val}`}
        </button>
      ))}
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
        new Response(JSON.stringify(slice(10, 'v1')), { status: 200, headers: { 'Content-Type': 'application/json' } }),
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

async function type(value: string): Promise<void> {
  await act(async () => {
    fireEvent.click(screen.getByRole('button', { name: `type-${value}` }));
    await Promise.resolve();
  });
}

/** Waits until the request leaves the road and the response lands in the cache. */
async function settled(count: number): Promise<void> {
  await waitFor(() => expect(patches).toHaveLength(count));
  await waitFor(() => expect(inFlightRowKeys(1, 202609).size).toBe(0));
}

function sent(index: number): number {
  return Number(patches[index]?.[0]?.cells[0]?.value);
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  vi.mocked(showWarning).mockClear();
});

describe('DocumentGrid: Undo двох правок однієї комірки (X2-01)', () => {
  it('10 → 20 → 25: Undo повертає 20 (показане), потім 10 — без хибного попередження', async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');

    await type('20');
    await type('25');
    await press('s', 'KeyS');
    await settled(1);
    expect(sent(0)).toBe(25);

    await press('z', 'KeyZ');
    await settled(2);
    // ⛔ Mutation: remove `asShownStep` in `applyEditedValue` and 10 goes out here.
    expect(sent(1)).toBe(20);

    await press('z', 'KeyZ');
    await settled(3);
    expect(sent(2)).toBe(10);
    expect(vi.mocked(showWarning)).not.toHaveBeenCalled();
  });

  it('V-01: 10 → 20 → 10 (не збережено) — Ctrl+Z повертає 20 без хибного попередження', async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');

    await type('20');
    await type('10');

    await press('z', 'KeyZ');

    // ⛔ Mutation: remove the step in the `V-01` branch: Undo of step `{10->20}` sees 10
    // instead of 20 and shows `grid.undoChangedSince`, having sent nothing.
    await settled(1);
    expect(sent(0)).toBe(20);
    expect(vi.mocked(showWarning)).not.toHaveBeenCalled();
  });

  it('повторне введення того самого незбереженого значення не пише порожнього кроку', async () => {
    mockServer();
    show();
    await screen.findByTestId('revogrid-stub');

    await type('20');
    await type('20');
    await press('s', 'KeyS');
    await settled(1);

    await press('z', 'KeyZ');
    await settled(2);
    expect(sent(1)).toBe(10);

    // ⛔ Without filtering, the history would keep one more step `{10->20}`: the second Ctrl+Z
    // would see 10 instead of 20 and falsely say "changed after the step".
    await press('z', 'KeyZ');
    await act(async () => {
      await Promise.resolve();
    });
    expect(patches).toHaveLength(2);
    expect(vi.mocked(showWarning)).not.toHaveBeenCalled();
  });
});
