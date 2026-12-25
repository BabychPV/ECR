import type { JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { slicePartOf } from '@/api/queryKeys';
import { cancelAutosave } from '../autosave';
import { pendingSlices, resetPending } from '../pendingStore';
import { DocumentGrid, forgetAsOfRequired } from '../DocumentGrid';
import { copyPiece } from '../gridPieces';
import { compactSlice } from '../sliceFetch';

/**
 * A copy over rows that are not read yet (server paging) is no worse than in a table that is loaded whole: the rows are read first, in the
 * portions the server allows, and the whole block goes to the clipboard. The browser lets a page write only within the keypress, so the write is
 * started at once and waits for the text. Escape, closing the table and another copy stop the reading; the rows read for it are not kept.
 */
interface GridProps { readonly source?: readonly unknown[] }
const said = vi.hoisted(() => ({ warning: vi.fn(), done: vi.fn() }));
vi.mock('@/shared/ui/notify', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/shared/ui/notify')>()), showWarning: said.warning, showDone: said.done }));
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: GridProps) => <div data-testid="revogrid-stub" tabIndex={-1} data-rows={String(props.source?.length ?? 0)} />,
}));

const [Total, PageRows, MaxRows] = [900, 50, 200];
const sliceOf = (from: number, count: number): TableSliceDto =>
  ({
    cellConfirmations: {}, cellPermissions: {}, periodKey: 202609, tableInstanceId: 1,
    columns: ['V', 'W'].map((code, i) => ({
      id: i + 1, code, header: code, dataType: 'Decimal', defaultValue: null, displayFormat: null, isReadOnly: false, isRequired: false,
      isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: i, unitId: null, unitSymbol: null,
    })),
    rows: Array.from({ length: count }, (_, i) => ({
      rowKey: `R${String(from + i + 1)}`, ordinal: from + i + 1, rowKind: 'Dynamic', label: null, rowVersion: 'AA==',
      cells: { V: `${String(from + i + 1)}.0000`, W: '7.5000' }, isOrphaned: false, style: null, defaults: null,
    })),
  }) as unknown as TableSliceDto;
/** The rows `[from, to]` (positions) as Excel takes them. */
const block = (from: number, to: number): string => Array.from({ length: to - from + 1 }, (_, i) => `${String(from + i + 1)}\t7.5\n`).join('');

const json = (body: unknown, status = 200): Response => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
interface Server { readonly asked: string[]; readonly signals: AbortSignal[]; readonly client: QueryClient; readonly show: (readOnly: boolean) => void; hold: boolean; failing: boolean; readonly arrive: () => void }

async function open(readOnly = false): Promise<Server> {
  let arrive = (): void => undefined;
  const arrived = new Promise<void>((resolve) => { arrive = resolve; });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const server: Server = { asked: [], signals: [], client, show: (value) => shown.rerender(table(value)), hold: false, failing: false, arrive: () => arrive() };
  const rowset = { totalRows: Total, rowsetToken: 't1' };
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    server.asked.push(url);
    if (url.includes('/tables/1/compact?rows=')) {
      return json({ ...compactSlice(sliceOf(0, PageRows)), ...rowset, paging: { cellBudget: 0, minRows: 0, maxRows: MaxRows, pageRows: PageRows } });
    }
    const page = /\/tables\/1\/rows\?from=(\d+)&count=(\d+)&rowset=t1$/.exec(url);
    if (page !== null) {
      if (init?.signal != null) server.signals.push(init.signal);
      if (server.hold) await arrived;
      if (server.failing) return json({ title: 'x', status: 500 }, 500);
      const from = Number(page[1]);
      const rows = compactSlice(sliceOf(from, Math.max(0, Math.min(Number(page[2]), MaxRows, Total - from))));

      return json({ from, page: { ...rows, slice: { ...rows.slice, columns: [] } }, ...rowset, rowsetChanged: false });
    }
    if (url.endsWith('/tables/1/totals')) {
      await arrived;

      return json({ columns: { V: { sum: '405450', count: Total } }, watermark: 'AAAAAAAAAAk=', ...rowset });
    }

    return json([]);
  }));
  const table = (closed: boolean): JSX.Element => (
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={202609} periodEnd="2026-09-30" readOnly={closed} allowsDynamicRows maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>
  );
  const shown = render(table(readOnly));
  await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset['rows']).toBe(String(Total)));
  await act(() => new Promise((resolve) => setTimeout(resolve, 150)));
  // The part that copies comes with the table; on a busy computer later than the pause above.
  await waitFor(() => expect(copyPiece.now()).toBeTruthy(), { timeout: 20_000 });

  return server;
}

