import { afterEach, describe, expect, it, vi } from 'vitest';
import { QueryClient, QueryObserver, focusManager } from '@tanstack/react-query';
import type { DocumentTableDto } from '@/api/types';
import { queryKeys } from '@/api/queryKeys';
import { createQueryClient } from '@/app/queryClient';
import { applySliceCachePolicy, invalidateSlices, markSliceHidden, markSlicesStale } from '../sliceCache';

/**
 * `CL-02` (`DIRECTIVE-14-ARCH.md` §3.5): slice invalidation is targeted, and
 * returning to the tab refetches nothing.
 *
 * ⛔ The proof is a REQUEST COUNTER per slice. "Faster" means nothing
 * here: the defect is that one import triggered up to 91 slice reads, and
 * that is exactly the number to verify.
 *
 * ⚠ Observers are created directly (`QueryObserver`), without React: a query's
 * activity is the presence of a subscriber, and rendering a component would add
 * nothing here except time.
 */

const PeriodKey = 202609;
const OtherPeriodKey = 202512;
const DocumentId = 5;

/** Sheet 1 - tables 700 and 701; sheet 2 - table 800. */
function documentTables(): DocumentTableDto[] {
  return [
    { sheetDefId: 1, tableInstanceId: 700 },
    { sheetDefId: 1, tableInstanceId: 701 },
    { sheetDefId: 2, tableInstanceId: 800 },
  ] as DocumentTableDto[];
}

interface Stand {
  client: QueryClient;
  /** How many times a table slice was requested. */
  reads: (tableInstanceId: number, periodKey?: number) => number;
  stop: () => void;
}

/**
 * ⚠ `null`, not `undefined`, for "no table list in the cache": an explicit
 * `undefined` argument substitutes the DEFAULT VALUE, so the test
 * "without a list" would silently get a list and check the wrong thing (verified:
 * that is exactly how it behaved while `undefined` stood here).
 *
 * ⛔ `policy` is applied BEFORE creating observers, and this is not line order
 * for tidiness: `setQueryDefaults` takes effect at the moment an observer
 * resolves its options. A policy enabled after `watch()` does not affect already
 * created queries at all - and the "does not refetch on focus" check would pass
 * even with `refetchOnWindowFocus` enabled (verified by mutation: that is how it
 * was).
 */
function stand(
  options: { tables?: DocumentTableDto[] | null; policy?: boolean } = {},
): Stand {
  const tables = 'tables' in options ? (options.tables ?? null) : documentTables();
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const counts = new Map<string, number>();
  const unsubscribes: (() => void)[] = [];

  if (options.policy === true) applySliceCachePolicy(client);

  // ⛔ Without `mount()` the client is not subscribed to `focusManager` at all, and the focus
  // event reaches no query: the "does not refetch on
  // focus" check would always pass, with or without the policy. In the app
  // `QueryClientProvider` does this.
  client.mount();

  if (tables !== null) {
    client.setQueryData(['document-tables', DocumentId, PeriodKey], tables);
  }

  const watch = (tableInstanceId: number, periodKey: number): void => {
    const id = `${String(tableInstanceId)}:${String(periodKey)}`;

    const observer = new QueryObserver(client, {
      queryKey: queryKeys.slices.one(tableInstanceId, periodKey),
      queryFn: () => {
        counts.set(id, (counts.get(id) ?? 0) + 1);

        return Promise.resolve({ tableInstanceId, periodKey });
      },
    });

    unsubscribes.push(observer.subscribe(() => undefined));
  };

  watch(700, PeriodKey);
  watch(701, PeriodKey);
  watch(800, PeriodKey);
  watch(900, OtherPeriodKey);

  return {
    client,
    reads: (tableInstanceId, periodKey = PeriodKey) =>
      counts.get(`${String(tableInstanceId)}:${String(periodKey)}`) ?? 0,
    stop: () => {
      for (const unsubscribe of unsubscribes) unsubscribe();
      client.unmount();
    },
  };
}

afterEach(() => {
  focusManager.setFocused(undefined);
  vi.unstubAllGlobals();
});

