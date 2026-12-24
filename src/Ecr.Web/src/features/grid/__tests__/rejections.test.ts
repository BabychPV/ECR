import { afterEach, describe, expect, it } from 'vitest';
import { EcrApiError } from '@/api/client';
import type { PendingEdit } from '../useCellPatch';
import {
  markPendingRejected,
  openDocument,
  pendingRejections,
  pendingSlices,
  putPendingEdit,
  resetPending,
  sendableEdits,
} from '../pendingStore';
import { deniedCellReasons, rejectionMarksOf } from '../saveErrors';

/**
 * `V-01` at the module level: which rejections HOLD edits and how the hold
 * is lifted. The full "rejected + new edit" scenario - in
 * `DocumentGrid.rejectedCellBlocking.test.tsx`.
 */

const Table = 1;
const Period = 202609;

function edit(rowKey: string, columnCode: string, value: unknown): PendingEdit {
  return { rowKey, columnCode, value, isEmpty: false, baseVersion: 'v1' };
}

function problem(status: number, errorCode: string, extensions2?: Record<string, unknown>): EcrApiError {
  return new EcrApiError({
    title: 't',
    status,
    errorCode,
    correlationId: 'c',
    detail: 'причина',
    ...(extensions2 === undefined ? {} : { extensions2 }),
  });
}

afterEach(() => resetPending());

describe('rejectionMarksOf — які відмови тримають правки', () => {
  const bad = edit('r1', 'C1', 'abc');
  const good = edit('r1', 'C2', 7);

  it('422 з названою колонкою тримає рівно її комірки', () => {
    const marks = rejectionMarksOf(problem(422, 'ECR-CELL-0422', { columnCode: 'C1' }), [bad, good]);

    expect(marks.map((mark) => mark.edit)).toEqual([bad]);
    expect(marks[0]?.scope).toBe('cell');
  });

  it('R4: new rows of an approved month - every typed value stays, with the full text of the server', () => {
    const refusal = { messageKey: 'err.ECR-ACCS-0403.addRowsMonthApproved', month: '11.2026', count: '1', rowKeys: 'NEW' };
    const typed = { ...edit('NEW', 'C1', 4), baseVersion: null };

    expect(deniedCellReasons(problem(403, 'ECR-ACCS-0403', refusal), [typed], undefined)).toEqual([]);
    expect(rejectionMarksOf(problem(403, 'ECR-ACCS-0403', refusal), [typed, good])).toMatchObject([
      { edit: typed, message: 'причина' },
      { edit: good, message: 'причина' },
    ]);

    // With a `reason` the banner would list the cell instead of the text with the month: that is why the server sends none.
    expect(
      deniedCellReasons(problem(403, 'ECR-ACCS-0403', { ...refusal, reason: 'DocumentApproved' }), [typed], undefined),
    ).toHaveLength(1);
  });

  it('422 без названої комірки тримає ВЕСЬ пакет — інакше він упав би знову цілим', () => {
    expect(rejectionMarksOf(problem(422, 'ECR-CELL-0422'), [bad, good])).toHaveLength(2);
  });

  it('AN-123: 409 ECR-DOC-4091 lockTimeout НЕ тримає — минуще, як 5xx', () => {
    // ⛔ Mutation: remove the `isTransientBusy` branch in `rejectionMarksOf` - the whole batch is held.
    expect(
      rejectionMarksOf(problem(409, 'ECR-DOC-4091', { messageKey: 'err.ECR-DOC-4091.lockTimeout' }), [bad, good]),
    ).toEqual([]);
  });

  it('X6-02: 409 ECR-DOC-4091 sheetBeingSubmitted НЕ тримає — подання аркуша минає само', () => {
    // ⛔ Mutation: remove `SheetBeingSubmittedMessageKey` from `isTransientBusy` - the whole batch is held.
    expect(
      rejectionMarksOf(
        problem(409, 'ECR-DOC-4091', { messageKey: 'err.ECR-DOC-4091.sheetBeingSubmitted' }),
        [bad, good],
      ),
    ).toEqual([]);
  });

  it('AN-123: інші 4091 (структуру змінено) і далі тримають — повтор того самого не вилікує', () => {
    expect(
      rejectionMarksOf(problem(409, 'ECR-DOC-4091', { messageKey: 'err.ECR-DOC-4091.structureChanged' }), [bad]),
    ).toHaveLength(1);
  });

  it('5xx і мережа НЕ тримають: повтор має везти ті самі правки', () => {
    expect(rejectionMarksOf(problem(500, 'ECR-SYS-0500'), [bad])).toEqual([]);
    expect(rejectionMarksOf(problem(429, 'ECR-REQ-0429'), [bad])).toEqual([]);
    expect(rejectionMarksOf(new TypeError('Failed to fetch'), [bad])).toEqual([]);
  });

  it('409 тримає розбіжні комірки з переліку — і лише їх', () => {
    const marks = rejectionMarksOf(
      problem(409, 'ECR-CELL-0409', { conflicts: [{ rowKey: 'r1', columnCode: 'C2', theirValue: 1 }] }),
      [bad, good],
    );

    expect(marks.map((mark) => mark.edit)).toEqual([good]);
    expect(marks[0]?.scope).toBe('cell');
  });

  it('AN-104 / D1-01: 409 «розійшовся весь рядок» (`*`) тримає правки ЦЬОГО рядка, а не весь пакет', () => {
    const other = edit('r2', 'C1', 5);
    const marks = rejectionMarksOf(
      problem(409, 'ECR-CELL-0409', {
        conflicts: [{ rowKey: 'r1', columnCode: '*', currentVersion: '' }],
      }),
      [bad, good, other],
    );

    // ⛔ Mutation: remove `wholeRows` - `*` matches no cell, and
    // the whole batch is held together with `r2`, which the conflict did not concern.
    expect(marks.map((mark) => mark.edit)).toEqual([bad, good]);
  });

  it('409 без переліку тримає весь пакет — інакше він пішов би знову й знову', () => {
    expect(rejectionMarksOf(problem(409, 'ECR-CELL-0409'), [bad, good])).toHaveLength(2);
  });

  it('ECR-CALC-0437 тримає правки названих РЯДКІВ із рівнем «рядок»', () => {
    const other = edit('r2', 'C1', 5);
    const marks = rejectionMarksOf(
      problem(422, 'ECR-CALC-0437', { cells: [{ rowKey: 'r1', columnCode: 'C9', ruleCode: 'x', message: 'm' }] }),
      [bad, good, other],
    );

    expect(marks.map((mark) => mark.edit)).toEqual([bad, good]);
    expect(marks.every((mark) => mark.scope === 'row')).toBe(true);
  });
});

