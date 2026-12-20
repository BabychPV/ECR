import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnRegular } from '@revolist/revogrid';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * Audit 2026-09-16, §10.2 (High, silent data loss): a successful save
 * cleared ALL unsaved edits, not just the ones just saved.
 *
 * ⛔ `setPending(new Map())` / `setOverrides(new Map())` did not look at
 * `touchedRowKeys`, unlike `requiredInputBlocked`/`saveErrorCells`
 * a few lines below, which filter by exactly that. And `save()` is called by
 * four INDEPENDENT, non-serialized paths (autosave, Ctrl+S, paste,
 * undo/redo), and nothing prevents two requests from being in flight at once.
 *
 * **Scenario:** edit A is in flight (slow PATCH) -> edit B saves
 * quickly and correctly clears `pending` -> edit C lands in `pending` and is
 * NOT yet sent -> slow A finally completes and unconditionally clears
 * `pending`, discarding C. The same resolve triggers `invalidateQueries`,
 * so `rows` is recomputed from `data` and the entered value disappears from the screen
 * with no error, no "unsaved" marker, no recovery.
 *
 * ⚠ What is observable is the "unsaved" marker (`data-cell-state="dirty"`,
 * `ФВ-14.18`), and it is read through the REAL `cellProperties` of the column,
 * the same callback RevoGrid calls in the app. Not via the "Save"
 * button: Mantine also disables it on `loading`, so while at least one request
 * is in flight its state does not distinguish "nothing saved" from
 * "saving".
 */
type CellProps = { class?: string; 'data-cell-state'?: string };

/**
 * ⛔ Autosave is not scheduled in THIS file at all, and this is not a weakening
 * of the check but a restoration of what the file says about itself above: "the order
 * of their completion is set by the TEST, not by chance".
 *
 * ⛔ Why this is needed. The scenario below addresses requests by
 * NUMBER (`settle(0)`, `settle(1)`, `inFlight[2]`): the number is the way
 * to say "slow A" or "fast B". Meanwhile the real debounce sets a
 * `setTimeout` of 500 ms of REAL time after each edit, and under the full
 * suite (where the file easily waits its turn for longer than half a second) that timer
 * manages to fire mid-scenario and append an extra patch to `inFlight`.
 * Then the numbers would mean something other than what is written: `settle(1)` would complete not
 * "fast B" but the autosave.
 *
 * ⚠ This is exactly how the "expected 1 but got 3" failure looked: the log ended up with
 * three requests: the explicit save (`r1`,`r2`), a foreign autosaved `r3` from the
 * PREVIOUS test's timer, and this test's own autosave. The latter is
 * CORRECT product behavior, so it can be removed only here, in the test, and
 * no check gets weaker because of it.
 *
 * ✎ `D14-12`: the stub covers `scheduleAutosave`, not `createDebouncer`.
 * The debouncer is now one per document and is created at module load
 * (`autosave.ts`), so replacing the factory would no longer silence anything: the real
 * timer would still be in place.
 *
 * ⚠ The debounce itself is not left unwatched: it is held by `autosave.test.ts`
 * (the timer as such) and `DocumentGrid.autosaveUnmount.test.tsx`, both the fact that it
 * fires on a mounted grid and the fact that an edit survives its unmount.
 * Here something DIFFERENT is checked: the patch SUCCESS handler.
 */
const scheduled = vi.hoisted(() => ({ count: 0 }));

vi.mock('@/features/grid/autosave', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/grid/autosave')>();

  return {
    ...actual,
    // ⚠ A counter, not a timer: AN-104 checks that a deferred edit ASKS for
    // autosave when the in-flight request is released.
    scheduleAutosave: (): void => {
      scheduled.count += 1;
    },
  };
});

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: {
    columns?: ColumnRegular[];
    onAfteredit?: (event: { detail: unknown }) => void;
  }) => (
    <div data-testid="revogrid-stub">
      {['r1', 'r2', 'r3'].map((rowKey) => (
        <button
          key={rowKey}
          type="button"
          onClick={() =>
            props.onAfteredit?.({
              detail: { prop: 'C1', model: { __rowKey: rowKey }, val: '5' },
            })
          }
        >
          {`edit-${rowKey}`}
        </button>
      ))}

      {/* AN-104: a second cell of the SAME row r1. */}
      <button
        type="button"
        onClick={() =>
          props.onAfteredit?.({
            detail: { prop: 'C2', model: { __rowKey: 'r1' }, val: '8' },
          })
        }
      >
        edit-r1-C2
      </button>

      {/* Mirror of cell states: exactly what the grid would paint itself. */}
      {['r1', 'r2', 'r3'].map((rowKey) => {
        const column = (props.columns ?? []).find((candidate) => candidate.prop === 'C1');
        const cellProperties = column?.cellProperties as
          | ((args: { model: unknown }) => CellProps)
          | undefined;
        const properties = cellProperties?.({ model: { __rowKey: rowKey } }) ?? {};

        return (
          <span key={`state-${rowKey}`} data-testid={`state-${rowKey}`}>
            {properties['data-cell-state'] ?? 'none'}
          </span>
        );
      })}
    </div>
  ),
}));