const node = (): HTMLElement => screen.getByTestId('revogrid-stub');
const select = (from: number, to: number, rowType = 'rgRow'): void => {
  node().dispatchEvent(new CustomEvent('focuscell', { bubbles: true, detail: { rowType, colType: 'rgCol', focus: { x: 0, y: from }, end: { x: 0, y: from } } }));
  if (rowType === 'rgRow') node().dispatchEvent(new CustomEvent('setrange', { bubbles: true, detail: { type: 'rgRow', x: 0, x1: 1, y: from, y1: to } }));
};
const setData = vi.fn();
const copy = (): boolean => fireEvent.copy(node(), { clipboardData: { setData } });
const loading = (): string | null => document.querySelector('[data-copy-loading]')?.textContent ?? null;
const pages = (client: QueryClient): number => client.getQueryCache().getAll().filter((query) => slicePartOf(query.queryKey) === 'page').length;

const textOf = (blob: Blob): Promise<string> =>
  new Promise((resolve) => { const reader = new FileReader(); reader.onload = () => resolve(String(reader.result)); reader.readAsText(blob); });
/** The clipboard of the browser: `write` is called in the keypress and takes the text when it is there. */
const written: string[] = [];
const write = vi.fn(async (items: readonly { readonly parts: Record<string, Promise<Blob>> }[]) => {
  const blob = await items[0]?.parts['text/plain'];
  if (blob !== undefined) written.push(await textOf(blob));
});
function giveClipboard(clipboard: Record<string, unknown> | undefined): void {
  Object.defineProperty(navigator, 'clipboard', { configurable: true, value: clipboard });
  if (clipboard?.['write'] !== undefined) vi.stubGlobal('ClipboardItem', class { constructor(readonly parts: Record<string, Promise<Blob>>) {} });
}

beforeEach(() => {
  written.length = 0;
  for (const mock of [write, setData, said.warning, said.done]) mock.mockClear();
  giveClipboard({ write });
});
afterEach(() => {
  cleanup();
  forgetAsOfRequired();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  Reflect.deleteProperty(navigator, 'clipboard');
  Reflect.deleteProperty(document, 'execCommand');
});

