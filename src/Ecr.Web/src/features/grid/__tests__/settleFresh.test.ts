import { QueryClient, QueryObserver } from '@tanstack/react-query';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import { calculationIssuesKey } from '@/features/calculationIssues/api';
import { tableStatusKey } from '@/features/documents/tableStatusKey';
import { settleRecalculation } from '../useCellPatch';
import { freshOfSettle, settleQueryOf, type SettleFresh } from '../settleFresh';
import { compactSlice } from '../sliceFetch';

/**
 * ✎ fx-cell-commit-3-requests (a cell commit ≤ 3 requests): at the end of the edit's job the slices, the calculation issues list and the table states
 * are taken from the `settle` response (read by the server after the job), not by separate `GET …/compact`, `calculation-issues`,
 * `tables/status`. What the response does not cover is re-read, as before.
 *
 * ⛔ Mutation proof: `const fromSettle = false` in `settleRecalculation` — "covers all visible" is red (the slice is re-read
 * by a request); `refreshCalcIssues(…, {})` instead of `fresh` — red (the issues list and table states are re-read by a request); removing the
 * `dataUpdateCount` check in `applyFreshSlices` — red "a write without a job between the request and the response"; removing
 * `fetchStatus === 'fetching'` — red "slice in flight".
 */
const Doc = 7;
const Period = 202609;

function slice(tableInstanceId: number, value: string): TableSliceDto {
  return {
    tableInstanceId,
    periodKey: Period,
    rows: [{ rowKey: 'R-1', ordinal: 1, rowKind: 'Dynamic', label: null, rowVersion: 'v2', cells: { F1: value }, isOrphaned: false, style: null, defaults: null }],
  } as unknown as TableSliceDto;
}

let seq = 0;
const jobId = (): string => `IFormulaRecalculationJob-fresh-${String((seq += 1))}`;
const unsubscribers: (() => void)[] = [];

/** Page: the document's table list, visible mounted slices 11 and 12, the issues list and table states with observers. */
function page(): { qc: QueryClient; fetched: string[] } {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
  const fetched: string[] = [];
  qc.setQueryData(['document-tables', Doc, Period], [
    { tableInstanceId: 11, sheetDefId: 1 },
    { tableInstanceId: 12, sheetDefId: 1 },
  ]);
  const watch = (key: readonly unknown[], data: unknown): void => {
    qc.setQueryData(key, data);
    const observer = new QueryObserver(qc, {
      queryKey: key,
      queryFn: () => {
        fetched.push(JSON.stringify(key));
        return Promise.resolve(data);
      },
      staleTime: Infinity,
    });
    unsubscribers.push(observer.subscribe(() => undefined));
  };
  watch(['table-slice', 11, Period], slice(11, '1'));
  watch(['table-slice', 12, Period], slice(12, '1'));
  watch(calculationIssuesKey(Doc, Period, null), { items: [], formulaErrors: [], tables: [] });
  watch(tableStatusKey(Doc, Period), []);

  return { qc, fetched };
}

afterEach(() => {
  for (const unsubscribe of unsubscribers.splice(0)) unsubscribe();
  vi.useRealTimers();
});

const flush = async (): Promise<void> => {
  for (let i = 0; i < 5; i += 1) await Promise.resolve();
  await new Promise((resolve) => setTimeout(resolve, 0));
};

