import type { JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { DocumentTableDto, TableSliceDto } from '@/api/types';
import { clearCellNavigation, useCellNavigation } from '../cellNavigation';
import { DocumentGrid } from '../DocumentGrid';
import { resetFocus } from '../focusStore';
import SinceSubmission from '../SinceSubmission';
import { compactSlice } from '../sliceFetch';

/**
 * fx-source-changed-cells-in-grid with paging: the changed cell stands on a page that isn't read yet. The line counts it all the same,
 * «Next changed cell» takes the person to it, and once its row is here the cell has the frame and the line above the table names the
 * submitted value.
 */
interface GridProps {
  readonly rowSize?: number;
  readonly onViewportscroll?: (event: CustomEvent) => void;
  readonly source?: readonly Record<string, unknown>[];
  readonly columns?: readonly { readonly prop?: unknown; readonly cellProperties?: (at: { model: unknown; rowIndex: number }) => Record<string, unknown> | undefined }[];
}
let props: GridProps = {};
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (next: GridProps) => {
    props = next;
    return <div data-testid="revogrid-stub" data-rows={String(next.source?.length ?? 0)} />;
  },
}));
const seen = vi.hoisted(() => ({ jumps: [] as number[] }));
vi.mock('@/features/grid/gridPieces', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/grid/gridPieces')>()),
  revealGridCell: (_: unknown, cell: { y: number }): Promise<boolean> => {
    seen.jumps.push(cell.y);
    // The grid scrolls to the cell and reports it: that is what reads the page.
    props.onViewportscroll?.(new CustomEvent('viewportscroll', { detail: { dimension: 'rgRow', coordinate: cell.y * (props.rowSize ?? 0) } }));
    return Promise.resolve(true);
  },
}));

configure({ asyncUtilTimeout: 8_000 });
vi.setConfig({ testTimeout: 40_000 });

const [Total, PageRows, Period, Place] = [2000, 50, 202609, 1499];
const asked: string[] = [];
const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

function sliceOf(from: number, count: number): TableSliceDto {
  return {
    cellConfirmations: {}, cellPermissions: {}, periodKey: Period, tableInstanceId: 1,
    columns: [{
      id: 1, code: 'V', header: 'Value', dataType: 'Decimal', defaultValue: null, displayFormat: null, isReadOnly: false,
      isRequired: false, isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 1, unitId: null, unitSymbol: null,
    }],
    rows: Array.from({ length: Math.min(count, Total - from) }, (_, i) => ({
      rowKey: `R${String(from + i + 1)}`, ordinal: from + i + 1, rowKind: 'Item', label: null, rowVersion: 'v1', cells: { V: String(from + i + 1) },
      isOrphaned: false, style: null, defaults: null,
    })),
  } as unknown as TableSliceDto;
}
function page(from: number, count: number): Response {
  const rows = compactSlice(sliceOf(from, count));
  return json({ from, page: { ...rows, slice: { ...rows.slice, columns: [] } }, totalRows: Total, rowsetToken: 't1', rowsetChanged: false });
}

beforeEach(() => {
  asked.length = 0;
  seen.jumps.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(String(input), 'http://localhost');
    if (url.pathname.includes('/tables/1/')) asked.push(url.pathname + url.search);
    if (url.pathname.endsWith('/cells-changed-since-submission')) {
      return json({
        cells: [{
          periodKey: Period, tableCode: 'T1', rowKey: `R${String(Place + 1)}`, columnCode: 'V', submittedValue: '12.4', changedAt: '2026-10-02T08:00:00Z',
          source: 'SRC-A', isResult: false,
        }],
        moreCells: false, resultsNotCompared: 0,
      });
    }
    if (url.pathname.endsWith('/me')) return json({ userId: 1, permissions: [] });
    if (url.pathname.endsWith('/compact')) {
      return json({ ...compactSlice(sliceOf(0, PageRows)), totalRows: Total, rowsetToken: 't1', paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: PageRows } });
    }
    if (url.pathname.endsWith('/rows')) return page(Number(url.searchParams.get('from')), Number(url.searchParams.get('count')));
    if (url.pathname.endsWith('/rows/by-keys')) {
      const { rowKeys } = JSON.parse(String(init?.body)) as { rowKeys: string[] };
      return page(Number(rowKeys[0]?.slice(1)) - 1, 1);
    }

    return json([]);
  }));
});
afterEach(() => {
  cleanup();
  clearCellNavigation();
  resetFocus();
  vi.unstubAllGlobals();
});

function Grid(): JSX.Element {
  const navigateTo = useCellNavigation();

  return (
    <DocumentGrid
      documentId={1} tableInstanceId={1} tableDefId={1} sheetDefId={9} sheetCode="S1" tableCode="T1" periodKey={Period} readOnly sheetState="Submitted"
      allowsDynamicRows={false} maxDynamicRows={null} navigateTo={navigateTo}
    />
  );
}
const tables = [{ sheetDefId: 9, tableCode: 'T1', tableDefId: 1, tableInstanceId: 1 }] as unknown as readonly DocumentTableDto[];

/** What the grid gives RevoGrid for the cell of the row at this place. */
function cellAt(place: number): Record<string, unknown> {
  const column = props.columns?.find((candidate) => candidate.prop === 'V');

  return column?.cellProperties?.({ model: props.source?.[place], rowIndex: place }) ?? {};
}

describe('a changed cell on a page that is not read yet', () => {
  it('is counted, reached by «next», framed when its row is here, and its submitted value is named', async () => {
    render(
      <MantineProvider>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MemoryRouter>
            <SinceSubmission documentId={1} periodKey={Period} tables={tables} />
            <Grid />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset['rows']).toBe(String(Total)));
    await screen.findByText(/grid\.sinceSubmission\.count/);

    // Not read: an empty row of the same height, without a frame; the rows that are here have none either.
    expect(asked.some((url) => url.endsWith('/rows/by-keys'))).toBe(false);
    expect(String(cellAt(Place).class ?? '')).not.toContain('ecr-cell-since-submission');
    expect(String(cellAt(0).class ?? '')).not.toContain('ecr-cell-since-submission');

    fireEvent.click(screen.getByTestId('since-submission-next'));

    await waitFor(() => expect(seen.jumps).toEqual([Place]));
    await waitFor(() => expect(cellAt(Place)['data-since-submission']).toBe('true'));
    expect(cellAt(Place).class).toContain('ecr-cell-since-submission');
    expect(cellAt(Place).title).toContain('grid.sinceSubmission.hintSource');
    await waitFor(() => expect(document.querySelector('[data-formula-bar-submitted]')?.textContent).toContain('grid.sinceSubmission.submitted'));
  });
});
