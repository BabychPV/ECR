import { createElement, type ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { followRecalculation, refreshStaleness } from '@/features/grid/useCellPatch';
import { noteSavedCells, resetSavedCells } from '../../issues/savedEdits';
import { calcStatusKey, useDocumentCalcStatus } from '../useDocumentCalcStatus';

/**
 * ✎ fx-ux-b48-meds AC-1 (тестер b48, live b74: Enter у комірці = 4 запити + 3 фонові `calc-status` = 7; стеля ≤ 3 на коміт).
 *
 * Що саме було фоновим: після задачі формул правки сервер ставить автоперерахунок методологій (`auto`, вікно злиття 3 с), і чип
 * опитував `GET calc-status` щосекунди, поки той у черзі й рахується (≈ 3-4 запити). Тепер задачу веде ОДИН довгий запит
 * `…/jobs/{id}/settle` (сервер чекає кінця): опитування чипа для неї не потрібне.
 *
 * Замір: годинник, моки `apiFetch`; правка в момент 0; рахуються запити ПІСЛЯ `settle` задачі правки (сам PATCH, його `settle` і
 * тиха перевірка `revalidate` — окремі кроки коміту й тут не вимірюються).
 */
const fetchMock = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (original) => ({ ...(await original<typeof import('@/api/client')>()), apiFetch: fetchMock }));

const DocumentId = 7;
const PeriodKey = 202609;
const AutoStartsMs = 3_000;
const AutoEndsMs = 4_500;

const idle = (calculatedAt: string) => ({ calculatedAt, resultsStale: false, activeJobs: [], staleMonths: [] });
const autoJob = (state: 'Queued' | 'Running') => ({
  jobId: 'auto-1', kind: 'auto', own: true, state, percent: 0, queuePosition: null, queuedAt: null, startedAt: null,
  startedByDisplayName: null, stepDone: null, stepTotal: null, currentPeriodKey: null, estimatedStartAt: null,
});

beforeEach(() => {
  vi.useFakeTimers();
  resetSavedCells();
  fetchMock.mockReset();
});

afterEach(() => {
  vi.useRealTimers();
});

describe('автоперерахунок після правки: скільки запитів іде ПІСЛЯ settle задачі правки', () => {
  it('задачу автоперерахунку (черга 3 с + прогін) відстежує один запит, а не опитування calc-status щосекунди', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }) => createElement(QueryClientProvider, { client }, children);
    let editedAt = Date.now() + 10_000_000;
    const sinceEdit = (): number => Date.now() - editedAt;
    const statusNow = () =>
      sinceEdit() < AutoStartsMs
        ? { ...idle('old'), activeJobs: [autoJob('Queued')] }
        : sinceEdit() < AutoEndsMs
          ? { ...idle('old'), activeJobs: [autoJob('Running')] }
          : idle('new');
    const sent: string[] = [];
    fetchMock.mockImplementation((url: string) => {
      const path = String(url);
      sent.push(path.replace(/\?.*$/, ''));
      if (path.includes('/jobs/job-edit/settle')) {
        return Promise.resolve({ job: { state: 'Succeeded', writtenCount: 0 }, calcStatus: { ...idle('old'), activeJobs: [autoJob('Queued')] } });
      }
      if (path.includes('/jobs/auto-1/settle')) {
        // Сервер тримає запит, доки задача в черзі чи рахується (до `waitMs`), і відповідає станом ПІСЛЯ неї.
        const wait = Number(/waitMs=(\d+)/.exec(path)?.[1] ?? 0);
        const left = Math.max(0, AutoEndsMs - sinceEdit());
        const delay = Math.min(left, wait);
        return new Promise((resolve) =>
          setTimeout(() => resolve({ job: { state: left <= wait ? 'Succeeded' : 'Running', writtenCount: 0 }, calcStatus: statusNow() }), delay),
        );
      }
      if (path.includes('/calc-status')) return Promise.resolve(statusNow());
      return Promise.resolve({});
    });
    renderHook(() => useDocumentCalcStatus(DocumentId, PeriodKey, false), { wrapper });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(client.getQueryData(calcStatusKey(DocumentId, PeriodKey))).toBeDefined();

    // Коміт: збереження, `refreshStaleness` і слідкування за задачею правки (`settle`) — те, що робить успішний PATCH.
    editedAt = Date.now();
    fetchMock.mockClear();
    sent.length = 0;
    noteSavedCells(DocumentId, 1, PeriodKey, [{ rowKey: 'r1', cells: [{ columnCode: 'A' }] }]);
    refreshStaleness(client, DocumentId, PeriodKey, ['r1'], undefined, true);
    followRecalculation(client, 'job-edit', DocumentId, PeriodKey, { settle: true });
    await act(async () => {
      await vi.advanceTimersByTimeAsync(12_000);
    });

    const afterEditSettle = sent.filter((path) => !path.includes('/jobs/job-edit/settle'));
    console.info(`[замір] після settle задачі правки: ${String(afterEditSettle.length)} запитів: ${afterEditSettle.join(', ')}`);
    expect(afterEditSettle.length, afterEditSettle.join('\n')).toBeLessThanOrEqual(1);
    expect(afterEditSettle.filter((path) => path.includes('/calc-status')), 'опитування calc-status для своєї задачі автоперерахунку').toEqual([]);
    // Кінець прогону дійшов у кеш чипа без опитування: «актуально», новий час розрахунку.
    expect((client.getQueryData(calcStatusKey(DocumentId, PeriodKey)) as { calculatedAt: string }).calculatedAt).toBe('new');
  });
});