describe('a copy over rows that are not read yet', () => {
  it('reads them and gives the whole block; the write starts within the keypress; nothing read for it is kept', async () => {
    const server = await open();
    const [before, kept] = [server.asked.length, pages(server.client)];
    select(48, 699);
    expect(copy(), 'the old way is stopped').toBe(false);
    expect(write).toHaveBeenCalledTimes(1);
    expect(setData).not.toHaveBeenCalled();
    await waitFor(() => expect(loading()).toContain('grid.copyLoading'));

    await waitFor(() => expect(written).toEqual([block(48, 699)]));
    await waitFor(() => expect(loading()).toBeNull());
    expect(said.warning).not.toHaveBeenCalled();
    expect(said.done.mock.calls).toEqual([['⟦grid.copyDone (count=652)⟧']]);
    const counts = server.asked.slice(before).map((url) => Number(/rows\?from=\d+&count=(\d+)/.exec(url)?.[1] ?? 0));
    expect(Math.max(...counts), 'the server gives at most this many rows at once').toBeLessThanOrEqual(MaxRows);
    expect(server.asked.filter((url) => /\/tables\/1(\/compact)?$/.test(url))).toEqual([]);
    expect(pages(server.client)).toBe(kept);
  });

  it('nothing chosen: nothing is read and nothing is copied', async () => {
    const server = await open();
    const before = server.asked.length;
    copy();
    await act(() => new Promise((resolve) => setTimeout(resolve, 50)));
    expect(setData).not.toHaveBeenCalled();
    expect(write).not.toHaveBeenCalled();
    expect(server.asked.length).toBe(before);
  });

  it('rows that are here are copied at once, as before', async () => {
    await open();
    select(0, 1);
    copy();
    expect(setData).toHaveBeenCalledWith('text/plain', block(0, 1));
    expect(write).not.toHaveBeenCalled();
  });

  it('on a read-only table as well', async () => {
    await open(true);
    select(600, 601);
    copy();
    await waitFor(() => expect(written).toEqual([block(600, 601)]));
  });

  it('totals still loading: the copy waits for them', async () => {
    const server = await open();
    select(0, 0, 'rowPinEnd');
    copy();
    await waitFor(() => expect(loading()).toContain('grid.copyTotalsLoading'));
    expect(written).toEqual([]);
    server.arrive();
    await waitFor(() => expect(written).toEqual(['405450\n']));
    expect(said.warning).not.toHaveBeenCalled();
  });

  it('the rows cannot be read: nothing is copied, and the person is told', async () => {
    const server = await open();
    server.failing = true;
    select(600, 610);
    copy();
    await waitFor(() => expect(said.warning.mock.calls).toEqual([['⟦grid.copyNotRead⟧']]));
    expect(written).toEqual([]);
    expect(loading()).toBeNull();
  });

  it.each(['Escape', 'closing the table'])('%s stops the reading; the clipboard keeps what it had, and the person is told', async (way) => {
    const server = await open();
    server.hold = true;
    server.signals.length = 0;
    select(600, 610);
    copy();
    await waitFor(() => expect(server.signals.length).toBeGreaterThan(0));
    if (way === 'Escape') fireEvent.keyDown(node(), { key: 'Escape' });
    else cleanup();
    await waitFor(() => expect(said.warning.mock.calls).toEqual([['⟦grid.copyCancelled⟧']]));
    expect(server.signals.at(-1)?.aborted).toBe(true);
    server.arrive();
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(written).toEqual([]);
  });

  it('another copy replaces the one that is still reading', async () => {
    const server = await open();
    server.hold = true;
    select(600, 610);
    copy();
    select(700, 701);
    copy();
    server.arrive();
    await waitFor(() => expect(written).toEqual([block(700, 701)]));
    expect(said.warning).not.toHaveBeenCalled();
  });

  it('the browser refuses: said with what to do, and the next Ctrl+C gives the block without reading it again', async () => {
    const server = await open();
    write.mockImplementationOnce(() => Promise.reject(new DOMException('no', 'NotAllowedError')));
    select(600, 610);
    copy();
    await waitFor(() => expect(said.warning.mock.calls).toEqual([['⟦grid.copyRefused⟧']]));
    const asked = server.asked.length;
    copy();
    await waitFor(() => expect(written).toEqual([block(600, 610)]));
    expect(server.asked.length).toBe(asked);
  });

  it('a page without the asynchronous clipboard (plain http): the block goes by the copy command of the browser', async () => {
    giveClipboard(undefined);
    const taken = vi.fn();
    Object.defineProperty(document, 'execCommand', {
      configurable: true,
      value: () => { const event = new Event('copy', { bubbles: true, cancelable: true }); Object.assign(event, { clipboardData: { setData: taken } }); document.body.dispatchEvent(event); return true; },
    });
    await open();
    select(600, 602);
    copy();
    await waitFor(() => expect(taken.mock.calls).toEqual([['text/plain', block(600, 602)]]));
    expect(said.warning).not.toHaveBeenCalled();
  });
});

describe('a cut over rows that are not read yet', () => {
  it.each([[600, 610], [0, 610]])('rows %i-%i: refused in words that say what to do, nothing is copied and nothing cleared', async (from, to) => {
    await open();
    select(from, to);
    const reached = vi.fn();
    document.addEventListener('cut', reached);
    expect(fireEvent.cut(node(), { clipboardData: { setData } })).toBe(false);
    document.removeEventListener('cut', reached);
    expect(reached, 'the grid would copy empty cells').not.toHaveBeenCalled();
    expect(said.warning.mock.calls).toEqual([['⟦grid.cutLoading⟧']]);
    expect(pendingSlices().flatMap((slice) => slice.edits)).toEqual([]);
  });
});

