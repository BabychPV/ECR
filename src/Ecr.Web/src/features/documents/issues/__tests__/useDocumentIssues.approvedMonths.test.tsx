import type { JSX, ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { calcStatusKey } from '../../calcStatus/useDocumentCalcStatus';
import type { DocumentCalcStatus } from '../../calcStatus/calcStatusModel';
import { issueTotals } from '../documentIssuesModel';
import { useDocumentIssues } from '../useDocumentIssues';

/**
 * F14: something an approved sheet reads has changed since the approval. The header and the month strip said so, the Issues panel and its
 * number did not. The state of the calculation already names the months, so the panel asks nothing more. The number does not count them
 * (D-616): the list of documents has its own mark for it.
 *
 * Mutations: count `closed` months too - the second test is red; `count: 1` - the first; keep the entry when the months are gone - the third.
 */
const Doc = 7;
const Period = 202603;

const month = (periodKey: number, lockedReason: string | null): DocumentCalcStatus['staleMonths'][number] => ({
  periodKey,
  since: '2026-05-01T00:00:00Z',
  recalculable: lockedReason === null,
  lockedReason,
});

const status = (staleMonths: DocumentCalcStatus['staleMonths']): DocumentCalcStatus =>
  ({ periodKey: Period, resultsStale: false, staleMonths, activeJobs: [], calculatedAt: '2026-04-01T00:00:00Z' }) as unknown as DocumentCalcStatus;

let asked: string[];

beforeEach(() => {
  asked = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      asked.push(String(input));
      return new Response('{}', { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function mount(staleMonths: DocumentCalcStatus['staleMonths']) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  client.setQueryData(calcStatusKey(Doc, Period), status(staleMonths));
  const wrapper = ({ children }: { children: ReactNode }): JSX.Element => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
  const { result } = renderHook(
    () => useDocumentIssues({ documentId: Doc, periodKey: Period, yearLayout: true, tables: [], messages: [], calc: [], activeCopyId: null }),
    { wrapper },
  );
  return { client, result };
}

describe('F14: approved months whose inputs have changed are in Issues', () => {
  it('one warning that names the months, and no counter counts them', () => {
    const { result } = mount([month(202601, 'approved'), month(202603, 'approved')]);

    expect(result.current.items).toHaveLength(0);
    expect(result.current.noted).toHaveLength(1);
    const item = result.current.noted?.[0];
    expect(item).toMatchObject({ severity: 'warning', count: 2, unit: 'months', periods: [202601, 202603], sheetKey: null });
    expect(item?.problem).toContain('calcStatus.approvedMonths');
    expect(item?.why).toContain('calcStatus.approvedMonthsHint');
    expect(issueTotals(result.current, null)).toMatchObject({ document: 0, documentErrors: 0 });
  });

  // F12. Mutation: the cause not read in `approvedMonthIssues` - red.
  it('says what has changed in the words of the header, months with another cause apart', () => {
    const gas = { methodologyId: 3, code: 'GAS', nameL10n: { values: { en: 'Gas flaring' } }, approvedVersion: '1.0', version: '2.0', publishedAt: '2026-04-01T09:00:00Z' };
    const { result } = mount([
      { ...month(202601, 'approved'), cause: { dataChanged: false, versions: [gas], versionCount: 1 } },
      { ...month(202602, 'approved'), cause: { dataChanged: true, versions: [], versionCount: 0 } },
      { ...month(202603, 'approved'), cause: { dataChanged: false, versions: [gas], versionCount: 1 } },
    ]);

    // Entries of one weight stand by their text, as in the whole panel.
    const noted = result.current.noted ?? [];
    expect(noted.map((item) => item.periods)).toEqual([[202602], [202601, 202603]]);
    expect(new Set(noted.map((item) => item.id)).size).toBe(2);
    expect(noted[1]?.problem).toContain('calcStatus.approvedMonthsVersions');
    expect(noted[1]?.why).toMatch(/calcStatus\.approvedVersion \(.*name=Gas flaring/);
    expect(noted[0]?.problem).toContain('calcStatus.approvedMonthsData');
    expect(issueTotals(result.current, null)).toMatchObject({ document: 0, documentErrors: 0 });
  });

  it('other stale months are not in it', () => {
    const { result } = mount([month(202601, null), month(202602, 'closed'), month(202603, 'notOpen')]);

    expect([...result.current.items, ...(result.current.noted ?? [])]).toHaveLength(0);
  });

  it('goes when the values are the old ones again, and asks the server nothing of its own', async () => {
    const { client, result } = mount([month(202603, 'approved')]);
    expect(result.current.noted).toHaveLength(1);

    act(() => {
      client.setQueryData(calcStatusKey(Doc, Period), status([]));
    });

    await waitFor(() => expect(result.current.noted).toHaveLength(0));
    expect(asked.filter((url) => url.includes('/calc-status'))).toHaveLength(0);
  });
});
