/**
 * Cache key of the connection list — one for the list and for all its edits.
 *
 * ⚠ A separate module, not an export of the page: the form and the page of a connection, which
 * invalidate the list, are themselves imported by it, and the key in it would close
 * a circle of modules.
 */
export const DataSourcesQueryKey = ['data-sources'] as const;
