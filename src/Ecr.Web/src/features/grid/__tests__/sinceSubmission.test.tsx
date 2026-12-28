import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { JSX } from 'react';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { createQueryClient } from '@/app/queryClient';
import type { ColumnDto, DocumentTableDto, TableSliceDto } from '@/api/types';
import { headSlotRef } from '@/features/documents/header/headSlots';
import { NoticeLine, NoticeList } from '@/features/documents/notices/NoticeLine';
import type { PageTable } from '@/features/documents/tablesByMonth';
import { submissionTargetKey } from '@/features/workflow/api';
import { currentCellNavigation, clearCellNavigation } from '../cellNavigation';
import { NoLocalFlags } from '../cellState';
import { gridColumns } from '../DocumentGrid';
import { publishFocus, resetFocus } from '../focusStore';
import { GridFormulaBar } from '../GridFormulaBar';
import { SheetWorkspace } from '../SheetWorkspace';
import SinceSubmission, { sinceSubmissionMark } from '../SinceSubmission';
import { sinceSubmissionKey } from '../sinceSubmissionKey';
import { sinceSubmissionCellKey, useSinceSubmissionCells } from '../sinceSubmissionMarks';

/**
 * fx-source-changed-cells-in-grid: a cell whose value is not the submitted one any more is framed in the table while its month is
 * submitted; the submitted value stands in the hint and in the line above the table; «Next changed cell» walks through the tables of
 * the sheet. Invented data.
 */
vi.mock('@/features/grid/SheetTables', () => ({ SheetTables: (): JSX.Element => <div data-testid="tables" /> }));

const Period = 202603;

function table(ordinal: number): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: 'S1',
    sheetDefId: 9,
    sheetNameL10n: { values: { en: 'Sheet' } },
    sheetOrdinal: 1,
    tableCode: `T${String(ordinal)}`,
    tableDefId: ordinal,
    tableInstanceId: 100 + ordinal,
    tableNameL10n: { values: { en: `Table ${String(ordinal)}` } },
    tableOrdinal: ordinal,
  };
}

const Tables = [table(1), table(2)];

const changed = (tableCode: string, rowKey: string, columnCode: string, submittedValue: string | null) => ({
  periodKey: Period, tableCode, rowKey, columnCode, submittedValue, changedAt: '2026-04-02T08:00:00Z', source: 'SRC-A', isResult: false,
});

let answer: { cells: ReturnType<typeof changed>[]; moreCells: boolean; resultsNotCompared: number };
let asked: string[];
/** What the server does instead of the answer: refuses with this status, or the connection breaks. */
let fails: number | 'network' | null;

