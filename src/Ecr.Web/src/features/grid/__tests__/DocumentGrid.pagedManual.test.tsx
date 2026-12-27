import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { requestCellNavigation, useCellNavigation } from '../cellNavigation';
import { pendingSlice, putPendingEdit, resetPending } from '../pendingStore';
import { publishSelection } from '../selectionStore';
import { DocumentGrid } from '../DocumentGrid';
import { compactSlice } from '../sliceFetch';

/**
 * «Only rows with manual values» of a table longer than one page: the counter, the filter and the ‹ › steps are over the WHOLE table right
 * after opening, although only the first page is loaded, and stay right after a save, a value given back to its source and somebody else's
 * change - without reopening. A table of one page asks nothing.
 */
interface GridProps {
  source?: { __rowKey?: string }[];
  onBeforeeditstart?: (event: CustomEvent) => void;
  onBeforeedit?: (event: { detail: unknown; preventDefault: () => void }) => void;
  onAfteredit?: (event: { detail: unknown }) => void;
}
let props: GridProps = {};

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (next: GridProps) => {
    props = next;
    return <div data-testid="revogrid-stub" data-rows={String(next.source?.length ?? 0)} />;
  },
}));
vi.mock('@/features/grid/autosave', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/grid/autosave')>()),
  scheduleAutosave: (): void => undefined,
}));
const seen = vi.hoisted(() => ({ jumps: [] as number[], revealed: Promise.resolve(true), errors: 0, warnings: [] as string[] }));
vi.mock('@/features/grid/gridPieces', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/grid/gridPieces')>()),
  revealGridCell: (_: unknown, cell: { y: number }): Promise<boolean> => {
    seen.jumps.push(cell.y);
    return seen.revealed;
  },
}));
vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showApiError: (): void => { seen.errors += 1; },
  showWarning: (text: string): void => { seen.warnings.push(text); },
}));

// A busy machine: what is waited for comes, only later.
configure({ asyncUtilTimeout: 8_000 });
vi.setConfig({ testTimeout: 40_000 });

const PageRows = 50;
const Period = 202609;
let total = 2000;
/** Rows with a manual value, in grid order. */
let manual: string[] = [];
let queryFails = false;
let rowsFail = false;
/** Rows the reader may not change (a locked row). */
let locked: string[] = [];
let asked: string[] = [];
let sent: unknown[] = [];
let version = 1;

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const keysFrom = (from: number, count: number): string[] =>
  Array.from({ length: Math.max(0, Math.min(count, total - from)) }, (_, i) => `R${String(from + i + 1)}`);
const positionOf = (rowKey: string): number => Number(rowKey.slice(1)) - 1;

function sliceOf(rowKeys: readonly string[]): TableSliceDto {
  return {
    cellConfirmations: {}, cellPermissions: Object.fromEntries(locked.filter((rowKey) => rowKeys.includes(rowKey)).map((rowKey) => [`${rowKey}:V`, 'RowLocked'])), periodKey: Period, tableInstanceId: 1,
    formulaOverride: {
      canOverride: true, overridableColumns: ['V'], overridableCells: [],
      manualCells: Object.fromEntries(manual.filter((rowKey) => rowKeys.includes(rowKey)).map((rowKey) => [`${rowKey}:V`, { reason: 'a', setBy: 'x', setAt: '2026-09-30T10:00:00Z' }])),
    },
    columns: [{
      id: 1, code: 'V', header: 'Value', dataType: 'Formula', defaultValue: null, displayFormat: null, isReadOnly: false,
      isRequired: false, isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 1, unitId: null, unitSymbol: null,
    }],
    rows: rowKeys.map((rowKey) => ({
      rowKey, ordinal: positionOf(rowKey) + 1, rowKind: 'Item', label: null, rowVersion: `v${String(version)}`,
      cells: { V: rowKey.slice(1) }, isOrphaned: false, style: null, defaults: null,
    })),
  } as unknown as TableSliceDto;
}

function pageOf(from: number | null, rowKeys: readonly string[]): Response {
  const rows = compactSlice(sliceOf(rowKeys));
  return json({ from, page: { ...rows, slice: { ...rows.slice, columns: [] } }, totalRows: total, rowsetToken: 't1', rowsetChanged: false });
}

const token = (): string => `set:${manual.join()}`;

