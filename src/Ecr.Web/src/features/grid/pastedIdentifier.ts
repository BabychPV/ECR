import type { ColumnDto, RegistryEntryDto } from '@/api/types';
import { entryLabelsOf } from '@/features/registries/lookupEntryLabels';
import { unitTextsOf } from '@/features/units/unitTexts';
import { t } from '@/shared/i18n';
import { cached, filled, indexOf, type ListIndex } from '@/shared/lists/textIndex';
import { copiedTextOf, type ListNames } from './listClipboard';
import { entriesOfLevel } from './lookupLevel';

/** What a pasted text means for a column: the text to store, or why it cannot be taken (in words for the person). */
export type ReadCell = { readonly value: string } | { readonly refused: string };

/**
 * The name, the shown text or the code of a list entry (or a unit) from the buffer → its identifier (`R-01`).
 *
 * ⛔ In an Excel sheet the unit column holds `kg`, and the registry column holds `KZ` or "Kazakhstan", not the internal numbers the person does not
 * know. The text is looked up as written, then without regard to case. Nothing is guessed:
 * - a unit in another case is taken only when no other unit is written like that, and never when the case makes it another unit
 *   (`Mg` is a megagram, `mg` a milligram), whether or not the catalog has that other one: the person chooses it;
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

/** Between the number of an entry and its description. */
const LeadSeparator = ' — ';
const entryCache = new WeakMap<readonly RegistryEntryDto[], ListIndex>();

export const entryTextsOf = (entries: readonly RegistryEntryDto[]): ListIndex =>
  cached(entryCache, entries, () => {
    // The shown text: a permit of a list of several types has its type in it.
    const labels = entryLabelsOf(entries);

    return indexOf(entries.map(({ id, code, display }) => {
      const cut = display.indexOf(LeadSeparator);

      return { id, texts: filled([labels.get(id), display, code]), leads: filled([cut > 0 ? display.slice(0, cut) : undefined]) };
    }));
  });
