import type { CellWindow } from './bindingApi';

/** ✎ D-603 крок 8: ключі кешу прив'язок комірок до PI. */
export const cellBindingKeys = {
  all: ['cell-bindings'] as const,
  table: (tableDefId: number) => ['cell-bindings', 'table', tableDefId] as const,
  preview: (tableDefId: number | null, year: number, window: CellWindow) =>
    ['cell-bindings', 'window-preview', tableDefId, year, window] as const,
};