function column(code: string, id = 1): ColumnDto {
  return {
    code,
    dataType: 'Decimal',
    defaultValue: null,
    displayFormat: null,
    header: code,
    id,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal: 0,
    unitId: null,
    unitSymbol: null,
  };
}

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [column('C1'), column('C2', 2)],
    rows: ['r1', 'r2', 'r3'].map((rowKey, index) => ({
      cells: { C1: index },
      isOrphaned: false,
      label: null,
      ordinal: index,
      rowKey,
      rowVersion: `v${index}`,
      rowKind: 'Item' as const,
    })),
  };
}

/**
 * Every `PATCH` stays in flight until the test itself completes it.
 *
 * ⛔ This is how the audit scenario is reproduced: two independent saves in flight
 * AT THE SAME TIME, and the order of their completion is set by the test, not by chance.
 */
interface InFlightPatch {
  rowKeys: string[];
  /** `rowKey:columnCode` of the cells sent. */
  cells: string[];
  settle: () => void;
}

const inFlight: InFlightPatch[] = [];

function mockServer(): void {
  inFlight.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn((_path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        const body = JSON.parse(String(init.body)) as {
          rows: { rowKey: string; cells: { columnCode: string }[] }[];
        };

        return new Promise<Response>((resolve) => {
          inFlight.push({
            rowKeys: body.rows.map((row) => row.rowKey),
            cells: body.rows.flatMap((row) => row.cells.map((cell) => `${row.rowKey}:${cell.columnCode}`)),
            settle: () =>
              resolve(
                new Response(
                  JSON.stringify({ appliedCells: 1, rowVersions: {}, validation: [] }),
                  { status: 200, headers: { 'Content-Type': 'application/json' } },
                ),
              ),
          });
        });
      }

      return Promise.resolve(
        new Response(JSON.stringify(sliceFixture()), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      );
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid
          documentId={1}
          tableInstanceId={1}
          tableDefId={1}
          periodKey={202609}
          readOnly={false}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Completes the request with the given number and lets React paint the consequences. */
async function settle(index: number): Promise<void> {
  const patch = inFlight[index];
  expect(patch, `запит №${index} має бути в дорозі`).toBeDefined();

  await act(async () => {
    patch?.settle();
    await Promise.resolve();
  });
}

function stateOf(rowKey: string): string {
  return screen.getByTestId(`state-${rowKey}`).textContent ?? '';
}

/**
 * Explicit save by the operator: `Ctrl+S`.
 *
 * ⛔ Not the "Save" button, and the reason is not stylistic. Mantine disables the button on
 * `loading={isPending}`, and `isPending` is true while AT LEAST ONE
 * request is in flight. So a second click on it in this scenario is a silent no-op: it does
 * not create a second save, it simply does nothing. The §10.2 scenario is entirely
 * built on TWO simultaneous requests, so it cannot be reproduced with the button
 * in principle.
 *
 * ⛔ The previous version of the file did click the button, and the "second request"
 * was actually not what was clicked but the 500 ms autosave, which managed to
 * fire inside `waitFor`. That is, the test both depended on the machine clock and
 * called that request by the wrong name. `Ctrl+S` (`onKeyDown` in `DocumentGrid.tsx`)
 * does NOT look at `isPending`: it is one of the four independent paths named
 * in the preamble, and it is what makes the scenario deterministic without waiting for time.
 */
async function pressCtrlS(): Promise<void> {
  await act(async () => {
    fireEvent.keyDown(screen.getByTestId('revogrid-stub'), { key: 's', ctrlKey: true });
    await Promise.resolve();
  });
}

afterEach(() => {
  // ⛔ `D14-12`: unsaved edits live in a MODULE-level store, so they
  // survive not only grid unmount but also the end of the test. The first
  // scenario deliberately leaves `r3` unsent; without this reset it
  // would end up in the very first `PATCH` of the next test, and that one would start
  // checking something quite different from what is written. The same lesson as with
  // `resetStaleVersion`.
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: успіх одного збереження не викидає правки інших рядків (§10.2)', () => {
  it('правка, введена доки повільний запит у дорозі, лишається незбереженою, а не зникає', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');

    // Edit A: row r1, the save is SLOW and stays in flight.
    fireEvent.click(screen.getByRole('button', { name: 'edit-r1' }));
    await pressCtrlS();
    await waitFor(() => expect(inFlight).toHaveLength(1));
    expect(inFlight[0]?.rowKeys).toEqual(['r1']);

    // Edit B: row r2, a separate save, also in flight, will complete FIRST.
    fireEvent.click(screen.getByRole('button', { name: 'edit-r2' }));
    await pressCtrlS();
    await waitFor(() => expect(inFlight).toHaveLength(2));

    // B completes: both rows of this patch correctly stop being dirty.
    await settle(1);
    await waitFor(() => expect(stateOf('r2')).toBe('none'));

    // Edit C: row r3 is in `pending`, NOT sent.
    fireEvent.click(screen.getByRole('button', { name: 'edit-r3' }));
    await waitFor(() => expect(stateOf('r3')).toBe('dirty'));

    // Only now does slow A complete: a patch that concerned ONLY r1.
    await settle(0);

    // ⛔ Mutation proof (RED before the fix): `setPending(new Map())` in the success
    // handler of A also threw out C: the "unsaved" marker on r3 went out and the value
    // disappeared from the screen (the same resolve invalidates the slice), and the
    // operator saw no error.
    await waitFor(() => expect(stateOf('r3')).toBe('dirty'));

    // ⚠ And it really is still sent: the next save carries r3.
    await pressCtrlS();
    await waitFor(() => expect(inFlight).toHaveLength(3));
    expect(inFlight[2]?.rowKeys).toEqual(['r3']);
  });

  it('успіх патчу знімає позначку саме зі своїх рядків', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');

    fireEvent.click(screen.getByRole('button', { name: 'edit-r1' }));
    fireEvent.click(screen.getByRole('button', { name: 'edit-r2' }));
    await waitFor(() => expect(stateOf('r1')).toBe('dirty'));
    expect(stateOf('r2')).toBe('dirty');

    await pressCtrlS();
    await waitFor(() => expect(inFlight).toHaveLength(1));
    expect(inFlight[0]?.rowKeys).toEqual(['r1', 'r2']);

    await settle(0);

    // ⚠ The flip side of the same filter: rows of THIS patch must
    // be cleared, otherwise the fix would merely turn one falsehood into another:
    // "unsaved" on something already saved.
    await waitFor(() => expect(stateOf('r1')).toBe('none'));
    expect(stateOf('r2')).toBe('none');
  });
});

/**
 * `keyboardPath.spec.ts` (`ФВ-14.16`), step 6, live on the stand: Ctrl+V sends
 * the patch IMMEDIATELY (`saveThroughStore`), and a reflexive Ctrl+S right after it
 * (`ФВ-4.1`) calls `save([...pending.values()])`, the same `onKeyDown` that
 * deliberately does NOT look at `isPending` (see `pressCtrlS` above, §10.2). Both
 * read the row version from ONE slice cache, which only the response to the
 * FIRST request will bump; the second goes right behind it with the same, already stale version.
 * Previously this was masked: the first (the paste patch itself) almost always
 * managed to answer 200 BEFORE the second managed to send anything to the
 * server. When the methodology-linked column added real work to the success path
 * (`EnforceRequiredInputsAsync`, `F-02`), the fast version-rejection path
 * (`EnsureNoVersionConflictsAsync`, the handler's first step)
 * began to outrun the slower success path, and the second request began REGULARLY
 * getting `409` on its own, just-sent values.
 */
describe('keyboardPath 409: рефлекторний Ctrl+S не дублює запит, що вже летить', () => {
  it('друге Ctrl+S за тим самим ще не підтвердженим значенням не шле другий PATCH', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');

    // Edit r1, first Ctrl+S: the patch flies, r1 is in flight.
    fireEvent.click(screen.getByRole('button', { name: 'edit-r1' }));
    await pressCtrlS();
    await waitFor(() => expect(inFlight).toHaveLength(1));

    // ⛔ Mutation proof (RED without dedup in `save()`, `DocumentGrid.tsx`):
    // without the `inFlightEdits` filter this second Ctrl+S would add a SECOND PATCH of the
    // same cell with the same value, exactly the request that on a real
    // server arrives right behind the first with a stale version and catches `409`.
    await pressCtrlS();
    expect(inFlight).toHaveLength(1);

    await settle(0);
    await waitFor(() => expect(stateOf('r1')).toBe('none'));
  });
});