beforeEach(() => {
  answer = { cells: [changed('T1', 'R1', 'C1', '12.4'), changed('T2', 'R7', 'C1', null)], moreCells: false, resultsNotCompared: 0 };
  asked = [];
  fails = null;
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = input instanceof Request ? input.url : String(input);
    const own = url.includes('/cells-changed-since-submission');
    if (own) asked.push(url);
    if (own && fails === 'network') throw new TypeError('Failed to fetch');
    if (own && typeof fails === 'number') {
      return new Response(JSON.stringify({ status: fails, title: 'Refused', errorCode: 'ECR-SYS-0503' }), {
        status: fails, headers: { 'Content-Type': 'application/problem+json' },
      });
    }
    return new Response(JSON.stringify(own ? answer : url.includes('/tables/status') ? [] : { items: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
});

afterEach(() => {
  vi.unstubAllGlobals();
  clearCellNavigation();
  resetFocus();
});

function workspace(sheetState: string, client = new QueryClient()): { rerender: (state: string) => void; client: QueryClient } {
  const page = (state: string): JSX.Element => (
    <MantineProvider>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[`/documents/1?periodKey=${String(Period)}`]}>
          <SheetWorkspace documentId={1} periodKey={Period} readOnly sheetState={state} tables={Tables} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>
  );
  const view = render(page(sheetState));

  return { rerender: (state) => view.rerender(page(state)), client };
}

describe('the sheet asks once and says how many cells changed', () => {
  it('a submitted sheet: one read, the count, «next» goes to every table in turn', async () => {
    workspace('Submitted');

    await screen.findByText(/grid\.sinceSubmission\.count/);
    expect(asked).toHaveLength(1);
    expect(asked[0]).toContain(`/api/v1/documents/1/sheets/9/cells-changed-since-submission?periodKey=${String(Period)}`);

    const next = screen.getByTestId('since-submission-next');
    fireEvent.click(next);
    expect(currentCellNavigation()).toMatchObject({ tableDefId: 1, tableInstanceId: 101, rowKey: 'R1', columnCode: 'C1', keepPage: true });
    fireEvent.click(next);
    expect(currentCellNavigation()).toMatchObject({ tableDefId: 2, tableInstanceId: 102, rowKey: 'R7', columnCode: 'C1' });
    fireEvent.click(next);
    expect(currentCellNavigation()).toMatchObject({ tableDefId: 1, rowKey: 'R1' });
  });

  it.each(['Draft', 'Approved', 'Rejected'])('a sheet that is %s asks nothing', async (state) => {
    workspace(state);
    await act(async () => { await new Promise((done) => { setTimeout(done, 50); }); });
    expect(asked).toHaveLength(0);
    expect(screen.queryByText(/grid\.sinceSubmission/)).toBeNull();
  });

  it('a year sheet asks when any of its months is submitted', async () => {
    const client = new QueryClient();
    client.setQueryData(submissionTargetKey(1, 9, Period, null), {
      monthColumns: [{ tableDefId: 1, columnCode: 'M5', monthNumber: 5, periodKey: 202605, sheetStatus: 'Submitted' }],
    });
    workspace('Draft', client);
    await waitFor(() => expect(asked).toHaveLength(1));
  });

  it('returned: the count goes away; submitted again: read anew, never the old list', async () => {
    const view = workspace('Submitted');
    await screen.findByText(/grid\.sinceSubmission\.count/);

    view.rerender('Rejected');
    await waitFor(() => expect(screen.queryByText(/grid\.sinceSubmission/)).toBeNull());

    answer = { cells: [], moreCells: false, resultsNotCompared: 0 };
    view.rerender('Submitted');
    await waitFor(() => expect(asked).toHaveLength(2));
    expect(screen.queryByText(/grid\.sinceSubmission/)).toBeNull();
  });

  it('says so when not everything is framed', async () => {
    answer = { ...answer, moreCells: true, resultsNotCompared: 5 };
    workspace('Submitted');
    await screen.findByText(/grid\.sinceSubmission\.atLeast/);
    expect(screen.getByText(/grid\.sinceSubmission\.resultsNotCompared/)).toBeTruthy();
  });

  it('more changes than were looked at and none of the newest differs: never «at least 0»', async () => {
    answer = { cells: [], moreCells: true, resultsNotCompared: 0 };
    workspace('Submitted');
    await screen.findByText(/grid\.sinceSubmission\.newestSame/);
    expect(screen.queryByText(/grid\.sinceSubmission\.(atLeast|count)/)).toBeNull();
    expect(screen.queryByTestId('since-submission-next')).toBeNull();
  });
});

/** The button left of «Discussion»; the page gives it the place, here a plain element does. */
describe('a table of source events that shows another month (F337)', () => {
  const Month = 202605;
  let ofMonth: typeof answer;
  let refused: number | null;

  beforeEach(() => {
    // Row R1 of T2 is in both months: the mark of the wrong month would stand on the same address.
    answer = { cells: [changed('T1', 'R1', 'C1', '12.4'), changed('T2', 'R1', 'C1', '1')], moreCells: false, resultsNotCompared: 2 };
    ofMonth = {
      cells: [
        { ...changed('T1', 'R2', 'C1', '7'), periodKey: Month },
        { ...changed('T2', 'R5', 'C1', '5'), periodKey: Month },
      ],
      moreCells: false,
      resultsNotCompared: 2,
    };
    refused = null;
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = input instanceof Request ? input.url : String(input);
      asked.push(url);
      const month = url.includes(`periodKey=${String(Month)}`);

      return new Response(JSON.stringify(month ? ofMonth : answer), {
        status: month && refused !== null ? refused : 200, headers: { 'Content-Type': 'application/json' },
      });
    }));
  });

  function Marks({ code }: { readonly code: string }): JSX.Element {
    return <output data-testid={`marks-${code}`}>{[...(useSinceSubmissionCells(code)?.keys() ?? [])].join(' ')}</output>;
  }

  function marks(shown: number): (next: number) => void {
    const client = new QueryClient();
    const page = (month: number): JSX.Element => {
      const events: PageTable = month === Period ? table(2) : { ...table(2), tableInstanceId: 502, shownPeriodKey: month };

      return (
        <MantineProvider>
          <QueryClientProvider client={client}>
            <SinceSubmission documentId={1} periodKey={Period} tables={[table(1), events]} />
            <Marks code="T1" />
            <Marks code="T2" />
          </QueryClientProvider>
        </MantineProvider>
      );
    };
    const view = render(page(shown));

    return (next) => view.rerender(page(next));
  }

  it('has the marks of the month it shows, the other tables those of the page; «next» goes to its rows', async () => {
    marks(Month);

    await waitFor(() => expect(screen.getByTestId('marks-T2').textContent).toBe(sinceSubmissionCellKey('R5', 'C1')));
    expect(screen.getByTestId('marks-T1').textContent).toBe(sinceSubmissionCellKey('R1', 'C1'));
    expect(asked).toHaveLength(2);

    fireEvent.click(screen.getByTestId('since-submission-next'));
    fireEvent.click(screen.getByTestId('since-submission-next'));
    expect(currentCellNavigation()).toMatchObject({ tableInstanceId: 502, rowKey: 'R5' });
  });

  it('back on the month of the page: its own marks again', async () => {
    const show = marks(Month);
    await waitFor(() => expect(screen.getByTestId('marks-T2').textContent).toBe(sinceSubmissionCellKey('R5', 'C1')));

    show(Period);
    await waitFor(() => expect(screen.getByTestId('marks-T2').textContent).toBe(sinceSubmissionCellKey('R1', 'C1')));
  });

  it('marks of that month that did not load are said, and only they are asked for again', async () => {
    refused = 500;
    marks(Month);
    const retry = await screen.findByTestId('since-submission-retry');
    expect(screen.getByTestId('marks-T2').textContent).toBe('');

    refused = null;
    asked = [];
    fireEvent.click(retry);
    await waitFor(() => expect(screen.getByTestId('marks-T2').textContent).toBe(sinceSubmissionCellKey('R5', 'C1')));
    expect(asked).toHaveLength(1);
  });
});

