import { lazyPiece } from './lazyPiece';

// Grid chunk budget: laying out a paste and scrolling to a cell are needed only for these actions; loaded when the grid mounts.
export type PastePiece = typeof import('./pastePlan');
export const pastePiece = lazyPiece<PastePiece>(() => import('./pastePlan'), 'grid.pasteNotLoaded');
/** A copy over rows that are not read yet: loaded with a table longer than one page. */
export const copyPiece = lazyPiece<typeof import('./paging/copyUnread')>(() => import('./paging/copyUnread'), 'grid.copyNotRead');
export const revealPiece = lazyPiece<typeof import('./cellReveal')>(() => import('./cellReveal'), 'grid.goToCellNotLoaded');

export const revealGridCell = async (...cell: Parameters<typeof import('./cellReveal').revealGridCell>): Promise<boolean> =>
  (await (revealPiece.now() ?? revealPiece.get()))?.revealGridCell(...cell) ?? false;

export const showGridColumn = async (...column: Parameters<typeof import('./cellReveal').showGridColumn>): Promise<void> =>
  (await (revealPiece.now() ?? revealPiece.get()))?.showGridColumn(...column);
