import type { PermitColumn, PermitRow } from './columns';

/**
 * Column groups of a wide table (PM-06). A mirror of the mockup's `DefTable`
 * (`docs/design/permits/screens-permits.js`): "40 columns are not scary this way".
 *
 * Default rule: when columns are MORE than {@link WideThreshold}, groups with
 * {@link CollapseMinColumns} or more columns are collapsed. A collapsed group is one summary
 * column: Σ if ALL its columns are numeric, otherwise "…" (so as not to sum the unsummable).
 */

/** A table is "wide" if it has strictly more columns. */
export const WideThreshold = 12;

/** Minimum number of group columns for it to be collapsed by default. */
export const CollapseMinColumns = 5;

/** Mode of the "Grouped / All columns" toggle. */
export type ColumnMode = 'grouped' | 'all';

/** One visible element of a table row: a regular column or the summary of a collapsed group. */
export type VisibleItem =
  | { readonly kind: 'column'; readonly column: PermitColumn }
  | { readonly kind: 'summary'; readonly group: string; readonly columns: readonly PermitColumn[] };

/** Contiguous span of the top header row: a group (or `null` — columns without a group). */
export interface GroupSpan {
  readonly group: string | null;
  readonly span: number;
  /** Index of the first visible element of the span. */
  readonly start: number;
}

export function isWide(columns: readonly PermitColumn[]): boolean {
  return columns.length > WideThreshold;
}

/** Group names in order of first appearance. */
export function groupNames(columns: readonly PermitColumn[]): string[] {
  const seen = new Set<string>();
  const out: string[] = [];
  for (const column of columns) {
    if (column.group !== undefined && column.group !== '' && !seen.has(column.group)) {
      seen.add(column.group);
      out.push(column.group);
    }
  }
  return out;
}

/** How many columns each group has. */
export function groupSizes(columns: readonly PermitColumn[]): ReadonlyMap<string, number> {
  const sizes = new Map<string, number>();
  for (const column of columns) {
    if (column.group !== undefined && column.group !== '') {
      sizes.set(column.group, (sizes.get(column.group) ?? 0) + 1);
    }
  }
  return sizes;
}

/**
 * Which groups are collapsed initially: in a wide table — groups with ≥ 5 columns, in a narrow one — none
 * (it is fully visible, and there is nothing to hide there).
 */
export function defaultCollapsed(columns: readonly PermitColumn[]): Set<string> {
  return isWide(columns) ? collapsedForMode(columns, 'grouped') : new Set();
}

/**
 * The "Grouped / All columns" toggle: `grouped` collapses groups with ≥ 5 columns, `all` expands everything.
 * A mirror of the mockup's `setCollapsed(on)` — with the difference that here it is a pure function.
 */
export function collapsedForMode(columns: readonly PermitColumn[], mode: ColumnMode): Set<string> {
  if (mode === 'all') return new Set();
  const collapsed = new Set<string>();
  for (const [group, size] of groupSizes(columns)) {
    if (size >= CollapseMinColumns) collapsed.add(group);
  }
  return collapsed;
}

/** Collapse/expand one group (returns a new set). */
export function toggleGroup(collapsed: ReadonlySet<string>, group: string): Set<string> {
  const next = new Set(collapsed);
  if (next.has(group)) next.delete(group);
  else next.add(group);
  return next;
}

/**
 * Visible row elements. A collapsed group gives ONE element in place of its FIRST column; the rest
 * of this group's columns, even if scattered across the table, are not output separately.
 */
export function visibleItems(
  columns: readonly PermitColumn[],
  collapsed: ReadonlySet<string>,
): VisibleItem[] {
  const items: VisibleItem[] = [];
  const emitted = new Set<string>();

  for (const column of columns) {
    const group = column.group;
    if (group !== undefined && group !== '' && collapsed.has(group)) {
      if (!emitted.has(group)) {
        emitted.add(group);
        items.push({ kind: 'summary', group, columns: columns.filter((c) => c.group === group) });
      }
    } else {
      items.push({ kind: 'column', column });
    }
  }

  return items;
}

function groupOf(item: VisibleItem): string | null {
  if (item.kind === 'summary') return item.group;
  const group = item.column.group;
  return group !== undefined && group !== '' ? group : null;
}

/** Top header row: adjacent elements of one group merge into one span. */
export function groupSpans(items: readonly VisibleItem[]): GroupSpan[] {
  const spans: GroupSpan[] = [];
  let i = 0;
  while (i < items.length) {
    const group = groupOf(items[i]!);
    if (group === null) {
      spans.push({ group: null, span: 1, start: i });
      i += 1;
      continue;
    }
    let j = i;
    while (j < items.length && groupOf(items[j]!) === group) j += 1;
    spans.push({ group, span: j - i, start: i });
    i = j;
  }
  return spans;
}

/** Sum for a numeric column; non-numbers (strings, `null`) are not added. Extra float tails are trimmed. */
export function sumColumn(rows: readonly PermitRow[], code: string): number {
  let total = 0;
  for (const row of rows) {
    const value = row[code];
    if (typeof value === 'number' && Number.isFinite(value)) total += value;
  }
  return roundSum(total);
}

/**
 * Σ of a collapsed group for one row. `null` if the group has non-numeric columns: the sum of "selection +
 * number" means nothing, and "0" there would be an invention.
 */
export function summaryValue(row: PermitRow, columns: readonly PermitColumn[]): number | null {
  if (columns.length === 0 || !columns.every((column) => column.type === 'number')) return null;
  let total = 0;
  for (const column of columns) {
    const value = row[column.code];
    if (typeof value === 'number' && Number.isFinite(value)) total += value;
  }
  return roundSum(total);
}

/** `0.1 + 0.2` → `0.3`: totals are shown to people, not compared bitwise. */
function roundSum(value: number): number {
  return Number(value.toFixed(9));
}
