import { describe, it, expect } from 'vitest';
import { AllowedIn, isAllowed, needsReason, type SheetState } from '../transitions';

/**
 * Workflow transition table.
 *
 * ⚠ The tests are not about "how the table is built" but about the fact that **the button is there where
 * the action works and absent where the server would refuse**. Before the audit (`A7-39`) half of
 * these buttons did not exist at all: `Approved` was an unreachable state, and the system
 * did not do what it exists for.
 */
const AllStates: readonly SheetState[] = ['Draft', 'Submitted', 'Approved', 'Rejected'];

describe('Погодження (ФВ-5.13, ФВ-5.14)', () => {
  it('ФВ-5.14: затвердити можна лише поданий аркуш', () => {
    // ⛔ `Approved` is the state in which the data becomes valid and enters
    // the regulator reports (`ФВ-10.11`). It can be reached ONLY from
    // `Submitted`: the domain refuses with `ECR-DOC-0409` from anywhere else.
    expect(isAllowed('approve', 'Submitted')).toBe(true);

    for (const state of AllStates.filter((s) => s !== 'Submitted')) {
      expect(isAllowed('approve', state), state).toBe(false);
    }
  });

  it('ФВ-5.13: подати можна чернетку і відхилений, але не подане', () => {
    expect(isAllowed('submit', 'Draft')).toBe(true);

    // ⚠ A rejected one is submitted again — otherwise the remark cannot be corrected.
    expect(isAllowed('submit', 'Rejected')).toBe(true);

    // ⛔ Resubmitting a submitted one is not "nothing changed" but an attempt
    // to overwrite the moment and author of the submission, on which the cut rests (ФВ-5.7).
    expect(isAllowed('submit', 'Submitted')).toBe(false);
    expect(isAllowed('submit', 'Approved')).toBe(false);
  });
});

describe('Відхилення і повернення (ФВ-5.15, ФВ-5.20a)', () => {
  it('ФВ-5.15: відхилення вимагає причини', () => {
    // A rejection without an explanation returns the work to someone who does not know what
    // to fix — and the cycle repeats. The domain requires a comment
    // (`ECR-DOC-0422`), the interface asks for it BEFORE sending.
    expect(needsReason('reject')).toBe(true);
    expect(isAllowed('reject', 'Submitted')).toBe(true);
    expect(isAllowed('reject', 'Draft')).toBe(false);
  });

  it('ФВ-5.20a: повернути в роботу можна подане і затверджене', () => {
    expect(isAllowed('reopen', 'Submitted')).toBe(true);
    expect(isAllowed('reopen', 'Approved')).toBe(true);

    // ⚠ A draft has nowhere to be "returned to work" from: it is already in work.
    expect(isAllowed('reopen', 'Draft')).toBe(false);
    expect(isAllowed('reopen', 'Rejected')).toBe(false);

    // The reason is mandatory here too: resubmission creates a NEW cut, and
    // the old one stays `Submitted` forever (ФВ-9.17).
    expect(needsReason('reopen')).toBe(true);
  });

  it('подання і затвердження причини не потребують', () => {
    // ⚠ An extra mandatory field costs no less than a missing one: a daily submission
    // with a mandatory comment turns into "." in every audit row.
    expect(needsReason('submit')).toBe(false);
    expect(needsReason('approve')).toBe(false);
  });
});

describe('Повнота таблиці', () => {
  it('кожна дія названа хоча б в одному стані', () => {
    // An action with an empty list of states is a button that will never exist;
    // a silent way to remove an entire process step from the interface.
    for (const [action, states] of Object.entries(AllowedIn)) {
      expect(states.length, action).toBeGreaterThan(0);
    }
  });

  it('у стані Draft доступне рівно подання', () => {
    // ⚠ A check from the bottom up: not "is the action allowed" but "what the operator sees
    // after opening a draft". That is where it would show that approval leaked
    // into a state where it makes no sense.
    const inDraft = Object.keys(AllowedIn).filter((action) =>
      isAllowed(action as keyof typeof AllowedIn, 'Draft'),
    );

    expect(inDraft).toEqual(['submit']);
  });

  it('у стані Submitted доступні погодження, відхилення і повернення', () => {
    const inSubmitted = Object.keys(AllowedIn).filter((action) =>
      isAllowed(action as keyof typeof AllowedIn, 'Submitted'),
    );

    // `recall` — `BE-31`: recall by the author; the reason is mandatory, as in `reopen`.
    expect([...inSubmitted].sort()).toEqual(['approve', 'recall', 'reject', 'reopen']);
    expect(needsReason('recall')).toBe(true);
  });
});
