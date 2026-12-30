import { notifications } from '@mantine/notifications';
import { apiFetch, EcrApiError } from '@/api/client';
import type { PatchCellStylesRequest, PatchCellStylesResponse, TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { notificationCloseButtonProps } from '@/shared/ui/notify';
import { logSuppressedDetail, problemText } from '@/shared/ui/problemText';
import { chunkPatches, deniedCellKeys } from './cellStylePatches';
import { denyText } from './permissions';
import type { StyleArea } from './cellStyleAreas';
import type { CellStylePatch } from './userCellStyle';

export { colourWrite } from './colourUnloaded';

export { applyStylePatches, isValidPatch, revertCellStyles } from './cellStylePatches';

/*
 * ⛔ Grid chunk budget (`check-bundle-budget.mjs`): the colour write body (`useCellStyles`) is a LAZY module, loaded
 * by the first write (`onMutate`). The behaviour is the same: requests, toasts, rollback and invalidation — as they were.
 */

/** Write variables (`useCellStyles().mutate`). */
export interface CellStylesVariables {
  readonly cells: readonly CellStylePatch[];
  /** Colours for `scope` (`cells` are empty when the area is too large for optimism). */
  readonly style?: Pick<CellStylePatch, 'backgroundHex' | 'foregroundHex' | 'isBold'>;
  /** Areas of one `scope` each (≤ 50,000 cells, `areaChunks`); `null` — `items` go. */
  readonly areas?: readonly StyleArea[] | null;
  readonly reset?: boolean;
}

function mergeResponses(a: PatchCellStylesResponse, b: PatchCellStylesResponse): PatchCellStylesResponse {
  const reasons: Record<string, number> = { ...(a.deniedByReason ?? {}) };

  for (const [reason, count] of Object.entries(b.deniedByReason ?? {})) reasons[reason] = (reasons[reason] ?? 0) + count;

  return {
    appliedCells: a.appliedCells + b.appliedCells,
    resetCells: a.resetCells + b.resetCells,
    deniedCells: a.deniedCells + b.deniedCells,
    skippedCells: a.skippedCells + b.skippedCells,
    deniedByReason: reasons,
  };
}

/**
 * Cells that the optimistic update drew but the server rejected; `null` — the response does NOT confirm the cache (then we re-read).
 *
 * - `items`: the server rejects entirely (403 → `error`), so success = everything applied → `[]`.
 * - `scope` (area): only when there was an optimistic update (`cells` non-empty) and what the server expanded equals what the
 *   client drew. An area without an optimistic update (> `OptimisticMaxCells`) and any discrepancy — `null`: we re-read, as before.
 * - Partial rejection (`deniedCells > 0`): rejected cells are restored from the permissions cache (`cellPermissions[cell]` ==
 *   rejection reason), but only when the number of cells with each reason EXACTLY equals the server's counter.
 */
export function confirmedDenied(
  slice: TableSliceDto,
  response: PatchCellStylesResponse | null,
  variables: { cells: readonly CellStylePatch[]; areas?: readonly StyleArea[] | null },
): string[] | null {
  if ((variables.areas ?? null) === null) return [];
  if (response === null || variables.cells.length === 0) return null;

  return deniedCellKeys(slice, variables.cells, response);
}

/** Write requests: area — one per `scope` part, otherwise `items` in batches of ≤ 1000, sequentially. */
export async function sendCellStyles(
  path: string,
  periodKey: number,
  { cells, areas = null, style = {}, reset = false }: CellStylesVariables,
  shownVersion?: number | null,
): Promise<PatchCellStylesResponse | null> {
  const shown = shownVersion == null ? {} : { templateVersionId: shownVersion };
  if (areas !== null) {
    let total: PatchCellStylesResponse | null = null;

    for (const area of areas) {
      const body: PatchCellStylesRequest = {
        periodKey,
        ...shown,
        reset: false,
        scope: {
          ...area,
          reset,
          allRows: area.allRows ?? false,
          allColumns: area.allColumns ?? false,
          backgroundHex: style.backgroundHex ?? null,
          foregroundHex: style.foregroundHex ?? null,
          isBold: style.isBold ?? null,
        },
      };
      const response = await apiFetch<PatchCellStylesResponse>(path, { method: 'PATCH', body: JSON.stringify(body) });

      total = total === null ? response : mergeResponses(total, response);
    }

    return total;
  }

  for (const chunk of chunkPatches(cells)) {
    const body: PatchCellStylesRequest = { periodKey, ...shown, items: chunk, reset };

    await apiFetch<unknown>(path, { method: 'PATCH', body: JSON.stringify(body) });
  }

  return null;
}

/** The write rejection toast is single (`onError` declared, the global handler stays silent). */
export function notifyCellStylesError(error: Error): void {
  const shown = problemText(error);
  const conflict = error instanceof EcrApiError && error.isConflict;

  logSuppressedDetail(shown);
  // `role="alert"` is given by Mantine itself; `data-testid` — for e2e on a real stand.
  notifications.show({
    color: conflict ? 'statusWarning' : 'statusError',
    message: conflict ? t('grid.cellColor.conflict') : (shown.detail ?? shown.title),
    closeButtonProps: notificationCloseButtonProps,
    ...{ 'data-testid': 'cell-color-toast' },
  });
}

/** Partial area rejection: a toast "N cells not changed" with reasons. */
export function notifyCellStylesPartial(response: PatchCellStylesResponse | null): void {
  if (response === null || response.deniedCells <= 0) return;

  const reasons = Object.entries(response.deniedByReason ?? {})
    .map(([reason, count]) => `${denyText(reason) ?? reason}: ${String(count)}`)
    .join(', ');

  notifications.show({
    color: 'statusWarning',
    message: t('grid.cellColor.partial', { count: response.deniedCells, reasons }),
    closeButtonProps: notificationCloseButtonProps,
    ...{ 'data-testid': 'cell-color-toast' },
  });
}