function manualAnswer(url: URL): Response {
  const step = Number(url.searchParams.get('step') ?? '0');
  const rowKey = url.searchParams.get('rowKey');
  const places = manual.map(positionOf);
  const at = rowKey === null ? (step > 0 ? -1 : total) : positionOf(rowKey);
  const next = step > 0 ? places.findIndex((place) => place > at) : places.filter((place) => place < at).length - 1;
  const index = next >= 0 ? next : step > 0 ? 0 : places.length - 1;
  const cell = step === 0 || places.length === 0 ? null : { rowKey: manual[index], columnCode: 'V', position: places[index], index };

  return json({ count: manual.length, token: token(), cell });
}

function answer(input: RequestInfo | URL, init?: RequestInit): Response {
  const url = new URL(String(input), 'http://localhost');
  if (init?.method === 'PATCH') {
    const body = JSON.parse(String(init.body)) as { rows: { rowKey: string; cells: { value: unknown }[] }[] };
    sent.push(...body.rows);
    for (const row of body.rows) {
      manual = manual.filter((rowKey) => rowKey !== row.rowKey);
      if (row.cells[0]?.value !== null) manual = [...manual, row.rowKey].sort((a, b) => positionOf(a) - positionOf(b));
    }
    version += 1;
    return json({ appliedCells: 1, rowVersions: Object.fromEntries(body.rows.map((row) => [row.rowKey, `v${String(version)}`])), validation: [] });
  }
  if (/\/tables\/1(\/|$)/.test(url.pathname)) asked.push(`${url.pathname.replace(/^.*\/tables\/1\/?/, '')}${url.search}`);
  if (url.pathname.endsWith('/compact')) {
    return json({ ...compactSlice(sliceOf(keysFrom(0, PageRows))), totalRows: total, rowsetToken: 't1', paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: PageRows } });
  }
  if (rowsFail && url.pathname.endsWith('/rows')) return json({ title: 'x', status: 500 }, 500);
  if (url.pathname.endsWith('/rows')) return pageOf(Number(url.searchParams.get('from')), keysFrom(Number(url.searchParams.get('from')), Number(url.searchParams.get('count'))));
  if (url.pathname.endsWith('/rows/by-keys')) {
    const { rowKeys } = JSON.parse(String(init?.body)) as { rowKeys: string[] };
    const found = rowKeys.filter((rowKey) => positionOf(rowKey) < total);
    return pageOf(rowKeys.length === 1 && found.length === 1 ? positionOf(found[0] ?? '') : null, found);
  }
  if (url.pathname.endsWith('/manual-cells')) return manualAnswer(url);
  if (url.pathname.endsWith('/query')) {
    if (queryFails) return json({ title: 'x', status: 500 }, 500);
    const body = JSON.parse(String(init?.body)) as { manualOnly?: boolean };
    const rowKeys = body.manualOnly === true ? manual : keysFrom(0, total);
    return json({ viewToken: 'v', matched: rowKeys.length, total: rowKeys.length, rowKeys, groups: [], totals: {}, watermark: null, manualToken: body.manualOnly === true ? token() : null });
  }
  return json([]);
}

beforeEach(() => {
  total = 2000;
  manual = ['R4', 'R1980'];
  queryFails = false;
  rowsFail = false;
  locked = [];
  asked = [];
  sent = [];
  version = 1;
  seen.jumps.length = 0;
  seen.revealed = Promise.resolve(true);
  seen.warnings.length = 0;
  seen.errors = 0;
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL, init?: RequestInit) => Promise.resolve(answer(input, init))));
});

afterEach(() => {
  cleanup();
  publishSelection(1, Period, null);
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

const wait = (ms: number): Promise<void> => act(() => new Promise<void>((resolve) => setTimeout(resolve, ms)));
const shownRows = (): (string | undefined)[] | undefined => props.source?.map((row) => row.__rowKey);
const count = (): string | null | undefined => document.querySelector('[data-manual-count]')?.getAttribute('data-manual-count');
const click = (selector: string): void => { fireEvent.click(document.querySelector(selector) as HTMLElement); };

/** The grid with the request a sheet passes to it (`SheetTables`). */
function Sheet(): React.JSX.Element {
  const navigation = useCellNavigation();
  return <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={Period} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} navigateTo={navigation} />;
}

async function open(): Promise<QueryClient> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <Sheet />
      </QueryClientProvider>
    </MantineProvider>,
    { reactStrictMode: true },
  );
  await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(total)));
  await waitFor(() => expect(props.source?.[0]?.__rowKey).toBe('R1'));

  return client;
}

