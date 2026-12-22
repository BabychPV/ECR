import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
import { compactSlice } from '../sliceFetch';

/**
 * #1473 on a table longer than one page: every way of writing says which value it replaces (`expected`), and it is the value the
 * person SAW - also in a row of a later page, in a row whose page has left the cache, and when the table was re-read meanwhile.
 *
 * The «server» keeps the values and refuses a save whose `expected` is another one, as the real one does for a cell kept in another
 * month's row. Autosave is muted: Ctrl+S sets the order.
 */
interface GridProps {
  source?: { __rowKey?: string; V?: unknown }[];
  rowSize?: number;
  onViewportscroll?: (event: CustomEvent) => void;
  onBeforeeditstart?: (event: CustomEvent) => void;
  onBeforeedit?: (event: { detail: unknown; preventDefault: () => void }) => void;
  onAfteredit?: (event: { detail: unknown }) => void;
  onBeforerangeedit?: (event: { detail: unknown; preventDefault: () => void }) => void;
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
const notes = vi.hoisted(() => ({ warnings: [] as string[], errors: 0 }));
vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showWarning: (text: string): void => { notes.warnings.push(text); },
  showApiError: (): void => { notes.errors += 1; },
}));

const Total = 500;
const PageRows = 50;
const Period = 202609;

interface SentCell { rowKey: string; baseVersion: string | null; value: unknown; expected: { value: unknown } | undefined }

let values = new Map<string, string>();
let versions = new Map<string, number>();
let confirmations: Record<string, string> = {};
let sent: SentCell[] = [];
let answers: number[] = [];
/** `by-keys` answers 500 while set. */
let keysFail = false;
/** Rows deleted on the server: `by-keys` does not return them. */
let deleted = new Set<string>();
/** Cells with a manual value over the formula. */
let manual: string[] = [];
/** First rows of the pages asked by position. */
let pagesAsked: number[] = [];

const valueOf = (rowKey: string): string => values.get(rowKey) ?? rowKey.slice(1);
const versionOf = (rowKey: string): string => `v${String(versions.get(rowKey) ?? 1)}`;
/** Somebody else's save: another value, another row version. */
function changedByOther(rowKey: string, value: string): void {
  values.set(rowKey, value);
  versions.set(rowKey, (versions.get(rowKey) ?? 1) + 1);
}

function sliceOf(rowKeys: readonly string[]): TableSliceDto {
  return {
    cellConfirmations: confirmations, cellPermissions: {}, periodKey: Period, tableInstanceId: 1,
    ...(manual.length === 0 ? {} : { formulaOverride: { canOverride: true, overridableColumns: ['V'], overridableCells: [], manualCells: Object.fromEntries(manual.filter((key) => rowKeys.includes(key.split(':')[0] ?? '')).map((key) => [key, { reason: 'a', setBy: 'x', setAt: '2026-09-30T10:00:00Z' }])) } }),
    columns: [{
      id: 1, code: 'V', header: 'Value', dataType: 'Decimal', defaultValue: null, displayFormat: null, isReadOnly: false,
      isRequired: false, isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 1, unitId: null, unitSymbol: null,
    }],
    rows: rowKeys.map((rowKey) => ({
      rowKey, ordinal: Number(rowKey.slice(1)), rowKind: 'Item', label: null, rowVersion: versionOf(rowKey),
      cells: { V: valueOf(rowKey) }, isOrphaned: false, style: null, defaults: null,
    })),
  } as unknown as TableSliceDto;
}

const keysFrom = (from: number, count: number): string[] =>
  Array.from({ length: Math.max(0, Math.min(count, Total - from)) }, (_, i) => `R${String(from + i + 1)}`);
const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function pageOf(from: number | null, rowKeys: readonly string[]): Response {
  const rows = compactSlice(sliceOf(rowKeys));
  return json({ from, page: { ...rows, slice: { ...rows.slice, columns: [] } }, totalRows: Total, rowsetToken: 't1', rowsetChanged: false });
}

