import type { ColumnDto, RegistryEntryDto, UnitRef } from '@/api/types';
import { cellText } from './cellValue';
import { lookupCellDisplay, NameOnItsWay } from './LookupCellEditor';
import { entriesOfLevel } from './lookupLevel';
import { entryIndexOf } from './rowIndex';
import { unitCellDisplay } from './UnitCellEditor';

interface CellsOfRow {
  readonly cells: Readonly<Record<string, unknown>>;
}

/** What the names of list cells are read from: the lists of the table, the units, and the names of entries that are in no list (closed ones). */
export interface ListNames {
  readonly entries: ReadonlyMap<number, readonly RegistryEntryDto[]>;
  readonly units: readonly UnitRef[] | undefined;
  readonly unlisted: ReadonlyMap<number, ReadonlyMap<number, string>>;
}

/**
 * The text of a cell for a copy, one function for a column: a list column gives the name it shows, never the internal number of the entry; every
 * other column `cellText`. «…» (`NameOnItsWay`) - the name is not here yet: such a text must not reach the clipboard.
 */
export function copiedTextOf(column: ColumnDto, { entries, units, unlisted }: ListNames): (value: unknown) => string {
  if (column.dataType === 'Unit') return (value) => unitCellDisplay(value, units);
  const registry = column.dataType === 'Lookup' ? column.lookupRegistryDefId : null;
  if (registry === null) return cellText;

  const listed = entries.get(registry) ?? [];
  const known = unlisted.get(registry);
  // The labels of the level the column takes (a permit of several types has its type in it); an entry of another level by the whole list.
  const ofLevel = entriesOfLevel(listed, column.lookupFilter);
  const names = ofLevel === listed ? known : { get: (id: number) => known?.get(id) ?? entryIndexOf(listed)?.get(id)?.display };

  return (value) => lookupCellDisplay(value, ofLevel, names);
}

/** The header of the first column with a cell in `rows` whose name is not here yet; `null` - every name is. */
export function unnamedColumnOf(columns: readonly ColumnDto[], rows: readonly CellsOfRow[], names: ListNames): string | null {
  const unnamed = columns.find((column) => {
    if (column.dataType !== 'Unit' && column.dataType !== 'Lookup') return false;
    const text = copiedTextOf(column, names);

    return rows.some((row) => text(row.cells[column.code]) === NameOnItsWay);
  });

  return unnamed?.header ?? null;
}

/**
 * Our own part of the clipboard beside the text: which entries the copied names are. Only our tables read it, and only to tell apart entries with
 * the same name: an entry is taken from it when its name is the pasted text (`pastedIdentifier.ts`).
 */
export const CopiedEntriesType = 'application/x-ecr-list-entries+json';

/** By the place in the copied block: the column, then the row. */
export function copiedEntries(columns: readonly ColumnDto[], rows: readonly CellsOfRow[]): string | null {
  const byColumn: Record<string, (number | null)[]> = {};
  columns.forEach((column, i) => {
    if (column.dataType !== 'Lookup') return;
    byColumn[String(i)] = rows.map((row) => Number(row.cells[column.code]) || null);
  });

  return Object.keys(byColumn).length === 0 ? null : JSON.stringify(byColumn);
}

/** `null` - the clipboard is not from our tables. */
export function readCopiedEntries(text: string): ((row: number, column: number) => number | null) | null {
  if (!text.startsWith('{')) return null;
  try {
    const byColumn = JSON.parse(text) as Record<string, unknown>;

    return (row, column) => {
      const ids = byColumn[String(column)];
      const id: unknown = Array.isArray(ids) ? ids[row] : null;

      return typeof id === 'number' && Number.isInteger(id) ? id : null;
    };
  } catch {
    return null;
  }
}
