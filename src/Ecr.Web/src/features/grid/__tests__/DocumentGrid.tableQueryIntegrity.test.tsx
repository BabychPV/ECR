import { type JSX } from 'react';
import { afterEach, describe, expect, it, vi, beforeAll } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { useDocumentPending } from '../documentPending';
import { pendingSlice, resetPending } from '../pendingStore';
import { applyQuery } from '@/features/grid/tableQuery';
import { language } from '@/shared/i18n';
import { DocumentGrid } from '../DocumentGrid';
// The grid loads it when it mounts; here it must be ready at the first paste.
import '../pastePlan';

/**
 * integ-table-filter-sort · AC-D / AC-P / AC-1 through the real `DocumentGrid` (RevoGrid stubbed).
 *
 * AC-D: a filter + sort never changes stored data — the cached slice keeps its values, `ordinal` and `rowKey` order;
 * paste writes only the rows the person sees, in the order they see them; "Row N" of a service-key row stays its
 * DOCUMENT number under a sort (conflict panel).
 * AC-P: typing a filter value recomputes nothing; Apply recomputes once and hands the grid one new row source.
 * AC-1: the status line shows "Σ of N shown" for the filtered column while the totals row covers all rows.
 *
 * Mutation proof (recorded in PR #1416, not committed): `onPaste` laying the buffer over `fullSlice.rows` instead of
 * the shown `data.rows` → the paste test goes red; `rowOrdinal` counting in `data.rows` → the conflict test goes red;
 * `applyRangeEdit` resolving fill row indexes against `fullSlice.rows` instead of the grid models → the fill test goes red.
 */

vi.mock('@/features/grid/tableQuery', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/grid/tableQuery')>();
  return { ...actual, applyQuery: vi.fn(actual.applyQuery) };
});

type Source = readonly Record<string, unknown>[];
const sources: Source[] = [];

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: {
    source?: Source;
    onAfteredit?: (event: { detail: unknown }) => void;
    onBeforerangeedit?: (event: { detail: unknown; preventDefault: () => void }) => void;
  }) => {
    if (props.source !== undefined && sources.at(-1) !== props.source) sources.push(props.source);
    // Fill handle as RevoGrid does it: rows by index of the grid SOURCE, `models[i]` = `source[i]`.
    const fill = (): void => {
      const rows = props.source ?? [];
      const detail = {
        type: 'rgRow',
        data: Object.fromEntries(rows.map((_, index) => [index, { A: '7' }])),
        models: Object.fromEntries(rows.map((row, index) => [index, row])),
      };
      let prevented = false;
      props.onBeforerangeedit?.({ detail, preventDefault: () => { prevented = true; } });
      if (!prevented) props.onAfteredit?.({ detail });
    };

    return (
      <div data-testid="revogrid-stub" data-order={(props.source ?? []).map((row) => String(row['__rowKey'])).join(',')}>
        <button
          type="button"
          onClick={() => props.onAfteredit?.({ detail: { prop: 'A', model: { __rowKey: Guid }, val: '7' } })}
        >
          edit-guid
        </button>
        <button type="button" onClick={fill}>
          fill
        </button>
      </div>
    );
  },
}));

const DocumentId = 9;
const Table = 1;
const Period = 202610;
const TableDef = 77;
/** A user-added row: a service key, shown as "Row N". */
const Guid = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';

function column(code: string, dataType: string, id: number): ColumnDto {
  return {
    code, dataType, defaultValue: null, displayFormat: null, header: `H-${code}`, id, isReadOnly: false, isRequired: false,
    isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: id, unitId: null, unitSymbol: null,
  } as ColumnDto;
}

