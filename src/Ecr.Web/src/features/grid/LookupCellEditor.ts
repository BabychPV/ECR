import type { RegistryEntryDto } from '@/api/types';
import { entryLabelsOf } from '@/features/registries/lookupEntryLabels';
import { t } from '@/shared/i18n';
import { createListCellEditor, type ListOption } from './listCellEditor';

/**
 * Editor of a `CellDataType.Lookup` cell — search and selection of a reference entry
 * (directive `docs/build/directive-registry-lookup-and-cell-style.md`, PR A4;
 * `X-13`).
 *
 * ✎ `X-13`: here stood a `<select>` saving on `onChange` — the first Down arrow
 * immediately saved the neighboring entry and closed the editor, and there was no search among
 * thousands of entries. Now it is the shared list editor
 * (`listCellEditor.ts`): arrows only move, Enter or click confirms,
 * typing searches by name and code.
 *
 * ⚠ Reference entries are NOT requested here: `DocumentGrid.tsx` already loads them
 * (`useQueries`, cache by reference code) and passes the ready array. `null` —
 * the reference is still on its way: the editor shows "loading", not an empty list,
 * which would read as "the reference was not filled".
 *
 * ⚠ `save` receives the entry identifier as a STRING (`'5'`), empty — clearing;
 * `coerce(raw, 'Lookup')` (`edits.ts`) turns it into a number, i.e. the same
 * path as the rest of the edits.
 */
export function createLookupCellEditor(entries: readonly RegistryEntryDto[] | null) {
  return createListCellEditor(
    () => ({ options: entries === null ? null : lookupOptionsOf(entries) }),
    t('grid.lookupEditorLabel'),
  );
}

/**
 * Reference choice options: "clear" plus one per entry.
 *
 * ⚠ Memoization is by the entries array itself (`WeakMap`): a reference of 50,000
 * entries is not rebuilt into options on every editor open.
 */
function lookupOptionsOf(entries: readonly RegistryEntryDto[]): readonly ListOption[] {
  const known = optionsCache.get(entries);
  if (known !== undefined) return known;

  // ✎ Permits: picker of a type group - "number — type" (`entryLabelsOf`); an ordinary reference - `display` as before.
  const labels = entryLabelsOf(entries);
  const built: ListOption[] = [
    { value: null, label: t('grid.listClear') },
    ...entries.map((entry) => ({ value: String(entry.id), label: labels.get(entry.id) ?? entry.display, hint: entry.code })),
  ];
  optionsCache.set(entries, built);

  return built;
}

const optionsCache = new WeakMap<readonly RegistryEntryDto[], readonly ListOption[]>();

/** In the place of a name that has not arrived yet. */
export const NameOnItsWay = '…';

/**
 * The cell's current selected entry — a number (`ValueRegistryEntryId`) or
 * a string representation of the same number (RevoGrid does not guarantee which
 * type `value` will arrive as).
 */
function currentEntryId(value: unknown): number | null {
  if (typeof value === 'number') return Number.isFinite(value) ? value : null;
  if (typeof value === 'string' && value.trim().length > 0) {
    const parsed = Number(value);
    return Number.isFinite(parsed) ? parsed : null;
  }

  return null;
}

/**
 * Display of a `Lookup` cell's value outside editing: `entry.Display`
 * (`DisplayL10n` in the interface language), not the raw `ValueRegistryEntryId`.
 *
 * ⛔ Never the identifier: to a person «7525» is a wrong value, not a missing name (fx-head-preview-raw-codes, owner 23.12). A name that is still on
 * its way (the list, or a closed entry asked for separately) is «…» - not an empty cell, it does hold something. An entry that the server
 * does not give has its words in `unlisted` (`unlistedLookupEntries.ts`).
 */
export function lookupCellDisplay(
  value: unknown,
  entries: readonly RegistryEntryDto[],
  unlisted?: Pick<ReadonlyMap<number, string>, 'get'>,
): string {
  const id = currentEntryId(value);
  if (id === null) return '';

  // PS-P2: a closed entry is not in the list for the date — its label ("name
  // (closed)") is supplied by `unlistedLookupEntries.ts`.
  return displayIndexOf(entries).get(id) ?? unlisted?.get(id) ?? NameOnItsWay;
}

/**
 * Display of reference entries by identifier (`CL-03`).
 *
 * ⛔ Here stood `entries.find(...)` — for EVERY `Lookup` cell on every
 * redraw. The customer's reference is thousands of entries, so a column of
 * 500 rows cost millions of comparisons per frame.
 */
const displayCache = new WeakMap<readonly RegistryEntryDto[], ReadonlyMap<number, string>>();

function displayIndexOf(entries: readonly RegistryEntryDto[]): ReadonlyMap<number, string> {
  const known = displayCache.get(entries);
  if (known !== undefined) return known;

  // ⚠ The first entry wins (as in `find()`) - guaranteed by `entryLabelsOf`, which is the single pass over entries.
  const index = entryLabelsOf(entries);

  displayCache.set(entries, index);

  return index;
}
