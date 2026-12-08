import type { DatasetColumnSpec } from './draftModel';

/**
 * Вибір колонок набору прапорцями (масові дії «видалити / перемістити вибрані»). Це не виділення клітинок матриці:
 * вибір тут — множина кодів колонок, окрема від клітинок, які редагує бічна панель.
 */
export type CheckedColumns = ReadonlySet<string>;

export const NoChecked: CheckedColumns = new Set<string>();

/** Ставить чи знімає один прапорець. */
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
 * Клік по прапорцю. Зі Shift — ставить чи знімає весь діапазон між попереднім клікнутим (`anchor`) і цим, у порядку
 * переліку; без Shift або без опорної колонки — лише одну.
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

/** Лишає в виборі тільки колонки, що ще є в описі (колонку могли прибрати чи перейменувати). */
export function pruneChecked(current: CheckedColumns, columns: readonly DatasetColumnSpec[]): CheckedColumns {
  if (current.size === 0) {
    return current;
  }

  const live = new Set(columns.map((column) => column.code));
  const kept = [...current].filter((code) => live.has(code));
  return kept.length === current.size ? current : new Set(kept);
}

/** Вибрані коди в порядку переліку колонок. */
export function checkedInOrder(current: CheckedColumns, columns: readonly DatasetColumnSpec[]): string[] {
  return columns.filter((column) => current.has(column.code)).map((column) => column.code);
}