function save(init: RequestInit): Response {
  const body = JSON.parse(String(init.body)) as { rows: { rowKey: string; baseVersion: string | null; cells: { value: unknown; expected?: { value: unknown } }[] }[] };
  const cells = body.rows.flatMap((row) => row.cells.map((cell) => ({ rowKey: row.rowKey, baseVersion: row.baseVersion, value: cell.value, expected: cell.expected })));
  sent.push(...cells);
  const stale = cells.filter((cell) => cell.expected === undefined || Number(cell.expected.value) !== Number(valueOf(cell.rowKey)));
  answers.push(stale.length > 0 ? 409 : 200);
  if (stale.length > 0) {
    return json({
      title: 'c', status: 409, detail: 'c', errorCode: 'ECR-CELL-0409', correlationId: 'c',
      conflicts: stale.map((cell) => ({ rowKey: cell.rowKey, columnCode: 'V', yourValue: cell.value, theirValue: valueOf(cell.rowKey), changedBy: 'x', changedByOrigin: null, changedAt: null, currentVersion: versionOf(cell.rowKey) })),
    }, 409);
  }
  for (const cell of cells) changedByOther(cell.rowKey, String(cell.value));
  return json({ appliedCells: cells.length, rowVersions: Object.fromEntries(cells.map((cell) => [cell.rowKey, versionOf(cell.rowKey)])), validation: [] });
}

beforeEach(() => {
  values = new Map();
  versions = new Map();
  confirmations = {};
  sent = [];
  answers = [];
  keysFail = false;
  deleted = new Set();
  manual = [];
  pagesAsked = [];
  notes.warnings.length = 0;
  notes.errors = 0;
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (init?.method === 'PATCH') return Promise.resolve(save(init));
    const open = /\/compact\?rows=(\d+)$/.exec(url);
    if (open !== null) {
      return Promise.resolve(json({ ...compactSlice(sliceOf(keysFrom(0, Math.min(Number(open[1]), PageRows)))), totalRows: Total, rowsetToken: 't1', paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: PageRows } }));
    }
    const page = /\/rows\?from=(\d+)&count=(\d+)/.exec(url);
    if (page !== null) pagesAsked.push(Number(page[1]));
    if (page !== null) return Promise.resolve(pageOf(Number(page[1]), keysFrom(Number(page[1]), Number(page[2]))));
    if (url.endsWith('/rows/by-keys')) {
      return Promise.resolve(keysFail ? json({ title: 'x', status: 500 }, 500) : pageOf(null, (JSON.parse(String(init?.body)) as { rowKeys: string[] }).rowKeys.filter((rowKey) => !deleted.has(rowKey))));
    }
    return Promise.resolve(json([]));
  }));
});

afterEach(() => {
  cleanup();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

const wait = (ms: number): Promise<void> => act(() => new Promise<void>((resolve) => setTimeout(resolve, ms)));

async function show(): Promise<QueryClient> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={Period} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
    { reactStrictMode: true },
  );
  await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(Total)));
  return client;
}

async function scrollTo(row: number): Promise<void> {
  await act(async () => {
    props.onViewportscroll?.(new CustomEvent('viewportscroll', { detail: { dimension: 'rgRow', coordinate: row * (props.rowSize ?? 0) } }));
    await Promise.resolve();
  });
  await waitFor(() => expect(props.source?.[row]?.__rowKey).toBe(`R${String(row + 1)}`), { timeout: 5_000 });
}

/** The table is read again in the background (recalculation, somebody's save, «Refresh»). */
async function reread(client: QueryClient): Promise<void> {
  await act(() => client.invalidateQueries({ queryKey: ['table-slice'] }));
  await wait(200);
}