async function openMenu(): Promise<void> {
  click('[data-grid-view-menu]');
  await waitFor(() => expect(document.querySelector('[data-manual-only-toggle]')).not.toBeNull(), { timeout: 5_000 });
}

async function filterManual(): Promise<void> {
  await openMenu();
  await waitFor(() => expect((document.querySelector('[data-manual-only-toggle]') as HTMLButtonElement).disabled).toBe(false));
  click('[data-manual-only-toggle]');
}

/** Somebody else's change reaches the client: the table is read again. */
async function liveRefresh(client: QueryClient): Promise<void> {
  await act(() => client.invalidateQueries({ queryKey: ['table-slice'] }));
}

const lastRowOf = (url: string): number => {
  const query = new URLSearchParams(url.slice(url.indexOf('?')));
  return Number(query.get('from')) + Number(query.get('count')) - 1;
};

/** The two pages the grid reads ahead by itself may still be asked for after a click. */
const readAhead = (url: string): boolean => Number(/[?&]from=(\d+)/.exec(url)?.[1] ?? 0) >= 50 && lastRowOf(url) <= 149;

describe('a long table: manual values right after opening', () => {
  it('the counter and the filter are over the whole table, one request each, no page in between is read', async () => {
    await open();
    expect(asked.filter((url) => url.startsWith('manual-cells'))).toEqual([]);
    await openMenu();
    await waitFor(() => expect(count()).toBe('2'));

    asked = [];
    click('[data-manual-only-toggle]');
    await waitFor(() => expect(shownRows()).toEqual(['R4', 'R1980']));
    await wait(100);
    expect(asked.filter((url) => url.startsWith('query'))).toHaveLength(1);
    expect(asked.filter((url) => url.startsWith('rows?') && !readAhead(url))).toEqual([]);

    click('[data-manual-only-toggle]');
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe('2000'));
  });

  it('› goes to both cells, also on a page never read, and round; ‹ back', async () => {
    await open();
    await openMenu();
    await waitFor(() => expect(document.querySelector('[data-manual-next]')).not.toBeNull());
    for (const [button, place] of [['next', 3], ['next', 1979], ['next', 3], ['prev', 1979]] as const) {
      const before = seen.jumps.length;
      click(`[data-manual-${button}]`);
      await waitFor(() => expect(seen.jumps.length).toBe(before + 1));
      expect(seen.jumps.at(-1)).toBe(place);
    }
  });

  it('inside the filtered view a step goes to the row of the view', async () => {
    await open();
    await filterManual();
    await waitFor(() => expect(shownRows()).toEqual(['R4', 'R1980']));
    click('[data-manual-prev]');
    await waitFor(() => expect(seen.jumps).toEqual([1]));
  });

  it("somebody else's manual value: the counter and the active filter follow the live refresh", async () => {
    const client = await open();
    await filterManual();
    await waitFor(() => expect(shownRows()).toEqual(['R4', 'R1980']));
    manual = ['R4', 'R700', 'R1980'];
    await liveRefresh(client);
    await waitFor(() => expect(count()).toBe('3'));
    await waitFor(() => expect(shownRows()).toEqual(['R4', 'R700', 'R1980']));
  });

  it('a refresh that leaves the manual values as they were does not run the filter again: one question, for the totals', async () => {
    const client = await open();
    await filterManual();
    await waitFor(() => expect(shownRows()).toEqual(['R4', 'R1980']));
    asked = [];
    await liveRefresh(client);
    await wait(200);
    expect(asked.filter((url) => url.startsWith('query')).length).toBeLessThanOrEqual(1);
    expect(shownRows()).toEqual(['R4', 'R1980']);
  });

  it('a value given back to its formula leaves the counter and the active filter after the save', async () => {
    await open();
    await filterManual();
    await waitFor(() => expect(shownRows()).toEqual(['R4', 'R1980']));
    await act(async () => {
      const detail = { prop: 'V', model: { __rowKey: 'R4' }, val: '' };
      props.onBeforeeditstart?.(new CustomEvent('beforeeditstart', { detail }));
      let prevented = false;
      props.onBeforeedit?.({ detail, preventDefault: () => { prevented = true; } });
      if (!prevented) props.onAfteredit?.({ detail });
      await Promise.resolve();
    });
    fireEvent.keyDown(screen.getByTestId('revogrid-stub'), { key: 's', ctrlKey: true });
    await waitFor(() => expect(sent).toHaveLength(1), { timeout: 5_000 });
    await waitFor(() => expect(shownRows()).toEqual(['R1980']));
    // The toolbar is built anew after an edit, which closes the menu.
    if (document.querySelector('[data-manual-count]') === null) await openMenu();
    await waitFor(() => expect(count()).toBe('1'));
  });

  it('a row with an unsaved value stays in the filtered view until the value is saved', async () => {
    const client = await open();
    await filterManual();
    await waitFor(() => expect(shownRows()).toEqual(['R4', 'R1980']));
    act(() => putPendingEdit(1, Period, { rowKey: 'R4', columnCode: 'V', value: '3', isEmpty: false, baseVersion: 'v1' }));
    manual = ['R1980'];
    await liveRefresh(client);
    await waitFor(() => expect(asked.filter((url) => url.startsWith('manual-cells')).length).toBeGreaterThan(1));
    await wait(300);
    expect(props.source).toHaveLength(2);

    act(() => resetPending());
    await waitFor(() => expect(shownRows()).toEqual(['R1980']));
  });

  it('the last manual value is gone while the filter is on: every row is shown, as in a table of one page, and it is said', async () => {
    const client = await open();
    await filterManual();
    await waitFor(() => expect(shownRows()).toEqual(['R4', 'R1980']));
    manual = [];
    await liveRefresh(client);
    await waitFor(() => expect(seen.warnings.join()).toContain('grid.formulaOverride.noManualLeft'));
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe('2000'));
  });

  it('the server cannot filter: said so, all rows stay and the button is not shown as pressed', async () => {
    queryFails = true;
    await open();
    await filterManual();
    await waitFor(() => expect(seen.errors).toBe(1));
    await waitFor(() => expect(document.querySelector('[data-manual-only-toggle]')?.getAttribute('aria-pressed')).toBe('false'));
    expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe('2000');
  });

  it('a table of one page asks nothing: its cells are all here', async () => {
    total = 40;
    manual = ['R4', 'R30'];
    await open();
    await filterManual();
    expect(count()).toBe('2');
    await waitFor(() => expect(shownRows()).toEqual(['R4', 'R30']));
    click('[data-manual-next]');
    await waitFor(() => expect(seen.jumps).toEqual([0]));
    expect(asked.filter((url) => /^(manual-cells|query)/.test(url))).toEqual([]);
  });
});

