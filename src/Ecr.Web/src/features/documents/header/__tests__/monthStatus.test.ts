import { describe, expect, it } from 'vitest';
import { idleNoteOf, LegendStates, monthCellOf, nextStepOf, type HeadActions } from '../monthStatus';

/**
 * ✎ doc-header-redesign AC-1/AC-2 (макет v5): одна палітра стану й таблиця роль × стан. Дії (що дозволено) вирішує
 * `useSheetActions` (стан, право, грант, маршрут); тут — лише що каже рядок «Next step» і блок дій без дії.
 *
 * Таблиця з коду (`SheetActions.tsx`: `AllowedIn`, `mayWorkflow`, `approver-edit`/`monthColumns.canDecide`, `canReturn`):
 * | стан      | власник (Write/Submit)            | погоджувач (Approve / крок маршруту)                  |
 * | Draft     | Submit → «Next step»               | дії немає → «Not submitted yet», «Nothing to do»      |
 * | Submitted | дії немає → «Waiting for approver» | Approve + Return for edits → «Your decision»          |
 * | Rejected  | Submit → «Next step» (resubmit)    | дії немає → «Waiting for the owner»                   |
 * | Approved  | дії немає → «Nothing to do»        | Reopen for edits (Document.Reopen) → «Nothing to do»  |
 */
const none: HeadActions = { submit: false, decide: false, reopen: false };
const owner = (status: string): HeadActions => ({ ...none, submit: status === 'Draft' || status === 'Rejected' });
const approver = (status: string): HeadActions => ({ ...none, decide: status === 'Submitted', reopen: status === 'Approved' });

describe('monthCellOf — одна палітра (AC-1)', () => {
  it('кожен стан — своя клітинка; сірий (draft) — лише Draft', () => {
    expect(['Draft', 'Submitted', 'Rejected', 'Approved'].map(monthCellOf)).toEqual(['draft', 'submitted', 'returned', 'approved']);
    expect(monthCellOf('Whatever')).toBe('unknown');
    expect(monthCellOf(null)).toBe('unknown');
    expect(new Set(LegendStates.map(monthCellOf)).size).toBe(LegendStates.length);
  });
});

describe('nextStepOf / idleNoteOf — роль × стан (AC-2)', () => {
  const cases: [string, string, HeadActions, string, string, string | null][] = [
    ['власник', 'Draft', owner('Draft'), 'next', 'submit', null],
    ['власник', 'Submitted', owner('Submitted'), 'none', 'waitApprover', 'waitingApprover'],
    ['власник', 'Rejected', owner('Rejected'), 'next', 'resubmit', null],
    ['власник', 'Approved', owner('Approved'), 'none', 'approved', null],
    ['погоджувач', 'Draft', approver('Draft'), 'none', 'waitOwnerDraft', 'notSubmitted'],
    ['погоджувач', 'Submitted', approver('Submitted'), 'decision', 'decide', null],
    ['погоджувач', 'Rejected', approver('Rejected'), 'none', 'waitOwnerReturned', 'waitingOwner'],
    ['погоджувач', 'Approved', approver('Approved'), 'none', 'approvedReopen', null],
  ];

  it.each(cases)('%s, %s', (_role, status, actions, kind, text, idle) => {
    expect(nextStepOf(status, actions)).toEqual({ kind, text });
    expect(idleNoteOf(status, actions)).toBe(idle);
  });

  it('погоджувач, що й подає (адміністратор): чернетка — «Next step», а не «чекаємо власника»', () => {
    expect(nextStepOf('Draft', { submit: true, decide: false, reopen: false })).toEqual({ kind: 'next', text: 'submit' });
    expect(idleNoteOf('Draft', { submit: true, decide: false, reopen: false })).toBeNull();
  });

  it('шаблон без погодження — «Nothing to do», без напису в блоці дій', () => {
    expect(nextStepOf('Draft', owner('Draft'), true)).toEqual({ kind: 'none', text: 'noApproval' });
    expect(idleNoteOf('Draft', none, true)).toBeNull();
  });

  it('стан невідомий — без вигаданого стану', () => {
    expect(nextStepOf(null, none)).toEqual({ kind: 'none', text: 'unknown' });
    expect(idleNoteOf(null, none)).toBeNull();
  });
});