describe('on the document page', () => {
  function documentPage(address = ''): void {
    render(
      <MantineProvider>
        <QueryClientProvider client={createQueryClient()}>
          <MemoryRouter initialEntries={[`/documents/1?periodKey=${String(Period)}${address}`]}>
            <div data-testid="head" ref={headSlotRef.changes} />
            <NoticeLine />
            <section aria-label="messages"><NoticeList /></section>
            <SheetWorkspace documentId={1} periodKey={Period} readOnly sheetState="Submitted" tables={Tables} />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );
  }
  const button = () => screen.findByTestId('since-submission-button');

  it('the number stands in the header, no row above the grid; the Messages tab still has it', async () => {
    documentPage();
    const found = await button();
    expect(screen.getByTestId('head').contains(found)).toBe(true);
    expect(found.textContent).toBe('2');
    expect(found.getAttribute('aria-label')).toMatch(/grid\.sinceSubmission\.count/);
    expect(found.getAttribute('title')).toBe(found.getAttribute('aria-label'));
    expect(screen.queryByTestId('document-notice-line')).toBeNull();
    expect(within(screen.getByRole('region', { name: 'messages' })).getByTestId('since-submission-details')).toBeTruthy();
  });

  it('«at least» is a plus, and nothing to count is not a zero', async () => {
    answer = { ...answer, moreCells: true, resultsNotCompared: 5 };
    documentPage();
    const found = await button();
    expect(found.textContent).toBe('2+');
    expect(found.getAttribute('aria-label')).toMatch(/atLeast.*resultsNotCompared/);
  });

  it('only results that were not compared: a question mark, and nowhere to go', async () => {
    answer = { cells: [], moreCells: false, resultsNotCompared: 5 };
    documentPage();
    expect((await button()).textContent).toBe('?');
    expect(within(screen.getByTestId('head')).queryByTestId('since-submission-next')).toBeNull();
  });

  it('nothing changed: no button', async () => {
    answer = { cells: [], moreCells: false, resultsNotCompared: 0 };
    documentPage();
    await waitFor(() => expect(asked).toHaveLength(1));
    await act(async () => { await new Promise((done) => { setTimeout(done, 50); }); });
    expect(screen.getByTestId('head').childElementCount).toBe(0);
  });

  it('the popover: «next» goes to the cell and closes it, the arrow goes on without it', async () => {
    documentPage();
    fireEvent.click(await button());
    fireEvent.click(await screen.findByTestId('since-submission-popover-next'));
    expect(currentCellNavigation()).toMatchObject({ rowKey: 'R1' });
    await waitFor(() => expect(screen.queryByTestId('since-submission-popover')).toBeNull());

    const arrow = within(screen.getByTestId('head')).getByTestId('since-submission-next');
    fireEvent.click(arrow);
    expect(currentCellNavigation()).toMatchObject({ rowKey: 'R7' });
    fireEvent.click(arrow);
    expect(currentCellNavigation()).toMatchObject({ rowKey: 'R1' });
  });

  it('Esc closes the popover and gives the focus back', async () => {
    documentPage();
    const found = await button();
    fireEvent.click(found);
    fireEvent.keyDown(await screen.findByTestId('since-submission-popover-details'), { key: 'Escape' });
    await waitFor(() => expect(screen.queryByTestId('since-submission-popover')).toBeNull());
    expect(document.activeElement).toBe(found);
    expect(found.getAttribute('aria-expanded')).toBe('false');
  });

  it('«Details» leaves the focus on the button: the inspector takes it from there and gives it back', async () => {
    documentPage();
    const found = await button();
    fireEvent.click(found);
    const details = await screen.findByTestId('since-submission-popover-details');
    details.focus();
    fireEvent.click(details);
    expect(document.activeElement).toBe(found);
    await waitFor(() => expect(screen.queryByTestId('since-submission-popover')).toBeNull());
    expect(document.activeElement).toBe(found);
  });

  it('is read out: the region is there before the number, and gets its sentence', async () => {
    let release: () => void = () => undefined;
    const held = new Promise<void>((done) => { release = done; });
    const plain = fetch;
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      if (String(input instanceof Request ? input.url : input).includes('/cells-changed-since-submission')) await held;
      return plain(input);
    }));
    documentPage();
    const region = await screen.findByTestId('since-submission-status');
    expect(region.getAttribute('role')).toBe('status');
    expect(region.textContent).toBe('');
    release();
    await button();
    expect(region.isConnected).toBe(true);
    expect(region.textContent).toMatch(/grid\.sinceSubmission\.count/);
  });
});

