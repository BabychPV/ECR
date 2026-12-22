/**
 * ⛔ Bundle: the entry point of the paging modules for code outside `paging/`. The frame query, rows by key and the loaded slice
 * live in `pageCache.ts` itself: the readers outside the grid (settle, colour, patches) and the grid then reach ONE module set,
 * so Rollup emits the paging code as ONE chunk instead of three (each chunk has its own gzip context and import lines - PSS-20
 * budget of `revo-grid.entry.js`). The project fixes chunking by the import graph, not `manualChunks` (see `vite.config.ts`).
 */
export {
  MaxRowsPerRequest,
  OpenRows,
  ensureFrame,
  ensureRows,
  findLoadedRow,
  frameQueryOptions,
  loadedPages,
  loadedSliceOf,
  markPagesStale,
  missingRowKeys,
  pageEntriesOf,
  sliceForRows,
  storeOpened,
  updatePagesWithRows,
  writeCountOf,
} from './pageCache';
export { PlaceholderCellClass, isPlaceholderRow, rowPositionIn } from './pagedSource';
