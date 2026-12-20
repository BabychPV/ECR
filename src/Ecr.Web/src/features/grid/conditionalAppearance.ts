import type { CellStyleDto, TableSliceDto } from '@/api/types';

/**
 * Conditional formatting on the live document grid (`FR-2.7`).
 *
 * The server computes the version's rules itself (`ConditionalFormatEvaluator`, the same
 * function as in the Excel export) and returns the READY result in the slice:
 * `TableSliceDto.cellFormats`, key `"{rowKey}:{columnCode}"` (`02-contracts.md`,
 * ✎ 2026-09-30). The client does not evaluate rules — it only paints cells with a key.
 * ⚠ The result is from the SAVED state: a not-yet-saved edit is repainted
 * after the slice is re-read.
 *
 * ⛔ The format is a LAYER on top of the author's style (`cellAppearance.ts`), not a third
 * mechanism alongside: it overrides in the column's `CellStyleDto` only what it
 * sets (fill, text colour, bold), and everything then goes the same way —
 * contrast for both themes, fill only on a cell without a state (`X-10`). So
 * an unsaved or locked cell stays recognizable even with a rule.
 *
 * ⚠ The module lives in the grid's lazy chunk: it is statically taken only by
 * `DocumentGrid`, so it does not widen the `DocumentPage` entry chunk (`D-132`).
 */

export type CellFormat = NonNullable<TableSliceDto['cellFormats']>[string];

/** Rule result for a cell; `null` — no rule fired. */
export function cellFormatOf(slice: Pick<TableSliceDto, 'cellFormats'>, key: string): CellFormat | null {
  return slice.cellFormats?.[key] ?? null;
}

/**
 * The author's style with the rule result applied. A rule sets only what it
 * sets: an empty colour keeps the author's colour, bold is added.
 */
export function withCellFormat(style: CellStyleDto | null | undefined, format: CellFormat): CellStyleDto {
  const base: CellStyleDto = style ?? {
    isBold: false,
    isItalic: false,
    foregroundArgb: null,
    backgroundArgb: null,
    horizontalAlign: null,
    verticalAlign: null,
    wrapText: false,
  };

  return {
    ...base,
    isBold: base.isBold || format.isBold,
    foregroundArgb: argbOfHex(format.foregroundHex) ?? base.foregroundArgb,
    backgroundArgb: argbOfHex(format.backgroundHex) ?? base.backgroundArgb,
  };
}

/**
 * `#rrggbb` → ARGB with the .NET `int` sign (opaque), a mirror of `hexOfArgb` in
 * `cellAppearance.ts`: `| 0` gives the same negative number as `StyleDef`.
 * Empty or not `#rrggbb` — `null` (theme colour).
 */
function argbOfHex(hex: string | null | undefined): number | null {
  if (hex === null || hex === undefined || !/^#[0-9a-fA-F]{6}$/.test(hex)) return null;

  return (0xff000000 | Number.parseInt(hex.slice(1), 16)) | 0;
}
