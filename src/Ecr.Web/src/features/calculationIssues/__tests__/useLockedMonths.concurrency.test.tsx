import { renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JSX, ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DocumentTableDto } from '@/api/types';
import { BackgroundMaxInFlight, resetBackgroundQueueForTests } from '@/api/backgroundQueue';
import { useLockedMonths } from '@/features/calculationIssues/useLockedMonths';

/**
 * login-docopen-speed (AC-4): річний документ (20 аркушів) на відкритті слав 20 запитів `submission-target` одразу й
 * займав усі з'єднання браузера (≤ 6 на хост) — довідники й комірки сітки стояли в черзі 17 с. Тепер читання станів
 * аркушів — фонове: одночасно не більше `BackgroundMaxInFlight`, але ВСІ аркуші зрештою прочитано.
 */
const fetchMock = vi.fn();

vi.mock('@/features/workflow/api', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/features/workflow/api')>();

  return { ...original, fetchSubmissionTarget: (...args: unknown[]) => fetchMock(...args) as Promise<unknown> };
});

function tableOf(sheetDefId: number): DocumentTableDto {
  return { sheetDefId, sheetCopyId: null } as unknown as DocumentTableDto;
}

describe('useLockedMonths — фонова черга читань', () => {
  beforeEach(() => {
    resetBackgroundQueueForTests();
    fetchMock.mockReset();
  });
  afterEach(() => vi.restoreAllMocks());

  it('20 аркушів: одночасно не більше двох запитів, прочитано всі двадцять', async () => {
    let active = 0;
    let peak = 0;
    fetchMock.mockImplementation(async () => {
      active += 1;
      peak = Math.max(peak, active);
      await new Promise((resolve) => setTimeout(resolve, 5));
      active -= 1;

      return { monthColumns: [] };
    });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }): JSX.Element => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    );
    const tables = Array.from({ length: 20 }, (_, index) => tableOf(350 + index));

    renderHook(() => useLockedMonths(96, 202601, true, tables), { wrapper });

    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(20), { timeout: 3000 });
    await waitFor(() => expect(active).toBe(0));
    expect(peak).toBeLessThanOrEqual(BackgroundMaxInFlight);
  });
});
