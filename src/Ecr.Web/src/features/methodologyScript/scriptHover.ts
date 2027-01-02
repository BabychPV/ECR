import { language } from '@/shared/i18n';
import { catalogueCard, registryArgumentAt, withDescribed } from './scriptCatalogue';
import { scriptCompletions, type ScriptCompletionContext, type ScriptCompletionItem } from './scriptCompletion';

/**
 * F400: the card under the mouse, and the nearest names after a mistake. Both ask the list itself, so a card, a suggestion
 * and a hint can never say different things. Pure functions, without Monaco.
 */

type Base = Omit<ScriptCompletionContext, 'text' | 'offset'>;

export interface ScriptHover {
  readonly from: number;
  readonly to: number;
  readonly item: ScriptCompletionItem;
}

const isWord = (character: string | undefined): boolean => character !== undefined && /\w/.test(character);

/** What the word at the position is; `null` - the editor does not know it, and then it says nothing. */
export function scriptHoverAt(text: string, offset: number, base: Base): ScriptHover | null {
  let from = Math.min(offset, text.length);
  let to = from;
  while (from > 0 && isWord(text[from - 1])) from -= 1;
  while (isWord(text[to])) to += 1;
  if (from === to) return null;

  const word = text.slice(from, to);
  // ⚠ The end of the word: a list inside a literal is narrowed by what stands before the cursor.
  const item = namesOf(text, to, base).find((candidate) => candidate.label === word);
  return item === undefined || (item.documentation === undefined && item.detail === undefined && item.name === undefined)
    ? null
    : { from, to, item };
}

function namesOf(text: string, offset: number, base: Base): ScriptCompletionItem[] {
  return scriptCompletions({ ...base, text, offset }).filter((item) => item.kind !== 'snippet' && item.kind !== 'keyword');
}

/**
 * What is known at the place, with the fields of the registry of the call around it: `ROW.` needs them, and the person may have
 * named the registry a moment ago.
 */
export async function withFieldsAt<T extends Base>(text: string, offset: number, base: T): Promise<T> {
  const code = registryArgumentAt(text.slice(0, offset))?.code;
  const entry = code === undefined ? undefined : base.catalogue?.find((candidate) => candidate.registryCode === code);
  if (entry === undefined || entry.fields.length > 0 || base.describe === undefined) return base;
  return { ...base, catalogue: withDescribed(base.catalogue ?? [], [await base.describe(entry)]) };
}

/** The card of an entry with the fields of the thing; `undefined` - the entry is not of the catalogue. */
export async function fullCard(item: ScriptCompletionItem, base: Base): Promise<string | undefined> {
  const entry = item.address === undefined ? undefined : base.catalogue?.find((candidate) => candidate.address === item.address);
  if (entry === undefined || base.describe === undefined) return item.documentation;
  return catalogueCard(await base.describe(entry));
}

/** Codes of diagnostics that mean "there is no such name". */
const NameMistakes: ReadonlySet<string> = new Set([
  'unknownName', 'unknownFunction', 'unknownTableAlias', 'unknownColumn', 'registryFieldUnknown', 'unknownRegistry', 'unknownStream',
]);

interface Mistake {
  readonly code: string;
  readonly line: number;
  readonly column: number;
  readonly length: number;
}

/** Up to three names close to the mistaken one, the closest first; empty - nothing is close enough. */
export function nearestNames(mistake: Mistake, text: string, base: Base): readonly string[] {
  if (!NameMistakes.has(mistake.code)) return [];

  let start = 0;
  for (let line = 1; line < mistake.line; line += 1) {
    const next = text.indexOf('\n', start);
    if (next < 0) return [];
    start = next + 1;
  }
  const from = start + mistake.column - 1;
  const name = /\w+(?=\W*$)/.exec(text.slice(from, from + mistake.length))?.[0];
  if (name === undefined || name.length < 3) return [];

  // The list as it is before the name is typed, so that nothing is narrowed by the mistake.
  const at = text.lastIndexOf(name, from + mistake.length - name.length);
  const limit = name.length < 6 ? 1 : 2;
  const wanted = name.toLowerCase();
  return namesOf(text, at, base)
    .filter((item) => item.unusable !== true && item.label !== name)
    .map((item) => ({ label: item.label, far: distance(wanted, item.label.toLowerCase(), limit) }))
    .filter((candidate) => candidate.far <= limit)
    .sort((a, b) => a.far - b.far || a.label.localeCompare(b.label, language()))
    .slice(0, 3)
    .map((candidate) => candidate.label);
}

/** Edits between two words; two neighbours in the wrong order are one edit. More than the limit is only told as more. */
function distance(a: string, b: string, limit: number): number {
  if (Math.abs(a.length - b.length) > limit) return limit + 1;

  let before: number[] = [];
  let previous = Array.from({ length: b.length + 1 }, (_, j) => j);
  for (let i = 1; i <= a.length; i += 1) {
    const current = [i];
    for (let j = 1; j <= b.length; j += 1) {
      const same = a[i - 1] === b[j - 1];
      let best = Math.min((previous[j] ?? 0) + 1, (current[j - 1] ?? 0) + 1, (previous[j - 1] ?? 0) + (same ? 0 : 1));
      if (i > 1 && j > 1 && a[i - 1] === b[j - 2] && a[i - 2] === b[j - 1]) best = Math.min(best, (before[j - 2] ?? 0) + 1);
      current.push(best);
    }
    before = previous;
    previous = current;
  }
  return previous[b.length] ?? limit + 1;
}
