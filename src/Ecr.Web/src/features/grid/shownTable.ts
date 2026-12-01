import { useSyncExternalStore } from 'react';

/**
 * ✎ integ-sheet-open-table AC-2: яку таблицю аркуша показує робоче місце (`SheetWorkspace`), коли адреса її не називає
 * (`?table=` немає — обрано за пам'яттю/проблемами/даними). Чат таблиці (`useChatTable`) бере ту саму, щоб обговорення
 * не прив'язувалось до іншої таблиці, ніж та, що на екрані. Адресу вибір НЕ змінює: посилання «без таблиці» лишається
 * таким, яким його відкрили.
 *
 * ⚠ Модуль без залежностей: пише чанк сітки, читає чанк чату (`D-132`).
 */
let shown: string | null = null;
const listeners = new Set<() => void>();

/** Ключ показаної таблиці (`tableUrlKey`); `null` — робоче місце не змонтоване. */
export function publishShownTable(key: string | null): void {
  if (shown === key) return;
  shown = key;
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

const read = (): string | null => shown;

/** Ключ показаної таблиці з підпискою. */
export function useShownTable(): string | null {
  return useSyncExternalStore(subscribe, read, read);
}
