import type { CellWindow } from './bindingApi';

/** Conversion bounds in the cache key: exactly one of three. */
export type LegacyScopeKey =
  | { readonly sourceEntityId: number }
  | { readonly tableDefId: number }
  | { readonly templateVersionId: number };

/** ✎ D-603 step 8: cache keys of cell-to-PI bindings. */
export const cellBindingKeys = {
  all: ['cell-bindings'] as const,
  table: (tableDefId: number) => ['cell-bindings', 'table', tableDefId] as const,
  /** ✎ integ-pi-binding-next AC-1: whether the table accepts bindings (Q-17). */
  support: (tableDefId: number) => ['cell-bindings', 'support', tableDefId] as const,
  preview: (tableDefId: number | null, year: number, window: CellWindow) =>
    ['cell-bindings', 'window-preview', tableDefId, year, window] as const,
  /** ✎ D-603 step 10: dry run of «Convert to binding» for the bounds. */
  legacy: (scope: LegacyScopeKey) => ['cell-bindings', 'convert-legacy', scope] as const,
};
