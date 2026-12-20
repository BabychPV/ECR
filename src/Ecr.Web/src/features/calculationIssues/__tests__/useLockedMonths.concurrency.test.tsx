import { renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JSX, ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DocumentTableDto } from '@/api/types';
import { useLockedMonths } from '@/features/calculationIssues/useLockedMonths';

/**
 * login-docopen-speed (AC-4): the annual document (20 sheets) on opening sent 20 `submission-target` requests at once and
 * occupied all browser connections. ✎ perf-live-doc96: now the states of all sheets are read by ONE batch request
 * `submission-targets` — it occupies no connections, there is no queue, and ALL sheets are read.
 */
const apiFetchMock = vi.fn();

vi.mock('@/api/client', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/api/client')>();

  return { ...original, apiFetch: (...args: unknown[]) => apiFetchMock(...args) as Promise<unknown> };
});

function tableOf(sheetDefId: number): DocumentTableDto {
  return { sheetDefId, sheetCopyId: null } as unknown as DocumentTableDto;
}

describe('useLockedMonths — пакетне читання станів аркушів', () => {
  beforeEach(() => {
    apiFetchMock.mockReset();
  });
  afterEach(() => vi.restoreAllMocks());

  it('20 аркушів: один пакетний запит на всі двадцять', async () => {
    apiFetchMock.mockImplementation(async (url: string) => {
      const ids = new URL(url, 'http://x').searchParams.getAll('sheetDefId').map(Number);

      return ids.map((id) => ({ sheetDefId: id, sheetCopyId: null, target: { periods: [], monthStates: [], monthTables: [], monthColumnCodes: [] } }));
    });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }): JSX.Element => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    );
    const tables = Array.from({ length: 20 }, (_, index) => tableOf(350 + index));

    renderHook(() => useLockedMonths(96, 202601, true, tables), { wrapper });

    await waitFor(() =>
      expect(
        client.getQueryCache().findAll({ queryKey: ['submission-target', 96] }).filter((q) => q.state.status === 'success'),
      ).toHaveLength(20),
    );
    const urls = apiFetchMock.mock.calls.map((call) => String(call[0]));
    expect(urls).toHaveLength(1);
    expect(urls[0]).toContain('/api/v1/documents/96/submission-targets/compact?periodKey=202601');
    expect(new URL(urls[0] ?? '', 'http://x').searchParams.getAll('sheetDefId')).toHaveLength(20);
  });

  it('аркуш без цілі в пакеті читається окремо (та сама відмова сервера)', async () => {
    apiFetchMock.mockImplementation(async (url: unknown) => {
      if (String(url).includes('/submission-targets')) {
        return [
          { sheetDefId: 1, sheetCopyId: null, target: { periods: [], monthStates: [], monthTables: [], monthColumnCodes: [] } },
          { sheetDefId: 2, sheetCopyId: null, target: null },
        ];
      }
      throw new Error('forbidden');
    });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }): JSX.Element => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    );

    renderHook(() => useLockedMonths(96, 202601, true, [tableOf(1), tableOf(2)]), { wrapper });

    await waitFor(() => expect(apiFetchMock).toHaveBeenCalledTimes(2));
    expect(String(apiFetchMock.mock.calls[1]?.[0])).toContain('/submission-target?sheetDefId=2&periodKey=202601');
  });

  // ✎ perf-phase2 (review #1077): 120 sheets — three batch requests of ≤ 50, no single ones.
  it('120 аркушів: пакет частинами по 50, без окремих запитів', async () => {
    apiFetchMock.mockImplementation(async (url: string) => {
      const ids = new URL(url, 'http://x').searchParams.getAll('sheetDefId').map(Number);

      return ids.map((id) => ({ sheetDefId: id, sheetCopyId: null, target: { periods: [], monthStates: [], monthTables: [], monthColumnCodes: [] } }));
    });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }): JSX.Element => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    );
    const tables = Array.from({ length: 120 }, (_, index) => tableOf(1000 + index));

    renderHook(() => useLockedMonths(96, 202601, true, tables), { wrapper });

    await waitFor(() =>
      expect(
        client.getQueryCache().findAll({ queryKey: ['submission-target', 96] }).filter((q) => q.state.status === 'success'),
      ).toHaveLength(120),
    );
    const sizes = apiFetchMock.mock.calls.map((call) => new URL(String(call[0]), 'http://x').searchParams.getAll('sheetDefId').length);
    expect(apiFetchMock.mock.calls.every((call) => String(call[0]).includes('/submission-targets/compact?'))).toBe(true);
    expect(sizes).toEqual([50, 50, 20]);
  });
});
