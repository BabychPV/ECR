import type { JSX } from 'react';
import { afterEach, describe, expect, it } from 'vitest';
import { act, cleanup, render, screen } from '@testing-library/react';
import type { PendingEdit } from '../useCellPatch';
import {
  cellKey,
  currentDocumentId,
  discardPendingRows,
  discardPendingEdit,
  hasFailedSave,
  hasFailedSendable,
  hasPending,
  noteSaveFailed,
  openDocument,
  pendingCount,
  pendingSlice,
  pendingSlices,
  putPendingEdit,
  replacePendingSlice,
  resetPending,
  usePendingCount,
  usePendingSlice,
} from '../pendingStore';

/**
 * `D14-12`: unsaved edits belong to the document, not to the grid.
 *
 * ⛔ The main thing proven here is that an edit SURVIVES grid unmount. The previous
 * scheme could not do exactly this: `pending` lived in `useState` inside
 * `DocumentGrid`, and switching sheets lost an edit younger than the debounce
 * (`W-02`). Therefore every test that claims anything about survival UNMOUNTS
 * the component, rather than merely rereading state.
 */

const Table = 700;
const Period = 202609;

function edit(rowKey: string, columnCode: string, value: unknown): PendingEdit {
  return { rowKey, columnCode, value, isEmpty: false, baseVersion: 'v1' };
}

afterEach(() => {
  cleanup();
  resetPending();
});

