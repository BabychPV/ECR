import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import type { PatchCellsRequest, PatchCellsResponse, RowDto, TableSliceDto } from '@/api/types';
import { queryKeys } from '@/api/queryKeys';
import { applyPatchToSlice } from '../sliceApply';
import { applySliceCachePolicy } from '../sliceCache';
import { buildRequest, useCellPatch } from '../useCellPatch';
import { usePagedSlice } from '../paging/usePagedSlice';
import { loadedSliceOf } from '../paging/pagedRows';

/**
 * `CL-01` (`DIRECTIVE-14-ARCH.md` §3.5): a successful `PATCH` does not trigger
 * a `GET` of the slice.
 *
 * ⛔ The proof is a REQUEST COUNTER, not time. The subject here is not speed but
 * the number of calls: `GET /documents/{id}/tables/{id}` is the heaviest
 * regular request in the system, and the question is exactly one - how many times it is called
 * per save. A time measurement would answer a different question and depend on the
 * machine.
 *
 * ⚠ The slice MUST have an active observer (`useQuery` below), otherwise the test is
 * empty: `invalidateQueries` by default refetches only active
 * queries, and without a mounted grid even the old code would make no
 * `GET`. That is why the hook is rendered here together with the slice query.
 *
 * ✎ Paging (DESIGN-doc-server-paging PR 2): the slice query is the grid's own (`usePagedSlice`: frame + pages); "a slice read" is
 * ANY read of the table (open, page, rows by key).
 */

const DocumentId = 7;
const TableInstanceId = 700;
const PeriodKey = 202609;

const SliceUrl = `/api/v1/documents/${String(DocumentId)}/tables/${String(TableInstanceId)}`;
const PatchUrl = `/api/v1/documents/${String(DocumentId)}/cells`;

function sliceFixture(): TableSliceDto {
  return {
    tableInstanceId: TableInstanceId,
    periodKey: PeriodKey,
    columns: [],
    rows: [
      {
        rowKey: 'R1',
        ordinal: 1,
        rowKind: 'Static',
        label: null,
        rowVersion: '0x01',
        cells: { C1: 10, C2: 20 },
        isOrphaned: false,
      },
      {
        rowKey: 'R2',
        ordinal: 2,
        rowKind: 'Static',
        label: null,
        rowVersion: '0x0A',
        cells: { C1: 99 },
        isOrphaned: false,
      },
    ],
    cellPermissions: {},
    cellConfirmations: {},
  } as TableSliceDto;
}

const patchResponse: PatchCellsResponse = {
  appliedCells: 1,
  rowVersions: { R1: '0x02' },
  validation: [],
};

/**
 * Row by position.
 *
 * ⚠ Throws rather than returning `undefined`: `noUncheckedIndexedAccess` would otherwise
 * force a question mark on every expectation, and the test would silently pass
 * on an empty slice.
 */
function rowAt(slice: TableSliceDto | undefined, index: number): RowDto {
  const row = slice?.rows[index];
  if (row === undefined) throw new Error(`у зрізі немає рядка ${String(index)}`);

  return row;
}

