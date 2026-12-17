/**
 * C-1: захист від формул Excel у буфері обміну. Окремий модуль без залежностей: його бере і сітка
 * (`tsvClipboard`), і матриця наборів даних, не тягнучи код сітки в спільний чанк (бюджет PSS-20).
 */
const FORMULA_TRIGGERS = '=+-@\t\r';
/** Звичайне число: Excel читає його числом, а не формулою, тож `'` не потрібен. */
const PLAIN_NUMBER = /^-?\d+(?:[.,]\d+)?$/;

/** З початку поля, пропустивши апострофи, пробіли й лапки, стоїть тригер формули (дзеркало `CsvFormat.StartsFormula`). */
function startsFormula(text: string): boolean {
  let i = 0;
  while (i < text.length && (text[i] === "'" || text[i] === ' ' || text[i] === '"')) i++;
  return i < text.length && FORMULA_TRIGGERS.includes(text[i] as string);
}

/**
 * C-1: Excel виконує як формулу комірку, що починається з `= + - @ TAB CR`. Префікс `'` робить її текстом;
 * звичайні числа (`-5`, `-0,25`) лишаються як є. Зворотне — {@link unescapeFormula}.
 */
export function neutralizeFormula(field: string): string {
  return startsFormula(field) && !PLAIN_NUMBER.test(field) ? `'${field}` : field;
}

/** Знімає рівно один `'`, поставлений {@link neutralizeFormula}: власний буфер вставляється назад без змін. */
export function unescapeFormula(field: string): string {
  return field.startsWith("'") && startsFormula(field.slice(1)) ? field.slice(1) : field;
}
