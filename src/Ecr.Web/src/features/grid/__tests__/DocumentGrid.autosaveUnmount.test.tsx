import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { useDocumentPending } from '../documentPending';
import { pendingCount, resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * An edit does not die with the grid (`D14-12`, `W-02`).
 *
 * ⛔ THIS FILE ASSERTED THE OPPOSITE, and the substitution must be called out loud. Until then
 * the first test here was named "an edit before unmount does NOT go to the server
 * as a request from a dead component" and required `expect(patched).toHaveLength(0)`.
 * It protected a real property: a `PATCH` sent by the timer of an already
 * unmounted grid has nowhere to show anything — neither a `409` conflict, nor a validation
 * rejection, nor a "not saved" banner; all that state belonged to the vanished tree.
 *
 * ⛔ But the price of that property was not named in the test itself: to
 * uphold it, `DocumentGrid` did `autosaveDebouncer.current.cancel()` in cleanup
 * — and an edit younger than 500 ms vanished SILENTLY on sheet switch. So the
 * green test guarded HALF the truth: it proved "do not send from a dead one", but
 * not "lose nothing", and it was this side that cost operator data (`W-02`,
 * severity B).
 *
 * ⚠ After `D14-12` both statements became compatible, so the substitution is not
 * a weakening:
 *   — WHAT REMAINS: an unmounted grid still sends nothing on its own. It
 *     only removes itself from the saver registry (`registerSliceSaver`);
 *   — WHAT APPEARED: the edit sits in the DOCUMENT store (`pendingStore.ts`), and
 *     the request for it is made by the document level (`useDocumentPending`), which is alive
 *     and has somewhere to show a rejection.
 * The old `toHaveLength(0)` expectation would now have become proof of a defect, not of
 * behaviour — so it is replaced, not softened.
 *
 * ⛔ The directive rejects both "cheap" ways to get the same green
 * result, and neither is here: `flush()` in the grid cleanup (brings back
 * exactly the defect — no one to show the result to) and forbidding sheet switching
 * when `pending > 0` (punishes the user for speed).
 *
 * ⚠ The wait is real (not fake timers) and deliberately LONGER than 500 ms.
 * It can err in only one direction: under load even more real time will pass
 * — so "green because it did not make it" is impossible here.
 *
 * ✎ B145: this holds for waits "longer than the debounce" (second and third tests), but NOT for the step
 * "switch the sheet after 100 ms" in the first: it must finish EARLIER than the debounce, and under
 * load it erred in the other direction. So the first test drives time itself (`passLogical`).
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { onAfteredit?: (event: { detail: unknown }) => void }) => (
    <div data-testid="revogrid-stub">
      <button
        type="button"
        onClick={() =>
          props.onAfteredit?.({
            detail: { prop: 'C1', model: { __rowKey: 'r1' }, val: '5' },
          })
        }
      >
        simulate-edit
      </button>
    </div>
  ),
}));

const DocumentId = 1;
const Period = 202609;

/** Sheet 1 and sheet 2: in the document these are DIFFERENT table instances. */
const FirstSheetTable = 1;
const SecondSheetTable = 2;

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: Period,
    tableInstanceId: FirstSheetTable,
    columns: [
      {
        code: 'C1',
        dataType: 'Decimal',
        defaultValue: null,
        displayFormat: null,
        header: 'C1',
        id: 1,
        isReadOnly: false,
        isRequired: false,
        isRequiredByMethodology: false,
        lookupRegistryDefId: null,
        ordinal: 0,
        unitId: null,
        unitSymbol: null,
      },
    ],
    rows: [
      {
        cells: { C1: 1 },
        isOrphaned: false,
        label: null,
        ordinal: 0,
        rowKey: 'r1',
        rowKind: 'Item',
        rowVersion: 'v1',
      },
    ],
  };
}

/** All `PATCH`es that reached the network, in order of arrival. */
const patched: { url: string; body: string }[] = [];

function mockServer(): void {
  patched.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        patched.push({ url: String(path), body: String(init.body) });

        return new Response(
          JSON.stringify({ appliedCells: 1, rowVersions: {}, validation: [] }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      return new Response(JSON.stringify(sliceFixture()), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

/**
 * A document with one sheet on screen — exactly the composition used in the app.
 *
 * ⛔ Sheet grids are rendered with `key={tableInstanceId}` (`SheetTables.tsx`),
 * so switching sheets UNMOUNTS the previous ones. The button below does exactly that,
 * not "changes a prop": otherwise the `W-02` scenario is not reproduced at all.
 *
 * ⚠ `useDocumentPending` is the same hook `DocumentPage` uses, not a
 * test stub. Without it there is no document, and an ownerless slice has nobody to
 * save it — exactly this boundary is what the test checks.
 */
function DocumentHost(): JSX.Element {
  useDocumentPending(DocumentId);
  const [table, setTable] = useState(FirstSheetTable);

  return (
    <>
      <button type="button" onClick={() => setTable(SecondSheetTable)}>
        switch-sheet
      </button>

      <DocumentGrid
        key={table}
        documentId={DocumentId}
        tableInstanceId={table}
        tableDefId={1}
        periodKey={Period}
        readOnly={false}
        allowsDynamicRows={false}
        maxDynamicRows={null}
      />
    </>
  );
}

function show(): { unmount: () => void } {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentHost />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Waits `ms` of real time, letting React paint the consequences. */
async function wait(ms: number): Promise<void> {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, ms));
  });
}

/** Advances `ms` of LOGICAL time (under `vi.useFakeTimers`), letting React paint the consequences. */
async function passLogical(ms: number): Promise<void> {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms);
  });
}

