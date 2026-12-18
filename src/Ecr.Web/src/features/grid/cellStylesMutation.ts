import { notifications } from '@mantine/notifications';
import { apiFetch, EcrApiError } from '@/api/client';
import type { PatchCellStylesRequest, PatchCellStylesResponse, TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { notificationCloseButtonProps } from '@/shared/ui/notify';
import { logSuppressedDetail, problemText } from '@/shared/ui/problemText';
import { chunkPatches, deniedCellKeys } from './cellStylePatches';
import { denyText } from './permissions';
import type { CellStylePatch, StyleArea } from './userCellStyle';

export { applyStylePatches, isValidPatch, revertCellStyles } from './cellStylePatches';

/*
 * ⛔ Бюджет чанка сітки (`check-bundle-budget.mjs`): тіло запису кольору (`useCellStyles`) — ЛІНИВИЙ модуль, його
 * вантажить перший запис (`onMutate`). Поведінка та сама: запити, тости, відкат і інвалідація — як і були.
 */

/** Змінні запису (`useCellStyles().mutate`). */
export interface CellStylesVariables {
  readonly cells: readonly CellStylePatch[];
  /** Кольори для `scope` (`cells` порожні, коли область завелика для оптимістики). */
  readonly style?: Pick<CellStylePatch, 'backgroundHex' | 'foregroundHex' | 'isBold'>;
  /** Області одного `scope` кожна (≤ 50 000 комірок, `areaChunks`); `null` — йдуть `items`. */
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
 * Комірки, які оптимістика намалювала, а сервер відмовив; `null` — відповідь НЕ підтверджує кеш (тоді перечитуємо).
 *
 * - `items`: сервер відмовляє повністю (403 → `error`), тож успіх = усе застосовано → `[]`.
 * - `scope` (область): лише коли оптимістика була (`cells` непорожні) і розгорнуте сервером дорівнює тому, що намалював
 *   клієнт. Область без оптимістики (> `OptimisticMaxCells`) і будь-яка розбіжність — `null`: перечитуємо, як і раніше.
 * - Часткова відмова (`deniedCells > 0`): відмовлені комірки відновлюються з кешу прав (`cellPermissions[комірка]` ==
 *   причина відмови), але лише коли кількість комірок з кожною причиною ТОЧНО дорівнює лічильнику сервера.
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

/** Запити запису: область — по одному `scope` на частину, інакше `items` порціями ≤ 1000, послідовно. */
export async function sendCellStyles(
  path: string,
  periodKey: number,
  { cells, areas = null, style = {}, reset = false }: CellStylesVariables,
): Promise<PatchCellStylesResponse | null> {
  if (areas !== null) {
    let total: PatchCellStylesResponse | null = null;

    for (const area of areas) {
      const body: PatchCellStylesRequest = {
        periodKey,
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
    const body: PatchCellStylesRequest = { periodKey, items: chunk, reset };

    await apiFetch<unknown>(path, { method: 'PATCH', body: JSON.stringify(body) });
  }

  return null;
}

/** Тост відмови запису — один (`onError` оголошений, глобальний обробник мовчить). */
export function notifyCellStylesError(error: Error): void {
  const shown = problemText(error);
  const conflict = error instanceof EcrApiError && error.isConflict;

  logSuppressedDetail(shown);
  // `role="alert"` дає сам Mantine; `data-testid` — для e2e на справжньому стенді.
  notifications.show({
    color: conflict ? 'statusWarning' : 'statusError',
    message: conflict ? t('grid.cellColor.conflict') : (shown.detail ?? shown.title),
    closeButtonProps: notificationCloseButtonProps,
    ...{ 'data-testid': 'cell-color-toast' },
  });
}

/** Часткова відмова області: тост «N комірок не змінено» з причинами. */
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