/**
 * AN-104 / `D1-01`: ANOTHER cell of the same row while the first request is in flight.
 *
 * ⛔ Until then dedup caught only "the same cell with the same value": the second
 * cell of row `r1` flew as a second PATCH with the same old version (the cache will bump
 * only on the first's response), and the store answered `409` to its own just-saved
 * edit, while the client showed "the row no longer exists" with a single action "Discard".
 */
describe('AN-104: другий запит у рядок, чий PATCH летить, чекає відповіді', () => {
  it('правка r1.C2 під час PATCH r1.C1 не йде, доки не прийде відповідь, і після неї просить автозбереження', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');

    fireEvent.click(screen.getByRole('button', { name: 'edit-r1' }));
    await pressCtrlS();
    await waitFor(() => expect(inFlight).toHaveLength(1));
    expect(inFlight[0]?.cells).toEqual(['r1:C1']);

    fireEvent.click(screen.getByRole('button', { name: 'edit-r1-C2' }));
    await pressCtrlS();

    // ⛔ Mutation: remove `splitByInFlight` in `save()` and here already the second PATCH
    // (r1.C2 with the stale version `v0`) goes out.
    expect(inFlight).toHaveLength(1);

    const before = scheduled.count;
    await settle(0);

    // Releasing a request wakes the deferred one: autosave is scheduled.
    expect(scheduled.count).toBeGreaterThan(before);

    // And the edit really goes out, now that the row is free.
    await pressCtrlS();
    await waitFor(() => expect(inFlight).toHaveLength(2));
    expect(inFlight[1]?.cells).toEqual(['r1:C2']);
  });
});