/** Skips the full debounce interval (500 ms) with margin. */
function passDebounceWindow(): Promise<void> {
  return wait(900);
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe('D14-12: перемикання аркуша не губить правку', () => {
  it('ввести значення → за 100 мс перемкнути аркуш → PATCH усе одно йде', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    /*
     * ✎ B145: these 100 ms are LOGICAL time (`setTimeout` is mocked), not real. Real 100 ms had to
     * finish before the real 500 ms of debounce, which was started a line above them; when the event loop under
     * load stalled for ≥ 400 ms, both timers became overdue together, the debounce
     * fired even before "switch-sheet", the edit was saved by the (still mounted) grid itself — and the test failed with
     * `expected +0 to be 1`, although the product behaved correctly. Now the debounce cannot fire until the
     * test itself advances the clock, however long the real pause lasts.
     */
    vi.useFakeTimers();
    fireEvent.click(screen.getByRole('button', { name: 'simulate-edit' }));

    // ⚠ One hundred milliseconds — verbatim from the `D14-12` proof: a fifth of the debounce
    // window, i.e. the moment when saving has not started yet.
    await passLogical(100);
    fireEvent.click(screen.getByRole('button', { name: 'switch-sheet' }));

    /*
     * ⛔ The first half of the proof, and it is exactly what fails when state is returned to
     * the grid (`useState` instead of the store): the edit outlived the component that
     * made it. Until then, at this moment it no longer existed anywhere.
     */
    expect(pendingCount()).toBe(1);

    // The rest of the debounce window (500 ms) with margin — by the same logical clock; then we wait for the server
    // response itself (it is not on a timer): `vi.waitFor` under mocked timers advances them by itself.
    await passLogical(900);
    await vi.waitFor(() => {
      expect(pendingCount()).toBe(0);
    });

    /*
     * ⛔ The second half: the request really went — to the DOCUMENT route and with the
     * value the operator entered. Here it used to be `toHaveLength(0)`:
     * the grid cancelled the debounce in cleanup, and nobody ever sent the edit
     * (`W-02`).
     */
    expect(patched).toHaveLength(1);
    expect(patched[0]?.url).toBe(`/api/v1/documents/${String(DocumentId)}/cells`);
    expect(patched[0]?.body).toContain('"rowKey":"r1"');
    // ✎ 2026-09-21: it used to be `'"value":5'`. After `e470777a` the decimal goes as a STRING,
    // so the request body has `"value":"5"` — and the string itself proves that
    // `Number` is no longer on this path.
    expect(patched[0]?.body).toContain('"value":"5"');

    // ⚠ And the server confirmed: nothing unsaved remains in the document. Without
    // this line the test would be green even when the edit is sent in
    // a loop, remaining "unsaved" forever.
    expect(pendingCount()).toBe(0);
  });

  it('розмонтована сітка не надсилає нічого САМА — за неї це робить документ', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'simulate-edit' }));
    fireEvent.click(screen.getByRole('button', { name: 'switch-sheet' }));

    /*
     * ⚠ What survived from the previous edition of the file, and it is not self-evident:
     * a vanished grid has no right to save on its own, because it has nowhere to show the result
     * (`409`, validation rejection, banner). It removes itself from the
     * saver registry, and the slice goes to the document — with a SINGLE request,
     * not two.
     *
     * ⛔ Mutation proof of exactly this line: if `registerSliceSaver` is not
     * removed in cleanup, both save — the dead grid and the document; here
     * there would be 2.
     */
    await passDebounceWindow();

    expect(patched).toHaveLength(1);
  });

  it('доки сітка змонтована, зберігає саме вона — і дебаунс таки спрацьовує', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');
    fireEvent.click(screen.getByRole('button', { name: 'simulate-edit' }));

    // ⚠ The flip side of the whole mechanism: if the document picked up slices always
    // (not only ownerless ones), autosave of a live grid would stop being its
    // business — and with it the error banner that only it shows would vanish. Here the grid is in place,
    // and there must be exactly one `PATCH`.
    await passDebounceWindow();

    expect(patched).toHaveLength(1);
    expect(patched[0]?.body).toContain('"rowKey":"r1"');
    expect(pendingCount()).toBe(0);
  });
});
