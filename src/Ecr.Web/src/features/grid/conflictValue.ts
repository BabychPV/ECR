import type { ColumnDto, UnitRef } from '@/api/types';
import { t } from '@/shared/i18n';
import { boolCellDisplay } from './BoolCellEditor';
import { cellDisplay, cellText } from './cellValue';
import { unitCellDisplay } from './UnitCellEditor';

/** What the panel needs to show a value the way the cell shows it. */
export interface ConflictColumn {
  readonly column: Pick<ColumnDto, 'dataType' | 'lookupRegistryDefId'> & Partial<ColumnDto>;

  /** Name of a list entry; `undefined` - not known (yet). */
  readonly labelOf?: ((registryId: number, id: number) => string | undefined) | undefined;

  readonly units?: readonly UnitRef[] | undefined;
}

/**
 * Both values of a conflict as text.
 *
 * ⚠ A list entry by its name, a unit by its code, a date without the midnight hour, yes/no in the reader's language: the
 * identifiers and records of the store say nothing to the person who decides. A number keeps every digit (`cellText`): rounded
 * as in the cell, two different numbers could read as one.
 */
export function conflictValues(yours: unknown, theirs: unknown, source: ConflictColumn | undefined): [string, string] {
  const shown = [yours, theirs].map((value) => textOf(value, source)) as [string, string];

  // Two different entries of the same name: the number of the entry tells them apart.
  return shown[0] === shown[1] && source?.column.dataType === 'Lookup' && String(yours) !== String(theirs)
    ? [`${shown[0]} (${cellText(yours)})`, `${shown[1]} (${cellText(theirs)})`]
    : shown;
}

function textOf(value: unknown, source: ConflictColumn | undefined): string {
  if (value === null || value === undefined || value === '') return t('grid.conflictNoValue');

  switch (source?.column.dataType) {
    case 'Lookup': {
      const registryId = source.column.lookupRegistryDefId;
      const label = registryId === null || registryId === undefined ? undefined : source.labelOf?.(registryId, Number(value));

      return label ?? cellText(value);
    }
    case 'Unit':
      return unitCellDisplay(value, source.units ?? []);
    case 'Bool':
      return boolCellDisplay(value);
    case 'Date':
      return cellDisplay(value, source.column as ColumnDto);
    default:
      return cellText(value);
  }
}
