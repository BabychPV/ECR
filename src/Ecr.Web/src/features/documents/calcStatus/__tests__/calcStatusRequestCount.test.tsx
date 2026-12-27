import { createElement, type ReactNode } from 'react';
import { focusManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { refreshStaleness } from '@/features/grid/useCellPatch';
import { noteSavedCells, resetSavedCells } from '../../issues/savedEdits';
import { calcStatusKey, useDocumentCalcStatus } from '../useDocumentCalcStatus';

/**
 * ✎ integ-fx-grid-requests AC-1: скільки `GET calc-status` коштує ОДНА правка. Раніше — інвалідація в `refreshStaleness` +
 * опитування кожні 3 с увесь 20-секундний вікно (~7), навіть коли задачу вже побачено і навіть у документі без методологій.
 * Замір: клієнт, моки `apiFetch`, правка в момент 0, 25 с годинника.
 */
const fetchMock = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (original) => ({ ...(await original<typeof import('@/api/client')>()), apiFetch: fetchMock }));

const DocumentId = 7;
const PeriodKey = 202609;

interface Status {
  calculatedAt: string | null;
  resultsStale: boolean;
  activeJobs: unknown[];
  staleMonths: unknown[];
}

const status = (patch: Partial<Status>): Status => ({ calculatedAt: '2026-09-01T00:00:00Z', resultsStale: false, activeJobs: [], staleMonths: [], ...patch });

beforeEach(() => {
  vi.useFakeTimers();
  resetSavedCells();
  fetchMock.mockReset();
});

afterEach(() => {
  focusManager.setFocused(undefined);
  vi.useRealTimers();
});

/** Збереження в момент 0, далі `seconds` с; повертає кількість `GET calc-status` ПІСЛЯ збереження. */
async function requestsPerEdit(responseAt: (secondsSinceSave: number) => Status, seconds: number): Promise<number> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
  let savedAtMs = Number.NaN;
  fetchMock.mockImplementation(() => Promise.resolve(responseAt((Date.now() - savedAtMs) / 1000)));
  savedAtMs = Date.now() + 10_000_000;
  renderHook(() => useDocumentCalcStatus(DocumentId, PeriodKey, false), { wrapper });
  await act(async () => {
    await vi.advanceTimersByTimeAsync(10);
  });
  expect(client.getQueryData(calcStatusKey(DocumentId, PeriodKey))).toBeDefined();
  fetchMock.mockClear();

  // Правка: збереження комірок і `refreshStaleness` — те, що робить успішний PATCH.
  savedAtMs = Date.now();
  noteSavedCells(DocumentId, 1, PeriodKey, [{ rowKey: 'r1', cells: [{ columnCode: 'A' }] }]);
  refreshStaleness(client, DocumentId, PeriodKey, ['r1']);
  await act(async () => {
    await vi.advanceTimersByTimeAsync(seconds * 1000);
  });

  return fetchMock.mock.calls.filter(([url]) => String(url).includes('/calc-status')).length;
}

describe('кількість GET calc-status на одну правку', () => {
  it('документ без методологій (calculatedAt = null): 0 запитів', async () => {
    const count = await requestsPerEdit(() => status({ calculatedAt: null }), 25);
    console.info(`[замір] документ без методологій: ${String(count)} GET calc-status на правку`);
    expect(count).toBe(0);
  });

  it('задачу автоперерахунку побачено на 4-й секунді — опитування зупиняється, поки вона йде, і далі не питає', async () => {
    const count = await requestsPerEdit(
      (at) => status(at >= 4 && at < 10 ? { activeJobs: [{ state: 'Running' }] } : {}),
      25,
    );
    console.info(`[замір] документ із методологією, задача на 4-й с: ${String(count)} GET calc-status на правку`);
    // ✎ fx-calc-issues-ui-1213 AC-3: 1 (інвалідація) + опитування щосекунди, поки задачу очікують (до 4 с) і поки вона йде
    // (4 … 10 с) = ≈ 11; після неї — тиша, а не вікно до 20 с (стеля 13 — запас на межі секунд, не друге вікно).
    expect(count).toBeLessThanOrEqual(13);
  });

  it('задачі немає взагалі (методологія є, але правка її не ставить) — вікно 20 с лишається', async () => {
    const count = await requestsPerEdit(() => status({}), 25);
    console.info(`[замір] документ із методологією, задачі немає: ${String(count)} GET calc-status на правку`);
    expect(count).toBeGreaterThanOrEqual(6);
  });
});

describe('G17: a page left open on "calculated"', () => {
  async function idlePage(answer: () => Status) {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
    fetchMock.mockImplementation(() => Promise.resolve(answer()));
    const page = renderHook(() => useDocumentCalcStatus(DocumentId, PeriodKey, false), { wrapper });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(10);
    });
    fetchMock.mockClear();

    return page;
  }

  it('learns that somebody else has changed a number, for at most one question in 96 s', async () => {
    let stale = false;
    const page = await idlePage(() => status({ resultsStale: stale }));
    expect(page.result.current?.resultsStale).toBe(false);
    stale = true;

    await act(async () => {
      await vi.advanceTimersByTimeAsync(95_000);
    });
    expect(fetchMock).not.toHaveBeenCalled();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(50_000);
    });

    expect(page.result.current?.resultsStale).toBe(true);
  });

  it('asks nothing while the page is hidden', async () => {
    await idlePage(() => status({}));
    focusManager.setFocused(false);

    await act(async () => {
      await vi.advanceTimersByTimeAsync(600_000);
    });

    expect(fetchMock).not.toHaveBeenCalled();
  });
});
