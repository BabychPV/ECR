import { useSyncExternalStore } from 'react';

/**
 * ✎ D-6: the decision target above a month of a yearly sheet — shared by the action row (`useSheetActions`) and the grid (the heading
 * of the monthly column). They live in different branches of the tree (the grid is a lazy chunk), so the link is a small store keyed
 * by `document × sheet`, not props.
 *
 * - INPUT (`picks`): the month the person chose (▾ or a click on the column state mark). The action row checks it
 *   against the months that actually await action — an extra choice is ignored.
 * - OUTPUT (`view`): what the action row published — for which months a column can be made a target (`eligible`) and which columns
 *   are targets now (`targets`: the "Approve/Reject" target and the "Return for edits" target — each with its own highlight in the heading).
 *
 * ⚠ The module has no dependencies on the grid or on `SheetActions`: both read it, and an import cycle here would be a mistake.
 */

/** For which decision a month is available to this person: `Submitted` — approve/reject, `Approved` — return. */
export type DecisionKind = 'Submitted' | 'Approved';

/** Published by the action row. */
export interface DecisionView {
  /** Months this person may make the target of a decision. */
  readonly eligible: ReadonlyMap<number, DecisionKind>;
  /**
   * Target months by decision kind: `Submitted` — the Approve/Reject target, `Approved` — the Return for edits target; `null` — there is no target
   * of this kind. Both are highlighted in the column heading (each in its own way) and give the mark `aria-pressed`.
   */
  readonly targets: { readonly Submitted: number | null; readonly Approved: number | null };
}

/** A month a person has asked for: `seq` tells a repeated request for the same month from the old one. */
export interface AskedMonth {
  readonly periodKey: number;
  readonly seq: number;
}

/** One count for all sheets and documents: whoever remembers the last request it has seen may outlive a sheet. */
let requests = 0;
const nextRequest = (): number => (requests += 1);

interface Entry {
  picks: { decide: number | null; reopen: number | null };
  /** By the state mark of a column. */
  marked?: AskedMonth;
  view: DecisionView;
}

const Empty: DecisionView = { eligible: new Map(), targets: { Submitted: null, Approved: null } };

const entries = new Map<string, Entry>();
const listeners = new Set<() => void>();
let version = 0;

const keyOf = (documentId: number, sheetDefId: number): string => `${String(documentId)}:${String(sheetDefId)}`;

function entryOf(key: string): Entry {
  let entry = entries.get(key);
  if (entry === undefined) {
    entry = { picks: { decide: null, reopen: null }, view: Empty };
    entries.set(key, entry);
  }

  return entry;
}

function changed(): void {
  version += 1;
  listeners.forEach((listener) => listener());
}

/** The person chose a month (▾ or the column mark): `Submitted` — the Approve/Reject target, `Approved` — the Return for edits target. */
export function pickDecisionMonth(documentId: number, sheetDefId: number, periodKey: number, kind: DecisionKind): void {
  const entry = entryOf(keyOf(documentId, sheetDefId));
  const field = kind === 'Submitted' ? 'decide' : 'reopen';
  if (entry.picks[field] === periodKey) return;

  entry.picks = { ...entry.picks, [field]: periodKey };
  changed();
}

/**
 * The person clicked the state mark of a month column. The month may be the target already while the page shows another one (chosen in the
 * strip, nothing to decide there): the pick alone would change nothing then.
 */
export function chooseMarkedMonth(documentId: number, sheetDefId: number, periodKey: number, kind: DecisionKind): void {
  pickDecisionMonth(documentId, sheetDefId, periodKey, kind);
  entryOf(keyOf(documentId, sheetDefId)).marked = { periodKey, seq: nextRequest() };
  changed();
}

export function useMarkedMonth(documentId: number, sheetDefId: number): AskedMonth | null {
  return useSyncExternalStore(
    subscribe,
    () => entries.get(keyOf(documentId, sheetDefId))?.marked ?? null,
    () => null,
  );
}

/** The month whose column the grids of the document have to show (a choice in the strip): they scroll, focus and selection stay. */
let columnShown: (AskedMonth & { readonly documentId: number; readonly done: boolean }) | null = null;

export function showMonthColumn(documentId: number, periodKey: number): void {
  columnShown = { documentId, periodKey, seq: nextRequest(), done: false };
  changed();
}

/** A table has shown the column. The wish may be older than the table: it waits for one, and tables that come after that stay as they are. */
export function monthColumnShown(seq: number): void {
  if (columnShown?.seq === seq) columnShown = { ...columnShown, done: true };
}

/** The person went to another place of the document: a wish that no table has carried out yet is no longer wanted. */
export function forgetMonthColumn(): void {
  columnShown = null;
  changed();
}

export function useMonthColumnToShow(documentId: number): (AskedMonth & { readonly done: boolean }) | null {
  const asked = useSyncExternalStore(subscribe, () => columnShown, () => null);

  return asked?.documentId === documentId ? asked : null;
}

/** The month the page of a year document stands on by the person's choice (in its address); `null` - none was chosen. */
let chosenMonth: { readonly documentId: number; readonly periodKey: number } | null = null;

/** No notification: a table asks once, when it is shown for the first time. A later choice comes to it as a wish (`showMonthColumn`). */
export function publishChosenMonth(documentId: number, periodKey: number | null): void {
  chosenMonth = periodKey === null ? null : { documentId, periodKey };
}

export function chosenMonthOf(documentId: number): number | null {
  return chosenMonth?.documentId === documentId ? chosenMonth.periodKey : null;
}

/** The person's choice for a sheet: `decide` / `reopen`. */
export function decisionPicks(documentId: number, sheetDefId: number): { readonly decide: number | null; readonly reopen: number | null } {
  return entries.get(keyOf(documentId, sheetDefId))?.picks ?? { decide: null, reopen: null };
}

/** The action row publishes which months are available and which is the target. An identical look — no notification (the effect does not loop). */
export function publishDecisionView(documentId: number, sheetDefId: number, view: DecisionView): void {
  const entry = entryOf(keyOf(documentId, sheetDefId));
  const same =
    entry.view.targets.Submitted === view.targets.Submitted &&
    entry.view.targets.Approved === view.targets.Approved &&
    entry.view.eligible.size === view.eligible.size &&
    [...view.eligible].every(([key, kind]) => entry.view.eligible.get(key) === kind);
  if (same) return;

  entry.view = view;
  changed();
}

/** The action row disappeared (another document or sheet): the choice and look are forgotten. */
export function clearDecisionTarget(documentId: number, sheetDefId: number): void {
  if (entries.delete(keyOf(documentId, sheetDefId))) changed();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => listeners.delete(listener);
}

/** Snapshot for `useSyncExternalStore`: the version changes on every store change. */
function snapshot(): number {
  return version;
}

/** The person's choice; recalculation — on a store change. */
export function useDecisionPicks(documentId: number, sheetDefId: number): { readonly decide: number | null; readonly reopen: number | null } {
  useSyncExternalStore(subscribe, snapshot, snapshot);

  return decisionPicks(documentId, sheetDefId);
}

/** The published look of the target for the grid. */
export function useDecisionView(documentId: number, sheetDefId: number | undefined): DecisionView {
  useSyncExternalStore(subscribe, snapshot, snapshot);

  return sheetDefId === undefined ? Empty : (entries.get(keyOf(documentId, sheetDefId))?.view ?? Empty);
}
