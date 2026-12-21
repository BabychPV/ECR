import { beforeEach, describe, expect, it, vi } from 'vitest';
import { QueryClient } from '@tanstack/react-query';
import type { PatchCellsRequest, PatchCellsResponse, TableSliceDto } from '@/api/types';
import { queryKeys } from '@/api/queryKeys';
import { applyPatchToSlice } from '../sliceApply';
import { applyPatchLocally } from '../useCellPatch';
import { frameQueryOptions, loadedSliceOf } from '../paging/pagedRows';

const apiFetch = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/api/client')>()), apiFetch }));

/**
 * `G1-01`: a slice `GET` that started BEFORE the `PATCH` commit must not overwrite
 * the locally applied response (the value and the new row version).
 *
 * ⚠ Deterministic: `queryFn` returns promises that the test resolves itself, in
 * the needed order — the "old read" arrives AFTER `applyPatchLocally`.
 *
 * ✎ Paging (DESIGN-doc-server-paging PR 2): the read in flight is the table's `'frame'` query (its open request also writes
 * page 0); the applied PATCH lives in the page. The rows are checked as the grid sees them (`loadedSliceOf`).
 */

const TableInstanceId = 700;
const PeriodKey = 202609;
const key = queryKeys.slices.frame(TableInstanceId, PeriodKey);
const at = { tableInstanceId: TableInstanceId, periodKey: PeriodKey };

function slice(value: number, version: string): TableSliceDto {
  return {
    tableInstanceId: TableInstanceId,
    periodKey: PeriodKey,
    columns: [],
    rows: [
      {
        rowKey: 'R2',
        ordinal: 1,
        rowKind: 'Static',
        label: null,
        rowVersion: version,
        cells: { C1: value },
        isOrphaned: false,
      },
    ],
    cellPermissions: {},
    cellConfirmations: {},
  } as TableSliceDto;
}

const request: PatchCellsRequest = {
  origin: 'UserEdit',
  tableInstanceId: TableInstanceId,
  periodKey: PeriodKey,
  rows: [{ rowKey: 'R2', baseVersion: 'v1', cells: [{ columnCode: 'C1', isEmpty: false, value: '7' }] }],
};

const response: PatchCellsResponse = { appliedCells: 1, rowVersions: { R2: 'v2' }, validation: [] };

async function settle(): Promise<void> {
  for (let i = 0; i < 5; i += 1) await Promise.resolve();
  await new Promise((resolve) => setTimeout(resolve, 0));
}

beforeEach(() => {
  apiFetch.mockReset();
});

describe('applyPatchLocally — GET зрізу, що летів до коміту PATCH (G1-01)', () => {
  it('старе читання не перезаписує застосований PATCH; зріз перечитується після коміту', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const before = slice(1, 'v1');
    apiFetch.mockResolvedValueOnce(before);
    await client.prefetchQuery(frameQueryOptions(client, 1, at));
    expect(loadedSliceOf(client, at)?.rows[0]?.rowVersion).toBe('v1');

    const gates: Array<(value: TableSliceDto) => void> = [];
    apiFetch.mockImplementation(
      () =>
        new Promise<TableSliceDto>((resolve) => {
          gates.push(resolve);
        }),
    );

    // Refetch after recalculation: started BEFORE the PATCH commit.
    void client.refetchQueries({ queryKey: key, exact: true });
    expect(client.getQueryState(key)?.fetchStatus).toBe('fetching');
    expect(gates).toHaveLength(1);

    applyPatchLocally(client, request, response);
    const applied = applyPatchToSlice(before, request, response);

    // The old read's response (DB before the commit): C1=1, version v1.
    gates[0]?.(slice(1, 'v1'));
    await settle();

    const cached = loadedSliceOf(client, at);
    expect(cached?.rows[0]?.rowVersion).toBe('v2');
    expect(cached?.rows[0]?.cells).toEqual(applied.rows[0]?.cells);

    // The read was restarted — it already sees the committed data.
    expect(gates).toHaveLength(2);
    gates[1]?.(slice(7, 'v2'));
    await settle();

    expect(loadedSliceOf(client, at)?.rows[0]?.rowVersion).toBe('v2');
    expect(loadedSliceOf(client, at)?.rows[0]?.cells).toEqual({ C1: 7 });
    expect(client.getQueryState(key)?.status).toBe('success');
  });

  it('без читання в дорозі — жодного запиту (CL-01 лишається)', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    apiFetch.mockResolvedValue(slice(1, 'v1'));
    await client.prefetchQuery(frameQueryOptions(client, 1, at));
    expect(apiFetch).toHaveBeenCalledTimes(1);

    applyPatchLocally(client, request, response);
    await settle();

    expect(apiFetch).toHaveBeenCalledTimes(1);
    expect(loadedSliceOf(client, at)?.rows[0]?.rowVersion).toBe('v2');
  });
});