describe('a long table: a jump from a remark', () => {
  const jump = (rowKey: string): void => { act(() => requestCellNavigation({ tableDefId: 1, rowKey, columnCode: 'V' })); };

  it('goes to a row whose page was never read', async () => {
    await open();
    jump('R1500');
    await waitFor(() => expect(seen.jumps).toEqual([1499]));
  });

  it('rows that come while the grid is still on its way to the cell do not start the jump again; the next jump there does', async () => {
    let arrive: (there: boolean) => void = () => undefined;
    seen.revealed = new Promise((resolve) => { arrive = resolve; });
    const client = await open();
    jump('R1500');
    await waitFor(() => expect(seen.jumps).toContain(1499));

    total = 1990;
    await liveRefresh(client);
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe('1990'));
    await wait(100);
    expect(seen.jumps).toEqual([1499]);

    await act(async () => { arrive(true); await seen.revealed; });
    jump('R1500');
    await waitFor(() => expect(seen.jumps).toEqual([1499, 1499]));
  });

  it('to a row that is no longer in the table: said so', async () => {
    await open();
    jump('R9999');
    await waitFor(() => expect(seen.warnings.join()).toContain('grid.jumpRowGone'));
    expect(seen.jumps).toEqual([]);
  });

  it('to a row the manual filter hides: said so, «show» takes the filter off and goes there', async () => {
    await open();
    await filterManual();
    await waitFor(() => expect(shownRows()).toEqual(['R4', 'R1980']));
    jump('R1500');
    await waitFor(() => expect(document.querySelector('[data-testid="tq-hidden-row"]')).not.toBeNull());
    click('[data-tq-show-hidden]');
    await waitFor(() => expect(seen.jumps).toEqual([1499]));
  });
});

