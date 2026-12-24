import { useSyncExternalStore } from 'react';

/**
 * ✎ UAT 08.11: the "rows that need attention" store — with no dependency on the grid, so that the status line
 * of saving and the inspector (page chunk) do not pull in the grid code (`D-132`). It is filled by `DocumentGrid`
 * (`rowAttention.ts`).
 */

/** A row that needs attention (currently — only a lost reference to a lookup). */
export interface RowAttentionItem {
  /** `"{tableInstanceId}:{rowKey}"` — the item address in Issues. */
  readonly key: string;
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly rowKey: string;
  readonly rowLabel: string;
  /** Row number on screen (1-based); the service GUID key is shown to the person as "Row N". */
  readonly rowOrdinal?: number;
  /** Explanation in plain words (without "separate approval"). */
  readonly reason: string;
  /**
   * ✎ F13-p210: `Warning` — a validation warning (the permit does not cover months with only computed values):
   * not an error, blocks nothing; absent — a row with a lost reference (an error).
   */
  readonly severity?: 'Warning';
  /** Where "!" leads: for a warning — the validation item in Issues (`data-inspector-finding`); absent — `key`. */
  readonly focusKey?: string;
}

/** What is known about one table. */
export interface TableAttention {
  readonly tableInstanceId: number;
  /** Template table (address of validation findings); absent — unknown. */
  readonly tableDefId?: number;
  readonly periodKey: number;
  readonly rows: readonly RowAttentionItem[];
  /** Rows with a lost reference in the whole of a long table, when that is known: more than `rows` lists if there are very many. */
  readonly lostTotal?: number;
  /** The lost references of the rest of a long table could not be read: `rows` are of the loaded rows only, and Issues says so. */
  readonly lostUnread?: boolean;
  /** Closed columns (rejection `PeriodClosed`) — "January–August"; `null` — none. */
  readonly lockedMonths: string | null;
  /**
   * ✎ 12.11 (human, doc 96 T3_00): closed months — per row, not one sentence per table with raw column
   * headers. Absent — the old publisher (only `lockedMonths`), Issues shows the table's sentence.
   */
  readonly lockedRows?: readonly LockedRowItem[];
}

/** A row that has cells of closed months (rejection `PeriodClosed`). */
export interface LockedRowItem {
  /** `"{tableInstanceId}:{rowKey}:locked"` — the item address in Issues. */
  readonly key: string;
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly rowKey: string;
  /** Row name (`label`); `null` — none or equal to the code. */
  readonly rowName: string | null;
  /** Row number on screen (1-based): the service GUID key in the text is replaced by it ("Row 3 (name)"). */
  readonly rowOrdinal?: number;
  /** Months of the row's closed columns, 1..12, without repeats and in order. */
  readonly months: readonly number[];
  /** Periods of these months (`YYYYMM`), without repeats and in order, — for "Reopen … for this document…". */
  readonly periodKeys: readonly number[];
  /** The row's closed columns by header names — only in the expanded view. */
  readonly columns: string;
  /** The first closed column — where a click leads (as in a validation item). */
  readonly columnCode: string;
}

const tables = new Map<number, TableAttention>();
let snapshot: readonly TableAttention[] = [];
let focus: { readonly key: string; readonly seq: number } | null = null;
const listeners = new Set<() => void>();

