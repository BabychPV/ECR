import type { ImportMapping, LookupResult } from './importApi';
import { pickerResolver, type DerivedHit, type LookupHit, type LookupResolver } from './importRows';
import { isLookup, type PermitField, type PickerData } from './model';

/*
 * Values of reference columns of a paste → records (human 06.11: NAE, Region, Area from different registries). Shared registries and type lists
 * are resolved by the SERVER by code or name in any language (`POST …/import/lookups`); a table of the same permit
 * (`SamePermitTable`) - a picker, as before: its rows belong to the permit, not to a registry.
 */

/** A column resolved by the server: a reference to a shared registry or a type list. */
export function resolvedOnServer(field: PermitField): boolean {
  return isLookup(field.column) && field.source.listScope !== 'SamePermitTable';
}

/** Distinct non-empty values of each server reference column (in table column order). */
export function lookupRequest(
  lines: readonly (readonly string[])[],
  fields: readonly PermitField[],
): { column: string; values: string[] }[] {
  return fields.flatMap((field, index) => {
    if (!resolvedOnServer(field)) return [];
    const values = [...new Set(lines.map((line) => (line[index] ?? '').trim()).filter((value) => value !== ''))].sort();
    return values.length === 0 ? [] : [{ column: field.column.code, values }];
  });
}

const ServerReason: Readonly<Record<string, 'unknownValue' | 'ambiguous' | 'notSource'>> = {
  unknown: 'unknownValue',
  ambiguous: 'ambiguous',
  notSource: 'notSource',
};

/**
 * Plan resolver: server columns - from the `result` response (`undefined` - not arrived yet: the value is «being checked»), the rest - pickers.
 * `derive` - Region/Area of the NAE source from the same response; `derivable`/`naeColumns` - from the saved mapping.
 */
export function serverResolver(
  fields: readonly PermitField[],
  result: LookupResult | undefined,
  mapping: ImportMapping | undefined,
  picker: PickerData,
): LookupResolver {
  const local = pickerResolver(fields, picker);
  const byColumn = new Map<string, Map<string, LookupHit>>();
  for (const column of result?.columns ?? []) {
    byColumn.set(
      column.column,
      new Map(
        column.values.map((value): [string, LookupHit] => [
          value.text.trim(),
          value.entryId == null
            ? { reason: ServerReason[value.reason ?? 'unknown'] ?? 'unknownValue' }
            : { id: String(value.entryId), label: value.label ?? String(value.entryId) },
        ]),
      ),
    );
  }

  const derived = new Map<string, Map<string, DerivedHit>>();
  for (const source of result?.derived ?? []) {
    derived.set(
      String(source.naeEntryId),
      new Map(
        source.cells.map((cell): [string, DerivedHit] => [
          cell.column,
          cell.entryId == null ? { reason: cell.reason ?? 'noMatch' } : { id: String(cell.entryId), label: cell.label ?? '' },
        ]),
      ),
    );
  }

  return {
    resolve: (field, text) => {
      if (!resolvedOnServer(field)) return local.resolve(field, text);
      if (result === undefined) return null;
      // The column is not in the response - the server does not know it (no such registry): the value is not resolved. A value outside the response -
      // not checked yet (a request with the new set is on the way).
      const column = byColumn.get(field.column.code);
      if (column === undefined) return { reason: 'unknownValue' };
      return column.get(text.trim()) ?? null;
    },
    derive: (naeId) => derived.get(naeId),
    derivable: mapping?.derivable ?? [],
    naeColumns: mapping?.naeColumns ?? [],
  };
}
