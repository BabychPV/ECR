import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { buildRequest, useCellPatch } from '../useCellPatch';
import type { PatchCellsResponse } from '@/api/types';
import { historyOf, seaWaterRow } from '@/features/permits/history/__tests__/historyFixture';
import { permitHistoryKey } from '@/features/permits/history/permitHistoryRead';

/**
 * Visible save state (`B-35`, `#38`).
 *
 * ⛔ D-134: silent autosave is a danger, not a convenience. These tests
 * prove that `status` really goes through `saving → saved`/`error`, and not
 * merely that `patch()` does not throw.
 */

function respond(body: unknown, status = 200): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      Promise.resolve(
        new Response(JSON.stringify(body), {
          status,
          headers: { 'Content-Type': 'application/json' },
        }),
      ),
    ),
  );
}

function wrapper({ children }: { children: ReactNode }) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return <QueryClientProvider client={client}>{children}</QueryClientProvider>;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('useCellPatch — видимий індикатор', () => {
  it('idle → saving → saved на успішному збереженні', async () => {
    const response: PatchCellsResponse = { appliedCells: 1, rowVersions: { R1: '0x02' }, validation: [] };
    respond(response);

    const { result } = renderHook(() => useCellPatch(7), { wrapper });

    expect(result.current.status).toBe('idle');

    let pending: Promise<PatchCellsResponse>;
    act(() => {
      pending = result.current.patch(buildRequest(700, 202609, []));
    });

    // ⚠ Synchronously after the call: the operator must see "saving", not
    // learn about it only after the request has finished.
    expect(result.current.status).toBe('saving');

    await act(async () => {
      await pending;
    });

    expect(result.current.status).toBe('saved');
  });

  it('status повертається в idle після завершення видимого вікна', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });

    const response: PatchCellsResponse = { appliedCells: 0, rowVersions: {}, validation: [] };
    respond(response);

    const { result } = renderHook(() => useCellPatch(7), { wrapper });

    await act(async () => {
      await result.current.patch(buildRequest(700, 202609, []));
    });

    expect(result.current.status).toBe('saved');

    await act(async () => {
      vi.advanceTimersByTime(2100);
    });

    await waitFor(() => expect(result.current.status).toBe('idle'));

    vi.useRealTimers();
  });

  it('status стає error, якщо сервер відхиляє запит', async () => {
    respond({ title: 'Конфлікт', status: 409, errorCode: 'ECR-CELL-0409', correlationId: 'c1' }, 409);

    const { result } = renderHook(() => useCellPatch(7), { wrapper });

    await act(async () => {
      await expect(result.current.patch(buildRequest(700, 202609, []))).rejects.toThrow();
    });

    expect(result.current.status).toBe('error');
  });
});

describe('F07: a number saved by hand in place of a calculated one that two permits share', () => {
  const month = seaWaterRow().splitMonths[0]!;
  const divided = { columnCode: 'Feb', total: '12.4', parts: ['5.4', '7'], isSplit: true, isCalculated: true };

  it.each([
    ['the divided number', 'Feb', true],
    ['another cell of the row', 'Mar', false],
  ])('the parts are asked for at once: %s', async (_, columnCode, stale) => {
    respond({ appliedCells: 1, rowVersions: { R1: '0x02' }, validation: [] });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(permitHistoryKey(7, 202602), historyOf(seaWaterRow({ splitMonths: [{ ...month, columnCodes: [], cells: [divided] }] })));
    const { result } = renderHook(() => useCellPatch(7), {
      wrapper: ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>,
    });

    await act(async () => {
      await result.current.patch(buildRequest(700, 202602, [{ rowKey: 'R1', columnCode, value: '15', isEmpty: false, baseVersion: '0x01' }]));
    });

    expect(client.getQueryState(permitHistoryKey(7, 202602))?.isInvalidated).toBe(stale);
  });
});
