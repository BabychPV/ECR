import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { PatchCellStylesResponse, TableSliceDto } from '@/api/types';
import type { CellStylesVariables } from './cellStylesMutation';

// ⛔ Бюджет чанка сітки (`check-bundle-budget.mjs`): тіло запису — окремим чанком, вантажиться першим записом.
const loadMutation = () => import('./cellStylesMutation');

/**
 * Запис користувацького кольору комірок (L4): `PATCH …/tables/{tid}/cell-styles`
 * (`PatchCellStylesRequest`: `periodKey`, `items`, `reset`).
 *
 * Семантика сервера: `null`/відсутнє поле — не чіпати, `""` — зняти, `reset: true` —
 * зняти все оформлення з перелічених комірок.
 *
 * - Область «рядок/колонка/таблиця» (`area`) йде ОДНИМ запитом зі `scope` (сервер розгортає, стеля 50 000,
 *   часткова відмова — `deniedCells`); `cells` тоді лише для оптимістичного оновлення.
 * - Виділення понад стелю сервера (2000) йде ПОРЦІЯМИ ≤ 1000, послідовно.
 * - Оптимістичне оновлення — лише після перевірки значень (`isValidPatch`).
 * - Після відмови (і завжди після завершення) зріз інвалідується: відкат іде на
 *   АКТУАЛЬНИЙ стан сервера, а не на знімок, що міг застаріти (409, часткове
 *   застосування порцій). `previous` — лише миттєвий відкат до відповіді сервера.
 * - Тост відмови один: `onError` оголошений, глобальний обробник мовчить.
 */
export function useCellStyles(documentId: number, tableInstanceId: number, periodKey: number) {
  const queryClient = useQueryClient();
  const sliceKey = queryKeys.slices.one(tableInstanceId, periodKey);
  const path = `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/cell-styles`;

  return useMutation({
    mutationFn: async (variables: CellStylesVariables): Promise<PatchCellStylesResponse | null> =>
      (await loadMutation()).sendCellStyles(path, periodKey, variables),
    meta: { handled: true },
    onMutate: async ({ cells }) => {
      const { applyStylePatches, isValidPatch } = await loadMutation();
      if (!cells.every(isValidPatch)) throw new Error('Invalid cell colour');

      await queryClient.cancelQueries({ queryKey: sliceKey });
      const previous = queryClient.getQueryData<TableSliceDto>(sliceKey);

      if (previous !== undefined) {
        queryClient.setQueryData<TableSliceDto>(sliceKey, applyStylePatches(previous, cells));
      }

      return { previous };
    },
    onError: async (error, _variables, context) => {
      if (context?.previous !== undefined) queryClient.setQueryData(sliceKey, context.previous);

      (await loadMutation()).notifyCellStylesError(error);
    },
    onSuccess: async (response) => {
      (await loadMutation()).notifyCellStylesPartial(response);
    },
    onSettled: async (response, error, variables, context) => {
      const { confirmedDenied, revertCellStyles } = await loadMutation();
      // ⛔ Perf: раніше ТУТ завжди йшов `invalidateQueries` зрізу = `GET /tables/{id}` (5,8 МБ на Land) після КОЖНОГО
      // кольору. Тепер успішний запис, який відповідь сервера підтвердила, лишає кеш як є (оптимістика == результат);
      // відмовлені сервером комірки (часткова відмова області) відкочуються точково, без перечитування.
      const current = error === null ? queryClient.getQueryData<TableSliceDto>(sliceKey) : undefined;
      const denied = current === undefined ? null : confirmedDenied(current, response ?? null, variables);

      if (error === null && denied !== null) {
        if (denied.length > 0) {
          queryClient.setQueryData<TableSliceDto>(sliceKey, (slice) =>
            slice === undefined ? slice : revertCellStyles(slice, denied, context?.previous),
          );
        }

        // Але `GET`, що почався ПІСЛЯ `onMutate` (а отже міг прочитати стару БД), перезаписав би підтверджене —
        // тоді перезапит, як у `applyPatchLocally` (G1-01).
        if (queryClient.getQueryState(sliceKey)?.fetchStatus !== 'fetching') return undefined;

        return queryClient.invalidateQueries({ queryKey: sliceKey, refetchType: 'all' });
      }

      // Відмова/409, часткова відмова, розбіжність лічильників, область без оптимістики — актуальний стан сервера.
      return queryClient.invalidateQueries({ queryKey: sliceKey });
    },
  });
}
