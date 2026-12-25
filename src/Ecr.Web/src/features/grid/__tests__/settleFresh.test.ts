import { QueryClient, QueryObserver } from '@tanstack/react-query';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import { calculationIssuesKey } from '@/features/calculationIssues/api';
import { tableStatusKey } from '@/features/documents/tableStatusKey';
import { settleRecalculation } from '../useCellPatch';
import { freshOfSettle, settleQueryOf, type SettleFresh } from '../settleFresh';
import { compactSlice } from '../sliceFetch';
import { loadedSliceOf } from '../paging/pagedRows';
import { seedSlice } from '../paging/__tests__/paging.fixtures';

/**
 * ✎ fx-cell-commit-3-requests (a cell commit ≤ 3 requests): at the end of the edit's job the slices, the calculation issues list and the table states
 * are taken from the `settle` response (read by the server after the job), not by separate `GET …/compact`, `calculation-issues`,
 * `tables/status`. What the response does not cover is re-read, as before.
 *
 * ⛔ Mutation proof: `const fromSettle = false` in `settleRecalculation` — "covers all visible" is red (the slice is re-read
 * by a request); `refreshCalcIssues(…, {})` instead of `fresh` — red (the issues list and table states are re-read by a request); removing the
 * `dataUpdateCount` check in `applyFreshSlices` — red "a write without a job between the request and the response"; removing
 * `fetchStatus === 'fetching'` — red "slice in flight".
 *
 * ✎ Paging (DESIGN-doc-server-paging PR 2): a visible table is its `'frame'` query (observed by the grid) + pages; the settle
 * slices are written into the pages of tables that fit one page, a re-read is a re-read of the frame. Rows are checked as the grid
 * sees them (`loadedSliceOf`).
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

const frameKey = (tableInstanceId: number): readonly unknown[] => ['table-slice', tableInstanceId, Period, 'frame'];
const cellsOf = (qc: QueryClient, tableInstanceId: number) => loadedSliceOf(qc, { tableInstanceId, periodKey: Period })?.rows[0]?.cells;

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
    if (data !== undefined) qc.setQueryData(key, data);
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
  seedSlice(qc, slice(11, '1'));
  seedSlice(qc, slice(12, '1'));
  watch(frameKey(11), qc.getQueryData(frameKey(11)));
  watch(frameKey(12), qc.getQueryData(frameKey(12)));
  watch(calculationIssuesKey(Doc, Period, null), { items: [], formulaErrors: [], tables: [] });
  watch(tableStatusKey(Doc, Period), []);

  return { qc, fetched };
}

// The lists are refreshed by a part that loads on demand. Loaded here: the first test after a cold start would look before it has arrived.
beforeAll(async () => {
  await import('@/features/calculationIssues/refreshIssues');
});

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
    expect(cellsOf(qc, 11)).toEqual({ F1: '8' });
    expect(cellsOf(qc, 12)).toEqual({ F1: '9' });
    expect(qc.getQueryData(calculationIssuesKey(Doc, Period, null))).toEqual(issues);
    expect(qc.getQueryData(tableStatusKey(Doc, Period))).toEqual([{ tableInstanceId: 11 }]);
  });

  it('відповідь покриває НЕ всі видимі зрізи — перечитуються, як доти (не гірше, ніж було)', async () => {
    const { qc, fetched } = page();
    const fresh: SettleFresh = { slices: [slice(11, '8')], issues: null, tableStatus: null, sliceUpdates: settleQueryOf(qc, Doc, Period).sliceUpdates };

    settleRecalculation(qc, jobId(), Doc, Period, 2, [Period], true, fresh);
    await flush();

    expect(fetched).toEqual(
      expect.arrayContaining([JSON.stringify(frameKey(11)), JSON.stringify(frameKey(12))]),
    );
  });

  it('без відповіді settle (інша задача, старий сервер) — перечитується, як доти', async () => {
    const { qc, fetched } = page();

    settleRecalculation(qc, jobId(), Doc, Period, 2, [Period], true, null);
    await flush();

    expect(fetched).toEqual(
      expect.arrayContaining([
        JSON.stringify(frameKey(11)),
        JSON.stringify(frameKey(12)),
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
    seedSlice(qc, slice(11, 'anchor'));
    const fresh: SettleFresh = { slices: [slice(11, '8'), slice(12, '9')], issues: null, tableStatus: null, sliceUpdates: asked.sliceUpdates };

    settleRecalculation(qc, jobId(), Doc, Period, 2, [Period], true, fresh);

    expect(cellsOf(qc, 11)).toEqual({ F1: 'anchor' });
    await flush();
    expect(fetched).toEqual(expect.arrayContaining([JSON.stringify(frameKey(11))]));
  });

  it('видимий зріз саме читається — зріз відповіді не береться (старіше читання перезаписало б свіже), перечитується', async () => {
    const { qc, fetched } = page();
    const asked = settleQueryOf(qc, Doc, Period);
    void qc.fetchQuery({ queryKey: frameKey(12), queryFn: () => new Promise<never>(() => undefined), staleTime: 0 });
    const fresh: SettleFresh = { slices: [slice(11, '8'), slice(12, '9')], issues: null, tableStatus: null, sliceUpdates: asked.sliceUpdates };

    settleRecalculation(qc, jobId(), Doc, Period, 2, [Period], true, fresh);

    expect(cellsOf(qc, 11)).toEqual({ F1: '1' });
    await flush();
    expect(fetched).toEqual(expect.arrayContaining([JSON.stringify(frameKey(11))]));
  });
});

/**
 * fx-year-page-stale-after-job: a year document keeps all months in slices of the page's own month (its anchor), and a job names the
 * months it wrote. A written November is this page: the fresh answer was thrown away, the old number stayed under «Recalculated»,
 * and the end of the methodology run was told that everything had been read.
 */
