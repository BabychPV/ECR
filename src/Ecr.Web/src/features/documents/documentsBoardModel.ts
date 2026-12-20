import type { DocumentSummary } from '@/api/types';
import { documentYearState } from './documentSheets';

/** Column of the «Board» view (`UI-40`). */
export type BoardColumnId = 'Draft' | 'PartlySubmitted' | 'Submitted' | 'Rework' | 'Approved' | 'NoApproval' | 'NoState';

export interface BoardColumn<T> {
  readonly id: BoardColumnId;
  /** Document per-year states (`documentYearState`) that fall into the column. */
  readonly states: readonly string[];
  /** «Needs attention» column: the counter is coloured only here and only when non-zero (KIT §1 item 3). */
  readonly attention: boolean;
  readonly items: readonly T[];
}

/**
 * Board columns — the same states as the counters above it (`DocumentListSummaryStrip`, per year):
 * Draft · Partly submitted · Waiting for approval · Returned or rejected · Approved.
 *
 * ✎ b14 documents-board-yearly (human 25.11: «4 Draft · 1 Partly submitted» above the board, while all 5 cards were in «No state
 * for this period»): «partly submitted» is its own column, as it is its own number on the strip; before that it hid among drafts.
 *
 * ⚠ `Returned` stays in the list of states: a state the rule does not know is returned as is, and a server that starts
 * returning it will land in «Returned or rejected», not in «no state».
 */
const Columns: readonly Omit<BoardColumn<never>, 'items'>[] = [
  { id: 'Draft', states: ['Draft'], attention: false },
  { id: 'PartlySubmitted', states: ['PartlySubmitted'], attention: false },
  { id: 'Submitted', states: ['Submitted'], attention: false },
  { id: 'Rework', states: ['Returned', 'Rejected'], attention: true },
  { id: 'Approved', states: ['Approved'], attention: false },
];

type BoardSource = Pick<DocumentSummary, 'sheetStates' | 'workflowMode' | 'periodStates' | 'projectId'>;

/**
 * Lays out the page documents into board columns, preserving the list order.
 *
 * ⛔ State — ONLY from the server response: `documentYearState` folds period states (`periodStates`, visible sheets, P1)
 * by the same rule by which the server computes year counters — so the column and the number above it say the same.
 *
 * @param startedOf started project periods (calendar); `undefined` — the calendar is still in flight.
 *
 * ⚠ The «no state» column stays only for a state the rule does not know (or a row with no states at all): hiding such
 * documents would mean saying «they do not exist»; so it appears only when there is something in it.
 */
export function boardColumns<T extends BoardSource>(
  documents: readonly T[],
  startedOf: (projectId: number) => ReadonlySet<number> | undefined = () => undefined,
): BoardColumn<T>[] {
  const stateOf = new Map(documents.map((document) => [document, documentYearState(document, startedOf(document.projectId))]));
  const columns: BoardColumn<T>[] = Columns.map((column) => ({
    ...column,
    items: documents.filter((document) => {
      const state = stateOf.get(document) ?? null;

      return state !== null && column.states.includes(state);
    }),
  }));

  // ✎ B147 (B75): «no approval» is neither a draft nor «no state»: its own column, only when there is something in it.
  const noApproval = documents.filter((document) => stateOf.get(document) === 'NoApproval');
  if (noApproval.length > 0) columns.push({ id: 'NoApproval', states: ['NoApproval'], attention: false, items: noApproval });

  const placed = new Set(columns.flatMap((column) => column.items));
  const rest = documents.filter((document) => !placed.has(document));
  if (rest.length > 0) columns.push({ id: 'NoState', states: [], attention: false, items: rest });

  return columns;
}

/** Document list view in the address (`?view=board`); everything else — the table. */
export type DocumentsView = 'table' | 'board';

export function parseDocumentsView(value: string | null): DocumentsView {
  return value === 'board' ? 'board' : 'table';
}
