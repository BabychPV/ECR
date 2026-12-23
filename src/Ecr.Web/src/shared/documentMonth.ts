/**
 * Address parameters that name a MONTH of a document, for links «this document, this month».
 *
 * ⛔ `periodKey` alone does not name January of a yearly document: the year is one copy with the first month as its key, so the page opened
 * without any month has the same address. `focusMonth` says that the month was meant; the page keeps the chosen month there. A document with a
 * copy per month needs only `periodKey` and drops the other one.
 */
export function monthParams(periodKey: number): { readonly periodKey: string; readonly focusMonth: string } {
  return { periodKey: String(periodKey), focusMonth: String(periodKey % 100) };
}

/** The same as text of an address: `periodKey=202611&focusMonth=11`. */
export function monthQuery(periodKey: number): string {
  return new URLSearchParams(monthParams(periodKey)).toString();
}
