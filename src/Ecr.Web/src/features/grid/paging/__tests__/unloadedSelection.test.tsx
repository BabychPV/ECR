import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, type QueryClient } from '@tanstack/react-query';
import type { JSX } from 'react';
import type { TableSliceDto } from '@/api/types';
import { testTheme } from '@/test/render';
import GridCellColour from '../../GridCellColour';
import GridRowActions from '../../GridRowActions';
import { publishSelection } from '../../selectionStore';
import type { StyleScope } from '../../userCellStyle';
import { storeOpened } from '../pageCache';
import { composeSlice, composeView } from '../pagedSource';
import type { SliceFrame, SlicePage } from '../pageFetch';
import { At, client as newClient, frameOf, pageDto } from './paging.fixtures';

/** Colouring and locking a selection that reaches rows not loaded: all of it or nothing, and it is said why. */
const warnings = vi.hoisted(() => [] as string[]);
vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showWarning: (text: string): void => { warnings.push(text); },
}));

const Total = 60_000;
let client: QueryClient;
let frame: SliceFrame;
let first: SlicePage;
let sent: { method: string; url: string; body: Record<string, unknown> }[] = [];
let readFails = false;
const json = (body: unknown, status = 200): Response => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

beforeAll(async () => {
  await Promise.all([import('../../cellStylesMutation'), import('../loadRange'), import('@/features/rowLocks/RowLockDialog')]);
}, 120_000);

beforeEach(() => {
  client = newClient();
  frame = frameOf(Total, 2);
  first = { from: 0, rowsetToken: 't1', slice: { ...frame.slice, rows: ['r0', 'r1'].map((rowKey) => ({ rowKey, label: rowKey, cells: {} })) } as unknown as TableSliceDto };
  storeOpened(client, At, frame, first);
  sent = [];
  readFails = false;
  warnings.length = 0;
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(String(input), 'http://localhost');
    const method = init?.method ?? 'GET';
    if (method === 'PATCH') {
      sent.push({ method, url: url.pathname, body: JSON.parse(String(init?.body)) as Record<string, unknown> });
      return Promise.resolve(json({ appliedCells: 1, resetCells: 0, deniedCells: 0, skippedCells: 0, deniedByReason: {} }));
    }
    if (readFails) return Promise.resolve(json({ title: 'x', status: 500 }, 500));
    if (url.pathname.endsWith('/rows')) return Promise.resolve(json(pageDto(Number(url.searchParams.get('from')), Number(url.searchParams.get('count')), Total)));
    if (url.pathname.endsWith('/rows/by-keys')) {
      const { rowKeys } = JSON.parse(String(init?.body)) as { rowKeys: string[] };
      return Promise.resolve(json({ ...pageDto(0, rowKeys.length, Total, { keys: rowKeys }), from: null }));
    }
    return Promise.resolve(json([]));
  }));
});

afterEach(() => {
  publishSelection(At.tableInstanceId, At.periodKey, null);
  vi.unstubAllGlobals();
});

function show(node: JSX.Element): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>{node}</QueryClientProvider>
    </MantineProvider>,
  );
}

async function colour(scope: StyleScope, toRow: number, order: readonly string[] | null = null): Promise<void> {
  const view = order === null ? composeSlice(frame, new Map([[0, first]])) : composeView(frame, order, [first]);
  show(
    <GridCellColour table={{ documentId: 1, ...At }} view={view} order={order} readOnly={false} selection={{ fromRow: 0, toRow, fromColumn: 0, toColumn: 0 }} labelOffset={0} scope={scope} onScopeChange={() => undefined} />,
  );
  fireEvent.click(screen.getByTestId('cell-color-fill'));
  fireEvent.click(await screen.findByTestId('cell-color-fill-reset'));
}

describe('colouring a selection that reaches rows not loaded', () => {
  it.each([
    ['selection', { rowKeys: ['r0', 'r1', 'r2', 'r3'], columnCodes: ['amount'], allRows: false, allColumns: false }],
    ['row', { rowKeys: ['r0', 'r1', 'r2', 'r3'], allRows: false, allColumns: true }],
  ] as const)('%s: one request with the keys of all its rows', async (scope, expected) => {
    await colour(scope, 3);
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.body['scope']).toMatchObject(expected);
    expect(warnings).toEqual([]);
  });

  it('in a sorted view the rows are those of the view', async () => {
    await colour('selection', 2, ['r0', 'r40', 'r7']);
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.body['scope']).toMatchObject({ rowKeys: ['r0', 'r40', 'r7'] });
  });

  it('a row that cannot be read: nothing is sent and it is said', async () => {
    readFails = true;
    await colour('selection', 3);
    await waitFor(() => expect(warnings.join()).toContain('grid.cellColor.rowsNotRead'));
    expect(sent).toEqual([]);
  });

  it('more than one request takes: nothing is sent, the message has both numbers', async () => {
    await colour('column', 0);
    await waitFor(() => expect(warnings.join()).toContain('grid.cellColor.tooLarge (count=60000, max=50000)'));
    expect(sent).toEqual([]);
  });
});

describe('locking a selection that reaches rows not loaded', () => {
  function rowActions(toRow: number): void {
    client.setQueryData(['document', 1, At.periodKey], { id: 1, canLockRows: true });
    show(
      <GridRowActions
        documentId={1}
        {...At}
        slice={composeSlice(frame, new Map([[0, first]]))}
        order={null}
        documentRows={undefined}
        canDelete={false}
        onDeleted={() => undefined}
        lockTable={{ sheetCode: 'S', tableCode: 'T', sheetCopyId: null }}
        locks={[]}
      />,
    );
    act(() => publishSelection(At.tableInstanceId, At.periodKey, { fromRow: 1, toRow, fromColumn: 0, toColumn: 0 }));
  }
  const button = (): Promise<HTMLButtonElement> => screen.findByRole('button', { name: /rowLock\.lockAction/ });

  it('the rows are read on the click and the dialog opens for all of them', async () => {
    rowActions(3);
    fireEvent.click(await button());
    expect((await screen.findByRole('dialog')).textContent).toContain('r1');
    const asked = vi.mocked(fetch).mock.calls.map(([input]) => String(input)).filter((url) => url.includes('/rows?'));
    expect(asked).toHaveLength(1);
    expect(asked[0]).toContain('from=2&count=2');
  });

  it('a row that cannot be read: no dialog, and it is said', async () => {
    readFails = true;
    rowActions(3);
    fireEvent.click(await button());
    await waitFor(() => expect(warnings.join()).toContain('rowLock.rowsNotRead'));
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('more rows than one lock takes: the button says how many are allowed', async () => {
    rowActions(600);
    await waitFor(async () => expect((await button()).title).toContain('rowLock.tooManyRows (count=600, max=500)'));
    expect((await button()).disabled).toBe(true);
  });
});
