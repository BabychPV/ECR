import type { CellNavigationTarget } from './cellNavigation';

/**
 * ✎ b18 budget D-132: "go to cell" without a static import of `cellNavigation` (+ `selection`) into the document route
 * chunk. `cellNavigation` registers itself here as soon as it is loaded (the grid pulls it statically); before that - a lazy import.
 */
let navigator: ((target: CellNavigationTarget) => void) | null = null;

/** Called only by `cellNavigation.ts` while loading. */
export function registerCellNavigator(navigate: (target: CellNavigationTarget) => void): void {
  navigator = navigate;
}

/** Request to go to a cell: synchronously if navigation is already loaded, otherwise - after the lazy import. */
export function navigateToCell(target: CellNavigationTarget): void {
  if (navigator !== null) {
    navigator(target);
    return;
  }

  void import('./cellNavigation').then((module) => { module.requestCellNavigation(target); });
}
