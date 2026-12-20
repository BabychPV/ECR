import { neutralizeFormula, unescapeFormula } from './formulaGuard';

export { neutralizeFormula, unescapeFormula };
/**
 * Parsing and building an Excel TSV buffer (RFC-4180 for cells with a line break, tab, quote).
 *
 * ⚠ Deliberately a separate module from `clipboard.ts` (route budget D-132): `clipboard.ts` pulls in
 * `edits.ts` -> `autosave.ts`, i.e. it statically enters the `DocumentPage` graph, while TSV is needed only by
 * the grid and the lookup constructor.
 */

/** The parsed buffer: rows x columns. */
export type ClipboardMatrix = string[][];

/**
 * The column separator in Excel.
 *
 * ⛔ Exactly tab, not semicolon. Excel puts `text/plain` with
 * tabs into the clipboard regardless of regional settings; a semicolon is the
 * separator in a CSV file, and confusing them means laying one row out into one
 * column.
 */
const ColumnSeparator = '\t';

/**
 * Parses an Excel clipboard buffer.
 *
 * ⚠ An empty trailing row is dropped: Excel ends the buffer with a line break, and
 * without this every paste would add an empty row at the bottom - silently and every time.
 */
export function parseClipboard(text: string): ClipboardMatrix {
  if (text.length === 0) return [];

  const normalized = text.replace(/\r\n/g, '\n').replace(/\r/g, '\n');
  // AN-39/L8-06: without quotes parsing is simple (the fast path, as it was).
  const rows: string[][] = normalized.includes('"')
    ? parseQuoted(normalized)
    : normalized.split('\n').map((row) => row.split(ColumnSeparator));

  while (rows.length > 0) {
    const last = rows[rows.length - 1];
    if (last?.length === 1 && last[0] === '') rows.pop();
    else break;
  }

  return rows.map((row) => row.map(unescapeFormula));
}

/**
 * TSV parsing per RFC-4180 (the way Excel puts cells with a line break, tab or quote).
 *
 * ⛔ Without this `"Boiler\nNo.2"<TAB>10` split into THREE rows: everything below shifted
 * and was written into other people's cells. A quote opens a field only at the START of a field; `""`
 * inside is one quote. A quote in the middle of a field (`5" pipe`) is an ordinary character.
 * Unclosed or not at the end of a field - read literally (as before the change).
 */
function parseQuoted(text: string): string[][] {
  const rows: string[][] = [];
  const n = text.length;
  let row: string[] = [];
  let i = 0;

  for (;;) {
    let field: string | null = null;

    if (text[i] === '"') {
      let j = i + 1;
      let buf = '';
      let closed = false;

      while (j < n) {
        if (text[j] === '"') {
          if (text[j + 1] === '"') {
            buf += '"';
            j += 2;
            continue;
          }

          closed = true;
          break;
        }

        buf += text[j];
        j++;
      }

      const next = text[j + 1];
      if (closed && (next === undefined || next === '\t' || next === '\n')) {
        field = buf;
        i = j + 1;
      }
    }

    if (field === null) {
      let end = i;
      while (end < n && text[end] !== '\t' && text[end] !== '\n') end++;
      field = text.slice(i, end);
      i = end;
    }

    row.push(field);

    if (i >= n) {
      rows.push(row);
      break;
    }

    if (text[i] === '\n') {
      rows.push(row);
      row = [];
    }

    i++;
    if (i >= n && text[i - 1] === '\n') break;
  }

  return rows;
}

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
