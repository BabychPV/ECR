import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { EcrApiError, SheetBeingSubmittedMessageKey } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { addRowRetryDelayMs, shouldRetryAddRow, useAddRow } from '../useAddRow';

/**
 * Y7-03 (client): adding a row is retried after a transient `409 sheetBeingSubmitted`, but not after
 * the row ceiling (`ECR-ROW-0409`).
 *
 * ⛔ Mutation proofs: remove `retry` from `useAddRow` — "retried after sheetBeingSubmitted" fails;
 * make `shouldRetryAddRow` unconditional — "ECR-ROW-0409 is not retried" fails.
 */
const showApiError = vi.hoisted(() => vi.fn());
vi.mock('@/shared/ui/notify', () => ({ showApiError, showWarning: vi.fn() }));
const followRecalculation = vi.hoisted(() => vi.fn());
vi.mock('@/features/grid/useCellPatch', () => ({ followRecalculation }));

function json(body: unknown, status: number): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

const busy = () =>
  json(
    { title: 'Busy', status: 409, errorCode: 'ECR-DOC-4091', messageKey: SheetBeingSubmittedMessageKey },
    409,
  );

let client = new QueryClient({ defaultOptions: { mutations: { retry: false } } });

const wrapper = ({ children }: { children: ReactNode }) => (
  <QueryClientProvider client={client}>{children}</QueryClientProvider>
);

describe('useAddRow', () => {
  const fetchMock = vi.fn<(input: RequestInfo | URL) => Promise<Response>>();

  beforeEach(() => {
    client = new QueryClient({ defaultOptions: { mutations: { retry: false } } });
    fetchMock.mockReset();
    showApiError.mockReset();
    vi.stubGlobal('fetch', fetchMock);
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    client.clear();
  });

  it('повторюється після sheetBeingSubmitted і без червоного тосту', async () => {
    fetchMock.mockResolvedValueOnce(busy()).mockResolvedValue(json({ rowKey: 'r1' }, 200));
    const onAdded = vi.fn();
    const { result } = renderHook(() => useAddRow(5, 9, onAdded, 202603), { wrapper });

    act(() => result.current.mutate());

    await waitFor(() => expect(onAdded).toHaveBeenCalledTimes(1), { timeout: 4000 });
    expect(fetchMock).toHaveBeenCalledTimes(2);
    expect(showApiError).not.toHaveBeenCalled();
  }, 8000);

  /** F58, F86: the row lies on the server already; an error after that is not its refusal. */
  it('a step after the added row fails: no refusal is shown, and the table is read again', async () => {
    fetchMock.mockResolvedValue(json({ rowKey: 'r1' }, 200));
    const logged = vi.spyOn(console, 'error').mockImplementation(() => undefined);
    const read = vi.spyOn(client, 'invalidateQueries');
    const onAdded = vi.fn(() => {
      throw new Error('drawing failed');
    });
    const { result } = renderHook(() => useAddRow(5, 9, onAdded, 202603), { wrapper });

    act(() => result.current.mutate());

    await waitFor(() => expect(result.current.isSuccess).toBe(true));
    expect(onAdded).toHaveBeenCalledTimes(1);
    expect(showApiError).not.toHaveBeenCalled();
    expect(read).toHaveBeenCalledWith({ queryKey: queryKeys.slices.one(9, 202603) });
    logged.mockRestore();
  });

  it('ECR-ROW-0409 не повторюється й показується', async () => {
    fetchMock.mockResolvedValue(
      json({ title: 'Limit', status: 409, errorCode: 'ECR-ROW-0409', messageKey: 'err.ECR-ROW-0409.limit' }, 409),
    );
    const { result } = renderHook(() => useAddRow(5, 9, vi.fn(), 202603), { wrapper });

    act(() => result.current.mutate());

    await waitFor(() => expect(showApiError).toHaveBeenCalledTimes(1));
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  // ✎ SHEETNAME (debt 09.11). Mutation: remove `followRecalculation` from `onSuccess` — fails.
  it('стежить за задачею формул нового рядка (SHEETNAME) і оновлює зріз', async () => {
    followRecalculation.mockReset();
    fetchMock.mockResolvedValue(json({ rowKey: 'r1', recalculationJobId: 'job-7' }, 201));
    const onAdded = vi.fn();
    const { result } = renderHook(() => useAddRow(5, 9, onAdded, 202603), { wrapper });

    act(() => result.current.mutate());

    await waitFor(() => expect(onAdded).toHaveBeenCalledTimes(1));
    expect(followRecalculation).toHaveBeenCalledWith(client, 'job-7', 5, 202603);
  });

  it('без задачі формул не стежить', async () => {
    followRecalculation.mockReset();
    fetchMock.mockResolvedValue(json({ rowKey: 'r1', recalculationJobId: null }, 201));
    const onAdded = vi.fn();
    const { result } = renderHook(() => useAddRow(5, 9, onAdded, 202603), { wrapper });

    act(() => result.current.mutate());

    await waitFor(() => expect(onAdded).toHaveBeenCalledTimes(1));
    expect(followRecalculation).not.toHaveBeenCalled();
  });

  it('політика: ліміт спроб і Retry-After як нижня межа відступу', () => {
    const transient = new EcrApiError({
      title: 'Busy',
      status: 409,
      errorCode: 'ECR-DOC-4091',
      correlationId: 'c',
      extensions2: { messageKey: SheetBeingSubmittedMessageKey },
      retryAfterSeconds: 7,
    });

    expect(shouldRetryAddRow(0, transient)).toBe(true);
    expect(shouldRetryAddRow(2, transient)).toBe(false);
    expect(addRowRetryDelayMs(0, transient)).toBe(7000);
    expect(addRowRetryDelayMs(1, new Error('x'))).toBe(2000);
  });
});