describe('CL-02 · адресна інвалідація', () => {
  it('інвалідація аркуша не чіпає зрізів інших аркушів і періодів', async () => {
    const { client, reads, stop } = stand();

    // First read - observers mounting; then we count only the increment.
    await vi.waitFor(() => expect(reads(700)).toBe(1));
    await vi.waitFor(() => expect(reads(800)).toBe(1));

    await invalidateSlices(client, { documentId: DocumentId, periodKey: PeriodKey, sheetDefId: 1 });

    expect(reads(700)).toBe(2);
    expect(reads(701)).toBe(2);

    // ⛔ Core of the check: the neighboring sheet and neighboring period were not requested.
    expect(reads(800)).toBe(1);
    expect(reads(900, OtherPeriodKey)).toBe(1);

    stop();
  });

  it('зріз поза аркушем позначено застарілим — він перечитається при наступному монтуванні', async () => {
    const { client, reads, stop } = stand();
    await vi.waitFor(() => expect(reads(800)).toBe(1));

    await invalidateSlices(client, { documentId: DocumentId, periodKey: PeriodKey, sheetDefId: 1 });

    const other = client
      .getQueryCache()
      .find({ queryKey: queryKeys.slices.one(800, PeriodKey) });

    expect(other?.isStale()).toBe(true);
    expect(reads(800)).toBe(1);

    stop();
  });

  it('імпорт без аркуша бере всі таблиці документа того самого періоду', async () => {
    const { client, reads, stop } = stand();
    await vi.waitFor(() => expect(reads(800)).toBe(1));
    // Initial reads must COMPLETE before invalidation: an in-flight success clears the mark (react-query 5.108 completes later).
    await vi.waitFor(() => expect(client.isFetching()).toBe(0));

    await invalidateSlices(client, { documentId: DocumentId, periodKey: PeriodKey });

    expect(reads(700)).toBe(2);
    expect(reads(800)).toBe(2);
    expect(reads(900, OtherPeriodKey)).toBe(1);

    stop();
  });

  it('без переліку таблиць у кеші намір звужується періодом, а не зникає', async () => {
    const { client, reads, stop } = stand({ tables: null });
    await vi.waitFor(() => expect(reads(700)).toBe(1));
    // Initial reads must COMPLETE before invalidation: an in-flight success clears the mark (react-query 5.108 completes later).
    await vi.waitFor(() => expect(client.isFetching()).toBe(0));

    await invalidateSlices(client, { documentId: DocumentId, periodKey: PeriodKey, sheetDefId: 1 });

    expect(reads(700)).toBe(2);
    expect(reads(800)).toBe(2);

    // The other period stays untouched even without a list.
    expect(reads(900, OtherPeriodKey)).toBe(1);

    stop();
  });

  it('перерахунок проєкту позначає зрізи застарілими, не запитуючи жодного', async () => {
    const { client, reads, stop } = stand();
    await vi.waitFor(() => expect(reads(700)).toBe(1));

    await markSlicesStale(client);

    expect(reads(700)).toBe(1);
    expect(reads(800)).toBe(1);
    expect(reads(900, OtherPeriodKey)).toBe(1);

    expect(
      client.getQueryCache().find({ queryKey: queryKeys.slices.one(700, PeriodKey) })?.isStale(),
    ).toBe(true);

    stop();
  });
});

