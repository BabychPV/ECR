import type { ColumnDto, RegistryEntryDto, UnitRef } from '@/api/types';
import { entryLabelsOf } from '@/features/registries/lookupEntryLabels';
import { unitNameById } from '@/features/units/unitChoice';
import { unitSymbol } from '@/features/units/unitFormat';
import { t } from '@/shared/i18n';
import { copiedTextOf, type ListNames } from './listClipboard';
import { entriesOfLevel } from './lookupLevel';

/** What a pasted text means for a column: the text to store, or why it cannot be taken (in words for the person). */
export type ReadCell = { readonly value: string } | { readonly refused: string };

/**
 * The name, the shown text or the code of a list entry (or a unit) from the buffer → its identifier (`R-01`).
 *
 * ⛔ In an Excel sheet the unit column holds `kg`, and the registry column holds `KZ` or "Kazakhstan", not the internal numbers the person does not
 * know. The match is EXACT only. Nothing is guessed:
 * - a text of several entries is refused, unless the block was copied from one of our tables: then `copiedId` tells which of THEM it was;
 * - a bare number is looked up as a code or a name like any text; before, it was taken for the internal number of some entry;
 * - a list that is not here cannot be searched: refused as well.
 * Any other unknown text goes as is: the server refuses the cell and names the column, and the text stays in it.
 *
 * One function for a column, for all its cells: the lists are indexed once.
 */
export function pastedIdentifier(column: ColumnDto | undefined, lists: ListNames): (text: string, copiedId?: number | null) => ReadCell {
  const isUnit = column?.dataType === 'Unit';
  const registry = column?.dataType === 'Lookup' ? column.lookupRegistryDefId : null;
  if (column === undefined || (!isUnit && registry === null)) return (value) => ({ value });

  const listed = registry === null ? undefined : lists.entries.get(registry);
  const index = isUnit
    ? lists.units && unitTextsOf(lists.units)
    : listed && entryTextsOf(entriesOfLevel(listed, column.lookupFilter));
  const shown = copiedTextOf(column, lists);

  return (text, copiedId = null) => {
    const value = text.trim();
    if (value.length === 0) return { value: text };
    if (index === undefined) return { refused: t('grid.pasteListNotLoaded', { value }) };

    const found = index.find(value);
    if (found.length === 1) return { value: String(found[0]) };
    // An entry that is no longer offered (closed) is in no list, but its own copied cell names it.
    if (copiedId !== null && (found.length === 0 ? shown(copiedId).trim() === value : found.includes(copiedId))) return { value: String(copiedId) };
    if (found.length > 1) return { refused: t('grid.pasteEntryAmbiguous', { value, count: found.length, options: index.optionsOf(found) }) };

    return Number.isFinite(Number(value)) ? { refused: t('grid.pasteEntryUnknown', { value }) } : { value: text };
  };
}

/** A list by its texts. */
interface ListIndex {
  /** Entries with this text: as written; else without regard to case; else by the part of the name before « — » (Excel has only the number). */
  readonly find: (text: string) => readonly number[];
  /** For a person: texts that each mean one of these entries. */
  readonly optionsOf: (ids: readonly number[]) => string;
}

const LeadSeparator = ' — ';
const MaxOptions = 5;

/** `texts` - every text an entry is found by, the one it is shown with first. */
function indexOf(items: readonly { readonly id: number; readonly texts: readonly string[]; readonly leads: readonly string[] }[]): ListIndex {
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
  const find = (text: string): readonly number[] => exact.get(text) ?? anyCase.get(text.toLowerCase()) ?? byLead.get(text.toLowerCase()) ?? [];
  let textsById: ReadonlyMap<number, readonly string[]> | null = null;

  return {
    find,
    optionsOf: (ids) => {
      textsById ??= new Map(items.map((item) => [item.id, item.texts]));
      const options = ids.slice(0, MaxOptions).map((id) => {
        const texts = textsById?.get(id) ?? [];

        return texts.find((text) => find(text).length === 1) ?? texts[0] ?? '';
      });

      return [...new Set(options)].join(', ') + (ids.length > MaxOptions ? ', …' : '');
    },
  };
}

// ⛔ C1-03: an index over the list, not a pass over it for every pasted cell: a registry of thousands of entries × a paste of thousands of cells
// gave tens of millions of comparisons in a synchronous `onPaste`. Kept as long as the list itself.
const unitCache = new WeakMap<readonly UnitRef[], ListIndex>();
const entryCache = new WeakMap<readonly RegistryEntryDto[], ListIndex>();

function cached<T extends object>(cache: WeakMap<T, ListIndex>, list: T, build: () => ListIndex): ListIndex {
  const known = cache.get(list);
  if (known !== undefined) return known;
  const built = build();
  cache.set(list, built);

  return built;
}

const filled = (texts: readonly (string | undefined)[]): string[] => texts.map((text) => (text ?? '').trim()).filter((text) => text.length > 0);

/**
 * ⚠ `mW` and `MW` are two units: the case decides first. A text that is the code of a unit means that unit (files carry codes); else the name the
 * page shows, or the symbol alone - refused when several units have it.
 */
export const unitTextsOf = (units: readonly UnitRef[]): ListIndex =>
  cached(unitCache, units, () => {
    const codes = new Set(units.map((unit) => unit.code));

    return indexOf(units.map((unit) => ({
      id: unit.id,
      texts: filled([unit.code, ...[unitNameById(units, unit.id), unitSymbol(unit)].filter((text) => text === undefined || !codes.has(text))]),
      leads: [],
    })));
  });

export const entryTextsOf = (entries: readonly RegistryEntryDto[]): ListIndex =>
  cached(entryCache, entries, () => {
    // The shown text: a permit of a list of several types has its type in it.
    const labels = entryLabelsOf(entries);

    return indexOf(entries.map(({ id, code, display }) => {
      const cut = display.indexOf(LeadSeparator);

      return { id, texts: filled([labels.get(id), display, code]), leads: filled([cut > 0 ? display.slice(0, cut) : undefined]) };
    }));
  });