describe('сховище: утримання відхилених правок', () => {
  it('автозбереження не бачить утриманої правки, але вона лишається незбереженою', () => {
    openDocument(1);
    putPendingEdit(Table, Period, edit('r1', 'C1', 'abc'));
    putPendingEdit(Table, Period, edit('r1', 'C2', 7));

    markPendingRejected(Table, Period, [{ edit: edit('r1', 'C1', 'abc'), message: 'm', scope: 'cell' }]);

    expect(sendableEdits(Table, Period).map((e) => e.columnCode)).toEqual(['C2']);
    expect(pendingSlices({ sendableOnly: true })[0]?.edits.map((e) => e.columnCode)).toEqual(['C2']);
    expect(pendingSlices()[0]?.edits).toHaveLength(2);
  });

  it('позначка не ставиться на значення, якого сервер не відхиляв', () => {
    openDocument(1);
    putPendingEdit(Table, Period, edit('r1', 'C1', 42));

    // While the request with `abc` was in flight, the operator had already corrected the cell.
    expect(markPendingRejected(Table, Period, [{ edit: edit('r1', 'C1', 'abc'), message: 'm', scope: 'cell' }])).toBe(0);
    expect(pendingRejections(Table, Period).size).toBe(0);
  });

  it('відмову рівня рядка відпускає будь-яка нова правка того самого рядка', () => {
    openDocument(1);
    putPendingEdit(Table, Period, edit('r1', 'C1', 5));
    markPendingRejected(Table, Period, [{ edit: edit('r1', 'C1', 5), message: 'm', scope: 'row' }]);
    expect(sendableEdits(Table, Period)).toHaveLength(0);

    putPendingEdit(Table, Period, edit('r1', 'C9', 1));

    expect(sendableEdits(Table, Period).map((e) => e.columnCode).sort()).toEqual(['C1', 'C9']);
  });
});
