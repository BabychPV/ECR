/**
 * C-1: protection against Excel formulas in the clipboard. A separate module without dependencies: it is used by both the grid
 * (`tsvClipboard`) and the dataset matrix, without pulling grid code into the shared chunk (budget PSS-20).
 */
const FORMULA_TRIGGERS = '=+-@\t\r';
/** An ordinary number: Excel reads it as a number, not a formula, so `'` is not needed. */
const PLAIN_NUMBER = /^-?\d+(?:[.,]\d+)?$/;

/** From the start of the field, skipping apostrophes, spaces and quotes, there is a formula trigger (mirror of `CsvFormat.StartsFormula`). */
function startsFormula(text: string): boolean {
  let i = 0;
  while (i < text.length && (text[i] === "'" || text[i] === ' ' || text[i] === '"')) i++;
  return i < text.length && FORMULA_TRIGGERS.includes(text[i] as string);
}

/**
 * C-1: Excel executes as a formula a cell starting with `= + - @ TAB CR`. The prefix `'` makes it text;
 * ordinary numbers (`-5`, `-0,25`) stay as they are. The reverse is {@link unescapeFormula}.
 */
export function neutralizeFormula(field: string): string {
  return startsFormula(field) && !PLAIN_NUMBER.test(field) ? `'${field}` : field;
}

/** Removes exactly one `'` put by {@link neutralizeFormula}: your own clipboard is pasted back unchanged. */
export function unescapeFormula(field: string): string {
  return field.startsWith("'") && startsFormula(field.slice(1)) ? field.slice(1) : field;
}
