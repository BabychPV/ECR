import { useCallback, useEffect } from 'react';

/**
 * ✎ DOCUX L7: «Details / Review» повідомлення відкриває вкладку повідомлень інспектора (✎ D-584: «Messages», колишня
 * Status); «Show issues» (Cannot submit) — вкладку Issues.
 *
 * ⚠ Без маршрутизатора: повідомлення публікують і сітки (лінивий чанк, у тестах — без `Router`), а адресу
 * (`?panel=…`) ставить сам інспектор, підписаний тут (`useStatusRequests`).
 */
export type InspectorRequest = 'status' | 'issues';

const listeners = new Set<(tab: InspectorRequest) => void>();
/** Запит прийшов, поки інспектора (лінивий чанк) ще немає, — він виконає його, щойно змонтується. */
let pending: InspectorRequest | null = null;

function request(tab: InspectorRequest): void {
  if (listeners.size === 0) {
    pending = tab;
    return;
  }
  for (const listener of listeners) listener(tab);
}

export function requestStatusTab(): void {
  request('status');
}

/** ✎ D-584: відкрити Issues (перелік того, що треба виправити). */
export function requestIssuesTab(): void {
  request('issues');
}

/** Дія «відкрити повідомлення» для кнопок повідомлень. */
export function useOpenStatus(): () => void {
  return useCallback(() => requestStatusTab(), []);
}

/** Інспектор: відкрити запитану вкладку. */
export function useStatusRequests(open: (tab: InspectorRequest) => void): void {
  useEffect(() => {
    listeners.add(open);
    if (pending !== null) {
      const tab = pending;
      pending = null;
      open(tab);
    }
    return () => {
      listeners.delete(open);
    };
  }, [open]);
}
