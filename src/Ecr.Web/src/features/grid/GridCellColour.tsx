import { useCallback, useMemo, type JSX } from 'react';
import { useIsMutating, useQueryClient } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showApiError } from '@/shared/ui/notify';
import { CellColorMenu, type ColourTarget } from './CellColorMenu';
import { colourableCells, scopeRange } from './colourScope';
import { denyText } from './permissions';
import type { GridSelection } from './selection';
import { cellStylesMutationKey, useCellStyles } from './useCellStyles';
import type { StyleScope } from './userCellStyle';

interface GridCellColourProps {
  readonly table: { readonly documentId: number; readonly tableInstanceId: number; readonly periodKey: number };
  readonly view: TableSliceDto | undefined;
  /** Row order of a server filter or sort; `null` - the table's own (the rows not loaded are read by it). */
  readonly order: readonly string[] | null;
  readonly readOnly: boolean;
  readonly selection: GridSelection['range'] | null;
  /** Grid indexes start with the column of row labels when there is one. */
  readonly labelOffset: number;
  readonly scope: StyleScope;
  readonly onScopeChange: (scope: StyleScope) => void;
}

/** L4: the colour menu of the toolbar with what the grid decides for it: which cells, whether they may be painted and why not, the write. */
export default function GridCellColour({ table, view, order, readOnly, selection, labelOffset, scope, onScopeChange }: GridCellColourProps): JSX.Element {
  const { mutate } = useCellStyles(table.documentId, table.tableInstanceId, table.periodKey);
  const client = useQueryClient();
  const pending = useIsMutating({ mutationKey: cellStylesMutationKey(table.tableInstanceId, table.periodKey) }) > 0;
  // ⛔ We do not materialize "the whole table" (~180k cells) on every selection change: for an area we only need
  // to know whether there is at least one allowed cell (early-exit); the array is built only for "Selection" and for optimistic updates ≤ 5000.
  const range = useMemo(() => (view === undefined ? null : scopeRange(view, selection, labelOffset, scope)), [view, selection, labelOffset, scope]);
  const allowed = useMemo(
    () => view !== undefined && !readOnly && colourableCells(view, range, labelOffset, 1).length > 0,
    [view, range, labelOffset, readOnly],
  );
  // The server decided that nothing may be painted: the reason is its own (`styleAccess.deniedReason`, text `deny.{reason}`).
  const access = view?.styleAccess;
  const denied =
    access !== null && access !== undefined && !access.canStyle && access.deniedReason !== null
      ? { reason: access.deniedReason, hint: denyText(access.deniedReason) }
      : null;
  const apply = useCallback(
    (target: ColourTarget, hex: string | null) => {
      if (view === undefined || !allowed) return;

      // Server: `""` — clear, `null` — do not touch. "No fill"/"Automatic" = `""`.
      const value = hex ?? '';
      const style = target === 'fill' ? { backgroundHex: value } : { foregroundHex: value };
      void import('./cellStylesMutation')
        .then((module) => module.colourWrite({ client, table, order }, view, selection, range, labelOffset, scope, style))
        .then((variables) => { if (variables !== null) mutate(variables); }, showApiError);
    },
    [allowed, mutate, client, table, order, view, selection, scope, labelOffset, range],
  );

  return (
    <CellColorMenu
      onApply={apply}
      disabled={!allowed}
      disabledHint={denied?.hint ?? t(readOnly ? 'grid.cellColor.readOnly' : 'grid.cellColor.noSelection')}
      disabledReason={denied?.reason ?? (readOnly ? 'readOnly' : 'noSelection')}
      scope={scope}
      onScopeChange={onScopeChange}
      pending={pending}
    />
  );
}
