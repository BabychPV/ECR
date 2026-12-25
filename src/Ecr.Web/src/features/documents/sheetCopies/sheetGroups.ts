import type { DocumentTableDto } from '@/api/types';
import { copyFieldsOf, groupNameOf, groupNameValuesOf, sheetStateKey, sheetTabKey, sheetTabLabel } from './sheetCopyTypes';

/** Document tab: a template sheet or its copy — with tables. */
export interface SheetGroup {
  sheetDefId: number;
  /** Template sheet code; the same for the original and copies. */
  code: string;
  /** Key in `sheetStates`: original — `CODE`, copy — `CODE#sheetCopyId`. */
  stateKey: string;
  /** Tab key (`?sheet=`): original — the code, copy — `code~id`. */
  key: string;
  /** Tab label («Name», «Name 2»). */
  name: string;
  /** Group name without the number in catalog languages — for the rename dialog. */
  groupNameValues: Record<string, string>;
  ordinal: number;
  copyOrdinal: number;
  sheetCopyId: number | null;
  isCopyable: boolean;
  tables: DocumentTableDto[];
}

/**
 * Tab state: original — `sheetStates[CODE]`, copy — `sheetStates[CODE#sheetCopyId]` (its own state, not the original's).
 * No record — `Draft` (the server reads it the same way).
 */
export function stateOfGroup(group: Pick<SheetGroup, 'stateKey'>, states: Readonly<Record<string, string>>): string {
  return states[group.stateKey] ?? 'Draft';
}

/**
 * ✎ UAT-recalc-ux / F13 p218 #788: the «recalculated after submission» mark of the tab — by the STATE KEY (`CODE` of the original,
 * `CODE#sheetCopyId` of the copy), like the state itself. By the bare code a submitted copy did not see the mark, while the original would give its own.
 */
/**
 * ✎ recalc-window (human decision 12.12): the «recalculated after input closed» mark of the tab — by the same STATE KEY
 * (GET /documents/{id} → sheets[].recalculatedAfterInputClosed): a draft whose numbers the recalculation changed in a month closed for
 * input.
 */
export function recalculatedAfterInputClosedOf(
  group: Pick<SheetGroup, 'stateKey'>,
  sheets: readonly { code: string; recalculatedAfterInputClosed?: boolean | null }[],
): boolean {
  return sheets.some((s) => s.code === group.stateKey && s.recalculatedAfterInputClosed === true);
}

/** What the recalculation did to a month closed for input: a number of its own, or only figures of the year kept in it. */
export interface InputClosedMark {
  readonly periodKey: number;
  /** `month`, `yearTotal`, or `null`: an entry written before the kind was kept. */
  readonly kind: string | null;
  /** The one other month that moved the figures of the year; `null`: not one, or not known. */
  readonly causePeriodKey: number | null;
}

/** The marks of all closed months of the year of the card (`sheets[].inputClosedMarks`), by the same STATE KEY. */
export function inputClosedMarksOf(
  group: Pick<SheetGroup, 'stateKey'>,
  sheets: readonly { code: string; inputClosedMarks?: readonly { periodKey: number; kind?: string | null; causePeriodKey?: number | null }[] | null }[],
): readonly InputClosedMark[] {
  return (sheets.find((s) => s.code === group.stateKey)?.inputClosedMarks ?? []).map((mark) => ({
    periodKey: mark.periodKey, kind: mark.kind ?? null, causePeriodKey: mark.causePeriodKey ?? null,
  }));
}

export function recalculatedAfterSubmissionOf(
  group: Pick<SheetGroup, 'stateKey'>,
  sheets: readonly { code: string; recalculatedAfterSubmission?: boolean | null }[],
): boolean {
  return sheets.some((s) => s.code === group.stateKey && s.recalculatedAfterSubmission === true);
}

/**
 * TC02: how many live chat messages will be deleted together with the copy (shown BEFORE confirmation).
 * The server returns the number in every table of the copy (`null` — original); the first set one is taken. None — `null`.
 */
export function chatMessageCountOf(group: Pick<SheetGroup, 'tables'>): number | null {
  for (const table of group.tables) {
    if (table.chatMessageCount !== undefined && table.chatMessageCount !== null) return table.chatMessageCount;
  }

  return null;
}

/** Sheet strip item: `code` — the tab key, the state is taken by the tab's state key (`stateOfGroup`). */
export function sheetItemsOf(
  sheets: readonly SheetGroup[],
  states: Readonly<Record<string, string>>,
): { code: string; name: string; state: string }[] {
  return sheets.map((s) => ({ code: s.key, name: s.name, state: stateOfGroup(s, states) }));
}

/**
 * Groups tables by sheets.
 *
 * ⚠ The server returns a flat list of instances: this way it can be returned in one
 * request without inventing a nested structure that is parsed anyway on the
 * client. Sheet copies (`sheetCopyId`) are separate tabs with the same sheet code.
 */
export function groupBySheet(tables: DocumentTableDto[]): SheetGroup[] {
  const sheets = new Map<string, SheetGroup>();
  // There are copies — the original is numbered too («Name 1»).
  const withCopies = new Set(
    tables.filter((table) => copyFieldsOf(table).sheetCopyId !== null).map((table) => table.sheetCode),
  );

  for (const table of tables) {
    const copy = copyFieldsOf(table);
    const key = sheetTabKey(table.sheetCode, copy.sheetCopyId);
    // ✎ b4b (P1 hidden sheets): the name — only from API data; none — «—», not the code.
    const group = sheets.get(key) ?? {
      sheetDefId: table.sheetDefId,
      code: table.sheetCode,
      stateKey: sheetStateKey(table.sheetCode, copy.sheetCopyId),
      key,
      name: sheetTabLabel(
        groupNameOf(table, withCopies.has(table.sheetCode)),
        copy.copyOrdinal,
        copy.sheetCopyId !== null,
        withCopies.has(table.sheetCode),
      ),
      groupNameValues: groupNameValuesOf(table, withCopies.has(table.sheetCode)),
      ordinal: table.sheetOrdinal,
      copyOrdinal: copy.copyOrdinal,
      sheetCopyId: copy.sheetCopyId,
      isCopyable: copy.isCopyable,
      tables: [],
    };

    group.tables.push(table);
    sheets.set(key, group);
  }

  return [...sheets.values()].sort((a, b) => a.ordinal - b.ordinal || a.copyOrdinal - b.copyOrdinal);
}
