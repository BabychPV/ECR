import { useSyncExternalStore } from 'react';
import type { NeedsInputCell } from './needsInput';

/**
 * (b18 D-132: only state and subscriptions — the F8 traversal/steps are in `needsInputStore`, so that SheetStrip does not pull them into the route.)
 * ✎ DOCUX L2: empty required cells of ALL mounted grids of the sheet — one store.
 *
 * Why module-level and not page state: grids live in a lazy chunk (`SheetTables`, `D-132`), while the counter on the "Submit"
 * button (L9), F8 / Shift+F8 and ‹ › in each table's toolbar must see the same thing. Each grid publishes its
 * cells (`publishNeedsInput`) and removes them on unmount.
 *
 * ⚠ Only MOUNTED grids: a table far down the sheet is mounted on scroll, and the client does not yet know its empty cells.
 * The final word at submission belongs to the server (L6).
 */
export interface NeedsInputTable {
  readonly tableInstanceId: number;
  readonly tableDefId: number;
  readonly periodKey: number;
  /** Table order on the sheet (the F8 traversal moves to the next table). */
  readonly order: number;
  /** Offset of the rendered column: 1 when the grid has a row-label column. */
  readonly labelOffset: number;
  readonly cells: readonly NeedsInputCell[];
}

const tables = new Map<string, NeedsInputTable>();
/** ✎ DOCUX L9: after a submit attempt — a 2 px border on all empty required cells (until they are filled). */
let emphasized = false;
const listeners = new Set<() => void>();
let version = 0;

export function key(tableInstanceId: number, periodKey: number): string {
  return `${String(tableInstanceId)}:${String(periodKey)}`;
}

function notify(): void {
  version += 1;
  for (const listener of listeners) listener();
}

export function publishNeedsInput(table: NeedsInputTable): void {
  const id = key(table.tableInstanceId, table.periodKey);
  const known = tables.get(id);
  if (known !== undefined && sameCells(known, table)) return;
  tables.set(id, table);
  notify();
}

export function clearNeedsInput(tableInstanceId: number, periodKey: number): void {
  if (tables.delete(key(tableInstanceId, periodKey))) notify();
}

/** For tests: forget everything. */
export function resetNeedsInput(): void {
  tables.clear();
  emphasized = false;
  unmountedTables = 0;
  notify();
}

/** Strengthen the marks (Submit was tried with empty required cells); removed as soon as none remain. */
export function emphasizeNeedsInput(on: boolean): void {
  if (emphasized === on) return;
  emphasized = on;
  notify();
}

function isEmphasized(): boolean {
  return emphasized && allNeedsInput().length > 0;
}

/** Whether the marks are strengthened (2 px border), with a subscription. */
export function useNeedsInputEmphasis(): boolean {
  return useSyncExternalStore(subscribe, isEmphasized, isEmphasized);
}

function sameCells(a: NeedsInputTable, b: NeedsInputTable): boolean {
  if (a.order !== b.order || a.labelOffset !== b.labelOffset || a.tableDefId !== b.tableDefId) return false;
  if (a.cells.length !== b.cells.length) return false;

  return a.cells.every((cell, index) => {
    const other = b.cells[index];
    return other !== undefined && cell.rowKey === other.rowKey && cell.columnCode === other.columnCode && cell.level === other.level && (cell.ownerPeriodKey ?? null) === (other.ownerPeriodKey ?? null);
  });
}

export function ordered(): NeedsInputTable[] {
  return [...tables.values()].sort((a, b) => a.order - b.order || a.tableInstanceId - b.tableInstanceId);
}

/** A flat list in traversal order: table by table, row by row. */
export function allNeedsInput(): { readonly table: NeedsInputTable; readonly cell: NeedsInputCell }[] {
  return ordered().flatMap((table) => table.cells.map((cell) => ({ table, cell })));
}

export interface NeedsInputSummary {
  readonly count: number;
  readonly blocking: number;
  /** How many sheet tables are not yet mounted (the client does not know their empty cells — the server checks). */
  readonly unmountedTables: number;
}

/**
 * ✎ DOCUX L9: yearly layout — a MONTH is submitted: cells of its column and of columns without a month (shared by
 * the year) are counted; `null` — no filter (an ordinary document).
 */
export function inMonth(entry: { readonly cell: NeedsInputCell }, month: number | null): boolean {
  const owner = entry.cell.ownerPeriodKey ?? null;
  return month === null || owner === null || owner === month;
}

let unmountedTables = 0;
let cachedKey = '';
let cachedSummary: NeedsInputSummary = { count: 0, blocking: 0, unmountedTables: 0 };

function summaryFor(month: number | null): NeedsInputSummary {
  const key = `${String(version)}:${String(month)}`;
  if (cachedKey !== key) {
    const all = allNeedsInput().filter((entry) => inMonth(entry, month));
    cachedSummary = { count: all.length, blocking: all.filter((entry) => entry.cell.level === 'block').length, unmountedTables };
    cachedKey = key;
  }

  return cachedSummary;
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

/** How many empty required cells on the sheet (mounted grids), with a subscription. */
export function useNeedsInputSummary(month: number | null = null): NeedsInputSummary {
  const read = (): NeedsInputSummary => summaryFor(month);
  return useSyncExternalStore(subscribe, read, read);
}

let tablesSnapshot: readonly NeedsInputTable[] = [];
let tablesVersion = -1;

function readTables(): readonly NeedsInputTable[] {
  if (tablesVersion !== version) {
    tablesSnapshot = ordered();
    tablesVersion = version;
  }

  return tablesSnapshot;
}

/** ✎ D-584: empty required cells of mounted grids by table — for the inspector's Issues, with a subscription. */
export function useNeedsInputTables(): readonly NeedsInputTable[] {
  return useSyncExternalStore(subscribe, readTables, readTables);
}

/** ✎ DOCUX L9: how many sheet tables are not yet mounted (lazy scroll) — `SheetTables`. */
export function publishUnmountedTables(count: number): void {
  if (unmountedTables === count) return;
  unmountedTables = count;
  notify();
}

/** The current summary without a subscription (the "Submit" click handler). */
export function needsInputSummary(month: number | null = null): NeedsInputSummary {
  return summaryFor(month);
}