function emit(): void {
  snapshot = [...tables.values()];
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** The table grid puts its state; `null` — removes it (unmount). The same object — no notification. */
export function publishTableAttention(tableInstanceId: number, value: TableAttention | null): void {
  const current = tables.get(tableInstanceId);
  if (value === null) {
    if (current === undefined) return;
    tables.delete(tableInstanceId);
  } else {
    if (current === value) return;
    tables.set(tableInstanceId, value);
  }
  emit();
}

/** The "!" mark next to the row label: asks Issues to open at this item. */
export function requestAttentionFocus(key: string): void {
  focus = { key, seq: (focus?.seq ?? 0) + 1 };
  emit();
}

/** Period tables with something that needs attention (rows or closed months). */
export function attentionForPeriod(all: readonly TableAttention[], periodKey: number): TableAttention[] {
  return all.filter(
    (table) =>
      table.periodKey === periodKey &&
      (table.rows.length > 0 || table.lockedMonths !== null || (table.lockedRows?.length ?? 0) > 0),
  );
}

/** Rows with a lost reference that are counted, but not listed. */
export function unlistedLostRows(table: TableAttention): number {
  return Math.max(0, (table.lostTotal ?? 0) - table.rows.filter((row) => row.severity !== 'Warning').length);
}

/** How many rows of the period need attention. */
export function attentionRowCount(all: readonly TableAttention[], periodKey: number): number {
  return attentionForPeriod(all, periodKey).reduce((sum, table) => sum + table.rows.length + unlistedLostRows(table), 0);
}

export function useTableAttention(): readonly TableAttention[] {
  return useSyncExternalStore(subscribe, () => snapshot, () => snapshot);
}

/**
 * ✎ F13-p210: a validation finding (Issues) that the grid shows on the row itself. The source is the validation result that
 * the document page already reads (`ValidationFindingDto`); there is no new request.
 */
export interface RowFinding {
  readonly tableDefId: number;
  readonly rowKey: string;
  readonly columnCode: string | null;
  /** Server text, already in the reader's language: permit, validity, months and what to do. */
  readonly message: string;
}

export interface PeriodRowFindings {
  readonly periodKey: number;
  readonly findings: readonly RowFinding[];
}

/** Rule (h): permit and months with data (`PermitCoverageIssues.RowRuleCode`). */
export const PermitValidityRule = 'PERMIT-VALIDITY';

/** A finding in the form the server returns it (a subset of `ValidationFindingDto`). */
interface FindingLike {
  readonly tableDefId: number;
  readonly rowKey: string | null;
  readonly columnCode: string | null;
  readonly ruleCode: string;
  readonly severity: string;
  readonly message: string;
}

/** Permit-rule warnings tied to a row (errors and findings without a row — no). */
export function permitRowWarningsOf(messages: readonly FindingLike[]): RowFinding[] {
  return messages.flatMap((finding) =>
    finding.ruleCode === PermitValidityRule && finding.severity === 'Warning' && finding.rowKey !== null && finding.tableDefId > 0
      ? [{ tableDefId: finding.tableDefId, rowKey: finding.rowKey, columnCode: finding.columnCode, message: finding.message }]
      : [],
  );
}

let rowFindings: PeriodRowFindings | null = null;

/** The document page puts the findings of the shown validation result; `null` — removes them. */
export function publishRowFindings(value: PeriodRowFindings | null): void {
  if (rowFindings === value) return;
  if (
    value !== null &&
    rowFindings !== null &&
    rowFindings.periodKey === value.periodKey &&
    rowFindings.findings.length === value.findings.length &&
    rowFindings.findings.every((finding, index) => {
      const next = value.findings[index];
      return (
        next !== undefined &&
        next.tableDefId === finding.tableDefId &&
        next.rowKey === finding.rowKey &&
        next.columnCode === finding.columnCode &&
        next.message === finding.message
      );
    })
  ) {
    return;
  }
  rowFindings = value;
  emit();
}

export function useRowFindings(): PeriodRowFindings | null {
  return useSyncExternalStore(subscribe, () => rowFindings, () => rowFindings);
}

/** Row labels known to the grids (`"{tableDefId}:{rowKey}"` → name), — for the finding's address in Issues. */
export function rowLabelsOf(all: readonly TableAttention[]): ReadonlyMap<string, string> {
  const labels = new Map<string, string>();
  for (const table of all) {
    if (table.tableDefId === undefined) continue;
    for (const row of table.rows) labels.set(`${String(table.tableDefId)}:${row.rowKey}`, row.rowLabel);
  }

  return labels;
}

export function useAttentionFocus(): { readonly key: string; readonly seq: number } | null {
  return useSyncExternalStore(subscribe, () => focus, () => focus);
}

/** For tests only: a clean store between tests. */
export function resetRowAttentionForTests(): void {
  tables.clear();
  focus = null;
  rowFindings = null;
  emit();
}
