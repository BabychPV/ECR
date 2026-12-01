import { useEffect } from 'react';
import { skipToken, useQuery, useQueryClient } from '@tanstack/react-query';

/** Запасна затримка: зрізу може не бути (порожній аркуш, відмова) — другу чергу читань пускаємо через 8 с. */
export const FIRST_SLICE_FALLBACK_MS = 8000;

/**
 * ✎ speed-first-open: `true`, щойно сітка поклала `true` у кеш `['first-slice', documentId, periodKey]`
 * (`DocumentGrid`, перший зріз прийшов) або спрацював запасний таймер. Ключ лише читається з кешу
 * (`skipToken`) — не «запит у польоті»; новий документ/період = новий ключ = `false`.
 */
export function useAfterFirstSlice(documentId: number, periodKey: number): boolean {
  const queryClient = useQueryClient();
  const done = useQuery<boolean>({ queryKey: ['first-slice', documentId, periodKey], queryFn: skipToken }).data ?? false;
  useEffect(() => {
    const timer = setTimeout(
      () => queryClient.setQueryData<boolean>(['first-slice', documentId, periodKey], true),
      FIRST_SLICE_FALLBACK_MS,
    );
    return () => clearTimeout(timer);
  }, [queryClient, documentId, periodKey]);
  return done;
}