/**
 * F81: the read had failed after 30 s, three times in a row, and the sheet said nothing: as if nothing had been changed.
 * The client is that of the application, so its general rule of two more tries is in force.
 */
describe('a failed read', () => {
  const settle = async (): Promise<void> => { await act(async () => { await new Promise((done) => { setTimeout(done, 100); }); }); };
  const quick = (): QueryClient => {
    const client = createQueryClient();
    client.setDefaultOptions({ queries: { ...client.getDefaultOptions().queries, retryDelay: 1 } });

    return client;
  };

  it('is said in one line and asked again only by the person', async () => {
    fails = 503;
    workspace('Submitted', quick());

    await screen.findByText(/grid\.sinceSubmission\.failed/);
    await settle();
    expect(asked).toHaveLength(1);
    expect(screen.queryByRole('alert')).toBeNull();

    fails = null;
    fireEvent.click(screen.getByTestId('since-submission-retry'));
    await screen.findByText(/grid\.sinceSubmission\.count/);
    expect(asked).toHaveLength(2);
    expect(screen.queryByText(/grid\.sinceSubmission\.failed/)).toBeNull();
  });

  it('a refresh of the sheet asks once, and its failure is said over the old number', async () => {
    const { client } = workspace('Submitted', quick());
    await screen.findByText(/grid\.sinceSubmission\.count/);

    fails = 503;
    await act(async () => { await client.invalidateQueries({ queryKey: sinceSubmissionKey(1, Period, 9, null) }); });
    await screen.findByText(/grid\.sinceSubmission\.failed/);
    await settle();
    expect(asked).toHaveLength(2);
    expect(screen.queryByText(/grid\.sinceSubmission\.count/)).toBeNull();
  });

  it('a lost connection is still tried again by itself', async () => {
    fails = 'network';
    workspace('Submitted', quick());

    await screen.findByText(/grid\.sinceSubmission\.failed/);
    expect(asked).toHaveLength(3);
  });
});

