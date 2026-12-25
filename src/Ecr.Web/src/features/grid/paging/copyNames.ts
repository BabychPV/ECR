import type { QueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import type { ColumnDto, RowDto } from '@/api/types';
import { t } from '@/shared/i18n';
import type { ListNames } from '../listClipboard';
import { unlistedDetailQuery, unlistedEntryLabel, unlistedIdsOf } from '../unlistedLookupEntries';

/**
 * `names` with those of the entries that stand in the copied rows and in no list (closed ones): the page asks for them only for the rows that were
 * on the screen, a copy also takes the others. The same requests as those of the page, so what it has read is not read again.
 */
export async function namesForCopy(
  client: QueryClient,
  columns: readonly ColumnDto[],
  rows: readonly RowDto[],
  registries: readonly { readonly id: number; readonly code: string }[],
  names: ListNames,
  accessDocumentId: number | null,
): Promise<ListNames> {
  const unlisted = new Map(names.unlisted);
  for (const { id: registry, code } of registries) {
    const codes = columns.filter((column) => column.dataType === 'Lookup' && column.lookupRegistryDefId === registry).map((column) => column.code);
    const ids = unlistedIdsOf(rows.flatMap((row) => codes.map((column) => row.cells[column])), names.entries.get(registry));
    const read = await Promise.all(ids.map(async (id): Promise<[number, string]> => {
      try {
        const entry = await client.fetchQuery(unlistedDetailQuery(code, id, accessDocumentId));

        return [id, entry === null ? t('grid.nameUnknown') : unlistedEntryLabel(entry)];
      } catch (error) {
        // No such registry, or no right to it: the cell says the same. Anything else - the name could not be read, and nothing is copied.
        if (error instanceof EcrApiError && (error.problem.status === 404 || error.problem.status === 403)) return [id, t('grid.nameUnknown')];
        throw error;
      }
    }));
    unlisted.set(registry, new Map([...(unlisted.get(registry) ?? []), ...read]));
  }

  return { ...names, unlisted };
}
