import type { JSX, ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderHook } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { cancelAutosave, holdRejectedEdits, resetFailedSaves, scheduleAutosave, useDocumentPending } from '../autosave';
import { buildRequest, patchCells } from '../cellPatchRequest';
import { peekLostEdits, recordLostEdits } from '../lostEdits';
import { dropSavedEdits, planRestore } from '../restoreEdits';
import type { TableSliceDto } from '@/api/types';
import { putPendingEdit, putPendingEdits, resetPending } from '../pendingStore';
import type { PendingEdit } from '../useCellPatch';

/**
 * fx-e2e-grid-unload-leave: the page leaves while the autosave `PATCH` is still in flight.
 *
 * ⛔ The browser cuts off an ordinary `fetch` together with the page, and `pagehide` skips rows that are in flight
 * (their version would give `409`), so nobody carried the edit: it vanished without a word. Only a `keepalive`
 * request outlives the page.
 */

const Owner = 42;
const PeriodKey = 202609;

type FetchCall = [string, RequestInit | undefined];

interface SentCell {
  readonly url: string;
  readonly keepalive: boolean;
  readonly rowKey: string;
  readonly baseVersion: string | null;
  readonly columnCode: string;
  readonly value: unknown;
}

/** Every cell that went to the server, in the order of sending. */
function sentCells(fetchMock: { mock: { calls: unknown[][] } }): SentCell[] {
  return (fetchMock.mock.calls as FetchCall[])
    .filter((call) => call[1]?.method === 'PATCH')
    .flatMap(([url, init]) => {
      const body = JSON.parse(String(init?.body)) as {
        rows: { rowKey: string; baseVersion: string | null; cells: { columnCode: string; value: unknown }[] }[];
      };

      return body.rows.flatMap((row) =>
        row.cells.map((cell) => ({
          url,
          keepalive: init?.keepalive === true,
          rowKey: row.rowKey,
          baseVersion: row.baseVersion,
          columnCode: cell.columnCode,
          value: cell.value,
        })),
      );
    });
}

/** Ends the requests of a test: the in-flight byte counter is the page's, not the document's. */
let endRequests: (() => void)[] = [];

/** Opens the document; no request answers during the test - it stays in flight. */
function open(documentId: number): ReturnType<typeof vi.fn> {
  return openPage(documentId).fetchMock;
}

function openPage(documentId: number): { fetchMock: ReturnType<typeof vi.fn>; unmount: () => void } {
  const fetchMock = vi.fn(
    (..._args: unknown[]) =>
      new Promise<Response>((_resolve, reject) => {
        endRequests.push(() => reject(new TypeError('the page is gone')));
      }),
  );
  vi.stubGlobal('fetch', fetchMock);
  const client = new QueryClient();
  const wrapper = ({ children }: { children: ReactNode }): JSX.Element => (
    <QueryClientProvider client={client}>{children}</QueryClientProvider>
  );
  const { unmount } = renderHook(() => useDocumentPending(documentId, Owner), { wrapper });

  return { fetchMock, unmount };
}

function beforeUnload(): Event {
  const event = new Event('beforeunload', { cancelable: true });
  window.dispatchEvent(event);

  return event;
}

function leave(): void {
  window.dispatchEvent(new Event('pagehide'));
}

/** Rows whose body alone is larger than the browser's `keepalive` limit (64 KiB). */
function hugeBatch(length = 2000): PendingEdit[] {
  return Array.from({ length }, (_, index) => ({
    rowKey: `00000000-0000-0000-0000-${String(index).padStart(12, '0')}`,
    columnCode: 'C1',
    value: '12345.6789',
    isEmpty: false,
    baseVersion: 'v1',
  }));
}

beforeEach(() => {
  vi.useFakeTimers();
});

