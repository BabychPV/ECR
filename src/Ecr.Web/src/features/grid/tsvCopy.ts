import { neutralizeFormula } from './formulaGuard';
import type { ClipboardMatrix } from './tsvClipboard';

// Apart from `tsvClipboard.ts` (grid chunk budget): the `copy` event needs the text at once, parsing a paste is loaded separately.

const ColumnSeparator = '\t';

/** A field that Excel puts in quotes: tab, line break or quote inside. */
function quoteField(raw: string): string {
  const field = neutralizeFormula(raw);
  return /[\t\n\r"]/.test(field) ? `"${field.replace(/"/g, '""')}"` : field;
}

/**
 * Builds the buffer in the format Excel accepts.
 *
 * ⚠ The trailing line break is mandatory: without it Excel pastes the last
 * row into the current cell instead of the next one - a one-row shift that
 * is not noticed right away.
 */
export function toClipboard(matrix: ClipboardMatrix): string {
  return matrix.map((row) => row.map(quoteField).join(ColumnSeparator)).join('\n') + '\n';
}