/** «Restore formula» acts on the whole selection or says before the click what it acts on; never on the loaded part without a word. */
describe('a long table: restoring the formula in a selection that reaches rows not loaded', () => {
  const button = (): HTMLButtonElement | null => document.querySelector('[data-restore-formula]');
  const unsaved = (): string[] => [...pendingSlice(1, Period).values()].map((edit) => `${edit.rowKey}=${String(edit.value)}`).sort();
  const saved = (): string[] =>
    (sent as { rowKey: string; cells: { value: unknown }[] }[]).map((row) => `${row.rowKey}=${String(row.cells[0]?.value)}`).sort();
  /** ⚠ The grid reads two pages ahead by itself (rows 50 to 149): only rows behind them are certain not to be loaded. */
  async function select(fromRow: number, toRow: number): Promise<void> {
    act(() => publishSelection(1, Period, { fromRow, toRow, fromColumn: 0, toColumn: 0 }));
    await waitFor(() => expect(button()).not.toBeNull());
  }

  it('the button names the number of selected rows; the rows are read on the click and every manual value of them goes', async () => {
    manual = ['R4', 'R70', 'R180', 'R1980'];
    await open();
    await select(0, 199);
    expect(button()?.textContent).toContain('grid.formulaOverride.restoreRows (count=200)');
    asked = [];
    fireEvent.click(button() as HTMLElement);
    await waitFor(() => expect(saved()).toEqual(['R180=null', 'R4=null', 'R70=null']));
    expect(asked.filter((url) => /^rows\?from=\d+&/.test(url) && lastRowOf(url) === 199)).toHaveLength(1);
    expect(manual).toEqual(['R1980']);
  });

  it('one click is one step back: Ctrl+Z gives back all 60 manual values, more than the history has steps', async () => {
    manual = keysFrom(0, 60);
    await open();
    await select(0, 199);
    fireEvent.click(button() as HTMLElement);
    await waitFor(() => expect(manual).toEqual([]));
    await waitFor(() => expect(unsaved()).toEqual([]));
    await wait(100);

    sent = [];
    fireEvent.keyDown(screen.getByTestId('revogrid-stub'), { key: 'z', ctrlKey: true });
    await waitFor(() => expect(manual).toEqual(keysFrom(0, 60)));
    expect(saved()).toHaveLength(60);
    expect(seen.warnings).toEqual([]);
  });

  it('a row that cannot be read: nothing is changed, not even in the loaded rows, and it is said', async () => {
    await open();
    await select(0, 199);
    rowsFail = true;
    fireEvent.click(button() as HTMLElement);
    await waitFor(() => expect(seen.warnings.join()).toContain('grid.formulaOverride.restoreRowsNotRead'));
    expect([...unsaved(), ...saved()]).toEqual([]);
  });

  it('more rows than are read at once: the button is off and says how many are allowed', async () => {
    await open();
    await select(0, 599);
    expect(button()?.disabled).toBe(true);
    expect(button()?.title).toContain('grid.formulaOverride.restoreTooManyRows (count=600, max=500)');
  });

  it('no manual value among the rows: it is said', async () => {
    await open();
    await select(160, 169);
    fireEvent.click(button() as HTMLElement);
    await waitFor(() => expect(seen.warnings.join()).toContain('grid.formulaOverride.restoreNothing'));
    expect([...unsaved(), ...saved()]).toEqual([]);
  });

  it('a manual value the person may not change stays, and it is said how many', async () => {
    manual = ['R4', 'R70', 'R120'];
    locked = ['R70'];
    await open();
    await select(0, 199);
    fireEvent.click(button() as HTMLElement);
    await waitFor(() => expect(saved()).toEqual(['R120=null', 'R4=null']));
    expect(seen.warnings.join()).toContain('grid.formulaOverride.restoredPart (done=2, count=3)');
  });

  it('all selected rows are loaded: the number of manual values, nothing is read', async () => {
    manual = ['R4', 'R7', 'R1980'];
    await open();
    await select(0, 9);
    expect(button()?.textContent).toContain('grid.formulaOverride.restoreMany (count=2)');
    asked = [];
    fireEvent.click(button() as HTMLElement);
    await waitFor(() => expect(saved()).toEqual(['R4=null', 'R7=null']));
    expect(asked.filter((url) => url.startsWith('rows') && !readAhead(url))).toEqual([]);
  });
});