describe('CL-02 · політика кешу зрізів', () => {
  it('зріз не перезапитується на поверненні до вкладки, хоча й застарілий', async () => {
    const { client, reads, stop } = stand({ policy: true });

    await vi.waitFor(() => expect(reads(700)).toBe(1));

    // The slice is clearly stale - so the only thing holding back a refetch is the
    // policy itself, not data freshness.
    await markSlicesStale(client);
    expect(reads(700)).toBe(1);

    focusManager.setFocused(false);
    focusManager.setFocused(true);

    await new Promise((resolve) => setTimeout(resolve, 20));

    expect(reads(700)).toBe(1);
    expect(reads(800)).toBe(1);

    stop();
  });

  it('політику застосовано до КЛІЄНТА застосунку, а не лише оголошено', () => {
    /*
     * ⛔ The guard was BY THE TEXT of `App.tsx` (`toContain('applySliceCachePolicy(
     * queryClient)')`) - and the reason was legitimate: the client was created as a
     * module variable in `App.tsx`, there was no way to get it from the test, and
     * mounting `App` together with the router and all pages for a single
     * check was too expensive.
     *
     * ⚠ After `UI-00` the client is created by `createQueryClient()`, and the crutch is no longer
     * needed: the test takes exactly the instance that `QueryClientProvider` receives, and asks it
     * for the policy ITSELF. A text guard would have stayed green after renaming the call;
     * this one would not.
     */
    const client = createQueryClient();

    const forSlice = client.getQueryDefaults(queryKeys.slices.one(700, PeriodKey));
    expect(forSlice.staleTime).toBeGreaterThanOrEqual(5 * 60_000);
    expect(forSlice.refetchOnWindowFocus).toBe(false);
  });

  it('perf: structuralSharing вимкнено для зрізів (O(n²) на мапах у десятки тисяч ключів), решта запитів — ні', () => {
    const client = new QueryClient();
    applySliceCachePolicy(client);

    expect(client.getQueryDefaults(queryKeys.slices.one(700, PeriodKey)).structuralSharing).toBe(false);
    expect(client.getQueryDefaults(['documents']).structuralSharing).toBeUndefined();

    // setQueryData does not rebuild the data: the reference to the new data is kept, replaceEqualDeep is not called.
    const key = queryKeys.slices.one(700, PeriodKey);
    const first = { cellPermissions: { a: 1 } };
    const equalCopy = { cellPermissions: { a: 1 } };
    client.setQueryData(key, first);
    client.setQueryData(key, equalCopy);
    expect(client.getQueryData(key)).toBe(equalCopy);
  });

  it('свіжість зрізу — не менше п’яти хвилин, і лише для зрізів', () => {
    const client = new QueryClient();
    applySliceCachePolicy(client);

    const forSlice = client.getQueryDefaults(queryKeys.slices.one(700, PeriodKey));
    expect(forSlice.staleTime).toBeGreaterThanOrEqual(5 * 60_000);
    expect(forSlice.refetchOnWindowFocus).toBe(false);

    // ⚠ The policy is targeted: the document list or a reference book does not
    // freeze for five minutes because of it.
    expect(client.getQueryDefaults(['documents']).refetchOnWindowFocus).toBeUndefined();
    expect(client.getQueryDefaults(queryKeys.registries.list()).staleTime).toBeUndefined();
  });
});

describe('C1-01 · приховані сітки «одна таблиця» не перезапитуються', () => {
  it('прихований зріз лише стає застарілим; після зняття позначки знову перезапитується', async () => {
    const { client, reads, stop } = stand();
    await vi.waitFor(() => expect(reads(701)).toBe(1));
    await vi.waitFor(() => expect(reads(700)).toBe(1));

    const release = markSliceHidden(701, PeriodKey);

    // A recalculation that wrote something: the intent is the whole document and period (`settleRecalculation`).
    await invalidateSlices(client, { documentId: DocumentId, periodKey: PeriodKey });

    expect(reads(700)).toBe(2);
    // ⛔ Core: the hidden slice was not requested but is marked invalidated - the grid will re-read it when shown.
    expect(reads(701)).toBe(1);
    expect(
      client.getQueryCache().find({ queryKey: queryKeys.slices.one(701, PeriodKey) })?.state.isInvalidated,
    ).toBe(true);

    release();
    // A double clear must not remove someone else's mark.
    release();

    await invalidateSlices(client, { documentId: DocumentId, periodKey: PeriodKey });
    expect(reads(701)).toBe(2);

    stop();
  });
});

/** F337: a recalculation of the year changes what a table of source events shows in the month on the screen, whose period is another one. */
describe('invalidateSlices with a table of source events', () => {
  it('re-reads the month on the screen; an ordinary table of another period stays', async () => {
    const January = 209901;
    const months = [{ periodKey: January, tableInstanceId: 1 }, { periodKey: 209903, tableInstanceId: 3 }];
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document-tables', DocumentId, January], [
      { sheetDefId: 1, tableInstanceId: 1, monthInstances: months }, { sheetDefId: 1, tableInstanceId: 2, monthInstances: null },
    ]);
    const reads: number[] = [];
    const stops = [3, 4].map((id) =>
      new QueryObserver(client, {
        queryKey: queryKeys.slices.one(id, 209903),
        queryFn: () => { reads.push(id); return Promise.resolve(id); },
      }).subscribe(() => undefined));
    // Until the first answers are in the cache an invalidation joins the reads under way and asks for nothing.
    await vi.waitFor(() => expect([reads.length, client.isFetching()]).toEqual([2, 0]));
    reads.length = 0;

    await invalidateSlices(client, { documentId: DocumentId, periodKey: January });

    expect(reads).toEqual([3]);
    stops.forEach((stop) => stop());
  });
});
