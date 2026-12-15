import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ project-window (етап 7, порція 2, P7b): вікно обслуговування нічного перенесення року в архів — стан для банера в
 * оболонці застосунку. Право не потрібне (будь-хто, хто увійшов).
 *
 * ⚠ Типи — прямо зі схеми: рукописних копій відповідей тут немає.
 */
export type MaintenanceWindowView = Schemas['MaintenanceWindowView'];
export type MaintenanceWindowNotice = Schemas['MaintenanceWindowNotice'];

/** Ключ стану вікна — один на застосунок (поза `queryKeys.ts`: споживач один, оболонка). */
export const maintenanceWindowKey = ['maintenance-window'] as const;

/**
 * Інтервал опитування: оголошення приходить за 15 хв до старту, пауза — на години, тож хвилина — досить швидко, і
 * це один дешевий запит на вкладку (сервер читає з кешу вузла ~5 с). Прихована вкладка не опитує
 * (`refetchIntervalInBackground` вимкнено), повернення у вкладку — одне читання (`refetchOnWindowFocus`).
 */
export const MaintenancePollMs = 60_000;

/** `GET /api/v1/maintenance/window` — чинне вікно; `window = null` — вікна немає. */
export function fetchMaintenanceWindow(): Promise<MaintenanceWindowView> {
  return apiFetch<MaintenanceWindowView>('/api/v1/maintenance/window');
}

/** Стан вікна з опитуванням раз на {@link MaintenancePollMs}; `enabled = false` — не питати зовсім. */
export function useMaintenanceWindow(enabled: boolean): UseQueryResult<MaintenanceWindowView> {
  return useQuery({
    queryKey: maintenanceWindowKey,
    queryFn: fetchMaintenanceWindow,
    enabled,
    staleTime: MaintenancePollMs / 2,
    refetchInterval: MaintenancePollMs,
    refetchOnWindowFocus: true,
    // Збій опитування банера — не привід для повторів: наступне опитування за хвилину.
    retry: false,
  });
}