describe('D14-12 · сховище правок рівня документа', () => {
  it('правка переживає розмонтування сітки, яка її зробила', () => {
    openDocument(5);

    function Grid(): JSX.Element {
      const pending = usePendingSlice(Table, Period);

      return <span>{`комірок: ${String(pending.size)}`}</span>;
    }

    const view = render(<Grid />);

    act(() => {
      putPendingEdit(Table, Period, edit('R1', 'C1', 12.4));
    });
    expect(screen.getByText('комірок: 1')).toBeDefined();

    // ⛔ Here it is: the grid disappears, the edit stays.
    view.unmount();

    expect(pendingSlice(Table, Period).size).toBe(1);
    expect(pendingCount()).toBe(1);
  });

  it('правки різних зрізів не змішуються, а разом дають лічильник документа', () => {
    openDocument(5);

    putPendingEdit(Table, Period, edit('R1', 'C1', 1));
    putPendingEdit(701, Period, edit('R1', 'C1', 2));
    putPendingEdit(Table, 202512, edit('R1', 'C1', 3));

    expect(pendingSlice(Table, Period).size).toBe(1);
    expect(pendingSlice(701, Period).size).toBe(1);
    expect(pendingSlice(Table, 202512).size).toBe(1);
    expect(pendingCount()).toBe(3);

    // ⚠ The slice key is a pair; the period distinguishes as much as the table does.
    expect(pendingSlices()).toHaveLength(3);
  });

  it('перехід в інший документ стирає накопичене, повторне відкриття того самого — ні', () => {
    openDocument(5);
    putPendingEdit(Table, Period, edit('R1', 'C1', 1));

    /*
     * ⛔ A repeated call must not clear: `DocumentPage` calls `openDocument`
     * in `useEffect`, which in `StrictMode` runs TWICE; clearing "just
     * in case" would destroy edits on the second pass, and the defect would look
     * like "sometimes disappears".
     */
    openDocument(5);
    expect(pendingCount()).toBe(1);

    openDocument(6);
    expect(pendingCount()).toBe(0);
    expect(currentDocumentId()).toBe(6);
  });

  it('зріз без правок зникає зі сховища, а не лишається порожнім', () => {
    openDocument(5);
    putPendingEdit(Table, Period, edit('R1', 'C1', 1));

    replacePendingSlice(Table, Period, new Map());

    expect(hasPending()).toBe(false);
    expect(pendingSlices()).toHaveLength(0);
  });

  it('підтвердження рядка прибирає його правки, але НЕ ті, що зроблені після надсилання', () => {
    openDocument(5);

    const sentR1C1 = edit('R1', 'C1', 1);
    putPendingEdit(Table, Period, sentR1C1);
    putPendingEdit(Table, Period, edit('R2', 'C1', 2));

    // Snapshot of what went to the server.
    const sent = new Map(pendingSlice(Table, Period));

    // While the patch was in flight, the user kept editing the same cell.
    putPendingEdit(Table, Period, edit('R1', 'C1', 99));

    discardPendingRows(Table, Period, ['R1'], sent);

    const left = pendingSlice(Table, Period);

    /*
     * ⛔ Mutation proof: remove the `newer` condition in `discardPendingRows`:
     * edit 99 disappears together with the confirmed one, i.e. a value the server
     * never saw would be silently lost. This very line would then fail.
     */
    expect(left.get(cellKey({ rowKey: 'R1', columnCode: 'C1' }))?.value).toBe(99);
    expect(left.get(cellKey({ rowKey: 'R2', columnCode: 'C1' }))?.value).toBe(2);
    expect(left.size).toBe(2);
  });

  it('підтвердження без правок після надсилання прибирає рядок цілком', () => {
    openDocument(5);
    putPendingEdit(Table, Period, edit('R1', 'C1', 1));
    putPendingEdit(Table, Period, edit('R2', 'C1', 2));

    const sent = new Map(pendingSlice(Table, Period));
    discardPendingRows(Table, Period, ['R1'], sent);

    expect([...pendingSlice(Table, Period).keys()]).toEqual([
      cellKey({ rowKey: 'R2', columnCode: 'C1' }),
    ]);
  });

  it('лічильник документа бачить правки сітки, якої на екрані вже немає', () => {
    openDocument(5);

    function Grid(): JSX.Element {
      usePendingSlice(Table, Period);

      return <span>сітка</span>;
    }

    function StatusBar(): JSX.Element {
      return <span>{`незбережено: ${String(usePendingCount())}`}</span>;
    }

    const grid = render(<Grid />);
    render(<StatusBar />);

    act(() => {
      putPendingEdit(Table, Period, edit('R1', 'C1', 1));
    });
    expect(screen.getByText('незбережено: 1')).toBeDefined();

    /*
     * ⛔ This is a precondition of `useBlocker` from `D14-12` (step 3). While the counter lived in
     * the grid, leaving the page COULD NOT learn about unsaved changes: the grid at that
     * moment was already unmounted by scrolling or by switching sheets.
     */
    grid.unmount();

    expect(screen.getByText('незбережено: 1')).toBeDefined();
  });

  it('зріз без правок віддає ТЕ САМЕ посилання — інакше useSyncExternalStore зациклиться', () => {
    openDocument(5);

    /*
     * ⚠ Not a micro-optimization. `useSyncExternalStore` compares snapshots by
     * reference; `new Map()` in the getter would mean a new snapshot on every
     * render, the "getSnapshot should be cached" warning and endless
     * re-rendering, on MOST slices, since they have no edits.
     */
    expect(pendingSlice(999, Period)).toBe(pendingSlice(998, 202512));

    putPendingEdit(Table, Period, edit('R1', 'C1', 1));
    const first = pendingSlice(Table, Period);

    expect(pendingSlice(Table, Period)).toBe(first);
  });
});

describe('fx-discard-chip · позначка невдалого збереження не переживає свій зріз', () => {
  it('«Discard mine»: зріз спорожнів — позначки немає, наступна правка не наслідує чип', () => {
    openDocument(5);
    putPendingEdit(Table, Period, edit('R1', 'C1', 1));
    noteSaveFailed(Table, Period);
    expect(hasFailedSave(Table, Period)).toBe(true);

    discardPendingEdit(Table, Period, { rowKey: 'R1', columnCode: 'C1' });

    expect(hasFailedSave(Table, Period)).toBe(false);
    putPendingEdit(Table, Period, edit('R2', 'C1', 2));
    expect(hasFailedSendable()).toBe(false);
  });

  it('зміна документа скидає позначки попереднього: охорона виходу не бачить чужий зріз', () => {
    openDocument(5);
    putPendingEdit(Table, Period, edit('R1', 'C1', 1));
    noteSaveFailed(Table, Period);

    openDocument(6);
    putPendingEdit(Table, Period, edit('R1', 'C1', 9));

    expect(hasFailedSave(Table, Period)).toBe(false);
    expect(hasFailedSendable()).toBe(false);
  });
});
