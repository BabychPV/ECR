import { QueryClient, QueryObserver } from '@tanstack/react-query';
import { beforeAll, describe, expect, it } from 'vitest';
import { calculationIssuesKey, calculationIssuesYearKey } from '../api';
import { refreshStaleness, settleRecalculation } from '@/features/grid/useCellPatch';
import { refreshTableStatus, tableStatusKey } from '@/features/documents/tableStatusKey';
import { calcStatusKey } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { refreshAfterValidation } from '../refreshIssues';
import { whenRefreshIssues } from '../refreshIssuesPiece';

// A lazy part, asked for when the grid mounts: loaded before the tests, as it is by the first save.
beforeAll(() => new Promise<void>((resolve) => whenRefreshIssues(new QueryClient(), 0, () => resolve())));

/**
 * ✎ DOCUX L1 (BUG-6, AC L1-4): a cell of a row from the calculation issues list was fixed — the list (the band above the grid)
 * is refetched at once, without window focus; a recalculation of the document's formulas resets the lists too. Red without the fix:
 * `refreshStaleness` invalidated only the card and results, `settleRecalculation` — only the slices.
 */
const listed = { items: [{ rowKey: 'R-1' }], formulaErrors: [{ rowKey: 'R-9' }], tables: [] };

function client(): QueryClient {
  const qc = new QueryClient();
  qc.setQueryData(calculationIssuesKey(7, 202609, null), listed);
  qc.setQueryData(calculationIssuesYearKey(7, 202601, null), { items: [], formulaErrors: [{ rowKey: 'R-9' }], tables: [] });
  qc.setQueryData(calculationIssuesKey(8, 202609, null), listed);
  return qc;
}

const invalidated = (qc: QueryClient, key: readonly unknown[]): boolean => qc.getQueryState(key)?.isInvalidated === true;

