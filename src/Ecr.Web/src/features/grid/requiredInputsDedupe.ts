import type { RequiredInputCell } from '@/api/client';

// ✎ doc-header-1366-4: a separate small module so the grid does not statically pull in all of `requiredInputsAlert` (budget PSS-20).
/** Requirements without repeats (row + column), methodologies merged. */
export function dedupeRequiredInputs(cells: readonly RequiredInputCell[]): RequiredInputCell[] {
  const byCell = new Map<string, RequiredInputCell>();
  for (const cell of cells) {
    const key = `${cell.rowKey}\u0000${cell.columnCode}`;
    const known = byCell.get(key);
    if (known === undefined) {
      byCell.set(key, cell);
      continue;
    }

    const merged = [...(known.methodologies ?? [])];
    for (const code of cell.methodologies ?? []) if (!merged.includes(code)) merged.push(code);
    byCell.set(key, { ...known, methodologies: merged });
  }

  return [...byCell.values()];
}
