import type { CellWindow } from './bindingApi';

/** Межі переводу в ключі кешу: рівно одне з трьох. */
export type LegacyScopeKey =
  | { readonly sourceEntityId: number }
  | { readonly tableDefId: number }
  | { readonly templateVersionId: number };

/** ✎ D-603 крок 8: ключі кешу прив'язок комірок до PI. */
export const cellBindingKeys = {
  all: ['cell-bindings'] as const,
  table: (tableDefId: number) => ['cell-bindings', 'table', tableDefId] as const,
  /** ✎ integ-pi-binding-next AC-1: whether the table accepts bindings (Q-17). */
  support: (tableDefId: number) => ['cell-bindings', 'support', tableDefId] as const,
  preview: (tableDefId: number | null, year: number, window: CellWindow) =>
    ['cell-bindings', 'window-preview', tableDefId, year, window] as const,
  /** ✎ D-603 крок 10: пробний запуск «Перевести на прив'язку» для меж. */
  legacy: (scope: LegacyScopeKey) => ['cell-bindings', 'convert-legacy', scope] as const,
};