function fixture(): TableSliceDto {
  return {
    cellConfirmations: {}, cellPermissions: {}, periodKey: Period, tableInstanceId: Table, formulaOverride: null,
    columns: [column('A', 'Decimal', 1), column('N', 'String', 2)],
    rows: [['r1', '5'], ['r2', '1'], ['r3', '9'], [Guid, '3']].map(([rowKey, a], ordinal) => ({
      cells: { A: a, N: `n-${String(rowKey)}` }, isOrphaned: false, label: null, ordinal, rowKey, rowKind: 'Item', rowVersion: 'v1',
    })),
  } as unknown as TableSliceDto;
}

const patches: { rowKey: string; columnCode: string; value: unknown }[][] = [];

function mockServer(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) => {
      if (init?.method !== 'PATCH') {
        return new Response(JSON.stringify(fixture()), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      const request = JSON.parse(String(init.body)) as { rows: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] };
      patches.push(request.rows.flatMap((row) => row.cells.map((cell) => ({ rowKey: row.rowKey, columnCode: cell.columnCode, value: cell.value }))));

      return new Response(
        JSON.stringify({
          title: 'x', status: 409, detail: 'x', errorCode: 'ECR-CELL-0409', correlationId: 'c',
          conflicts: [{ rowKey: Guid, columnCode: 'A', theirValue: 4, theirUser: 'U', theirChangedAt: null }],
        }),
        { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
      );
    }),
  );
}

/** The query of this tab's session (filters never travel in the link — review #1416). */
function withQuery(query: object): void {
  window.sessionStorage.setItem(`ecr.tq.${String(TableDef)}`, JSON.stringify(query));
}

function DocumentHost(): JSX.Element {
  useDocumentPending(DocumentId);

  return (
    <DocumentGrid
      documentId={DocumentId} tableInstanceId={Table} tableDefId={TableDef} periodKey={Period}
      readOnly={false} allowsDynamicRows={false} maxDynamicRows={null}
    />
  );
}

let client: QueryClient;

function show(): void {
  mockServer();
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentHost />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const order = (): string => screen.getByTestId('revogrid-stub').getAttribute('data-order') ?? '';
const cachedSlice = (): TableSliceDto | undefined =>
  client.getQueryCache().getAll().map((query) => query.state.data).find((data): data is TableSliceDto =>
    typeof data === 'object' && data !== null && 'rows' in data && 'columns' in data);

/** Filter A ≥ 3, sort A descending: r3 (9), r1 (5), Guid (3); r2 (1) is hidden. */
const FilteredSorted = { filters: [{ col: 'A', op: 'ge', v: '3' }], sort: [{ col: 'A', dir: 'desc' }] };

/*
 * The grid's lazy parts are loaded first. A synchronous `act` (every `fireEvent`) that meets a pending `React.lazy` retries
 * it in a loop, and the import cannot finish meanwhile: on a slow machine the file hung with 100 % CPU, no output.
 */
beforeAll(async () => {
  await Promise.all([import('../TableQueryBar'), import('../GridCellColour'), import('../ConflictPanel'), import('../GridNoticeBlocks'), import('../GridViewMenu'), import('../GridDialogs')]);
});

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  vi.mocked(applyQuery).mockClear();
  patches.length = 0;
  sources.length = 0;
  window.sessionStorage.clear();
  window.history.replaceState(null, '', '/');
});

