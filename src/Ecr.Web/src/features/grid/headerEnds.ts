/**
 * fx-small-findings AC-3: headers of one table that start alike and differ only at the end («Running hours of the pump, month 2» and
 * «…, month 3»). In a narrow column the end was cut, so all of them read the same. Such a header is drawn in two pieces: the start
 * gives way with an ellipsis, the end that tells the columns apart stays whole.
 */

/** A shorter header fits one line of an ordinary column: nothing to protect. */
const LongHeader = 14;

/** Fewer equal characters at the start are a coincidence of words, not a series. */
const SharedStart = 8;

/** A longer end would itself be cut: then the ordinary two lines tell more. */
const LongestEnd = 16;

function sharedStart(a: string, b: string): number {
  const max = Math.min(a.length, b.length);
  let at = 0;
  while (at < max && a[at] === b[at]) at += 1;

  return at;
}

/** Header → where its own end starts; a header that isn't here is drawn as before. */
export function headerEnds(headers: readonly string[]): ReadonlyMap<string, number> {
  const sorted = [...new Set(headers)].sort();
  const ends = new Map<string, number>();

  sorted.forEach((header, index) => {
    if (header.length <= LongHeader) return;
    // Sorted: the header that shares the longest start stands next to this one.
    const shared = Math.max(
      ...[sorted[index - 1], sorted[index + 1]].map((other) => (other === undefined ? 0 : sharedStart(header, other))),
    );
    if (shared < SharedStart || shared >= header.length) return;

    // The end starts with a whole word: «month 11», not «1».
    const words = header.slice(0, shared).split(' ');
    const last = words.length > 1 ? words.slice(0, -1).join(' ').length : shared;
    const from = previousWord(header, last);
    const start = lengthOfEnd(header, from) <= LongestEnd ? from : last;
    if (start > 0 && lengthOfEnd(header, start) <= LongestEnd) ends.set(header, start);
  });

  return ends;
}

const lengthOfEnd = (header: string, from: number): number => header.slice(from).trim().length;

/** One word more («month 3», not a lone «3») when the end is only a number. */
function previousWord(header: string, from: number): number {
  if (/\p{L}/u.test(header.slice(from))) return from;
  const space = header.slice(0, from).lastIndexOf(' ');

  return space > 0 ? space : from;
}
