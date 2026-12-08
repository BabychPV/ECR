import { useSyncExternalStore, type JSX } from 'react';

/**
 * ✎ perf-live-doc96 (бюджет маршруту D-132): пункти меню «More» документа (журнал, номер справи, перенос версії, доступ до
 * редагування, видалення) публікує лінивий `DocumentMenuActionsHost`, а читає рядок дій (`DocumentActionBar`, теж лінивий).
 * Сторінка документа цього сховища НЕ читає: інакше кожна публікація перемальовувала б її разом із хостом — по колу.
 */
type Items = readonly (JSX.Element | null)[];

const empty: Items = [];
let current: Items = empty;
const listeners = new Set<() => void>();

/** Хост публікує свої пункти (нові елементи на кожен свій рендер); `null` — хост пішов. */
export function publishDocumentMenuItems(items: Items | null): void {
  current = items ?? empty;
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** Пункти меню «More» від хоста; поки він не завантажився — порожньо. */
export function useDocumentMenuItems(): Items {
  return useSyncExternalStore(subscribe, () => current, () => empty);
}
