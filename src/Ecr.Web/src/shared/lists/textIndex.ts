/** A list by its texts. */
export interface ListIndex {
  /** Entries with this text: as written; else without regard to case; else by the part of the name before « — » (Excel has only the number). */
  readonly find: (text: string) => readonly number[];
  /** For a person: texts that each mean one of these entries. */
  readonly optionsOf: (ids: readonly number[]) => string;
}

const MaxOptions = 5;

/** `texts` - every text an entry is found by, the one it is shown with first. */
export function indexOf(
  items: readonly { readonly id: number; readonly texts: readonly string[]; readonly leads: readonly string[] }[],
  meansAnother: (written: string, listed: string) => boolean = () => false,
): ListIndex {
  const exact = new Map<string, number[]>();
  const anyCase = new Map<string, number[]>();
  const byLead = new Map<string, number[]>();
  const put = (map: Map<string, number[]>, text: string, id: number): void => {
    const ids = map.get(text);
    if (ids === undefined) map.set(text, [id]);
    else if (!ids.includes(id)) ids.push(id);
  };
  for (const { id, texts, leads } of items) {
    for (const text of texts) {
      put(exact, text, id);
      put(anyCase, text.toLowerCase(), id);
    }
    for (const lead of leads) put(byLead, lead.toLowerCase(), id);
  }
  let textsById: ReadonlyMap<number, readonly string[]> | null = null;
  const textsOf = (id: number): readonly string[] => (textsById ??= new Map(items.map((item) => [item.id, item.texts]))).get(id) ?? [];
  const inAnyCase = (text: string): readonly number[] | undefined => {
    const written = text.toLowerCase();
    const found = anyCase.get(written);

    // The only one there is, and the case makes it another unit: it is not the one meant.
    return found?.length === 1 && textsOf(found[0]!).some((listed) => listed.toLowerCase() === written && meansAnother(text, listed)) ? [] : found;
  };
  const find = (text: string): readonly number[] => exact.get(text) ?? inAnyCase(text) ?? byLead.get(text.toLowerCase()) ?? [];

  return {
    find,
    optionsOf: (ids) => {
      const options = ids.slice(0, MaxOptions).map((id) => {
        const texts = textsOf(id);

        return texts.find((text) => find(text).length === 1) ?? texts[0] ?? '';
      });

      return [...new Set(options)].join(', ') + (ids.length > MaxOptions ? ', …' : '');
    },
  };
}

// ⛔ C1-03: an index over the list, not a pass over it for every pasted cell: a registry of thousands of entries × a paste of thousands of cells
// gave tens of millions of comparisons in a synchronous `onPaste`. Kept as long as the list itself.
export function cached<T extends object>(cache: WeakMap<T, ListIndex>, list: T, build: () => ListIndex): ListIndex {
  const known = cache.get(list);
  if (known !== undefined) return known;
  const built = build();
  cache.set(list, built);

  return built;
}

export const filled = (texts: readonly (string | undefined)[]): string[] => texts.map((text) => (text ?? '').trim()).filter((text) => text.length > 0);
