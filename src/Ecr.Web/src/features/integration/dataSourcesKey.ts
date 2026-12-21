/**
 * Cache key of the connection list — one for the list and for all its edits.
 *
 * ⚠ A separate module, not an export of `DataSourcesTable`: the form and drawer, which
 * invalidate the list, are themselves imported by the table, and the key in it would close
 * a circle of modules.
 */
export const DataSourcesQueryKey = ['data-sources'] as const;
