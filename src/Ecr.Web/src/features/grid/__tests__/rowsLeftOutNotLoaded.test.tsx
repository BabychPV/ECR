import { act, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import type { PatchCellsRequest, PatchCellsResponse, RowKeyResponse } from '@/api/types';
import { applyPatchLocally } from '../cellPatchRequest';
import { useAddRow } from '../useAddRow';

/** F13: the part with the words did not come from the network - the person still hears that an approved month does not take the rows. */
const showWarning = vi.hoisted(() => vi.fn<(message: string, stays?: string, onClose?: () => void) => void>());
vi.mock('@/shared/ui/notify', () => ({ showApiError: vi.fn(), showErrorText: vi.fn(), showWarning }));
vi.mock('@/features/grid/useCellPatch', () => ({ followRecalculation: vi.fn() }));
vi.mock('@/features/grid/lazyPiece', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/features/grid/lazyPiece')>();
  const offline = (): Promise<never> => Promise.reject(new TypeError('Failed to fetch dynamically imported module'));
  return { lazyPiece: (_load: unknown, ...rest: [string, string?]) => original.lazyPiece(offline, ...rest) };
});

const leftOut = { months: '2026-01', hiddenMonths: false, rowNames: ['12'], rows: 1 };
let client = new QueryClient();
const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;

beforeEach(() => {
  client = new QueryClient({ defaultOptions: { mutations: { retry: false } } });
  showWarning.mockReset();
});
afterEach(() => {
  vi.unstubAllGlobals();
  client.clear();
});

/** Said once, and it stays until it is closed. */
const told = (): Promise<void> =>
  waitFor(() => expect(showWarning.mock.calls).toEqual([[expect.stringContaining('grid.rowsLeftOutNotLoaded'), 'rows-left-out-not-loaded']]));

it('the button "Add row"', async () => {
  const answer = { rowKey: 'r1', leftOut } as RowKeyResponse;
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(answer), { status: 200, headers: { 'Content-Type': 'application/json' } })));
  const { result } = renderHook(() => useAddRow(5, 9, vi.fn(), 202601), { wrapper });
  act(() => result.current.mutate());
  await told();
});

it('rows saved with their cells; nothing left out - nothing is said', async () => {
  const request: PatchCellsRequest = {
    origin: 'UserEdit', tableInstanceId: 9, periodKey: 202601,
    rows: [{ rowKey: 'R1', baseVersion: null, cells: [{ columnCode: 'C1', isEmpty: false, value: '7' }] }],
  };
  const answer = (left: typeof leftOut | null): PatchCellsResponse => ({ appliedCells: 1, rowVersions: { R1: 'v1' }, validation: [], leftOut: left }) as PatchCellsResponse;
  applyPatchLocally(client, request, answer(null));
  applyPatchLocally(client, request, answer(leftOut));
  await told();
});
