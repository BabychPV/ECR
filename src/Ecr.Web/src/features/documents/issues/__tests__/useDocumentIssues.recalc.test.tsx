import type { JSX, ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { calculationIssuesKey } from '@/features/calculationIssues/api';
import { queryKeys } from '@/api/queryKeys';
import { calcStatusKey } from '../../calcStatus/useDocumentCalcStatus';
import { useDocumentIssues } from '../useDocumentIssues';
import { issueErrorsKey } from '../issueErrorsKey';
import { calcSavedCellsOf, noteSavedCells, resetSavedCells } from '../savedEdits';
import { noteSettleRead } from '@/features/grid/sliceReadMarks';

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

  /*
   * ⛔ integ-fx-grid-freshness AC-1 (тестер A-01: Gas, Qty 4, Factor 2 → 5; «✓ Calculated», Mass 20, а Emission 24 замість 60 до
   * F5): колонку методології пише прогін `calc-status`, а сітка перечитувала зрізи лише по кінці задачі формул правки (посеред
   * розрахунку). Тепер кінець прогону перечитує зрізи документа за період; поки прогін іде — ні.
   */
  it('кінець прогону calc-status — зрізи документа за період перечитуються; поки йде — ні', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('{}', { status: 200 })));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
    client.setQueryData(['document-tables', 9, 202606], [{ tableInstanceId: 58270, sheetDefId: 1 }]);
    const slice = queryKeys.slices.one(58270, 202606);
    client.setQueryData(slice, { rows: [], columns: [] });
    client.setQueryData(calcStatusKey(9, 202606), status('2026-12-06T21:00:00Z', 0));

    renderHook(
      () => useDocumentIssues({ documentId: 9, periodKey: 202606, yearLayout: false, tables: [], messages: [], calc: [], activeCopyId: null }),
      { wrapper: wrapperOf(client) },
    );

    await act(async () => {
      client.setQueryData(calcStatusKey(9, 202606), status('2026-12-06T21:00:00Z', 1));
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(client.getQueryState(slice)?.isInvalidated).toBe(false);

    await act(async () => {
      client.setQueryData(calcStatusKey(9, 202606), status('2026-12-06T21:01:00Z', 0));
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(client.getQueryState(slice)?.isInvalidated).toBe(true);
  });

  /*
   * ⛔ integ-fx-grid-freshness AC-2 (тестер A-02): помилки моделі Issues — у кеш (`issueErrorsKey`), звідки їх читає крапка шапки;
   * ворота «ще перераховується» помилкою не рахуються (як і в Issues).
   */
  it('модель Issues кладе число помилок у кеш для шапки; ворота «ще перераховується» — не помилка', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('{}', { status: 200 })));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
    const finding = (ruleCode: string, messageKey: string | null) => ({
      tableDefId: 0,
      ruleCode,
      messageKey,
      severity: 'Error',
      message: 'm',
      rowKey: null,
      columnCode: null,
      periodKey: 202606,
    });
    const { rerender } = renderHook(
      ({ messages }: { messages: unknown[] }) =>
        useDocumentIssues({ documentId: 11, periodKey: 202606, yearLayout: false, tables: [], messages: messages as never, calc: [], activeCopyId: null }),
      { wrapper: wrapperOf(client), initialProps: { messages: [finding('ECR-SUB-4221', 'err.ECR-SUB-4221.ownRecalculationPending')] } },
    );
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(client.getQueryData(issueErrorsKey(11, 202606))).toBe(0);

    rerender({ messages: [finding('ECR-HDR-0422', null)] });
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(client.getQueryData(issueErrorsKey(11, 202606))).toBe(1);

    // Перевірки немає (не вантажилась / не запускалась) — модель не знає помилок перевірки: шапка лишається на сирому числі.
    rerender({ messages: null as never });
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(client.getQueryData(issueErrorsKey(11, 202606))).toBeNull();
  });

  /*
   * ✎ integ-issues-freshness AC-0: після правки Issues каже «Recalculating… issues will update», поки йде перерахунок;
   * кінець прогону знімає «збережене після прогону» — але лише до збереження, з яким прогін почався. Без фіксу червоні:
   * `calcState` не було, а збережене не знімалося ніколи.
   */
  it('правка → pending; прогін іде → pending; правка під час прогону лишається після його кінця; кінець → null', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('{}', { status: 200 })));
    resetSavedCells();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
    client.setQueryData(calcStatusKey(6, 202606), status('2026-11-28T20:00:00Z', 0));

    const { result } = renderHook(
      () => useDocumentIssues({ documentId: 6, periodKey: 202606, yearLayout: false, tables: [], messages: [], calc: [], activeCopyId: null }),
      { wrapper: wrapperOf(client) },
    );
    expect(result.current.calcState).toBeNull();

    await act(async () => {
      noteSavedCells(6, 60, 202606, [{ rowKey: 'R1', cells: [{ columnCode: 'QTY' }] }]);
      client.setQueryData(calcStatusKey(6, 202606), { ...status('2026-11-28T20:00:00Z', 0), resultsStale: true });
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(result.current.calcState).toBe('pending');

    await act(async () => {
      client.setQueryData(calcStatusKey(6, 202606), { ...status('2026-11-28T20:00:00Z', 1), resultsStale: true });
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(result.current.calcState).toBe('pending');

    // Правка ПІД ЧАС прогону — прогін її не бачив.
    await act(async () => {
      noteSavedCells(6, 60, 202606, [{ rowKey: 'R2', cells: [{ columnCode: 'QTY' }] }]);
      await new Promise((resolve) => setTimeout(resolve, 10));
    });

    await act(async () => {
      client.setQueryData(calcStatusKey(6, 202606), { ...status('2026-11-28T20:31:00Z', 0), resultsStale: true });
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(calcSavedCellsOf(6).cells.map((cell) => cell.rowKey)).toEqual(['R2']);
    expect(result.current.calcState).toBe('pending');

    await act(async () => {
      client.setQueryData(calcStatusKey(6, 202606), status('2026-11-28T20:32:00Z', 1));
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    await act(async () => {
      client.setQueryData(calcStatusKey(6, 202606), status('2026-11-28T20:33:00Z', 0));
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(calcSavedCellsOf(6).cells).toHaveLength(0);
    expect(result.current.calcState).toBeNull();
  });

  /*
   * ✎ integ-issues-stale-header AC-0 (тестер b48 issues-fresh): тиха перевірка після правки застала задачу в черзі — ворота
   * «ще перераховується» (`ownRecalculationPending`) у збереженій перевірці, «Recalculating… issues will update». Кінець
   * прогону перечитував лише проблеми розрахунку, а перевірку — ніхто: напис лишався до F5. Тепер кінець прогону кличе тиху
   * перевірку — лише коли показана перевірка чекала перерахунку.
   */
  it.each([
    ['ворота «ще перераховується» — тиха перевірка після кінця прогону', true, 1],
    ['без воріт — перевірка не потрібна', false, 0],
  ])('%s', async (_name, gate, expected) => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('{}', { status: 200 })));
    resetSavedCells();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
    client.setQueryData(calcStatusKey(7, 202606), status('2026-12-06T19:02:00Z', 1));
    const revalidate = vi.fn();
    const messages = gate
      ? [
          {
            tableDefId: 0,
            ruleCode: 'ECR-SUB-4221',
            messageKey: 'err.ECR-SUB-4221.ownRecalculationPending',
            severity: 'Error',
            message: 'recalculating',
            rowKey: null,
            columnCode: null,
            periodKey: 202606,
          },
        ]
      : [];

    const { result } = renderHook(
      () =>
        useDocumentIssues({
          documentId: 7,
          periodKey: 202606,
          yearLayout: false,
          tables: [],
          messages: messages as never,
          calc: [],
          activeCopyId: null,
          revalidate,
        }),
      { wrapper: wrapperOf(client) },
    );
    if (gate) expect(result.current.calcState).toBe('pending');
    expect(revalidate).not.toHaveBeenCalled();

    await act(async () => {
      client.setQueryData(calcStatusKey(7, 202606), status('2026-12-06T19:03:00Z', 0));
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(revalidate).toHaveBeenCalledTimes(expected);
  });

  /*
   * ✎ integ-issues-stale-header-2 (вікно злиття 3 с): прогін малого документа почався й закінчився між двома опитуваннями чипа —
   * хук бачить лише новий `calculatedAt`. Позначка `settle` («уже перечитано після старту прогону») стосувалась ПОПЕРЕДНЬОГО
   * прогону, тож пропуск був би неправдою: Issues лишався зі старою проблемою до Validate.
   * ⛔ Мутаційний доказ: `if (!settleAlreadyRead(…))` замість `if (!runSeen || …)` у `useRefreshAfterRecalculation` — червоний.
   */
  it('прогін, якого чип не застав, — переліки перечитуються, навіть якщо settle читав після попереднього прогону', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('{}', { status: 200 })));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
    const issuesKey = calculationIssuesKey(12, 202606, null);
    client.setQueryData(issuesKey, { items: [] });
    client.setQueryData(calcStatusKey(12, 202606), status('2026-12-08T10:00:00Z', 0));
    renderHook(
      () => useDocumentIssues({ documentId: 12, periodKey: 202606, yearLayout: false, tables: [], messages: [], calc: [], activeCopyId: null }),
      { wrapper: wrapperOf(client) },
    );

    // Перший прогін чип бачив (старт і кінець).
    await act(async () => {
      client.setQueryData(calcStatusKey(12, 202606), status('2026-12-08T10:00:00Z', 1));
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    await act(async () => {
      client.setQueryData(calcStatusKey(12, 202606), status('2026-12-08T10:01:00Z', 0));
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(client.getQueryState(issuesKey)?.isInvalidated).toBe(true);

    // Наступна правка: її задача формул закінчилась (settle перечитав, прогону попереду ще не видно) …
    client.setQueryData(issuesKey, { items: [] });
    noteSettleRead(12, 202606, false);
    // … а її прогін пройшов між опитуваннями — видно лише новий час.
    await act(async () => {
      client.setQueryData(calcStatusKey(12, 202606), status('2026-12-08T10:02:00Z', 0));
      await new Promise((resolve) => setTimeout(resolve, 10));
    });
    expect(client.getQueryState(issuesKey)?.isInvalidated).toBe(true);
  });
});