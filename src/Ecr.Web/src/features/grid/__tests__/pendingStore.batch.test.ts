import { afterEach, describe, expect, it, vi } from 'vitest';
import type { PendingEdit } from '../useCellPatch';
import {
  markPendingRejected,
  openDocument,
  pendingRejections,
  pendingSlice,
  putPendingEdit,
  putPendingEdits,
  resetPending,
  sendableEdits,
  subscribePending,
} from '../pendingStore';

/**
 * Batch write of edits (`putPendingEdits`) - a paste from Excel.
 *
 * ⛔ What broke. `saveThroughStore` called `putPendingEdit` in a loop, and each
 * call copied the WHOLE slice and notified subscribers: pasting N cells meant N
 * copies of a growing map (quadratic) and N notifications inside a synchronous `onPaste`.
 *
 * ⚠ The proof is counters (map copies, notifications), not a stopwatch: time in CI
 * fluctuates, the number of copies does not.
 */

const Table = 1;
const Period = 202609;

function edit(rowKey: string, columnCode: string, value: unknown): PendingEdit {
  return { rowKey, columnCode, value, isEmpty: false, baseVersion: 'v1' };
}

/** A rectangle of edits `rows x columns` - the shape of an Excel paste. */
function block(rows: number, columns: number): PendingEdit[] {
  const edits: PendingEdit[] = [];
  for (let r = 0; r < rows; r += 1) {
    for (let c = 0; c < columns; c += 1) edits.push(edit(`r${String(r)}`, `C${String(c)}`, r * columns + c));
  }

  return edits;
}

/**
 * Counts `new Map(<another Map>)` - i.e. map COPIES - while `run` executes.
 *
 * ⚠ The global is replaced only for the duration of the call: React and Vitest itself, outside this
 * window, see the real `Map`.
 */
function countMapCopies(run: () => void): number {
  const Original = Map;
  let copies = 0;

  class CountingMap<K, V> extends Original<K, V> {
    constructor(entries?: Iterable<readonly [K, V]> | null) {
      super(entries);
      if (entries instanceof Original) copies += 1;
    }
  }

  vi.stubGlobal('Map', CountingMap);
  try {
    run();
  } finally {
    vi.unstubAllGlobals();
  }

  return copies;
}

afterEach(() => {
  vi.unstubAllGlobals();
  resetPending();
});

describe('putPendingEdits — вставка без квадратичної вартості', () => {
  it('30 000 правок: одне сповіщення і одна копія мапи зрізу', () => {
    openDocument(1);
    const edits = block(1000, 30);
    let notified = 0;
    const unsubscribe = subscribePending(() => {
      notified += 1;
    });

    const copies = countMapCopies(() => putPendingEdits(Table, Period, edits));
    unsubscribe();

    expect(notified).toBe(1);
    expect(copies).toBe(1);
    expect(pendingSlice(Table, Period).size).toBe(30_000);
  });

  it('контроль лічильника: поштучний запис тих самих правок дає N сповіщень і N копій', () => {
    // ⚠ Without this control the test above could be green because of a broken
    // counter, not because of the batch.
    openDocument(1);
    const edits = block(10, 3);
    let notified = 0;
    const unsubscribe = subscribePending(() => {
      notified += 1;
    });

    const copies = countMapCopies(() => {
      for (const e of edits) putPendingEdit(Table, Period, e);
    });
    unsubscribe();

    expect(notified).toBe(30);
    expect(copies).toBe(30);
  });

  it('порожній пакет нічого не змінює і нікого не будить', () => {
    openDocument(1);
    let notified = 0;
    const unsubscribe = subscribePending(() => {
      notified += 1;
    });

    putPendingEdits(Table, Period, []);
    unsubscribe();

    expect(notified).toBe(0);
    expect(pendingSlice(Table, Period).size).toBe(0);
  });
});

describe('putPendingEdits ≡ послідовність putPendingEdit', () => {
  /**
   * Initial state with rejections at both levels:
   *   r1:C1 - cell rejection; r1:C2 - no rejection;
   *   r2:C1 - row rejection;   r3:C1 - cell rejection (the batch does not touch it);
   *   r4:C1 - row rejection    (the batch does not touch it).
   */
  function seed(): void {
    openDocument(1);
    putPendingEdits(Table, Period, [
      edit('r1', 'C1', 'abc'),
      edit('r1', 'C2', 7),
      edit('r2', 'C1', 5),
      edit('r3', 'C1', 'xyz'),
      edit('r4', 'C1', 9),
    ]);
    markPendingRejected(Table, Period, [
      { edit: edit('r1', 'C1', 'abc'), message: 'cell', scope: 'cell' },
      { edit: edit('r2', 'C1', 5), message: 'row', scope: 'row' },
      { edit: edit('r3', 'C1', 'xyz'), message: 'cell', scope: 'cell' },
      { edit: edit('r4', 'C1', 9), message: 'row', scope: 'row' },
    ]);
  }

  /** Snapshot of the store state, suitable for `toEqual`. */
  function snapshot(): unknown {
    return {
      slice: [...pendingSlice(Table, Period)],
      rejections: [...pendingRejections(Table, Period)],
      sendable: sendableEdits(Table, Period).map((e) => `${e.rowKey}:${e.columnCode}`).sort(),
    };
  }

  const batch: PendingEdit[] = [
    // The same cell, the SAME value - releases the cell rejection (`V-01`).
    edit('r1', 'C1', 'abc'),
    // Another cell of a row with a row-level rejection - releases it.
    edit('r2', 'C7', 1),
    // Another cell of a row with a CELL-level rejection - does not release it.
    edit('r3', 'C2', 2),
    // A new cell of a new row.
    edit('r5', 'C1', 3),
    // A duplicate within the batch: the last edit wins, as with one-by-one writes.
    edit('r5', 'C1', 4),
  ];

  it('той самий стан: правки, відмови комірки й рядка, sendable', () => {
    seed();
    for (const e of batch) putPendingEdit(Table, Period, e);
    const sequential = snapshot();
    resetPending();

    seed();
    putPendingEdits(Table, Period, batch);
    const batched = snapshot();

    expect(batched).toEqual(sequential);

    // And the state itself is what `V-01` requires, not merely "equally broken".
    const held = [...pendingRejections(Table, Period).keys()].sort();
    expect(held).toEqual(['r3:C1', 'r4:C1']);
    expect(pendingSlice(Table, Period).get('r5:C1')?.value).toBe(4);
  });
});