afterEach(async () => {
  for (const end of endRequests) end();
  endRequests = [];
  await vi.advanceTimersByTimeAsync(0);
  cancelAutosave();
  resetFailedSaves();
  resetPending();
  sessionStorage.clear();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

const cases: readonly (readonly [string, number, number, PendingEdit])[] = [
  ['document 1, number column', 1, 4, { rowKey: 'r1', columnCode: 'C1', value: 5, isEmpty: false, baseVersion: 'v1' }],
  ['document 96, text column', 96, 17, { rowKey: 'r7', columnCode: 'NOTE', value: '0012', isEmpty: false, baseVersion: 'v9', text: true }],
  ['document 96, cleared cell', 96, 17, { rowKey: 'r8', columnCode: 'DAY', value: null, isEmpty: true, baseVersion: 'v9' }],
];

describe('page left while the autosave PATCH is in flight', () => {
  it.each(cases)('(a) failed save, "Leave", the timer flush is in flight at pagehide - %s', (_name, documentId, table, edit) => {
    const fetchMock = open(documentId);
    putPendingEdit(table, PeriodKey, edit);
    holdRejectedEdits(table, PeriodKey, new TypeError('Failed to fetch'), [edit]);

    expect(beforeUnload().defaultPrevented).toBe(true);
    // The browser runs the zero timer after "Leave" and before `pagehide`.
    vi.runOnlyPendingTimers();
    leave();

    // ⛔ Mutation: drop `keepalive` in `patchCells` - `keepalive` is `false` and the edit dies with the page.
    expect(sentCells(fetchMock)).toEqual([
      {
        url: `/api/v1/documents/${String(documentId)}/cells`,
        keepalive: true,
        rowKey: edit.rowKey,
        baseVersion: edit.baseVersion,
        columnCode: edit.columnCode,
        value: edit.value,
      },
    ]);
  });

  it.each(cases)('(b) tab closed during an ordinary autosave - %s', (_name, documentId, table, edit) => {
    const fetchMock = open(documentId);
    putPendingEdit(table, PeriodKey, edit);
    scheduleAutosave();
    vi.runOnlyPendingTimers();

    expect(beforeUnload().defaultPrevented).toBe(true);
    leave();

    // Exactly one request with this row: a second one would carry the same version and only earn a `409`.
    const sent = sentCells(fetchMock);
    expect(sent.map((cell) => [cell.rowKey, cell.value])).toEqual([[edit.rowKey, edit.value]]);
    expect(sent[0]?.keepalive).toBe(true);
  });
});

describe('the browser limit on keepalive bodies is shared by the page', () => {
  it('a batch over the limit goes as an ordinary request, and closing the tab still asks', () => {
    const fetchMock = open(1);
    putPendingEdits(4, PeriodKey, hugeBatch());
    scheduleAutosave();
    vi.runOnlyPendingTimers();

    // ⛔ Mutation: always `keepalive` - the browser would refuse the request at once and nothing would be saved.
    const sent = sentCells(fetchMock);
    expect(sent).toHaveLength(2000);
    expect(sent.some((cell) => cell.keepalive)).toBe(false);
    expect(beforeUnload().defaultPrevented).toBe(true);
  });

  it('bytes already in flight count: the second batch that no longer fits goes without keepalive', () => {
    const fetchMock = open(1);
    const third = hugeBatch().slice(0, 380);
    for (const table of [4, 5]) putPendingEdits(table, PeriodKey, third);
    scheduleAutosave();
    vi.runOnlyPendingTimers();

    const flags = (fetchMock.mock.calls as FetchCall[]).map(([, init]) => init?.keepalive === true);
    const bytes = (fetchMock.mock.calls as FetchCall[]).map(([, init]) => String(init?.body).length);

    // Each batch fits alone, both together do not.
    expect(bytes.every((size) => size < 60 * 1024)).toBe(true);
    expect(bytes.reduce((sum, size) => sum + size, 0)).toBeGreaterThan(64 * 1024);
    // ⛔ Mutation: check only the own body - both are `true`, and the browser refuses the second.
    expect(flags).toEqual([true, false]);
  });

  it('a finished request gives its bytes back', async () => {
    const fetchMock = open(1);
    const request = buildRequest(4, PeriodKey, hugeBatch().slice(0, 380));
    const first = patchCells(1, request).catch(() => 'failed');
    for (const end of endRequests) end();
    expect(await first).toBe('failed');

    void patchCells(1, request).catch(() => undefined);

    // ⛔ Mutation: do not release - after the first few pastes no autosave survives leaving the page.
    expect((fetchMock.mock.calls as FetchCall[]).map(([, init]) => init?.keepalive === true)).toEqual([true, true]);
  });
});

describe('a beacon after a request that was already sent', () => {
  it('carries the same row version, so the server accepts only one of the two', () => {
    const fetchMock = open(1);
    const edit: PendingEdit = { rowKey: 'r1', columnCode: 'C1', value: 5, isEmpty: false, baseVersion: 'v1' };
    putPendingEdit(4, PeriodKey, edit);
    scheduleAutosave();

    // No question: the beacon goes from `beforeunload`; the page then stays (another tab action cancelled the close),
    // and the ordinary autosave sends the same edit.
    expect(beforeUnload().defaultPrevented).toBe(false);
    vi.runOnlyPendingTimers();

    // ⛔ Mutation: refresh the version without a response - a blind overwrite of someone else's value becomes possible.
    const sent = sentCells(fetchMock);
    expect(sent).toHaveLength(2);
    expect(sent.map((cell) => cell.baseVersion)).toEqual(['v1', 'v1']);
    expect(sent.map((cell) => cell.value)).toEqual([5, 5]);
  });
});

describe('AC-D: the answer after leaving is seen by nobody, so the edit leaves a trace in the tab', () => {
  const edit: PendingEdit = { rowKey: 'r1', columnCode: 'C1', value: 5, isEmpty: false, baseVersion: 'v1' };

  it.each(['autosave in flight', 'beacon without a question'])('%s: the trace holds the edit', (kind) => {
    open(1);
    putPendingEdit(4, PeriodKey, edit);
    if (kind === 'autosave in flight') {
      scheduleAutosave();
      vi.runOnlyPendingTimers();
    }
    beforeUnload();
    leave();

    // ⛔ Mutation: do not record on `pagehide` - `null`, a refused request is a silent loss.
    const trace = peekLostEdits(Owner);
    expect(trace?.documentId).toBe(1);
    expect(trace?.slices.flatMap((slice) => slice.edits.map((item) => item.value))).toEqual([5]);
    expect(localStorage.length).toBe(0);
  });

  it('a trace of edits known to be lost (401) is not overwritten on the way to the login page', () => {
    open(1);
    putPendingEdit(4, PeriodKey, edit);
    recordLostEdits(Owner, '/documents/1');
    leave();

    // ⛔ Mutation: always overwrite - the trace becomes "unconfirmed", and the login page says nothing about the loss.
    expect(peekLostEdits(Owner)?.unconfirmed).toBeUndefined();
  });

  it('the login redirect and `pagehide` write the same edits: the number of lost ones does not grow', () => {
    open(1);
    putPendingEdits(4, PeriodKey, hugeBatch().slice(0, 640));
    recordLostEdits(Owner, '/documents/1');
    leave();

    expect(peekLostEdits(Owner, 1)?.count).toBe(640);
  });

  it('the same page came back from bfcache: its edits are in memory, the trace is erased', () => {
    open(1);
    putPendingEdit(4, PeriodKey, edit);
    beforeUnload();
    leave();
    expect(peekLostEdits(Owner)?.unconfirmed).toBe(true);

    window.dispatchEvent(Object.assign(new Event('pageshow'), { persisted: true }));

    expect(peekLostEdits(Owner)).toBeNull();
  });

  /** The page leaves with this edit and the next one starts in the same tab. */
  function leaveWith(documentId: number, edits: readonly PendingEdit[]): void {
    const { unmount } = openPage(documentId);
    putPendingEdits(4, PeriodKey, edits);
    leave();
    unmount();
    resetPending();
  }

  const values = (documentId: number): unknown[] =>
    peekLostEdits(Owner, documentId)?.slices.flatMap((slice) => slice.edits.map((item) => item.value)) ?? [];

  it('an unanswered trace stays when the page is left again - in the same document and in another one', () => {
    leaveWith(1, [edit]);
    leaveWith(96, [{ ...edit, value: 96 }]);
    leaveWith(1, [{ ...edit, rowKey: 'r2', value: 6 }]);

    // ⛔ Mutation: one trace per user, or replace instead of merge - 5 is gone without a word.
    expect(values(1)).toEqual([6, 5]);
    expect(values(96)).toEqual([96]);
  });

  it('the page came back from bfcache: an older unanswered trace is still there', () => {
    leaveWith(1, [edit]);
    openPage(1);
    putPendingEdit(4, PeriodKey, { ...edit, rowKey: 'r2', value: 6 });
    leave();
    window.dispatchEvent(Object.assign(new Event('pageshow'), { persisted: true }));

    expect(values(1)).toEqual([5]);
  });

  it('the same cell typed again: the newest value replaces the unanswered one', () => {
    leaveWith(1, [edit]);
    leaveWith(1, [{ ...edit, value: 6 }]);

    expect(values(1)).toEqual([6]);
  });

  it('at the bound the values of the last leave go first, and the trace says how many did not fit', () => {
    leaveWith(1, hugeBatch(5000));
    leaveWith(1, [{ ...edit, value: 6 }]);

    const trace = peekLostEdits(Owner, 1);
    expect(values(1)).toHaveLength(5000);
    expect(values(1)[0]).toBe(6);
    expect(trace?.count).toBe(5001);
  });

  it.each([
    [640, [100, 100]],
    [5000, [0, 100]],
  ])('100 refused values, then a paste of %i cells that was saved: the refused ones are still named', (pasted, expected) => {
    const refused = hugeBatch(100).map((item) => ({ ...item, rowKey: `old-${item.rowKey}` }));
    leaveWith(1, refused);
    leaveWith(1, hugeBatch(pasted));

    const rows = hugeBatch(pasted).map((item) => ({ rowKey: item.rowKey, rowVersion: 'v2', cells: { C1: item.value } }));
    const missing = dropSavedEdits(peekLostEdits(Owner, 1)?.slices ?? [], () => ({ columns: [], rows }) as unknown as TableSliceDto);

    // [values to restore, all values not on the server]
    // ⛔ Mutation: take what did not fit for saved together with the paste - the 100 refused values vanish.
    const kept = missing.reduce((sum, slice) => sum + slice.edits.length, 0);
    expect([kept, kept + missing.reduce((sum, slice) => sum + (slice.dropped ?? 0), 0)]).toEqual(expected);
  });

  it('a trace of the previous client does not displace a newer one, and its number of lost edits is kept', () => {
    leaveWith(1, [{ ...edit, rowKey: 'r2', value: 6 }]);
    const slices = [{ tableInstanceId: 4, periodKey: PeriodKey, edits: [edit] }];
    sessionStorage.setItem(`ecr.lostEdits.v2:${String(Owner)}`, JSON.stringify({ documentId: 1, count: 3, from: '/', slices }));

    expect(values(1)).toEqual([6, 5]);
    expect(peekLostEdits(Owner, 1)?.count).toBe(4);
    expect(sessionStorage.length).toBe(1);
  });

  it('a value typed over the one in flight is not a conflict with the own save', () => {
    openPage(1);
    putPendingEdit(4, PeriodKey, { ...edit, before: 3 });
    scheduleAutosave();
    vi.runOnlyPendingTimers();
    putPendingEdit(4, PeriodKey, { ...edit, before: 3, value: 9 });
    leave();

    const plan = (cell: number) =>
      planRestore(
        peekLostEdits(Owner, 1)?.slices ?? [],
        () => ({ columns: [], rows: [{ rowKey: 'r1', rowVersion: 'v2', cells: { C1: cell } }] }) as unknown as TableSliceDto,
      );

    // The own save (5) landed: 9 goes on top of it. Someone else's 7: the person decides.
    expect(plan(5).applied.map((item) => [item.edit.value, item.edit.baseVersion])).toEqual([[9, 'v2']]);
    expect(plan(7).conflicts.map((item) => [item.edit.value, item.currentValue])).toEqual([[9, 7]]);
  });

  it('nothing unsaved: leaving writes no trace', () => {
    open(1);
    beforeUnload();
    leave();

    expect(peekLostEdits(Owner)).toBeNull();
  });
});