describe('переліки проблем розрахунку після збереження й перерахунку (DOCUX L1)', () => {
  it('збережено рядок із переліку — перелік цього документа інвалідується; чужий документ — ні', () => {
    const qc = client();
    refreshStaleness(qc, 7, 202609, ['R-1']);

    expect(invalidated(qc, calculationIssuesKey(7, 202609, null))).toBe(true);
    expect(invalidated(qc, calculationIssuesYearKey(7, 202601, null))).toBe(false);
    expect(invalidated(qc, calculationIssuesKey(8, 202609, null))).toBe(false);
  });

  it('рядок помилки формули (рік) — інвалідується перелік року', () => {
    const qc = client();
    refreshStaleness(qc, 7, 202609, ['R-9']);

    expect(invalidated(qc, calculationIssuesYearKey(7, 202601, null))).toBe(true);
  });

  it('збережено рядок, якого в переліку немає — запиту немає (автозбереження не платить GET)', () => {
    const qc = client();
    refreshStaleness(qc, 7, 202609, ['R-404']);

    expect(invalidated(qc, calculationIssuesKey(7, 202609, null))).toBe(false);
    expect(invalidated(qc, calculationIssuesYearKey(7, 202601, null))).toBe(false);
  });

  it('перерахунок формул документа завершився — усі переліки документа інвалідуються', () => {
    const qc = client();
    settleRecalculation(qc, `job-docux-${String(Date.now())}`, 7, 202609, 3, [202609]);

    expect(invalidated(qc, calculationIssuesKey(7, 202609, null))).toBe(true);
    expect(invalidated(qc, calculationIssuesYearKey(7, 202601, null))).toBe(true);
    expect(invalidated(qc, calculationIssuesKey(8, 202609, null))).toBe(false);
  });

  /*
   * ✎ integ-issues-freshness (c): the red error counter and the dots of the table tree (`tables/status`) were invalidated only by
   * the sheet copies band. Red without the fix: after a recalculation the key stayed fresh.
   */
  it('перерахунок завершився — заповненість/помилки таблиць документа теж інвалідуються (усі періоди), чужий документ — ні', () => {
    const qc = client();
    qc.setQueryData(tableStatusKey(7, 202609), []);
    qc.setQueryData(tableStatusKey(7, 202610), []);
    qc.setQueryData(tableStatusKey(8, 202609), []);
    settleRecalculation(qc, `job-status-${String(Date.now())}`, 7, 202609, 3, [202609]);

    expect(invalidated(qc, tableStatusKey(7, 202609))).toBe(true);
    expect(invalidated(qc, tableStatusKey(7, 202610))).toBe(true);
    expect(invalidated(qc, tableStatusKey(8, 202609))).toBe(false);
  });

  it('refreshTableStatus (кінець перевірки) — інвалідує заповненість/помилки таблиць документа', () => {
    const qc = client();
    qc.setQueryData(tableStatusKey(7, 202609), []);
    refreshTableStatus(qc, 7);

    expect(invalidated(qc, tableStatusKey(7, 202609))).toBe(true);
  });

  /*
   * ✎ integ-issues-stale-header AC-2 (tester b48: "Validate does not help for 35+ s"): "Validate" refetched only the tables; the calculation
   * issues ("Fill in: Quantity", the "Calculated with issues" header) and the calculation state stayed old.
   */
  it('refreshAfterValidation (ручна «Validate») — проблеми розрахунку, таблиці й calc-status документа; чужий документ — ні', () => {
    const qc = client();
    qc.setQueryData(tableStatusKey(7, 202609), []);
    qc.setQueryData(calcStatusKey(7, 202609), { resultsStale: false, activeJobs: [], staleMonths: [] });
    qc.setQueryData(calcStatusKey(8, 202609), { resultsStale: false, activeJobs: [], staleMonths: [] });
    refreshAfterValidation(qc, 7, 202609);

    expect(invalidated(qc, calculationIssuesKey(7, 202609, null))).toBe(true);
    expect(invalidated(qc, calculationIssuesYearKey(7, 202601, null))).toBe(true);
    expect(invalidated(qc, tableStatusKey(7, 202609))).toBe(true);
    expect(invalidated(qc, calcStatusKey(7, 202609))).toBe(true);
    expect(invalidated(qc, calculationIssuesKey(8, 202609, null))).toBe(false);
    expect(invalidated(qc, calcStatusKey(8, 202609))).toBe(false);
  });

  /*
   * ✎ integ-fx-grid-freshness AC-1 (no more requests per edit): the edit's formula job finished, while the methodology run is still
   * ahead (`calc-status` is observed and has jobs) — the issue lists are still intermediate here; they (and the slices) are refetched at the end of
   * the run (`useDocumentIssues`). The run is not visible — as before.
   */
  it.each([
    ['прогін попереду (calc-status спостерігається, задачі є) — переліки не перечитуються', 1, true, false],
    ['задач немає — перечитуються', 0, true, true],
    ['calc-status ніхто не спостерігає — перечитуються (кінця прогону ніхто не побачить)', 1, false, true],
  ])('%s', (_name, jobs, observed, expected) => {
    const qc = client();
    qc.setQueryData(calcStatusKey(7, 202609), { resultsStale: false, activeJobs: Array.from({ length: jobs }, () => ({ state: 'Queued' })), staleMonths: [] });
    // Like the calculation chip: an ACTIVE observer (disabled, as in `useDocumentIssues`, nobody polls — `isActive()`, AC-5 integ-fx-grid-requests).
    const stop = observed
      ? new QueryObserver(qc, { queryKey: calcStatusKey(7, 202609), queryFn: () => new Promise(() => undefined), staleTime: Infinity }).subscribe(() => undefined)
      : () => undefined;
    settleRecalculation(qc, `job-ahead-${String(jobs)}-${String(observed)}-${String(Date.now())}`, 7, 202609, 3, [202609]);

    expect(invalidated(qc, calculationIssuesKey(7, 202609, null))).toBe(expected);
    stop();
  });
});
