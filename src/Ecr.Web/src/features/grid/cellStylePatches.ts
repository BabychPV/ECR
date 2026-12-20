import type { PatchCellStylesResponse, TableSliceDto } from '@/api/types';
import { isHexColour } from '@/shared/theme/cellPalette';
import { cellKey } from './permissions';
import type { CellStylePatch, UserCellFormat } from './userCellStyle';

/*
 * ⛔ Grid chunk budget (`check-bundle-budget.mjs`): writing a user color (L4) — batches, request check,
 * optimistic cache and rollback of refused cells. Nothing in the grid chunk imports it statically: `useCellStyles`
 * loads the `cellStylesMutation.ts` module (and this one with it) at the moment of the first write.
 */

/** Write batch size: with headroom under the server ceiling, batches go sequentially. */
export const CellStyleChunkSize = 1000;

export function chunkPatches<T>(items: readonly T[], size: number = CellStyleChunkSize): T[][] {
  const chunks: T[][] = [];

  for (let i = 0; i < items.length; i += size) chunks.push(items.slice(i, i + size));

  return chunks;
}

/** Color in the request — only `#rrggbb`, `""` (clear) or "do not touch". */
export function isValidPatch(patch: CellStylePatch): boolean {
  return [patch.backgroundHex, patch.foregroundHex].every(
    (color) => color === undefined || color === null || color === '' || isHexColour(color),
  );
}

/** Slice cache after optimistic application of a write (server semantics: `null` — do not touch, `""` — clear). */
export function applyStylePatches(slice: TableSliceDto, patches: readonly CellStylePatch[]): TableSliceDto {
  const next: Record<string, UserCellFormat> = { ...(slice.cellStyles ?? {}) };

  for (const patch of patches) {
    const key = cellKey(patch.rowKey, patch.columnCode);
    const before: UserCellFormat = next[key] ?? { backgroundHex: null, foregroundHex: null, isBold: false };
    const pick = (value: string | null | undefined, old: string | null): string | null =>
      value === undefined || value === null ? old : value === '' ? null : value;
    const merged: UserCellFormat = {
      backgroundHex: pick(patch.backgroundHex, before.backgroundHex),
      foregroundHex: pick(patch.foregroundHex, before.foregroundHex),
      isBold: patch.isBold ?? before.isBold,
    };

    if (merged.backgroundHex === null && merged.foregroundHex === null && !merged.isBold) delete next[key];
    else next[key] = merged;
  }

  return { ...slice, cellStyles: next };
}

/**
 * Keys of cells that the client optimistically painted but the server refused in a partial refusal of the area (`scope`);
 * `null` — the response cannot be reduced to the cache (counters diverged or refused cells cannot be determined unambiguously).
 *
 * In the response the server gives only COUNTERS (`deniedByReason`), not cells. But a cell's refusal reason is the same value
 * that lies in `slice.cellPermissions[cell]` (`LockedByOwner` etc.): optimistic cells with such a reason are considered
 * refused, and the response is reduced to the cache only when the rest (`applied + reset + skipped`) equals the number of
 * the remaining optimistic cells. Otherwise — `null`, a re-read.
 */
export function deniedCellKeys(
  slice: Pick<TableSliceDto, 'cellPermissions'>,
  cells: readonly Pick<CellStylePatch, 'rowKey' | 'columnCode'>[],
  response: PatchCellStylesResponse,
): string[] | null {
  const allowed = response.appliedCells + response.resetCells + (response.skippedCells ?? 0);
  const reasons = response.deniedByReason ?? {};
  const painted: string[] = [];
  const perReason = new Map<string, number>();

  for (const cell of cells) {
    const key = cellKey(cell.rowKey, cell.columnCode);
    const permission = slice.cellPermissions[key];

    if (permission === undefined || reasons[permission] === undefined) continue;

    painted.push(key);
    perReason.set(permission, (perReason.get(permission) ?? 0) + 1);
  }

  // Allowed by the server == painted by the client minus refused, and refused reasons are no more than the server named
  // (the other refused cells are outside the optimistics: the client did not paint them, e.g. columns with `styleAccess`).
  if (allowed !== cells.length - painted.length) return null;
  if (painted.length > (response.deniedCells ?? 0)) return null;

  for (const [reason, count] of perReason) if (count > (reasons[reason] ?? 0)) return null;

  return painted;
}

/** Returns the styling of the given cells to the `previous` value (none there — clears): rollback of server-refused cells. */
export function revertCellStyles(
  slice: TableSliceDto,
  keys: readonly string[],
  previous: Pick<TableSliceDto, 'cellStyles'> | undefined,
): TableSliceDto {
  const next: Record<string, UserCellFormat> = { ...(slice.cellStyles ?? {}) };

  for (const key of keys) {
    const before = previous?.cellStyles?.[key];

    if (before === undefined) delete next[key];
    else next[key] = before;
  }

  return { ...slice, cellStyles: next };
}
