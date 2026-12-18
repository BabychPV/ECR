import { useMutation } from '@tanstack/react-query';
import { postRowLocks } from '@/features/documents/rowLocks/createApi';
import type { CreateRowLocksRequest } from '@/features/documents/rowLocks/api';
import { showApiError } from '@/shared/ui/notify';

/**
 * `POST …/row-locks`; успіх — `onCreated`, далі `refresh` (перелік і зрізи документа за період — `useRowLocksRefresh`
 * сітки); відмова — `showApiError` (текст каталогу за кодом, без сирої подробиці сервера).
 *
 * ✎ rowlock-split (бюджет PSS-20): модуль лише лінивого діалогу; оновлення приходить параметром, а не імпортом із
 * модулів сітки — інакше замикання діалогу тягне весь чанк сітки.
 */
export function useCreateRowLocks(documentId: number, onCreated: () => void, refresh: () => Promise<void>) {
  return useMutation({
    mutationFn: (body: CreateRowLocksRequest) => postRowLocks(documentId, body),
    onSuccess: async () => {
      onCreated();
      await refresh();
    },
    onError: (error: unknown) => showApiError(error),
  });
}