/** How many times the table was read (open, a page, rows by key). */
function countSliceReads(fetchMock: ReturnType<typeof vi.fn>): number {
  return fetchMock.mock.calls.filter(([url]) => String(url).startsWith(SliceUrl)).length;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('CL-01 · збереження не перезапитує зріз', () => {
  it('після успішного PATCH — нуль GET зрізу, а значення й версія оновлені локально', async () => {
    const fetchMock = vi.fn(async (url: unknown) => {
      const body = String(url) === PatchUrl ? patchResponse : sliceFixture();
      expect(String(url).startsWith(PatchUrl) || String(url) === `${SliceUrl}/compact?rows=100`).toBe(true);

      return new Response(JSON.stringify(body), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    });

    vi.stubGlobal('fetch', fetchMock);

    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    // ⚠ The same policy as in the app (`CL-02`): without it the slice's `staleTime`
    // is zero, i.e. the query is always stale, and the check "the slice
    // is marked stale" below would prove nothing (verified by mutation:
    // it passed even WITHOUT the marking).
    applySliceCachePolicy(client);

    function wrapper({ children }: { children: ReactNode }) {
      return <QueryClientProvider client={client}>{children}</QueryClientProvider>;
    }

    const { result } = renderHook(
      () => ({
        slice: usePagedSlice(DocumentId, TableInstanceId, PeriodKey),
        patch: useCellPatch(DocumentId),
      }),
      { wrapper },
    );

    await waitFor(() => expect(result.current.slice.data).toBeDefined());
    expect(countSliceReads(fetchMock)).toBe(1);

    await act(async () => {
      await result.current.patch.patch(
        buildRequest(TableInstanceId, PeriodKey, [
          { rowKey: 'R1', columnCode: 'C1', value: 42, isEmpty: false, baseVersion: '0x01' },
        ]),
      );
    });

    // ⛔ The core of the check: no new slice read at all.
    expect(countSliceReads(fetchMock)).toBe(1);

    // ⚠ And yet the data on screen is fresh: the value is its own, the version is from
    // the response. Without this half "zero GET" would simply mean a stale
    // grid.
    const shown = loadedSliceOf(client, { tableInstanceId: TableInstanceId, periodKey: PeriodKey });
    expect(result.current.slice.data?.rows.map((row) => row.cells.C1)).toEqual([42, 99]);

    expect(rowAt(shown, 0).cells.C1).toBe(42);
    expect(rowAt(shown, 0).rowVersion).toBe('0x02');

    // The neighbouring row is untouched - neither value nor version.
    expect(rowAt(shown, 1).cells.C1).toBe(99);
    expect(rowAt(shown, 1).rowVersion).toBe('0x0A');

    // ⚠ The slice is marked stale - so that computed columns arrive on
    // the next grid mount - but only marked, without a request: otherwise
    // the "zero GET" above would have been bought at the price of a permanently stale table.
    expect(
      client.getQueryCache().find({ queryKey: queryKeys.slices.frame(TableInstanceId, PeriodKey), exact: true })
        ?.isStale(),
    ).toBe(true);

    expect(countSliceReads(fetchMock)).toBe(1);
  });
});

describe('CL-01 · застосування відповіді до зрізу', () => {
  const request: PatchCellsRequest = {
    tableInstanceId: TableInstanceId,
    periodKey: PeriodKey,
    origin: 'UserEdit',
    rows: [
      {
        rowKey: 'R1',
        baseVersion: '0x01',
        cells: [
          { columnCode: 'C1', value: 42, isEmpty: false },
          { columnCode: 'C2', value: null, isEmpty: true },
        ],
      },
    ],
  };

  it('R-B4: явна порожнеча лишає ключ зі значенням null, стирання прибирає ключ', () => {
    const next = applyPatchToSlice(sliceFixture(), request, patchResponse);

    expect('C2' in rowAt(next, 0).cells).toBe(true);
    expect(rowAt(next, 0).cells.C2).toBeNull();

    const erased = applyPatchToSlice(
      sliceFixture(),
      {
        ...request,
        rows: [
          {
            rowKey: 'R1',
            baseVersion: '0x01',
            cells: [{ columnCode: 'C2', value: null, isEmpty: false }],
          },
        ],
      },
      patchResponse,
    );

    expect('C2' in rowAt(erased, 0).cells).toBe(false);
  });

  it('повертає НОВИЙ об’єкт зрізу і новий рядок — інакше сітка не перемалюється', () => {
    const before = sliceFixture();
    const after = applyPatchToSlice(before, request, patchResponse);

    expect(after).not.toBe(before);
    expect(rowAt(after, 0)).not.toBe(rowAt(before, 0));

    // ⚠ An untouched row stays THE SAME object: row-wise memoization
    // (`rowIndex.ts`, `CL-03`) and reference comparison in the grid
    // rely on this.
    expect(rowAt(after, 1)).toBe(rowAt(before, 1));
    expect(rowAt(before, 0).cells.C1).toBe(10);
  });

  it('батч чужого екземпляра таблиці не застосовується', () => {
    const before = sliceFixture();
    const after = applyPatchToSlice(before, { ...request, tableInstanceId: 999 }, patchResponse);

    expect(after).toBe(before);
  });

  it('версія без запису у відповіді лишається старою, а не зникає', () => {
    const after = applyPatchToSlice(sliceFixture(), request, {
      appliedCells: 1,
      rowVersions: {},
      validation: [],
    });

    expect(rowAt(after, 0).rowVersion).toBe('0x01');
  });
});