describe('settle приносить те, що перечитувалось по кінцю задачі (fx-cell-commit-3-requests)', () => {
  it('просить видимі зрізи, активний перелік проблем і стан таблиць', () => {
    const { qc } = page();

    const asked = settleQueryOf(qc, Doc, Period);

    expect(asked.query).toBe('&tables=11&tables=12&issues=true&tableStatus=true');
    expect(asked.issuesKey).toEqual(calculationIssuesKey(Doc, Period, null));
  });

  it('відповідь покриває всі видимі зрізи — у кеш без жодного запиту (зрізи, проблеми, стан таблиць)', async () => {
    const { qc, fetched } = page();
    const asked = settleQueryOf(qc, Doc, Period);
    const issues = { items: [{ rowKey: 'R-1' }], formulaErrors: [], tables: [] };
    const fresh = freshOfSettle(
      {
        job: { jobId: 'x', state: 'Succeeded', percent: 100 },
        calcStatus: {},
        slices: [compactSlice(slice(11, '8')), compactSlice(slice(12, '9'))],
        calculationIssues: issues,
        tableStatus: [{ tableInstanceId: 11 }],
      } as never,
      asked,
      Period,
    );

    expect(settleRecalculation(qc, jobId(), Doc, Period, 2, [Period], true, fresh)).toBe(true);
    await flush();

    expect(fetched).toEqual([]);
    expect(qc.getQueryData<TableSliceDto>(['table-slice', 11, Period])?.rows[0]?.cells).toEqual({ F1: '8' });
    expect(qc.getQueryData<TableSliceDto>(['table-slice', 12, Period])?.rows[0]?.cells).toEqual({ F1: '9' });
    expect(qc.getQueryData(calculationIssuesKey(Doc, Period, null))).toEqual(issues);
    expect(qc.getQueryData(tableStatusKey(Doc, Period))).toEqual([{ tableInstanceId: 11 }]);
  });

  it('відповідь покриває НЕ всі видимі зрізи — перечитуються, як доти (не гірше, ніж було)', async () => {
    const { qc, fetched } = page();
    const fresh: SettleFresh = { slices: [slice(11, '8')], issues: null, tableStatus: null, sliceUpdates: settleQueryOf(qc, Doc, Period).sliceUpdates };

    settleRecalculation(qc, jobId(), Doc, Period, 2, [Period], true, fresh);
    await flush();

    expect(fetched).toEqual(
      expect.arrayContaining([JSON.stringify(['table-slice', 11, Period]), JSON.stringify(['table-slice', 12, Period])]),
    );
  });

  it('без відповіді settle (інша задача, старий сервер) — перечитується, як доти', async () => {
    const { qc, fetched } = page();

    settleRecalculation(qc, jobId(), Doc, Period, 2, [Period], true, null);
    await flush();

    expect(fetched).toEqual(
      expect.arrayContaining([
        JSON.stringify(['table-slice', 11, Period]),
        JSON.stringify(['table-slice', 12, Period]),
        JSON.stringify(calculationIssuesKey(Doc, Period, null)),
        JSON.stringify(tableStatusKey(Doc, Period)),
      ]),
    );
  });

  /*
   * ⛔ Review #1166 (MED): a write WITHOUT a job (anchor text AN-142, row add/delete) was committed between the server read and
   * the `settle` response — it is already in the cache, but not in the response. The response slice would erase it and roll back rowVersion (then 409).
   */
  it('запис у зріз між запитом settle і відповіддю — зріз відповіді НЕ береться, перечитується', async () => {
    const { qc, fetched } = page();
    const asked = settleQueryOf(qc, Doc, Period);
    qc.setQueryData(['table-slice', 11, Period], slice(11, 'anchor'));
    const fresh: SettleFresh = { slices: [slice(11, '8'), slice(12, '9')], issues: null, tableStatus: null, sliceUpdates: asked.sliceUpdates };

    settleRecalculation(qc, jobId(), Doc, Period, 2, [Period], true, fresh);

    expect(qc.getQueryData<TableSliceDto>(['table-slice', 11, Period])?.rows[0]?.cells).toEqual({ F1: 'anchor' });
    await flush();
    expect(fetched).toEqual(expect.arrayContaining([JSON.stringify(['table-slice', 11, Period])]));
  });

  it('видимий зріз саме читається — зріз відповіді не береться (старіше читання перезаписало б свіже), перечитується', async () => {
    const { qc, fetched } = page();
    const asked = settleQueryOf(qc, Doc, Period);
    void qc.fetchQuery({ queryKey: ['table-slice', 12, Period], queryFn: () => new Promise<never>(() => undefined), staleTime: 0 });
    const fresh: SettleFresh = { slices: [slice(11, '8'), slice(12, '9')], issues: null, tableStatus: null, sliceUpdates: asked.sliceUpdates };

    settleRecalculation(qc, jobId(), Doc, Period, 2, [Period], true, fresh);

    expect(qc.getQueryData<TableSliceDto>(['table-slice', 11, Period])?.rows[0]?.cells).toEqual({ F1: '1' });
    await flush();
    expect(fetched).toEqual(expect.arrayContaining([JSON.stringify(['table-slice', 11, Period])]));
  });
});
