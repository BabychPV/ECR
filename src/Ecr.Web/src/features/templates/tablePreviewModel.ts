import type { TableDto } from '@/api/types';
import type { ConditionalFormatRuleDto } from './conditionalFormatApi';
import { AA, contrast } from '@/shared/theme/contrast';
import { themeSurface } from '@/shared/theme/theme';
import {
  firstMatchingRule,
  ruleFromWire,
  whyRuleIncomplete,
  type ConditionalRule,
} from './conditionalFormat';

/**
 * The template table preview in the constructor (`FR-2.6`): what the table will look like
 * with the current order of columns and rows, types, units and conditional
 * formatting by rules (`FR-2.7`). The model only — without React, so it can be
 * checked without the DOM; the render is `TablePreview.tsx` (⚠ a name other than `tablePreview`: the Windows build is case-insensitive) (a lazy chunk).
 *
 * ⛔ The preview writes nothing: it reads the version structure (`GET …/structure`, already in
 * the page cache) and the rules (`GET …/conditional-formats`).
 *
 * ⚠ The rules are checked by the same `firstMatchingRule` as in the rule
 * editor: the first complete column rule that fires wins.
 */

/** A preview column — in the order the grid will show it. */
export interface PreviewColumn {
  readonly code: string;
  readonly label: string;
  readonly dataType: string;
  readonly unitSymbol: string | null;
  readonly isRequired: boolean;
  readonly isReadOnly: boolean;
  /** The default column width, px (D-234); `null` — the default for the type. */
  readonly widthPx: number | null;
  /** Full column rules in priority order. */
  readonly rules: readonly ConditionalRule[];
}

/** A preview row; `depth` — nesting by `parentRowKey` (0 — the root). */
export interface PreviewRow {
  readonly rowKey: string;
  readonly label: string;
  readonly rowKind: string;
  readonly isReadOnly: boolean;
  readonly depth: number;
}

export interface TablePreviewModel {
  readonly columns: readonly PreviewColumn[];
  /** Hidden columns: not visible in the grid, so the preview only counts them. */
  readonly hiddenColumns: number;
  readonly rows: readonly PreviewRow[];
  /** More rows than shown (`MaxPreviewRows`). */
  readonly truncatedRows: number;
  /**
   * Rules of THIS table's columns that the preview does not show: the column is hidden,
   * the operator is unknown or the rule is incomplete. Rules of other tables of the version are not
   * counted — the rule set belongs to the version, not to the table.
   */
  readonly ignoredRules: number;
}

/**
 * The row limit in the preview. ⚠ The preview is about the look, not a full list:
 * a thousand rows in a dialog would add nothing but a delay of opening.
 */
export const MaxPreviewRows = 200;

function byOrdinal<T extends { readonly ordinal: number }>(key: (item: T) => string) {
  return (a: T, b: T): number => a.ordinal - b.ordinal || key(a).localeCompare(key(b));
}

/**
 * The table preview model.
 *
 * @param label The column/row label in the interface language (`localized`), passed
 *   from outside so that the module does not depend on the current language.
 */
export function buildTablePreview(
  table: Pick<TableDto, 'columns' | 'rows'>,
  rules: readonly ConditionalFormatRuleDto[],
  label: (l10n: TableDto['columns'][number]['headerL10n']) => string,
): TablePreviewModel {
  const visible = table.columns
    .filter((column) => !column.isHidden)
    .sort(byOrdinal((column) => column.code));
  const codes = new Set(visible.map((column) => column.code));
  const own = rules.filter((rule) => table.columns.some((column) => column.code === rule.columnCode));

  const complete = own
    .map(ruleFromWire)
    .filter((rule): rule is ConditionalRule => rule !== null && whyRuleIncomplete(rule) === null);
  const applied = complete.filter((rule) => codes.has(rule.columnCode));

  const columns = visible.map<PreviewColumn>((column) => ({
    code: column.code,
    label: label(column.headerL10n) || column.code,
    dataType: column.dataType,
    unitSymbol: column.unitSymbol,
    isRequired: column.isRequired,
    isReadOnly: column.isReadOnly,
    widthPx: column.widthPx ?? null,
    rules: applied.filter((rule) => rule.columnCode === column.code),
  }));

  const sortedRows = [...table.rows].sort(byOrdinal((row) => row.rowKey));
  const parentOf = new Map(sortedRows.map((row) => [row.rowKey, row.parentRowKey]));

  const depthOf = (rowKey: string): number => {
    // ⚠ Protection against a cycle in the data: the depth is not greater than the number of rows.
    let depth = 0;
    let parent = parentOf.get(rowKey) ?? null;
    while (parent !== null && parentOf.has(parent) && depth < sortedRows.length) {
      depth += 1;
      parent = parentOf.get(parent) ?? null;
    }
    return depth;
  };

  const rows = sortedRows.slice(0, MaxPreviewRows).map<PreviewRow>((row) => ({
    rowKey: row.rowKey,
    label: row.label?.trim() ? row.label : row.rowKey,
    rowKind: row.rowKind,
    isReadOnly: row.isReadOnly,
    depth: depthOf(row.rowKey),
  }));

  return {
    columns,
    hiddenColumns: table.columns.length - visible.length,
    rows,
    truncatedRows: Math.max(0, sortedRows.length - MaxPreviewRows),
    ignoredRules: own.length - applied.length,
  };
}

/** The cell look by a rule — an inline style for the preview. */
export interface CellLook {
  readonly backgroundColor?: string;
  readonly color?: string;
  readonly fontWeight?: 'bold';
}

const Hex = /^#[0-9a-fA-F]{6}$/;

/**
 * How a rule will colour a cell on the theme surface `surface`.
 *
 * ⚠ The same readability policy as in the grid (`cellAppearance.ts`, `X-10`):
 * the author's text colour only when it is readable (`AA.text`) on what is under
 * it; otherwise — the theme text colour that gives more contrast with the fill, or
 * none (the theme colour) if there is no fill.
 */
export function cellLook(rule: ConditionalRule | null, surface: string): CellLook {
  if (rule === null) return {};

  const fill = Hex.test(rule.backgroundHex) ? rule.backgroundHex : null;
  const foreground = Hex.test(rule.foregroundHex) ? rule.foregroundHex : null;
  const under = fill ?? surface;

  let color: string | undefined;
  if (foreground !== null && contrast(foreground, under) >= AA.text) color = foreground;
  else if (fill !== null) color = bestTextOn(fill);

  return {
    ...(fill === null ? {} : { backgroundColor: fill }),
    ...(color === undefined ? {} : { color }),
    ...(rule.isBold ? { fontWeight: 'bold' as const } : {}),
  };
}

function bestTextOn(fill: string): string {
  const dark = themeSurface.light.text;
  const light = themeSurface.light.body;

  return contrast(dark, fill) >= contrast(light, fill) ? dark : light;
}

/** The cell look of a column with a sample value (`null` — an empty cell). */
export function previewCellLook(column: PreviewColumn, sample: string | null, surface: string): CellLook {
  return cellLook(firstMatchingRule(column.rules, column.code, sample), surface);
}