const edits = (): unknown[] => pendingSlices().flatMap((slice) => slice.edits);

describe('a paste that waits for its rows', () => {
  it('the sheet is closed for editing meanwhile: nothing is pasted, and the person is told why', async () => {
    const server = await open();
    server.hold = true;
    select(600, 600);
    fireEvent.paste(node(), { clipboardData: { getData: () => '1\n2' } });
    await waitFor(() => expect(document.querySelector('[data-paste-loading]')).not.toBeNull());
    server.show(true);
    server.arrive();
    await waitFor(() => expect(said.warning.mock.calls).toEqual([['⟦grid.pasteReadOnly⟧']]));
    expect(edits()).toEqual([]);
  });
});

describe('Ctrl+D', () => {
  // ⛔ RevoGrid knows no fill: it took the letter as typed, opened the cell and put «d» over its value.
  it.each([[600, 610], [0, 610], [0, 1]])('rows %i-%i: it is not a fill; refused in words, nothing is changed and no «d» is typed', async (from, to) => {
    await open();
    select(from, to);
    const reached = vi.fn();
    document.addEventListener('keydown', reached);
    // The key of the letter, whatever the language of the keyboard.
    expect(fireEvent.keyDown(node(), { key: 'в', code: 'KeyD', ctrlKey: true })).toBe(false);
    document.removeEventListener('keydown', reached);
    expect(reached).not.toHaveBeenCalled();
    expect(said.warning.mock.calls).toEqual([['⟦grid.fillDownNotHere⟧']]);
    expect(edits()).toEqual([]);
  });

  it('no other shortcut types its letter into a cell either; those of the grid and typing itself go on', async () => {
    await open();
    // RevoGrid asks by this event before it acts on a key.
    const typed = (init: KeyboardEventInit): boolean =>
      node().dispatchEvent(new CustomEvent('beforekeydown', { bubbles: true, cancelable: true, detail: { original: new KeyboardEvent('keydown', init) } }));
    expect(typed({ key: 'f', code: 'KeyF', ctrlKey: true })).toBe(false);
    expect(typed({ key: 'k', code: 'KeyK', metaKey: true })).toBe(false);
    for (const [key, code] of [['c', 'KeyC'], ['v', 'KeyV'], ['x', 'KeyX'], ['a', 'KeyA'], ['Enter', 'Enter'], ['ArrowDown', 'ArrowDown']] as const) expect(typed({ key, code, ctrlKey: true }), key).toBe(true);
    expect(typed({ key: 'f', code: 'KeyF' })).toBe(true);
    expect(typed({ key: '@', code: 'KeyV', ctrlKey: true, altKey: true, modifierAltGraph: true })).toBe(true);
  });
});

describe('a quick arrow off a row that is not read yet, and typing at once', () => {
  const typed: string[] = [];
  const note = (event: KeyboardEvent): void => { if (event.key.length === 1 && !event.defaultPrevented) typed.push(event.key); };
  beforeEach(() => { typed.length = 0; document.addEventListener('keydown', note); });
  afterEach(() => document.removeEventListener('keydown', note));
  const key = (name: string): boolean => fireEvent.keyDown(node(), { key: name, code: name });

  it('to a loaded row: what was typed lands there, whole', async () => {
    await open();
    act(() => node().focus());
    select(600, 600);
    key('ArrowUp');
    for (const one of ['8', '5', '1']) key(one);
    select(1, 1); // the step of the grid comes later
    await waitFor(() => expect(typed).toEqual(['8', '5', '1']));
    expect(said.warning).not.toHaveBeenCalled();
  });

  it('to another row that is not read either: refused in words, nothing lands', async () => {
    await open();
    act(() => node().focus());
    select(600, 600);
    key('ArrowUp');
    for (const one of ['8', '5', '1']) key(one);
    select(599, 599);
    await waitFor(() => expect(said.warning.mock.calls).toEqual([['⟦grid.rowLoading⟧']]));
    expect(typed).toEqual([]);
  });
});