describe('DocumentGrid · table filter never changes stored data (AC-D)', () => {
  it('paste under filter + sort writes only the shown rows, in the shown order; the cached slice is unchanged', async () => {
    withQuery(FilteredSorted);
    show();
    await waitFor(() => expect(order()).toBe(`r3,r1,${Guid}`));

    fireEvent.paste(screen.getByTestId('revogrid-stub'), { clipboardData: { getData: () => '70\n80' } });

    const pending = pendingSlice(Table, Period);
    expect([...pending.keys()].sort()).toEqual(['r1:A', 'r3:A']);
    expect(pending.get('r3:A')?.value).toBe('70');
    expect(pending.get('r1:A')?.value).toBe('80');

    // The stored slice: same values, same order, same ordinals and keys.
    const stored = cachedSlice();
    expect(stored?.rows.map((row) => [row.rowKey, row.ordinal, row.cells['A']])).toEqual(
      fixture().rows.map((row) => [row.rowKey, row.ordinal, row.cells['A']]),
    );
  });

  it('fill-handle drag under filter + sort writes only the shown rows (AC-D)', async () => {
    withQuery(FilteredSorted);
    show();
    await waitFor(() => expect(order()).toBe(`r3,r1,${Guid}`));

    fireEvent.click(screen.getByRole('button', { name: 'fill' }));

    // The hidden r2 is not touched; the three shown rows get the filled value.
    const pending = pendingSlice(Table, Period);
    expect([...pending.keys()].sort()).toEqual([`${Guid}:A`, 'r1:A', 'r3:A'].sort());
    expect([...pending.values()].map((edit) => edit.value)).toEqual(['7', '7', '7']);
    expect(cachedSlice()?.rows.find((row) => row.rowKey === 'r2')?.cells['A']).toBe('1');
  });

  it('"Row N" of a service-key row stays its document number under a sort (conflict panel)', async () => {
    withQuery(FilteredSorted);
    show();
    await waitFor(() => expect(order()).toBe(`r3,r1,${Guid}`));

    fireEvent.click(screen.getByRole('button', { name: 'edit-guid' }));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 900));
    });

    expect(patches[0]).toEqual([{ rowKey: Guid, columnCode: 'A', value: '7' }]);
    const panel = await screen.findByTestId('grid-conflict');
    // Document position 4 (r1, r2, r3, Guid), not the on-screen position 3.
    expect(panel.textContent).toMatch(/row=4\b/); // the sentence itself says «Row»
    expect(panel.textContent).not.toMatch(/row=3\b/);
  });
});

describe('DocumentGrid · table filter performance (AC-P)', () => {
  it('typing a 10-character value recomputes nothing; Apply recomputes once and gives the grid one new source', async () => {
    show();
    await waitFor(() => expect(order()).toBe(`r1,r2,r3,${Guid}`));
    vi.mocked(applyQuery).mockClear();

    fireEvent.click(await waitFor(() => { const el = document.querySelector('[data-tq-add]'); expect(el).not.toBeNull(); return el as HTMLElement; }));
    fireEvent.click(await screen.findByText('H-N'));
    const input = await waitFor(() => {
      const element = document.querySelector<HTMLInputElement>('[data-tq-value]');
      expect(element).not.toBeNull();
      return element!;
    });
    const typed = 'n-r1xxxxxx';
    for (let i = 1; i <= typed.length; i++) fireEvent.change(input, { target: { value: typed.slice(0, i) } });
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 350));
    });
    expect(applyQuery).not.toHaveBeenCalled();

    fireEvent.change(input, { target: { value: 'n-r1' } });
    const before = sources.length;
    fireEvent.click(document.querySelector('[data-tq-apply]') as HTMLElement);
    await waitFor(() => expect(order()).toBe('r1'));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 50));
    });

    expect(applyQuery).toHaveBeenCalledTimes(1);
    // Text sorts by the reader's UI language (engine collator, review #1415).
    expect(vi.mocked(applyQuery).mock.calls[0]?.[2]).toMatchObject({ locale: language() });
    expect(sources.length - before).toBe(1);
  });
});

describe('DocumentGrid · status line under a filter (AC-1)', () => {
  it('"Σ of N shown" sums the shown rows of the filtered column', async () => {
    withQuery({ filters: [{ col: 'A', op: 'ge', v: '3' }], sort: [] });
    show();
    await waitFor(() => expect(order()).toBe(`r1,r3,${Guid}`));

    const line = await screen.findByTestId('grid-status-shown-sum');
    // 5 + 9 + 3 over 3 of 4 data rows; the hidden r2 (1) is not in the shown sum.
    expect(line.textContent).toContain('17');
    expect(line.textContent).toMatch(/shown.*3|3.*shown/);
  });
});
