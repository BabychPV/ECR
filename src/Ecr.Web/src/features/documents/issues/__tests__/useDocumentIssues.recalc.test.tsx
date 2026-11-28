import type { JSX, ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { calculationIssuesKey } from '@/features/calculationIssues/api';
import { calcStatusKey } from '../../calcStatus/useDocumentCalcStatus';
import { useDocumentIssues } from '../useDocumentIssues';

/**
 * ✎ D-584 (живий прохід 28.11): автоперерахунок після правки завершився, а Issues до перезавантаження показував старі
 * проблеми розрахунку. Завершення прогону (той самий `calc-status`, що в чипа) перечитує всі переліки проблем документа.
 */
afterEach(() => {
  vi.unstubAllGlobals();
});

function wrapperOf(client: QueryClient): (props: { children: ReactNode }) => JSX.Element {
  return ({ children }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
}

const status = (calculatedAt: string, jobs: number) => ({
  resultsStale: false,
  calculatedAt,
  staleMonths: [],
  activeJobs: Array.from({ length: jobs }, () => ({ kind: 'auto' })),
});

describe('useDocumentIssues: оновлення після перерахунку', () => {
  it('задача завершилась (задач 0, новий calculatedAt) — переліки проблем розрахунку застарілі; поки йде — ні', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('{}', { status: 200 })));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
    const issuesKey = calculationIssuesKey(5, 202606, null);
    client.setQueryData(issuesKey, { items: [] });
    client.setQueryData(calcStatusKey(5, 202606), status('2026-11-28T20:00:00Z', 0));

    renderHook(
      () => useDocumentIssues({ documentId: 5, periodKey: 202606, yearLayout: false, tables: [], messages: [], calc: [], activeCopyId: null }),
      { wrapper: wrapperOf(client) },
    );
    expect(client.getQueryState(issuesKey)?.isInvalidated).toBe(false);

    await act(async () => {
      client.setQueryData(calcStatusKey(5, 202606), status('2026-11-28T20:00:00Z', 1));
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(client.getQueryState(issuesKey)?.isInvalidated).toBe(false);

    await act(async () => {
      client.setQueryData(calcStatusKey(5, 202606), status('2026-11-28T20:31:00Z', 0));
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(client.getQueryState(issuesKey)?.isInvalidated).toBe(true);
  });
});
