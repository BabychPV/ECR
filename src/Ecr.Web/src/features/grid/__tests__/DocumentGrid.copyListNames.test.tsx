import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, RegistryEntryDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { pendingSlice, resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
// Loaded by the grid when it mounts; here they must be ready at the first key.
import '../pastePlan';
import '../paging/copyUnread';

/**
 * A tester's finding: a copy of a list column gave the internal number of the entry, the screen shows its name. Two invented tables: a flat one
 * (equipment) and one with row names, a registry of levels and permits of several types. Copied is what is shown; a paste finds the entry again,
 * and where a name does not say which one, nothing is pasted and the person is told.
 */
vi.mock('@revolist/react-datagrid', () => ({ RevoGrid: () => <div data-testid="revogrid-stub" /> }));

const Period = 202609;

const column = (code: string, ordinal: number, dataType: ColumnDto['dataType'], over: Partial<ColumnDto> = {}): ColumnDto => ({
  code, dataType, defaultValue: null, displayFormat: null, header: `Head ${code}`, id: ordinal + 1, isReadOnly: false, isRequired: false,
  isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal, unitId: null, unitSymbol: null, ...over,
});

const entry = (id: number, code: string, display: string, over: Partial<RegistryEntryDto> = {}): RegistryEntryDto => ({
  id, code, display, parentEntryId: null, validFrom: null, validTo: null, ...over,
});

const slice = (columns: ColumnDto[], rows: Record<string, unknown>[], labels: (string | null)[] = []): TableSliceDto => ({
  cellConfirmations: {}, cellPermissions: {}, periodKey: Period, tableInstanceId: 1, columns,
  rows: rows.map((cells, i) => ({ cells, isOrphaned: false, label: labels[i] ?? null, ordinal: i, rowKey: `r${String(i + 1)}`, rowKind: 'Item' as const, rowVersion: `v${String(i)}` })),
});

interface World {
  readonly slice: TableSliceDto;
  readonly registries: Record<string, { id: number; entries: RegistryEntryDto[] | 'never'; closed?: Record<number, { code: string; name: string; validTo: string }> }>;
}

/** Equipment: a flat table, two columns over one registry and one over another. */
const equipment = (): World => ({
  slice: slice(
    [column('NOTE', 0, 'String'), column('KIND', 1, 'Lookup', { lookupRegistryDefId: 42 }), column('SPARE', 2, 'Lookup', { lookupRegistryDefId: 42 }), column('PLACE', 3, 'Lookup', { lookupRegistryDefId: 43 })],
    [
      { NOTE: 'first', KIND: 701, SPARE: null, PLACE: 901 },
      { NOTE: 'second', KIND: 703, SPARE: null, PLACE: 902 },
      { NOTE: 'third', KIND: 702, SPARE: null, PLACE: null },
    ],
  ),
  registries: {
    KINDS: { id: 42, entries: [entry(701, 'P-1', 'Pump, small'), entry(702, 'F-1', 'Fan'), entry(703, 'F-2', 'Fan'), entry(704, '701', 'Valve')] },
    // «Fan» is one entry here, and «P-1» is the name of a place.
    PLACES: { id: 43, entries: [entry(901, 'N', 'North yard'), entry(902, 'S', 'South yard'), entry(903, 'FN', 'Fan')] },
  },
});

/** Permits: rows with names, a column that takes one level of its registry, and permits whose number repeats in another type. */
const permits = (): World => ({
  slice: slice(
    [column('SITE', 0, 'Lookup', { lookupRegistryDefId: 7, lookupFilter: 'level=site' } as Partial<ColumnDto>), column('PERMIT', 1, 'Lookup', { lookupRegistryDefId: 8 }), column('Q', 2, 'Decimal')],
    [
      { SITE: 12, PERMIT: 31, Q: '5.0000' },
      { SITE: 13, PERMIT: 39, Q: '7.5000' },
      { SITE: null, PERMIT: null, Q: null },
    ],
    ['Boiler house', 'Workshop', 'Store'],
  ),
  registries: {
    AREAS: {
      id: 7,
      entries: [entry(11, 'A1', 'West', { levelCode: 'area' }), entry(12, 'S1', 'West', { levelCode: 'site' }), entry(13, 'S2', 'East', { levelCode: 'site' })],
    },
    PRMG_X: {
      id: 8,
      entries: [entry(31, '0014', '0014', { typeCode: 'AIR', typeName: 'Air' }), entry(32, '0014', '0014', { typeCode: 'WTR', typeName: 'Water' })],
      closed: { 39: { code: '0009', name: '0009', validTo: '2026-01-31' } },
    },
  },
});

const patched: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] = [];

