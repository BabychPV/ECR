/**
 * Command stack for Undo/Redo (criterion FQ-1 #6).
 *
 * ⚠ **Own command model**, not the library's "state history". Copying
 * the whole slice on every keypress would mean keeping in memory
 * fifty copies of a 500×60 table — and precisely on the heavy table this
 * whole thing is done for. A command stores only what changed.
 */

/** Change of one cell: what was and what became. */
export interface CellEdit {
  rowKey: string;
  columnCode: string;
  before: unknown;
  after: unknown;
  /**
   * ✎ D-461: the "manual value instead of formula" state BEFORE and AFTER the step — only for formula cells a person can
   * replace: `{ reason }` — a manual value with this reason, `null` — the cell is calculated by the formula. Absent — an ordinary
   * cell. Undo/Redo restore EXACTLY the state: going back to `null` is returning the formula (value `null`), not
   * writing the former computed number as manual; going back to `{ reason }` — a manual value with the same reason.
   */
  manualBefore?: ManualState;
  manualAfter?: ManualState;
}

/** ✎ D-461: a manual value with a reason, or `null` — the cell is calculated by the formula. */
export type ManualState = { readonly reason: string } | null;

/**
 * History step.
 *
 * ⚠ A range paste is **one** step, not hundreds. Otherwise a single Ctrl+V
 * would eat the entire history depth, and Ctrl+Z would roll the paste back cell by cell —
 * i.e. would do exactly what the user did not ask for.
 */
interface HistoryStep {
  /** What exactly happened; shown to the user. */
  label: string;
  edits: CellEdit[];
}

/** How many history steps to keep. */
export const HistoryLimit = 50;

/**
 * Undo stack within ONE table.
 *
 * ⛔ History is reset on switching to another table. A step applied to
 * a foreign slice would write values into cells with the same codes but of another
 * document — and it would look like ordinary editing.
 */
export class UndoStack {
  private readonly done: HistoryStep[] = [];
  private readonly undone: HistoryStep[] = [];
  private scope: string;

  constructor(scope: string) {
    this.scope = scope;
  }

  /** How many steps can be undone. */
  get depth(): number {
    return this.done.length;
  }

  /** Whether there is anything to undo. */
  get canUndo(): boolean {
    return this.done.length > 0;
  }

  /** Whether there is anything to redo. */
  get canRedo(): boolean {
    return this.undone.length > 0;
  }

  /**
   * Switches the stack to another table.
   *
   * Returns <c>true</c> if the history was reset.
   */
  rescope(scope: string): boolean {
    if (scope === this.scope) return false;

    this.scope = scope;
    this.done.length = 0;
    this.undone.length = 0;

    return true;
  }

  /**
   * Records a step.
   *
   * ⚠ A new step erases the redo branch — as in any editor: after
   * undo and a new edit "redo" makes no sense, and a leftover redo
   * would apply a change on top of a different history.
   */
  push(step: HistoryStep): void {
    if (step.edits.length === 0) return;

    this.done.push(step);
    this.undone.length = 0;

    // The oldest step is evicted: fifty is a requirement, not a memory
    // ceiling, and keeping more would mean paying for something nobody
    // uses.
    while (this.done.length > HistoryLimit) {
      this.done.shift();
    }
  }

  /** Undoes the last step and returns the changes that must be applied. */
  undo(): CellEdit[] | null {
    const step = this.done.pop();
    if (step === undefined) return null;

    this.undone.push(step);

    // Undo goes in REVERSE order: two edits of the same cell in
    // one step would otherwise roll back to the intermediate value.
    return [...step.edits]
      .reverse()
      .map((edit) => swapped(edit));
  }

  /** Repeats the undone step. */
  redo(): CellEdit[] | null {
    const step = this.undone.pop();
    if (step === undefined) return null;

    this.done.push(step);

    return step.edits;
  }
}

/** Inverse step: the value and the manual-value state (D-461) are swapped. */
function swapped(edit: CellEdit): CellEdit {
  const { manualBefore, manualAfter, ...rest } = edit;

  return {
    ...rest,
    before: edit.after,
    after: edit.before,
    ...(manualAfter === undefined ? {} : { manualBefore: manualAfter }),
    ...(manualBefore === undefined ? {} : { manualAfter: manualBefore }),
  };
}
