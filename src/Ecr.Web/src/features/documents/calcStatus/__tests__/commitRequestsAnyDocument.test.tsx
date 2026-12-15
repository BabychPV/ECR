import { QueryClient, QueryObserver } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { calculationIssuesKey, calculationIssuesYearKey } from '@/features/calculationIssues/api';
import { tableStatusKey } from '@/features/documents/tableStatusKey';
import { queryKeys } from '@/api/queryKeys';
import { calcStatusKey } from '../useDocumentCalcStatus';

/**
 * ✎ ux-b48-commit-requests (AC-1, стеля людини 15.12: 4 запити на коміт комірки — PATCH, settle задачі правки, settle автоперерахунку,
 * тиха перевірка). Live b75 (doc 96, рік, Land): 9-10 запитів — `calculation-issues` ×1-2, `tables/status`, `…/compact`, `calc-status`
 * ×2-3 понад це. Причина — у документі «рік» на сторінці одночасно активні ДВА переліки проблем (місячний ключ дерева таблиць
 * `SheetWorkspace` і річний ключ Issues), а `settle` приносить лише один; плюс записані періоди, чиїх таблиць сторінка не читала.
 *
 * Тест міряє те, що РОБИТЬ клієнт після PATCH: запити слідкувача й усі перечитування кешу; PATCH і `revalidate` (2 з 4) додаються
 * рівно. Документ — довільний: кількість таблиць, період і ключі задаються в сценарії, жодних кодів чи ідентифікаторів документів.
 */
const fetchMock = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (original) => ({ ...(await original<typeof import('@/api/client')>()), apiFetch: fetchMock }));

const FixedRequests = 2; // PATCH cells + POST revalidate
const Budget = 4;

const idle = (calculatedAt: string) => ({ calculatedAt, resultsStale: false, activeJobs: [], staleMonths: [] });
const autoJob = {
  jobId: 'auto-1', kind: 'auto', own: true, state: 'Queued', percent: 0, queuePosition: null, queuedAt: null, startedAt: null,
  startedByDisplayName: null, stepDone: null, stepTotal: null, currentPeriodKey: null, estimatedStartAt: null,
};

interface Scenario {
  readonly name: string;
  readonly yearKeys: boolean;
  /** Документ має методології: правка ставить автоперерахунок (`kind: auto`), який веде ще один `settle`. */
  readonly auto: boolean;
  readonly periodKey: number;
  readonly tableIds: readonly number[];
  readonly writtenPeriods: readonly number[];
}

const month = 202609;
const monthIssues = (documentId: number, periodKey: number) => [calculationIssuesKey(documentId, periodKey, null)];
const yearIssues = (documentId: number, periodKey: number) => [calculationIssuesKey(documentId, periodKey, null), calculationIssuesYearKey(documentId, periodKey, null)];
const year = 202601;
const scenarios: Scenario[] = [
  { name: 'місячний документ, 1 таблиця', periodKey: month, tableIds: [11], yearKeys: false, auto: true, writtenPeriods: [month] },
  {
    name: 'місячний документ, 5 аркушів',
    periodKey: month,
    tableIds: [11, 12, 13, 14, 15],
    yearKeys: false,
    auto: true,
    writtenPeriods: [month],
  },
  {
    name: 'документ «рік», 4 аркуші: перелік дерева (місяць) + Issues (рік), перерахунок пише в місяці року',
    periodKey: year,
    tableIds: [21, 22, 23, 24],
    yearKeys: true,
    auto: true,
    writtenPeriods: [year, 202609, 202610],
  },
  {
    name: 'документ «рік» без методологій: задача формул пише в місяці року, яких сторінка не читала',
    periodKey: year,
    tableIds: [31, 32, 33],
    yearKeys: true,
    auto: false,
    writtenPeriods: [year, 202609, 202610],
  },
];

beforeEach(() => {
  vi.useFakeTimers();
  vi.resetModules();
  fetchMock.mockReset();
});
afterEach(() => vi.useRealTimers());

