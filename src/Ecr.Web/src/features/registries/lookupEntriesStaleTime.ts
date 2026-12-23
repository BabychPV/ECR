// Apart from `api.ts`: the grid needs only this constant, not the registry actions (bundle budget).

/**
 * How long the Lookup registry entries on the document screen count as fresh: returning to the tab earlier does not
 * re-download the registry (up to 50k entries), later — one refetch on focus.
 *
 * ⛔ AN-108 / P2-04: one constant for ALL observers of the key `queryKeys.registries.entries(code)` on the document
 * page (grid, header). TanStack Query computes freshness per observer, and a focus refetch
 * fires if even one is stale: a header with the 30 s default reduced the grid's 5 min to nothing.
 */
export const LookupEntriesStaleTimeMs = 5 * 60_000;
