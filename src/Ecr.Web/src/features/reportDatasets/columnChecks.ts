import type { DatasetColumnSpec } from './draftModel';

/**
 * Choosing dataset columns by checkboxes (bulk actions «delete / move selected»). This is not the matrix cell selection:
 * the choice here is a set of column codes, separate from the cells edited by the side panel.
 */
export type CheckedColumns = ReadonlySet<string>;

export const NoChecked: CheckedColumns = new Set<string>();

/** Sets or clears one checkbox. */
export function setChecked(current: CheckedColumns, code: string, on: boolean): CheckedColumns {
  if (current.has(code) === on) {
    return current;
  }

  const next = new Set(current);
  if (on) {
    next.add(code);
  } else {
    next.delete(code);
  }

  return next;
}

/**
 * A checkbox click. With Shift — sets or clears the whole range between the previously clicked one (`anchor`) and this one, in list
 * order; without Shift or without an anchor column — only one.
 */
export function applyCheck(
  current: CheckedColumns,
  columns: readonly DatasetColumnSpec[],
  anchor: string | null,
  code: string,
  on: boolean,
  shift: boolean,
): CheckedColumns {
  const to = columns.findIndex((column) => column.code === code);
  const from = shift && anchor !== null ? columns.findIndex((column) => column.code === anchor) : -1;
  if (to < 0 || from < 0) {
    return setChecked(current, code, on);
  }

  const next = new Set(current);
  for (let at = Math.min(from, to); at <= Math.max(from, to); at += 1) {
    const column = columns[at];
    if (column === undefined) {
      continue;
    }

    if (on) {
      next.add(column.code);
    } else {
      next.delete(column.code);
    }
  }

  return next;
}

export function allChecked(columns: readonly DatasetColumnSpec[]): CheckedColumns {
  return new Set(columns.map((column) => column.code));
}

/** Keeps in the selection only the columns still present in the description (a column could have been removed or renamed). */
export function pruneChecked(current: CheckedColumns, columns: readonly DatasetColumnSpec[]): CheckedColumns {
  if (current.size === 0) {
    return current;
  }

  const live = new Set(columns.map((column) => column.code));
  const kept = [...current].filter((code) => live.has(code));
  return kept.length === current.size ? current : new Set(kept);
}

/** Selected codes in the column list order. */
export function checkedInOrder(current: CheckedColumns, columns: readonly DatasetColumnSpec[]): string[] {
  return columns.filter((column) => current.has(column.code)).map((column) => column.code);
}