describe('коміт комірки: стеля 4 запити для будь-якого документа', () => {
  scenarios.forEach((scenario, index) => it(scenario.name, async () => {
    // ⚠ Модулі з глобальним станом (`settledJobs`, відмітки читання) беруться свіжими на кожен сценарій.
    const { followRecalculation, refreshStaleness } = await import('@/features/grid/useCellPatch');
    const { noteSavedCells } = await import('../../issues/savedEdits');
    const DocumentId = 100 + index;
    const editJob = `job-edit-${String(index)}`;
    const { periodKey } = scenario;
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const sent: string[] = [];
    const watch = <T,>(key: readonly unknown[], data: T, label: string) => {
      client.setQueryData(key, data);
      const observer = new QueryObserver(client, {
        queryKey: key,
        queryFn: () => {
          sent.push(label);
          return Promise.resolve(data);
        },
        staleTime: 60_000,
      });
      return observer.subscribe(() => undefined);
    };
    const stops: (() => void)[] = [];
    client.setQueryData(['document-tables', DocumentId, periodKey], scenario.tableIds.map((tableInstanceId) => ({ tableInstanceId, sheetDefId: tableInstanceId })));
    for (const id of scenario.tableIds) stops.push(watch(queryKeys.slices.one(id, periodKey), { tableInstanceId: id, periodKey, rows: [] }, `compact ${String(id)}`));
    for (const key of (scenario.yearKeys ? yearIssues : monthIssues)(DocumentId, periodKey)) stops.push(watch(key, { items: [], formulaErrors: [] }, `calculation-issues ${String(key[3])}`));
    stops.push(watch(tableStatusKey(DocumentId, periodKey), [], 'tables/status'));
    stops.push(watch(calcStatusKey(DocumentId, periodKey), idle('old'), 'calc-status'));
    stops.push(watch(['document', DocumentId, periodKey], { resultsStale: false }, 'document card'));
    stops.push(watch(['documents', 'summary', periodKey], {}, 'documents/summary'));

    // Що відповідає сервер: те, що попросили в `settle` (як `DocumentAfterSaveController`), і більше нічого.
    fetchMock.mockImplementation((url: string) => {
      const path = String(url);
      sent.push(path.replace(/\?.*$/, '').replace(/\/documents\/\d+/, '').replace(/\/jobs\/[^/]+/, '/jobs/J'));
      const query = new URLSearchParams(path.split('?')[1] ?? '');
      // Сервер читає свіже ПІСЛЯ кінця задачі, коли вона щось записала чи це невідомо (`WrittenCount` ≠ 0) — і лише попросене.
      const fresh = () => ({
        slices: query.getAll('tables').map((id) => ({ slice: { tableInstanceId: Number(id), periodKey, rows: [] }, cellColumns: [], rows: [] })),
        calculationIssues:
          query.get('issues') === 'true'
            ? { items: [{ monthNumber: periodKey % 100, rowKey: 'a' }, { monthNumber: 9, rowKey: 'b' }], formulaErrors: [] }
            : null,
        tableStatus: query.get('tableStatus') === 'true' ? [] : null,
      });
      if (path.includes(`/jobs/${editJob}/settle`)) {
        return Promise.resolve({
          job: { state: 'Succeeded', writtenCount: 3, writtenPeriods: scenario.writtenPeriods },
          calcStatus: { ...idle('old'), activeJobs: scenario.auto ? [autoJob] : [] },
          ...fresh(),
        });
      }
      if (path.includes('/jobs/auto-1/settle')) {
        // Прогін методологій: `writtenCount` невідомий (не задача формул) — сервер віддає свіже після кінця.
        return new Promise((resolve) =>
          setTimeout(() => resolve({ job: { state: 'Succeeded' }, calcStatus: idle('new'), ...fresh() }), 1_500),
        );
      }
      return Promise.resolve({});
    });

    sent.length = 0;
    noteSavedCells(DocumentId, scenario.tableIds[0] ?? 0, periodKey, [{ rowKey: 'r1', cells: [{ columnCode: 'A' }] }]);
    refreshStaleness(client, DocumentId, periodKey, ['r1'], undefined, true);
    followRecalculation(client, editJob, DocumentId, periodKey, { settle: true });
    await vi.advanceTimersByTimeAsync(6_000);

    const total = sent.length + FixedRequests;
    process.stdout.write(`[замір] ${scenario.name}: ${String(total)} запитів (PATCH + revalidate + ${sent.join(', ')})` + String.fromCharCode(10));
    expect(total, `запити коміту:\n${['PATCH cells', 'POST revalidate', ...sent].join('\n')}`).toBeLessThanOrEqual(Budget);
    // Місячний перелік дерева таблиць документа «рік» = річний, відфільтрований за місяцем якоря, — з тієї ж відповіді `settle`: без запиту й
    // без старого числа (бейдж дерева збігається з Issues одразу).
    if (scenario.yearKeys) {
      sent.length = 0;
      await vi.advanceTimersByTimeAsync(20_000);
      expect(sent.filter((line) => line.startsWith('calculation-issues')), 'перечитування переліків після паузи').toEqual([]);
      const month = client.getQueryData<{ items: { rowKey: string }[] }>(calculationIssuesKey(DocumentId, periodKey, null));
      expect(month?.items.map((item) => item.rowKey)).toEqual(['a']);
    }
    stops.forEach((stop) => stop());
  }));
});
