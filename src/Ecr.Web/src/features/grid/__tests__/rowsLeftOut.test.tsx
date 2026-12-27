import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import type { PatchCellsRequest, PatchCellsResponse, RowKeyResponse } from '@/api/types';
import { applyPatchLocally } from '../cellPatchRequest';
import { useAddRow } from '../useAddRow';

/**
 * F13: a row added after a month was approved is not in that month. The person who adds it is told: which rows, which months, what to do.
 */
const showWarning = vi.hoisted(() => vi.fn<(message: string, stays?: string, onClose?: () => void) => void>());
vi.mock('@/shared/ui/notify', () => ({ showApiError: vi.fn(), showErrorText: vi.fn(), showWarning }));
vi.mock('@/features/grid/useCellPatch', () => ({ followRecalculation: vi.fn() }));
vi.mock('@/shared/i18n', async (original) => ({
  ...(await original<object>()),
  t: (key: string, params?: Record<string, string | number>) =>
    `${key}(${Object.entries(params ?? {}).map(([name, value]) => `${name}=${value}`).join('; ')})`,
}));

interface LeftOut {
  months: string | null;
  hiddenMonths: boolean;
  rowNames: string[];
  rows: number;
}

let client = new QueryClient();
const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;

describe('rows an approved month does not take', () => {
  beforeEach(() => {
    client = new QueryClient({ defaultOptions: { mutations: { retry: false } } });
    showWarning.mockReset();
  });

  afterEach(() => {
    // The person closes every message, so the next test starts without one.
    for (const [, , onClose] of showWarning.mock.calls) onClose?.();
    vi.unstubAllGlobals();
    client.clear();
  });

  function patched(leftOut: LeftOut | null): void {
    const request: PatchCellsRequest = {
      origin: 'UserEdit',
      tableInstanceId: 9,
      periodKey: 202601,
      rows: [{ rowKey: 'R1', baseVersion: null, cells: [{ columnCode: 'C1', isEmpty: false, value: '7' }] }],
    };
    const response = { appliedCells: 1, rowVersions: { R1: 'v1' }, validation: [], leftOut } as PatchCellsResponse;
    applyPatchLocally(client, request, response);
  }

  it('the button "Add row": the months and the row are named', async () => {
    const answer = {
      rowKey: 'r1',
      leftOut: { months: '2026-01, 2026-11', hiddenMonths: false, rowNames: ['12'], rows: 1 } satisfies LeftOut,
    } as RowKeyResponse;
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(answer), { status: 200, headers: { 'Content-Type': 'application/json' } })));
    const { result } = renderHook(() => useAddRow(5, 9, vi.fn(), 202601), { wrapper });

    act(() => result.current.mutate());

    await waitFor(() => expect(showWarning).toHaveBeenCalledTimes(1));
    expect(showWarning.mock.calls[0]?.[0]).toBe('grid.rowsLeftOut(months=2026-01, 2026-11; rows=12)');
  });

  it('many pasted rows: the named ones and how many more', async () => {
    patched({ months: '2026-11', hiddenMonths: true, rowNames: ['1', '2', '3', '4', '5'], rows: 7 });

    await waitFor(() => expect(showWarning).toHaveBeenCalledTimes(1));
    expect(showWarning.mock.calls[0]?.[0]).toBe(
      'grid.rowsLeftOutAndHidden(months=2026-11; rows=grid.rowsLeftOutMore(rows=1, 2, 3, 4, 5; count=2))',
    );
  });

  it('only months outside the role: none is named', async () => {
    patched({ months: null, hiddenMonths: true, rowNames: ['1'], rows: 1 });

    await waitFor(() => expect(showWarning).toHaveBeenCalledTimes(1));
    expect(showWarning.mock.calls[0]?.[0]).toBe('grid.rowsLeftOutHidden(rows=1)');
  });

  it('ten rows one by one: one message with all of them; closed, it starts again', async () => {
    for (let i = 1; i <= 10; i++) {
      patched({ months: '2026-11', hiddenMonths: false, rowNames: [`R${i}`], rows: 1 });
    }

    await waitFor(() => expect(showWarning).toHaveBeenCalledTimes(10));
    expect([...new Set(showWarning.mock.calls.map((call) => call[1]))]).toEqual(['rows-left-out:9']);
    expect(showWarning.mock.calls[9]?.[0]).toBe(
      'grid.rowsLeftOut(months=2026-11; rows=grid.rowsLeftOutMore(rows=R1, R2, R3, R4, R5; count=5))',
    );

    showWarning.mock.calls[9]?.[2]?.();
    patched({ months: '2026-11', hiddenMonths: false, rowNames: ['R11'], rows: 1 });
    await waitFor(() => expect(showWarning).toHaveBeenCalledTimes(11));
    expect(showWarning.mock.calls[10]?.[0]).toBe('grid.rowsLeftOut(months=2026-11; rows=R11)');
  });

  it('no approved month: nothing is said', async () => {
    patched(null);
    await new Promise((resolve) => setTimeout(resolve, 20));

    expect(showWarning).not.toHaveBeenCalled();
  });
});