function serve(world: World): void {
  patched.length = 0;
  const json = (body: unknown, status = 200): Response => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
    if (init?.method === 'PATCH') {
      patched.push(...(JSON.parse(String(init.body)) as { rows: typeof patched }).rows);

      return Promise.resolve(json({ appliedCells: 1, rowVersions: {}, validation: [] }));
    }
    const path = String(input).split('?')[0] ?? '';
    if (path.endsWith('/api/v1/registries')) {
      return Promise.resolve(json(Object.entries(world.registries).map(([code, { id }]) => ({ id, code, nameL10n: { values: {} }, isTemporal: false }))));
    }
    const asked = /\/registries\/([^/]+)\/entries(\/names)?$/.exec(path);
    if (asked !== null) {
      const registry = world.registries[asked[1] ?? ''];
      if (asked[2] === undefined) return registry?.entries === 'never' ? new Promise<Response>(() => undefined) : Promise.resolve(json(registry?.entries ?? []));
      const ids = new URL(String(input), 'http://localhost').searchParams.getAll('ids').map(Number);

      // Only the entries there are: one that is gone is not in the answer.
      return Promise.resolve(json(ids.flatMap((id) => {
        const closed = registry?.closed?.[id];

        return closed === undefined ? [] : [{ id, code: closed.code, displayL10n: { values: { en: closed.name } }, validFrom: null, validTo: closed.validTo }];
      })));
    }

    return Promise.resolve(json(world.slice));
  }));
}

async function open(world: World): Promise<HTMLElement> {
  serve(world);
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={Period} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  const stub = await screen.findByTestId('revogrid-stub');
  // The names of the lists and of the closed entries are here.
  await waitFor(() => expect(vi.mocked(fetch).mock.calls.some(([url]) => String(url).includes('/entries'))).toBe(true));
  await new Promise((resolve) => setTimeout(resolve, 60));

  return stub;
}

/** Selects the cells of the grid: `x` columns (a column of row names is the first), `y` rows. */
function select(stub: HTMLElement, x: number, y: number, x1 = x, y1 = y): void {
  stub.dispatchEvent(new CustomEvent('focuscell', { bubbles: true, composed: true, detail: { rowType: 'rgRow', colType: 'rgCol', focus: { x, y }, end: { x: x1, y: y1 }, range: { x, y, x1, y1 } } }));
  if (x !== x1 || y !== y1) stub.dispatchEvent(new CustomEvent('setrange', { bubbles: true, composed: true, detail: { type: 'rgRow', x, y, x1, y1 } }));
}

/** The clipboard as the browser has it: everything one copy puts there, by type. */
type Board = Map<string, string>;

function copy(stub: HTMLElement): Board {
  const board: Board = new Map();
  fireEvent.copy(stub, { clipboardData: { getData: () => '', setData: (type: string, value: string) => board.set(type, value) } });

  return board;
}

/** The same text out of another program: nothing but the text. */
const outside = (text: string): Board => new Map([['text/plain', text]]);

function paste(stub: HTMLElement, board: Board): void {
  fireEvent.paste(stub, { clipboardData: { getData: (type: string) => board.get(type) ?? '', setData: vi.fn() } });
}

const sent = (): unknown[] => patched.flatMap((row) => row.cells.map((cell) => [row.rowKey, cell.columnCode, cell.value]));

