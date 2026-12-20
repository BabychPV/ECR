import type { ColumnRegular } from '@revolist/revogrid';
import type { ColumnDto } from '@/api/types';
import { isNumericColumn } from './cellValue';

/**
 * Pinned (frozen) key columns of the document grid.
 *
 * Wide sheets (HSE401 - 63 columns) lose the columns that identify the row when scrolled
 * right. RevoGrid pins columns natively: `pin: 'colPinStart'` on
 * `ColumnRegular`; pinned columns live in their OWN viewport, separate from `rgCol`.
 *
 * ⚠ Everywhere here `count` is the number of pinned GRID columns, i.e. including the row-label
 * column (`__rowLabel`) if there is one. The FIRST `count` columns are always pinned, so the global
 * column order (aria-colindex, selection indices) does not change.
 *
 * ⛔ A pure module: default rules, limits and `pin` overlays are checked without
 * the grid (`frozenColumns.test.ts`). RevoGrid event -> global column index is in `selection.ts`.
 */

/** At most how many DATA columns are pinned by default. */
export const MaxDefaultFrozenDataColumns = 4;

/**
 * How many pixels the pinned part (with the label column) may occupy by default.
 *
 * ⚠ The pinned part does not scroll: if it takes half the screen, nothing is left for the
 * scrollable rest. This is a ceiling ONLY for the default choice; an explicit user choice is not limited by it.
 */
export const MaxDefaultFrozenWidthPx = 600;

/**
 * The default pinning applies only to WIDE tables: with fewer data columns nothing is pinned.
 * On a table with 3-5 columns it is pointless (nothing to scroll). An explicit user choice applies on any.
 */
export const MinDataColumnsForDefaultFreeze = 12;

/** How many leading columns the "Freeze columns" dropdown offers. */
export const MaxFrozenChoices = 8;

/** Dropdown value for "Default". */
export const FrozenDefaultChoice = 'default';

/** Dropdown value for "None". */
export const FrozenNoneChoice = '0';

/** What must be known about a data column to decide whether to pin it. */
export interface FrozenColumnProbe {
  readonly numeric: boolean;
  readonly width: number;
  /** TOP-level header group; `null` - a column without a group. */
  readonly groupId: number | null;
}

interface GroupLike {
  readonly id: number;
  readonly parentId?: number | null;
}

/** Id of the top-level group for the column's deepest group; `null` - no group. */
export function topGroupIdOf(
  groupId: number | null | undefined,
  groups: readonly GroupLike[] | null | undefined,
): number | null {
  if (groupId === null || groupId === undefined || groups === null || groups === undefined) return null;

  const byId = new Map(groups.map((group) => [group.id, group] as const));
  const seen = new Set<number>();
  let current = byId.get(groupId);
  if (current === undefined) return null;

  while (current.parentId !== null && current.parentId !== undefined && !seen.has(current.id)) {
    seen.add(current.id);
    const parent = byId.get(current.parentId);
    if (parent === undefined) break;
    current = parent;
  }

  return current.id;
}

/** Slice columns -> data for the pinning decision. */
export function frozenProbesOf(
  columns: readonly ColumnDto[],
  groups: readonly GroupLike[] | null | undefined,
  widthOf: (column: ColumnDto) => number,
): FrozenColumnProbe[] {
  return columns.map((column) => ({
    numeric: isNumericColumn(column),
    width: widthOf(column),
    groupId: topGroupIdOf(column.headerGroupId, groups),
  }));
}

/** Number of pinned columns within `0..total-1`: at least one column stays scrollable. */
export function clampFrozenCount(count: number, totalColumns: number): number {
  if (!Number.isFinite(count) || totalColumns <= 1) return 0;

  return Math.max(0, Math.min(Math.trunc(count), totalColumns - 1));
}

/**
 * Default number of pinned columns (including the label column).
 *
 * Rule: the label column (if any) + the leading run of NON-numeric data columns (Lookup/Text/...),
 * stopping at the first numeric one; no more than `MaxDefaultFrozenDataColumns` data columns and no wider than
 * `MaxDefaultFrozenWidthPx`. If the leading run covers ALL columns (no numeric ones), only
 * the label column is pinned (or nothing) - pinning "everything" is pointless.
 *
 * ⚠ The boundary does not cut a top-level header group: if the last pinned column and the next one
 * belong to the same group, pinning backs off to the start of that group (the group stays whole in one
 * viewport, its label is not split in two).
 */
export function defaultFrozenCount(
  hasRowLabel: boolean,
  probes: readonly FrozenColumnProbe[],
  labelWidth = 0,
): number {
  const total = (hasRowLabel ? 1 : 0) + probes.length;
  const labelCount = hasRowLabel ? 1 : 0;

  if (probes.length < MinDataColumnsForDefaultFreeze) return 0;

  let run = 0;
  while (run < probes.length && probes[run]?.numeric === false) run += 1;
  if (run === probes.length) return clampFrozenCount(labelCount, total);

  let lead = 0;
  let width = hasRowLabel ? labelWidth : 0;
  while (lead < run && lead < MaxDefaultFrozenDataColumns) {
    const next = width + (probes[lead]?.width ?? 0);
    if (next > MaxDefaultFrozenWidthPx) break;
    width = next;
    lead += 1;
  }

  while (lead > 0) {
    const last = probes[lead - 1]?.groupId ?? null;
    const following = probes[lead]?.groupId ?? null;
    if (last === null || last !== following) break;
    lead -= 1;
  }

  return clampFrozenCount(labelCount + lead, total);
}

/** Resulting number: the user's choice (if any) or the default, within the grid. */
export function resolveFrozenCount(override: number | undefined, defaultCount: number, totalColumns: number): number {
  return clampFrozenCount(override ?? defaultCount, totalColumns);
}

/** The first `count` columns get `pin: 'colPinStart'`; the rest are untouched. */
export function applyFrozenColumns(columns: readonly ColumnRegular[], count: number): ColumnRegular[] {
  if (count <= 0) return columns as ColumnRegular[];

  return columns.map((column, index) => (index < count ? { ...column, pin: 'colPinStart' as const } : column));
}

/** Dropdown item. */
export interface FrozenChoice {
  /** `default`, `0` (None) or the number of columns (string) including the label column. */
  readonly value: string;
  /** For "Up to column X" items: the column header; `null` - for service items. */
  readonly columnName: string | null;
}

/**
 * Choice items: None, "up to column X" for the first `MaxFrozenChoices` columns, Default.
 * The last column is not offered (at least one stays scrollable).
 */
export function frozenChoices(columnNames: readonly string[]): FrozenChoice[] {
  const upTo = Math.min(MaxFrozenChoices, Math.max(0, columnNames.length - 1));
  const choices: FrozenChoice[] = [{ value: FrozenDefaultChoice, columnName: null }, { value: FrozenNoneChoice, columnName: null }];

  for (let index = 1; index <= upTo; index += 1) {
    choices.push({ value: String(index), columnName: columnNames[index - 1] ?? '' });
  }

  return choices;
}

/** Dropdown value for the user's current choice. */
export function frozenChoiceValue(override: number | undefined, totalColumns: number): string {
  if (override === undefined) return FrozenDefaultChoice;

  return String(clampFrozenCount(override, totalColumns));
}

/** Dropdown value -> user's choice; `undefined` - "Default". */
export function frozenOverrideOfChoice(value: string | null): number | undefined {
  if (value === null || value === FrozenDefaultChoice) return undefined;

  const parsed = Number.parseInt(value, 10);

  return Number.isInteger(parsed) && parsed >= 0 ? parsed : undefined;
}