/** The cell editor as RevoGrid opens and closes it: the event, then the field in the DOM. */
async function openEditor(rowKey: string): Promise<void> {
  await act(async () => {
    props.onBeforeeditstart?.(new CustomEvent('beforeeditstart', { detail: { prop: 'V', model: { __rowKey: rowKey } } }));
    const wrapper = document.createElement('div');
    wrapper.className = 'edit-input-wrapper';
    wrapper.appendChild(document.createElement('input'));
    screen.getByTestId('revogrid-stub').appendChild(wrapper);
    await Promise.resolve();
  });
}
const typeInto = (value: string): void => { fireEvent.input(document.querySelector('.edit-input-wrapper input') as HTMLInputElement, { target: { value } }); };
/** Enter: `beforeedit`, `afteredit` unless prevented, the editor closes. */
async function commit(rowKey: string, val: string): Promise<void> {
  await act(async () => {
    let prevented = false;
    const detail = { prop: 'V', model: { __rowKey: rowKey }, val };
    props.onBeforeedit?.({ detail, preventDefault: () => { prevented = true; } });
    if (!prevented) props.onAfteredit?.({ detail });
    document.querySelector('.edit-input-wrapper')?.remove();
    await Promise.resolve();
  });
}
async function type(rowKey: string, val: string): Promise<void> {
  await openEditor(rowKey);
  typeInto(val);
  await commit(rowKey, val);
}
const key = (init: { key: string; ctrlKey: boolean }): void => { fireEvent.keyDown(screen.getByTestId('revogrid-stub'), init); };
async function saveNow(answersWanted: number): Promise<void> {
  key({ key: 's', ctrlKey: true });
  await waitFor(() => expect(answers).toHaveLength(answersWanted), { timeout: 5_000 });
  await wait(20);
}
/** The pages holding the row leave the cache (LRU after a long scroll). */
async function evict(client: QueryClient, row: number): Promise<void> {
  await act(async () => {
    client.removeQueries({ predicate: (query) => query.queryKey[3] === 'page' && (query.queryKey[4] !== 't1' || query.queryKey[5] === Math.floor(row / PageRows)) });
    await Promise.resolve();
  });
  await wait(20);
  expect(props.source?.[row]?.__rowKey).toBe('');
}

