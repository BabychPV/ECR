import { lazyPiece } from './lazyPiece';

// Grid chunk budget: laying out a paste and scrolling to a cell are needed only for these actions; loaded when the grid mounts.
export type PastePiece = typeof import('./pastePlan');
export const pastePiece = lazyPiece<PastePiece>(() => import('./pastePlan'), 'grid.pasteNotLoaded');
/** The search and the list of a cell that is chosen from a list (`listCellEditor.ts`). */
export type ListEditorPiece = typeof import('./listEditorField');
export const listEditorPiece = lazyPiece<ListEditorPiece>(() => import('./listEditorField'), 'grid.listNotLoaded');
/** The content of «+ Filter»: loaded beside its bar, asked for at the click. */
export const filterEditorPiece = lazyPiece<typeof import('./FilterEditor')>(() => import('./FilterEditor'), 'grid.filterNotLoaded');
/** A copy over rows that are not read yet: loaded with a table longer than one page. */
export const copyPiece = lazyPiece<typeof import('./paging/copyUnread')>(() => import('./paging/copyUnread'), 'grid.copyNotRead');
export const revealPiece = lazyPiece<typeof import('./cellReveal')>(() => import('./cellReveal'), 'grid.goToCellNotLoaded');

export const revealGridCell = async (...cell: Parameters<typeof import('./cellReveal').revealGridCell>): Promise<boolean> =>
  (await (revealPiece.now() ?? revealPiece.get()))?.revealGridCell(...cell) ?? false;

export const showGridColumn = async (...column: Parameters<typeof import('./cellReveal').showGridColumn>): Promise<void> =>
  (await (revealPiece.now() ?? revealPiece.get()))?.showGridColumn(...column);

/** Rows an approved month does not take: loaded when there are some. Not loaded - the person still hears that there are. */
const rowsLeftOutPiece = lazyPiece<typeof import('./rowsLeftOut')>(() => import('./rowsLeftOut'), 'grid.rowsLeftOutNotLoaded', 'rows-left-out-not-loaded');
export const tellRowsLeftOut = async (...rows: Parameters<typeof import('./rowsLeftOut').tellRowsLeftOut>): Promise<void> =>
  rows[0] == null ? undefined : (await rowsLeftOutPiece.get())?.tellRowsLeftOut(...rows);