/** The dialog of the refusal, with nothing written anywhere. */
async function refusal(): Promise<string> {
  const dialog = await screen.findByRole('dialog');
  expect(patched).toEqual([]);
  expect(pendingSlice(1, Period).size).toBe(0);

  return dialog.textContent ?? '';
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('a copy of a list column is the text on the screen', () => {
  it('one cell, a block and the whole table of the flat one', async () => {
    const stub = await open(equipment());
    select(stub, 1, 0);
    expect(copy(stub).get('text/plain')).toBe('Pump, small\n');
    select(stub, 1, 0, 3, 2);
    expect(copy(stub).get('text/plain')).toBe('Pump, small\t\tNorth yard\nFan\t\tSouth yard\nFan\t\t\n');
  });

  it('a table with row names: the level, the type of a permit and a closed permit as shown; the number stays a number', async () => {
    const stub = await open(permits());
    select(stub, 1, 0, 3, 1);
    expect(copy(stub).get('text/plain')).toBe('West\t0014 — Air\t5\nEast\t⟦grid.lookupClosedEntry (name=0009)⟧\t7.5\n');
  });
});

describe('the grid library', () => {
  /** What RevoGrid sends before it writes its own text over ours: its listener on the page does not look whether the copy is done. */
  const library = (stub: HTMLElement, original: Event): boolean => stub.dispatchEvent(new CustomEvent('beforecopy', { bubbles: true, cancelable: true, detail: { event: original } }));
  const event = (type: string, target: HTMLElement, board: Board): Event => {
    const original = new Event(type, { cancelable: true });
    Object.assign(original, { clipboardData: { setData: (kind: string, value: string) => board.set(kind, value) } });
    Object.defineProperty(original, 'target', { value: target });

    return original;
  };

  it('never puts its raw values on the clipboard; a cut gives the names as a copy does', async () => {
    const stub = await open(equipment());
    select(stub, 1, 0);
    const board: Board = new Map();
    expect(library(stub, event('cut', stub, board))).toBe(false);
    expect(board.get('text/plain')).toBe('Pump, small\n');

    const done = event('copy', stub, new Map());
    done.preventDefault();
    expect(library(stub, done), 'our copy is made already').toBe(false);
  });

  it('text chosen in a field is copied by the browser, not replaced by the table', async () => {
    const stub = await open(equipment());
    select(stub, 1, 0);
    const field = stub.appendChild(document.createElement('input'));
    const board = copy(field);
    expect(board.size).toBe(0);
    expect(library(stub, event('copy', field, board))).toBe(false);
    expect(board.size).toBe(0);
  });
});

describe('a copied list cell is pasted back', () => {
  it('into another column of the same list: the very entry, also when two have the same name', async () => {
    const stub = await open(equipment());
    select(stub, 1, 0, 1, 2);
    const board = copy(stub);
    select(stub, 2, 0);
    paste(stub, board);
    await waitFor(() => expect(sent()).toHaveLength(3));
    expect(sent()).toEqual([['r1', 'SPARE', 701], ['r2', 'SPARE', 703], ['r3', 'SPARE', 702]]);
  });

  it('into a column of another list: by the name, never by the number of the first list', async () => {
    const stub = await open(equipment());
    select(stub, 1, 1);
    const board = copy(stub);
    select(stub, 3, 2);
    paste(stub, board);
    await waitFor(() => expect(sent()).toEqual([['r3', 'PLACE', 903]]));
  });

  it('a permit and a closed permit in the table with row names', async () => {
    const stub = await open(permits());
    select(stub, 1, 0, 2, 0);
    const first = copy(stub);
    select(stub, 1, 2);
    paste(stub, first);
    await waitFor(() => expect(sent()).toEqual([['r3', 'SITE', 12], ['r3', 'PERMIT', 31]]));

    select(stub, 2, 1);
    const closed = copy(stub);
    patched.length = 0;
    select(stub, 2, 2);
    paste(stub, closed);
    await waitFor(() => expect(sent()).toEqual([['r3', 'PERMIT', 39]]));
  });
});

describe('a text from another program', () => {
  it('finds the entry by its name, its code and the shown text of a permit', async () => {
    const stub = await open(equipment());
    select(stub, 1, 0);
    paste(stub, outside('Valve\nF-2\n'));
    await waitFor(() => expect(sent()).toEqual([['r1', 'KIND', 704], ['r2', 'KIND', 703]]));
  });

  it('a name on two levels is the one of the level the column takes; the shown text of a permit names its type', async () => {
    const stub = await open(permits());
    select(stub, 1, 1);
    paste(stub, outside('West\t0014 — Water\n'));
    await waitFor(() => expect(sent()).toEqual([['r2', 'SITE', 12], ['r2', 'PERMIT', 32]]));
  });

  it('a name of two entries: nothing is pasted, the refusal says why', async () => {
    const stub = await open(equipment());
    select(stub, 1, 0);
    paste(stub, outside('Pump, small\nFan\n'));
    const said = await refusal();
    expect(said).toContain('grid.pasteEntryAmbiguous');
    expect(said).toContain('grid.rejectedEntryHint');
  });

  it('a number that two types of permits have: refused as well', async () => {
    const stub = await open(permits());
    select(stub, 2, 2);
    paste(stub, outside('0014\n'));
    expect(await refusal()).toContain('grid.pasteEntryAmbiguous');
  });

  it('a number is a code or a name, never the internal number of an entry', async () => {
    const stub = await open(equipment());
    select(stub, 1, 1);
    // «701» is the code of the valve; the internal number 701 belongs to the pump.
    paste(stub, outside('701\n'));
    await waitFor(() => expect(sent()).toEqual([['r2', 'KIND', 704]]));
    cancelAutosave();
    resetPending();
    patched.length = 0;
    select(stub, 1, 2);
    paste(stub, outside('703\n'));
    expect(await refusal()).toContain('grid.pasteEntryUnknown');
  });

  it('the list has not come yet: nothing is copied as «…» and nothing is guessed', async () => {
    const world = equipment();
    const stub = await open({ ...world, registries: { ...world.registries, KINDS: { id: 42, entries: 'never' } } });
    select(stub, 1, 0);
    expect(copy(stub).get('text/plain') ?? null).toBeNull();
    paste(stub, outside('701\n'));
    expect(await refusal()).toContain('grid.pasteListNotLoaded');
  });
});