describe('DocumentGrid, a long table: every save says which value the person saw', () => {
  it('typing into a row of a later page', async () => {
    await show();
    await scrollTo(300);
    await type('R301', '7');
    await saveNow(1);

    expect(sent).toEqual([{ rowKey: 'R301', baseVersion: 'v1', value: '7', expected: { value: '301' } }]);
    expect(answers).toEqual([200]);
  });

  it('the table is re-read while the editor is open: the value under the editor is the one that was seen', async () => {
    const client = await show();
    await scrollTo(300);
    await openEditor('R301');
    typeInto('7');
    changedByOther('R301', '50');
    await reread(client);
    await commit('R301', '7');
    await saveNow(1);

    expect(sent).toEqual([{ rowKey: 'R301', baseVersion: 'v1', value: '7', expected: { value: '301' } }]);
    expect(answers).toEqual([409]);
    expect(valueOf('R301')).toBe('50');
  });

  it('nothing typed, the table was re-read meanwhile: leaving the editor saves nothing', async () => {
    const client = await show();
    await openEditor('R3');
    changedByOther('R3', '50');
    await reread(client);
    await commit('R3', '3');
    key({ key: 's', ctrlKey: true });
    await wait(50);

    expect(sent).toEqual([]);
  });

  it('an own save that ends while the editor is open is no conflict', async () => {
    const client = await show();
    await type('R3', '5');
    await openEditor('R3');
    typeInto('7');
    await saveNow(1);
    await reread(client);
    await commit('R3', '7');
    await saveNow(2);

    expect(answers).toEqual([200, 200]);
    expect(sent[1]?.expected).toEqual({ value: '5' });
  });

  it('the confirmation dialog is open while the table is re-read', async () => {
    confirmations = { 'R3:V': 'outside the window' };
    const client = await show();
    await openEditor('R3');
    typeInto('7');
    await commit('R3', '7');
    const proceed = await screen.findByText(/grid\.confirmProceed/);
    changedByOther('R3', '50');
    await reread(client);
    fireEvent.click(proceed);
    await saveNow(1);

    expect(sent[0]).toMatchObject({ rowKey: 'R3', baseVersion: 'v1', expected: { value: '3' } });
    expect(answers).toEqual([409]);
  });

  it('a second value typed over an unsaved one after a re-read: the screen never showed the new value', async () => {
    const client = await show();
    await type('R3', '7');
    changedByOther('R3', '50');
    await reread(client);
    await type('R3', '8');
    await saveNow(1);

    expect(sent).toEqual([{ rowKey: 'R3', baseVersion: 'v1', value: '8', expected: { value: '3' } }]);
    expect(answers).toEqual([409]);
  });

  it('a paste over an unsaved value after a re-read: the same', async () => {
    const client = await show();
    await type('R1', '7');
    changedByOther('R1', '50');
    await reread(client);
    fireEvent.paste(screen.getByTestId('revogrid-stub'), { clipboardData: { getData: () => '8' } });
    await waitFor(() => expect(answers).toHaveLength(1));

    expect(sent).toEqual([{ rowKey: 'R1', baseVersion: 'v1', value: '8', expected: { value: '1' } }]);
    expect(answers).toEqual([409]);
  });

  it('a paste over rows not loaded: the values read for it', async () => {
    await show();
    await wait(150);
    changedByOther('R220', '99');
    fireEvent.paste(screen.getByTestId('revogrid-stub'), { clipboardData: { getData: () => Array.from({ length: 220 }, () => '8').join('\n') } });
    await waitFor(() => expect(answers).toEqual([200]), { timeout: 5_000 });

    expect(sent).toHaveLength(220);
    expect(sent[219]).toEqual({ rowKey: 'R220', baseVersion: 'v2', value: '8', expected: { value: '99' } });
  });

  it('fill and clear in a later page', async () => {
    await show();
    await scrollTo(300);
    await act(async () => {
      props.onAfteredit?.({ detail: { data: { 300: { V: '7' }, 301: { V: null } }, models: { 300: { __rowKey: 'R301' }, 301: { __rowKey: 'R302' } } } });
      await Promise.resolve();
    });
    await waitFor(() => expect(answers).toHaveLength(1));

    expect(sent.map((cell) => [cell.rowKey, cell.value, cell.expected?.value])).toEqual([['R301', '7', '301'], ['R302', null, '302']]);
  });

  it('undo and redo of a cell whose page has left the cache: the row is read first', async () => {
    const client = await show();
    await scrollTo(300);
    await type('R301', '7');
    await saveNow(1);
    await scrollTo(0);
    await evict(client, 300);

    key({ key: 'z', ctrlKey: true });
    await waitFor(() => expect(answers).toHaveLength(2), { timeout: 5_000 });
    expect(sent[1]).toEqual({ rowKey: 'R301', baseVersion: 'v2', value: '301', expected: { value: '7' } });

    await wait(20);
    await evict(client, 300);
    key({ key: 'y', ctrlKey: true });
    await waitFor(() => expect(answers).toHaveLength(3), { timeout: 5_000 });
    expect(sent[2]).toMatchObject({ value: '7', expected: { value: '301' } });
    expect(answers).toEqual([200, 200, 200]);
  });

  it('undo of such a cell that somebody else has changed since: not written', async () => {
    const client = await show();
    await scrollTo(300);
    await type('R301', '7');
    await saveNow(1);
    await scrollTo(0);
    await evict(client, 300);
    changedByOther('R301', '50');
    key({ key: 'z', ctrlKey: true });
    await waitFor(() => expect(notes.warnings.join()).toContain('grid.undoChangedSince'), { timeout: 5_000 });
    expect(sent).toHaveLength(1);

    expect(answers).toEqual([200]);
  });

  it('undo of such a cell while the row cannot be read: the step stays and works later', async () => {
    const client = await show();
    await scrollTo(300);
    await type('R301', '7');
    await saveNow(1);
    await scrollTo(0);
    await evict(client, 300);
    keysFail = true;
    key({ key: 'z', ctrlKey: true });
    await waitFor(() => expect(notes.errors).toBe(1));
    expect(notes.warnings).toEqual([]);
    expect(answers).toEqual([200]);

    keysFail = false;
    key({ key: 'z', ctrlKey: true });
    await waitFor(() => expect(answers).toEqual([200, 200]), { timeout: 5_000 });
    expect(valueOf('R301')).toBe('301');
  });

  it('the row under the editor has left the cache (a row was added above, the pages are read again): the value is not lost', async () => {
    const client = await show();
    await scrollTo(300);
    await openEditor('R301');
    typeInto('7');
    await scrollTo(0);
    await act(async () => {
      client.removeQueries({ predicate: (query) => query.queryKey[3] === 'page' && query.queryKey[5] === 6 });
      await Promise.resolve();
    });
    changedByOther('R301', '50');
    await commit('R301', '7');
    await wait(100);
    await saveNow(1);

    expect(sent).toEqual([{ rowKey: 'R301', baseVersion: 'v1', value: '7', expected: { value: '301' } }]);
    expect(answers).toEqual([409]);
  });

  it('the row was deleted on the server while its cell was being typed: the person is told the value was not saved', async () => {
    const client = await show();
    await scrollTo(300);
    await openEditor('R301');
    typeInto('7');
    await scrollTo(0);
    await act(async () => {
      client.removeQueries({ predicate: (query) => query.queryKey[3] === 'page' && query.queryKey[5] === 6 });
      await Promise.resolve();
    });
    deleted.add('R301');
    await commit('R301', '7');
    await waitFor(() => expect(notes.warnings.join()).toContain('grid.editRowGone'), { timeout: 5_000 });

    expect(notes.warnings).toHaveLength(1);
    expect(sent).toEqual([]);
  });

  it('«only rows with manual values», two of them at both ends of the table: the pages between them are not read', async () => {
    manual = ['R4:V', 'R480:V'];
    await show();
    await scrollTo(479);
    await wait(200);
    const before = pagesAsked.length;
    fireEvent.click(document.querySelector('[data-grid-view-menu]') as HTMLElement);
    await waitFor(() => expect(document.querySelector('[data-manual-only-toggle]')).not.toBeNull());
    fireEvent.click(document.querySelector('[data-manual-only-toggle]') as HTMLElement);
    await waitFor(() => expect(props.source?.map((row) => row.__rowKey)).toEqual(['R4', 'R480']));
    await act(async () => {
      props.onViewportscroll?.(new CustomEvent('viewportscroll', { detail: { dimension: 'rgRow', coordinate: 0 } }));
      await Promise.resolve();
    });
    await wait(400);

    expect(pagesAsked.slice(before)).toEqual([]);
  });

  it('a retry goes with the seen value again; «Keep mine» with the one the panel showed, also when the page has left the cache', async () => {
    const client = await show();
    await scrollTo(300);
    changedByOther('R301', '50');
    await type('R301', '7');
    await saveNow(1);
    await scrollTo(0);
    await evict(client, 300);
    await saveNow(2);
    expect(sent[1]?.expected).toEqual({ value: '301' });

    fireEvent.click(await screen.findByText(/grid\.conflictKeepMine/));
    await waitFor(() => expect(answers).toEqual([409, 409, 200]), { timeout: 5_000 });
    expect(sent[2]).toMatchObject({ value: '7', baseVersion: 'v2', expected: { value: '50' } });
  });
});
