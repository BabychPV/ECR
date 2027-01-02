import { getRegistryRows, type RegistryRow } from './api';

/** What is stored now in a field that the person has changed too. `mine` is not given where the page has no name for the typed value. */
export interface StoredNow {
  readonly entry: string;
  /** The name of the field; `null` - the entry is not there any more, the change of it is dropped. */
  readonly field: string | null;
  readonly now: string;
  readonly mine?: string;
}

/** The most entries read at once; the rest stay marked as changed and are read by the next press. */
const ReadAtOnce = 200;

/** Keys of the rows of a batch report that the server refused because somebody else has changed the entry since. */
export function changedRowKeys(problems: ReadonlyMap<string, readonly { readonly messageKey: string }[]>): string[] {
  return [...problems].filter(([, list]) => list.some((p) => p.messageKey.startsWith('err.ECR-REG-4093.'))).map(([key]) => key);
}

/** The entries as they are stored now, in one request. An entry that is not there is left out of the answer; `asked` - which ones were read. */
export async function readStoredNow(
  code: string,
  asOf: string | null,
  ids: readonly number[],
): Promise<{ readonly asked: readonly number[]; readonly rows: ReadonlyMap<number, RegistryRow> }> {
  const asked = ids.slice(0, ReadAtOnce);
  const page = await getRegistryRows(code, { ...(asOf ? { asOf } : {}), ids: asked, limit: ReadAtOnce });
  return { asked, rows: new Map(page.items.map((row) => [row.id, row])) };
}

/**
 * The typed values over the values stored now: one that equals the stored one is no change any more, the others stay. `both` - fields stored with
 * another value than at the opening, where the save would write the typed one over it. An unknown opening value (`was` without the field) counts
 * as another one: better named once more than written over in silence.
 */
export function keepTyped<V extends string | null>(
  was: Readonly<Record<string, string | null | undefined>> | undefined,
  typed: Readonly<Record<string, V>>,
  now: Readonly<Record<string, string | null | undefined>>,
): { readonly values: Record<string, V>; readonly both: readonly string[] } {
  const values: Record<string, V> = {};
  const both: string[] = [];
  for (const [field, mine] of Object.entries(typed) as [string, V][]) {
    const stored = now[field] ?? '';
    if (stored === (mine ?? '')) continue;
    values[field] = mine;
    if (was === undefined || (was[field] ?? '') !== stored) both.push(field);
  }
  return { values, both };
}
