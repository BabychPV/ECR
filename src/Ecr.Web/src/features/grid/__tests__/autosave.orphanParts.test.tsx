import type { JSX, ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { flushUnsaved } from '@/shared/ui/unsavedSources';
import { cancelAutosave, scheduleAutosave } from '../autosave';
import { useDocumentPending } from '../documentPending';
import type { PendingEdit } from '../cellPatchRequest';
import { PatchCellsMaxCells } from '../saveInParts';
import { pendingSlice, putPendingEdits, resetPending } from '../pendingStore';

/**
 * PSS-17 / review L10, L1: a slice whose grid is already unmounted (the sheet was switched in the middle of a large paste) saves
 * the document (`saveOrphanSlice`) - and above the server ceiling it also does so in parts, not as a single `PATCH` that the server would reject.
 *
 * Mutation proof (not in the commit): in `saveOrphanSlice` instead of `saveInParts(versioned, savePart, …)` -
 * `savePart(versioned)` → red (one PATCH of 51 000, `422`).
 */

vi.mock('@mantine/notifications', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@mantine/notifications')>();
  return { ...actual, notifications: { ...actual.notifications, show: vi.fn(), update: vi.fn(), hide: vi.fn() } };
});

const Table = 4;
const Period = 202609;

function wrapper({ children }: { children: ReactNode }): JSX.Element {
  return <QueryClientProvider client={new QueryClient()}>{children}</QueryClientProvider>;
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('PSS-17: безхазяйний зріз понад стелю — частинами', () => {
  it('51 000 незбережених комірок без сітки на екрані — два PATCH по черзі, кожен ≤ 50 000; сховище порожнє', async () => {
    const sizes: number[] = [];
    let inFlight = 0;
    let maxInFlight = 0;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
        const request = JSON.parse(String(init?.body)) as { rows: { rowKey: string; cells: unknown[] }[] };
        const cells = request.rows.reduce((sum, row) => sum + row.cells.length, 0);
        sizes.push(cells);
        inFlight += 1;
        maxInFlight = Math.max(maxInFlight, inFlight);
        await new Promise((resolve) => setTimeout(resolve, 5));
        inFlight -= 1;

        if (cells > PatchCellsMaxCells) {
          return new Response(JSON.stringify({ title: 'x', status: 422, errorCode: 'ECR-REQ-0422', correlationId: 'c' }), {
            status: 422,
            headers: { 'Content-Type': 'application/problem+json' },
          });
        }

        const rowVersions = Object.fromEntries(request.rows.map((row) => [row.rowKey, 'v2']));
        return new Response(JSON.stringify({ appliedCells: cells, rowVersions, validation: [] }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );

    renderHook(() => useDocumentPending(9), { wrapper });

    const edits: PendingEdit[] = [];
    for (let r = 0; r < 1020; r++) {
      for (let c = 0; c < 50; c++) {
        edits.push({ rowKey: `r${String(r)}`, columnCode: `C${String(c)}`, value: r + c, isEmpty: false, baseVersion: 'v1' });
      }
    }
    putPendingEdits(Table, Period, edits);
    scheduleAutosave();

    await waitFor(() => expect(pendingSlice(Table, Period).size).toBe(0), { timeout: 10_000 });

    expect(sizes).toEqual([50_000, 1_000]);
    expect(maxInFlight).toBe(1);
  }, 30_000);

  /** F58, F86: the server has the value; the part of the screen that shows it fails. */
  it('a step after the save fails: the value is no longer unsaved, and it is sent once', async () => {
    const send = vi.fn(async () =>
      new Response(JSON.stringify({ appliedCells: 1, rowVersions: { r0: 'v2' }, validation: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } }));
    vi.stubGlobal('fetch', send);
    const logged = vi.spyOn(console, 'error').mockImplementation(() => undefined);
    const client = new QueryClient();
    vi.spyOn(client, 'getQueryState').mockImplementation(() => {
      throw new Error('cache failed');
    });
    renderHook(() => useDocumentPending(9), {
      wrapper: ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>,
    });

    putPendingEdits(Table, Period, [{ rowKey: 'r0', columnCode: 'C0', value: 5, isEmpty: false, baseVersion: 'v1' }]);
    scheduleAutosave();

    await waitFor(() => expect(pendingSlice(Table, Period).size).toBe(0), { timeout: 5000 });
    expect(logged).toHaveBeenCalledWith(expect.stringContaining('The change is saved'), expect.any(Error));
    expect(send.mock.calls.filter((call) => (call as unknown as [unknown, RequestInit?])[1]?.method === 'PATCH')).toHaveLength(1);
    logged.mockRestore();
  }, 10_000);

  it('L2: вихід зі сторінки, доки йде пакет частинами, ЧЕКАЄ на нього довше за звичні 3 с — і йде мовчки, коли все збережено', async () => {
    // Each part "flies" longer than the exit timeout (here 40 ms instead of 3 s).
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
        const request = JSON.parse(String(init?.body)) as { rows: { rowKey: string; cells: unknown[] }[] };
        await new Promise((resolve) => setTimeout(resolve, 120));
        const rowVersions = Object.fromEntries(request.rows.map((row) => [row.rowKey, 'v2']));
        return new Response(
          JSON.stringify({ appliedCells: request.rows.length, rowVersions, validation: [] }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }),
    );

    renderHook(() => useDocumentPending(9), { wrapper });

    const edits: PendingEdit[] = [];
    for (let r = 0; r < 2000; r++) {
      for (let c = 0; c < 60; c++) {
        edits.push({ rowKey: `r${String(r)}`, columnCode: `C${String(c)}`, value: r + c, isEmpty: false, baseVersion: 'v1' });
      }
    }
    putPendingEdits(Table, Period, edits);

    // What `UnsavedGuard` calls when trying to leave the page.
    const saved = await flushUnsaved(40);

    expect(saved).toBe(true);
    expect(pendingSlice(Table, Period).size).toBe(0);
  }, 30_000);
});