describe('a year document: any written month of its year is the open page', () => {
  const Anchor = 202601;
  const inAnchor = (id: number, value: string): TableSliceDto => ({ ...slice(id, value), periodKey: Anchor });
  function yearPage(layout: string | null): { qc: QueryClient; fetched: string[] } {
    const { qc } = page();
    const fetched: string[] = [];
    qc.setQueryData(['document', Doc, Anchor], { id: Doc, templateLayout: layout });
    qc.setQueryData(['document-tables', Doc, Anchor], [{ tableInstanceId: 21, sheetDefId: 1 }, { tableInstanceId: 22, sheetDefId: 1, sheetCopyId: 5 }]);
    for (const id of [21, 22]) {
      seedSlice(qc, inAnchor(id, '1'));
      const key = ['table-slice', id, Anchor, 'frame'];
      const frame = qc.getQueryData(key);
      const observer = new QueryObserver(qc, { queryKey: key, queryFn: () => { fetched.push(JSON.stringify(key)); return Promise.resolve(frame); }, staleTime: Infinity });
      unsubscribers.push(observer.subscribe(() => undefined));
    }

    return { qc, fetched };
  }
  const value = (qc: QueryClient, id: number): unknown => loadedSliceOf(qc, { tableInstanceId: id, periodKey: Anchor })?.rows[0]?.cells['F1'];
  const settled = (qc: QueryClient, ids: readonly number[]): SettleFresh =>
    freshOfSettle({ job: { jobId: 'x', state: 'Succeeded', percent: 100 }, calcStatus: {}, slices: ids.map((id) => compactSlice(inAnchor(id, '8'))) } as never, settleQueryOf(qc, Doc, Anchor), Anchor);

  it.each([[[202611]], [[202602]], [[202612]], [[202602, 202611, 202612]]])('wrote %j: the answer of settle is shown, on the original and on the sheet copy, without a request', async (written) => {
    const { qc, fetched } = yearPage('YearWithMonthColumns');
    settleRecalculation(qc, jobId(), Doc, Anchor, 2, written, true, settled(qc, [21, 22]));
    await flush();
    expect([value(qc, 21), value(qc, 22)]).toEqual(['8', '8']);
    expect(fetched).toEqual([]);
  });

  it('without an answer that covers the visible tables they are read once each, however many months were written', async () => {
    const { qc, fetched } = yearPage('YearWithMonthColumns');
    settleRecalculation(qc, jobId(), Doc, Anchor, 2, [202602, 202603, 202611], true, null);
    await flush();
    expect(fetched.sort()).toEqual([JSON.stringify(['table-slice', 21, Anchor, 'frame']), JSON.stringify(['table-slice', 22, Anchor, 'frame'])]);
  });

  it('another year is not this page; a monthly document does not re-read its month for another one', async () => {
    const other = yearPage('YearWithMonthColumns');
    settleRecalculation(other.qc, jobId(), Doc, Anchor, 2, [202511], true, null);
    const monthly = yearPage('PerMonthCopies');
    settleRecalculation(monthly.qc, jobId(), Doc, Anchor, 2, [202611], true, null);
    await flush();
    expect(other.fetched).toEqual([]);
    expect(monthly.fetched).toEqual([]);
  });
});
