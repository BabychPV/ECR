import { QueryClient, QueryObserver } from '@tanstack/react-query';
import { describe, expect, it, vi } from 'vitest';
import { calculationResultsKey } from '@/features/methodologies/calculationResultsKey';
import { refreshStaleness } from '../useCellPatch';
import { SummaryRefetchDelayMs } from '../cellPatchRequest';

/**
 * RC15-C: банер «результати застаріли» з'являється без перезавантаження сторінки - збереження правки
 * інвалідує картку документа, але лише коли вона ще не застаріла (не `GET` на кожне автозбереження).
 */
function clientWith(summary: unknown): QueryClient {
  const client = new QueryClient();
  if (summary !== undefined) client.setQueryData(['document', 7, 202609], summary);
  client.setQueryData(calculationResultsKey(7, 202609), []);
  return client;
}

const invalidated = (client: QueryClient, key: readonly unknown[]): boolean =>
  client.getQueryState(key)?.isInvalidated === true;

describe('refreshStaleness', () => {
  it('картка свіжа (resultsStale=false) - картка й числа методологій інвалідуються', () => {
    const client = clientWith({ resultsStale: false });
    refreshStaleness(client, 7, 202609);
    expect(invalidated(client, ['document', 7, 202609])).toBe(true);
    expect(invalidated(client, calculationResultsKey(7, 202609))).toBe(true);
  });

  // ✎ ux-b48-meds AC-1: перехід false -> true відомий без запиту - картка оновлюється локально, `GET /documents/{id}` не йде.
  it('картка свіжа - resultsStale стає true локально, а спостерігач картки не робить запиту', async () => {
    const client = clientWith({ resultsStale: false, title: 'x' });
    const queryFn = vi.fn(() => Promise.resolve({ resultsStale: true }));
    const observer = new QueryObserver(client, { queryKey: ['document', 7, 202609], queryFn, staleTime: Infinity });
    const unsubscribe = observer.subscribe(() => undefined);
    queryFn.mockClear();
    refreshStaleness(client, 7, 202609);
    await Promise.resolve();
    expect(client.getQueryData(['document', 7, 202609])).toEqual({ resultsStale: true, title: 'x' });
    expect(queryFn).not.toHaveBeenCalled();
    unsubscribe();
  });

  it.each([[{ resultsStale: true }], [{ resultsStale: null }], [{}], [undefined]])(
    'картка %j - запиту немає (уже показано або не знаємо)',
    (summary) => {
      const client = clientWith(summary);
      refreshStaleness(client, 7, 202609);
      expect(invalidated(client, ['document', 7, 202609])).toBe(false);
      expect(invalidated(client, calculationResultsKey(7, 202609))).toBe(false);
    },
  );

  /*
   * ✎ integ-issues-stale-header AC-1 (тестер b48 issues-fresh): друга правка після завершеного автоперерахунку. Картка в кеші
   * лишилась `resultsStale: true` (після прогону її не перечитують), а `calc-status` — «актуально, задач немає» і не опитується.
   * Доти правка `calc-status` не чіпала (рішення за карткою) — чип не бачив задачі правки, Issues і шапка стояли до F5.
   */
  it.each([
    [{ resultsStale: false, activeJobs: [], staleMonths: [] }, true],
    [{ resultsStale: true, activeJobs: [], staleMonths: [] }, false],
    [{ resultsStale: false, activeJobs: [{ state: 'Queued' }], staleMonths: [] }, false],
  ])('картка вже застаріла, calc-status %j — calc-status перечитується: %s', (status, expected) => {
    const client = clientWith({ resultsStale: true });
    client.setQueryData(['document', 7, 202609, 'calc-status'], status);
    refreshStaleness(client, 7, 202609);
    expect(invalidated(client, ['document', 7, 202609, 'calc-status'])).toBe(expected);
    // Картка однаково не перечитується (CL-01).
    expect(invalidated(client, ['document', 7, 202609])).toBe(false);
  });

  // ✎ ux-b48-rest AC-1: коміт комірки ≤ 3 запити. Відповідь PATCH несе задачу — `…/settle` сам кладе calc-status, тож
  // `GET calc-status` після збереження не йде; зведення переліку лишається одним запитом (перехід «застаріло», AN-108).
  // ⛔ Мутаційний доказ: прибери `!settleFollows &&` у `refreshStaleness` - тест почервоніє.
  it('задача правки вже слідкується (settle) - зведення один запит, GET calc-status і картки немає: разом з PATCH і settle <= 3', async () => {
    const client = clientWith({ resultsStale: false });
    const statusFn = vi.fn(() => Promise.resolve({ resultsStale: true, activeJobs: [], staleMonths: [], calculatedAt: 'x' }));
    const summaryFn = vi.fn(() => Promise.resolve({}));
    const cardFn = vi.fn(() => Promise.resolve({ resultsStale: true }));
    client.setQueryData(['document', 7, 202609, 'calc-status'], { resultsStale: false, activeJobs: [], staleMonths: [], calculatedAt: 'x' });
    client.setQueryData(['documents', 'summary', 202609], {});
    const observers = [
      new QueryObserver(client, { queryKey: ['document', 7, 202609, 'calc-status'], queryFn: statusFn, staleTime: Infinity }),
      new QueryObserver(client, { queryKey: ['documents', 'summary', 202609], queryFn: summaryFn, staleTime: Infinity }),
      new QueryObserver(client, { queryKey: ['document', 7, 202609], queryFn: cardFn, staleTime: Infinity }),
    ];
    const unsubscribe = observers.map((observer) => observer.subscribe(() => undefined));
    statusFn.mockClear(); summaryFn.mockClear(); cardFn.mockClear();
    vi.useFakeTimers();
    refreshStaleness(client, 7, 202609, ['r1'], undefined, true);
    await vi.advanceTimersByTimeAsync(12_000);
    expect(statusFn).not.toHaveBeenCalled();
    expect(cardFn).not.toHaveBeenCalled();
    // Зведення — не в вікні коміту (PATCH + settle + тиха перевірка = 3), а одним перезапитом після паузи в правках.
    expect(summaryFn).not.toHaveBeenCalled();
    refreshStaleness(client, 7, 202609, ['r1'], undefined, true);
    await vi.advanceTimersByTimeAsync(SummaryRefetchDelayMs + 100);
    expect(summaryFn).toHaveBeenCalledTimes(1);
    vi.useRealTimers();
    unsubscribe.forEach((stop) => stop());
  });

  it('чужий документ чи період не чіпається', () => {
    const client = clientWith({ resultsStale: false });
    refreshStaleness(client, 8, 202609);
    expect(invalidated(client, ['document', 7, 202609])).toBe(false);
  });

  // ⛔ Мутаційний доказ: прибери перший `invalidateQueries` у `refreshStaleness` - тест почервоніє.
  it.each([[{ resultsStale: true }], [undefined]])(
    'зведення переліку документів інвалідується завжди (картка %j) - чіп «Needs recalculation (N)»',
    (summary) => {
      const client = clientWith(summary);
      client.setQueryData(['documents', 'summary', 202609], { staleResultsCount: 0 });
      refreshStaleness(client, 7, 202609);
      expect(invalidated(client, ['documents', 'summary', 202609])).toBe(true);
    },
  );

  /**
   * AN-108 / P2-01: активний спостерігач зведення (бейдж меню на сторінці документа) НЕ перезапитує зведення на
   * кожне автозбереження — лише на перехід картки false → true.
   * ⛔ Мутаційний доказ: поверни безумовний `invalidateQueries` з `refetchType` за замовчуванням — перший кейс
   * почервоніє.
   */
  it.each([
    [{ resultsStale: true }, 0],
    [undefined, 0],
    [{ resultsStale: null }, 0],
    [{ resultsStale: false }, 1],
  ])('активне зведення, картка %j — перезапитів зведення: %i', async (summary, expected) => {
    const client = clientWith(summary);
    const fetchSummary = vi.fn(() => Promise.resolve({ staleResultsCount: 0 }));
    const observer = new QueryObserver(client, {
      queryKey: ['documents', 'summary', 202609],
      queryFn: fetchSummary,
      staleTime: 60_000,
    });
    const unsubscribe = observer.subscribe(() => undefined);
    await vi.waitFor(() => expect(fetchSummary).toHaveBeenCalledTimes(1));
    // Перший запит має ЗАВЕРШИТИСЬ до інвалідації: успіх у польоті скидає позначку «застаріле» (react-query 5.108 завершує його пізніше).
    await vi.waitFor(() => expect(client.getQueryState(['documents', 'summary', 202609])?.fetchStatus).toBe('idle'));
    fetchSummary.mockClear();

    refreshStaleness(client, 7, 202609);
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(fetchSummary).toHaveBeenCalledTimes(expected);
    // Без перезапиту зведення все одно позначене застарілим — перелік перечитає його при монтуванні.
    if (expected === 0) expect(invalidated(client, ['documents', 'summary', 202609])).toBe(true);
    unsubscribe();
  });
});
