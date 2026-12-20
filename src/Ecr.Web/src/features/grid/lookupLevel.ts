/**
 * HSE401: the filter of a Lookup column `ColumnDef.lookupFilter` has the format `level=<LEVEL CODE>` (server: `LookupFilterSpec`).
 * An unknown format gives `null` (no narrowing): the server will still reject a record of the wrong level.
 */
export function lookupLevelOf(filter: string | null | undefined): string | null {
  if (filter === null || filter === undefined) return null;

  const match = /^level=([A-Za-z0-9_.-]{1,64})$/.exec(filter.trim());

  return match?.[1] ?? null;
}

/**
 * The level shared by ALL Lookup columns of the registry `registryId`: then the record list can be narrowed by the `?level=` request
 * (for large hierarchical registries this also means less data). Columns with different levels (or some without a filter)
 * give `null`: the registry list is shared, and the column narrows it itself (`entriesOfLevel`).
 */
export function sharedLookupLevel(
  columns: readonly { dataType: string; lookupRegistryDefId: number | null; lookupFilter?: string | null }[],
  registryId: number,
): string | null {
  const levels = columns
    .filter((column) => column.dataType === 'Lookup' && column.lookupRegistryDefId === registryId)
    .map((column) => lookupLevelOf(column.lookupFilter));

  if (levels.length === 0 || levels.some((level) => level === null)) return null;

  return levels.every((level) => level?.toLowerCase() === levels[0]?.toLowerCase()) ? (levels[0] ?? null) : null;
}

/** Records suitable for a column with a `level=` filter: without a filter, all; records without `levelCode` are cut off. */
export function entriesOfLevel<T extends { levelCode?: string | null }>(
  entries: readonly T[],
  filter: string | null | undefined,
): readonly T[] {
  const level = lookupLevelOf(filter);
  if (level === null) return entries;

  const wanted = level.toLowerCase();

  return entries.filter((entry) => entry.levelCode?.toLowerCase() === wanted);
}