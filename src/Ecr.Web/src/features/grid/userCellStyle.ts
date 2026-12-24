import type { CellFormatDto, CellStyleChange, CellStyleDto, TableSliceDto } from '@/api/types';
import { cellAppearanceOf } from './cellAppearance';
import { luminance } from '@/shared/theme/contrast';
import { isHexColour } from '@/shared/theme/cellPalette';
import { withCellFormat } from './conditionalAppearance';

/**
 * User cell colour "as in Excel" (L4): fill, text colour and weight
 * that a person applies to the selection from the grid toolbar.
 *
 * Contract (CELL-STYLE L3a, `schema.d.ts`): `TableSliceDto.cellStyles` — key
 * `"{rowKey}:{columnCode}"`, value — `CellFormatDto`; write —
 * `PATCH /documents/{id}/tables/{tid}/cell-styles` with `PatchCellStylesRequest`.
 *
 * Layers: column < row < user < CONDITIONAL FORMAT < state (Audit decision
 * 12.10, as in Excel: a rule overrides a manual fill). Everything else goes by the same
 * path as the author style and CF (`cellAppearanceOf`): contrast for both themes,
 * fill only where `cellEditors.css` allows it.
 */
export type UserCellFormat = Pick<CellFormatDto, 'backgroundHex' | 'foregroundHex' | 'isBold'>;

/** One cell of the write: `undefined`/`null` — do not touch; `""` — clear; `#rrggbb` — set. */
export type CellStylePatch = Pick<CellStyleChange, 'rowKey' | 'columnCode' | 'backgroundHex' | 'foregroundHex' | 'isBold'>;

/** Colour application scope: selection or extension to row/column/table. */
export type StyleScope = 'selection' | 'row' | 'column' | 'table';

export const StyleScopes: readonly StyleScope[] = ['selection', 'row', 'column', 'table'];

/**
 * "Row" layer: the template row style (`RowDto.style`) on top of the column style. Row colour/alignment
 * overrides the column, weight/italic/wrap — are added.
 */
export function withRowStyle(column: CellStyleDto | null | undefined, row: CellStyleDto | null | undefined): CellStyleDto | null {
  if (row === null || row === undefined) return column ?? null;
  if (column === null || column === undefined) return row;

  return {
    ...column,
    isBold: column.isBold || row.isBold,
    isItalic: column.isItalic || row.isItalic,
    wrapText: column.wrapText || row.wrapText,
    foregroundArgb: row.foregroundArgb ?? column.foregroundArgb,
    backgroundArgb: row.backgroundArgb ?? column.backgroundArgb,
    horizontalAlign: row.horizontalAlign ?? column.horizontalAlign,
    verticalAlign: row.verticalAlign ?? column.verticalAlign,
  };
}

/** WCAG relative luminance above which the header fill is considered "light" (Audit decision: #C6D9F1 L≈0.68 — yes, #FFC000 L≈0.58 — no). */
export const LightHeaderLuminance = 0.6;

/** Light header fill: in Dark it maps to the `--ecr-sunken` token (mockup D15-01). */
export function isLightHeaderFill(fill: string): boolean {
  return isHexColour(fill) && luminance(fill) >= LightHeaderLuminance;
}

/** Header cell properties from `TableSliceDto.headerStyle` (class + variables, as for cells). */
export function headerStyleProps(style: CellStyleDto | null | undefined): { class: string; style: Record<string, string> } | null {
  const appearance = cellAppearanceOf(style);

  if (appearance === undefined) return null;

  const vars: Record<string, string> = {};
  for (const [name, value] of Object.entries(appearance)) {
    if (name.startsWith('--') && typeof value === 'string') vars[name] = value;
  }
  if (appearance.fontWeight === 'bold') vars['--ecr-header-weight'] = 'bold';
  if (appearance.fontStyle === 'italic') vars['--ecr-header-style'] = 'italic';

  const fill = vars['--ecr-cell-fill'];
  // ⚠ Header only: user cell fills (`cellStyles`) are not touched in Dark.
  const light = typeof fill === 'string' && isLightHeaderFill(fill);

  return { class: light ? 'ecr-header-styled ecr-header-fill-light' : 'ecr-header-styled', style: vars };
}

export function userStyleOf(slice: Pick<TableSliceDto, 'cellStyles'>, key: string): UserCellFormat | null {
  const found = slice.cellStyles?.[key];

  if (found === undefined) return null;

  return found.backgroundHex === null && found.foregroundHex === null && !found.isBold ? null : found;
}

/** Style with the user formatting applied (colour, weight — from the server). */
export function withUserStyle(
  style: Parameters<typeof withCellFormat>[0],
  format: UserCellFormat,
): ReturnType<typeof withCellFormat> {
  return withCellFormat(style, {
    backgroundHex: format.backgroundHex,
    foregroundHex: format.foregroundHex,
    isBold: format.isBold,
  });
}

export { StandardColours, ThemeColours, ThemeShades, isHexColour } from '@/shared/theme/cellPalette';
// ✎ Grid chunk budget: the colour write (optimistic update, batches, rollback) lives in `cellStylePatches.ts`, loaded only by
// `useCellStyles` during a write, and which cells may be painted in `colourScope.ts`, which comes with the menu; here — only what is needed for display.