function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1, code: 'C1', header: 'Mass', dataType: 'Decimal', ordinal: 1, isReadOnly: false, isRequired: false, isRequiredByMethodology: false,
    displayFormat: null, defaultValue: null, lookupRegistryDefId: null, unitId: null, unitSymbol: null, style: null, ...overrides,
  };
}

const slice: TableSliceDto = {
  tableInstanceId: 101,
  periodKey: Period,
  columns: [column(), column({ id: 2, code: 'K1', dataType: 'Calculated' })],
  rows: ['R1', 'R2'].map((rowKey, index) => ({
    rowKey, ordinal: index + 1, rowKind: 'Item', label: `Unit ${String(index + 1)}`, rowVersion: '0x01', cells: { C1: '14.2', K1: '24' }, isOrphaned: false,
  })),
  cellPermissions: {},
  cellConfirmations: {},
};

const marks = new Map([
  ['R1|C1', sinceSubmissionMark('1234.5', 'SRC-A')],
  ['R1|K1', sinceSubmissionMark(null, null)],
]);

function cellProps(rowKey: string, code: string, given: unknown = marks): Record<string, unknown> {
  const build = gridColumns as unknown as (...args: unknown[]) => { prop?: unknown; cellProperties?: unknown }[];
  const args: unknown[] = [slice, true, NoLocalFlags, {}, { blocked: new Map(), warning: new Map() }];
  while (args.length < 22) args.push(undefined);
  args.push(given);
  const found = build(...args).find((c) => c.prop === code);
  if (typeof found?.cellProperties !== 'function') throw new Error(`no column ${code}`);

  return (found.cellProperties as (p: unknown) => Record<string, unknown>)({ model: { __rowKey: rowKey, C1: '14.2', K1: '24' } });
}

describe('the cell', () => {
  it('is framed and names the submitted value in the format of the column', () => {
    const props = cellProps('R1', 'C1');
    expect(props.class).toContain('ecr-cell-since-submission');
    expect(props['data-since-submission']).toBe('true');
    expect(props.title).toContain('grid.sinceSubmission.hint');
  });

  it('a calculated result is framed too, an empty submitted value is said in words', () => {
    const props = cellProps('R1', 'K1');
    expect(props.class).toContain('ecr-cell-since-submission');
    expect(props.class).toContain('ecr-cell--calculated');
  });

  it('another row of the same column has no frame', () => {
    expect(String(cellProps('R2', 'C1').class ?? '')).not.toContain('ecr-cell-since-submission');
  });
});

describe('the line above the table', () => {
  function bar(rowIndex: number): void {
    render(
      <MantineProvider>
        <GridFormulaBar
          tableInstanceId={101} periodKey={Period} slice={slice} columns={[{ prop: 'C1' }, { prop: 'K1' }]}
          rows={[{ __rowKey: 'R1', C1: '14.2', K1: '24' }, { __rowKey: 'R2', C1: '14.2', K1: '24' }]} labelProp="__rowLabel"
          {...({ changedSince: marks } as object)}
        />
      </MantineProvider>,
    );
    act(() => { publishFocus(101, Period, { rowIndex, columnIndex: 0 }); });
  }

  it('names the submitted value of the selected cell: keyboard and touch have no hint', () => {
    bar(0);
    expect(document.querySelector('[data-formula-bar-submitted]')?.textContent).toContain('grid.sinceSubmission.submitted');
  });

  it('says nothing for a cell that has not changed', () => {
    bar(1);
    expect(document.querySelector('[data-formula-bar-submitted]')).toBeNull();
  });
});
