import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { JobSummary } from '@/api/types';
import { myTasksUrl } from './api';
import { jittered, jitteredUp, stepOf, streakOf } from '@/shared/polling/pollBackoff';
import { pollingJobCount } from './myTasks';

/*
 * ⛔ Адреса НЕ набирається тут іще раз: вона береться з `myTasksUrl`
 * (`features/jobs/api.ts`), де живуть і решта клієнтських літералів `/api/v1/jobs`.
 * Друга копія рядка — це друге місце, яке треба не забути правити, і перший же
 * привід для розбіжності між шапкою й екраном черги.
 */

/** Опитування, доки серед ВЛАСНИХ задач є `Queued`/`Running`. */
export const MyTasksActivePollMs = 3_000;

/**
 * Опитування, коли активних задач немає.
 *
 * ⛔ Не `false`, і це не марнотратство, а саме те, заради чого індикатор
 * існує. `useRecentJobs` зупиняє опитування на порожньому переліку — і має
 * рацію: екран `#/admin/jobs` відкривають, щоб подивитися на чергу ЗАРАЗ.
 * Шапка ж мусить ПОМІТИТИ появу задачі, якої ще секунду тому не було, —
 * зокрема поставленої з іншої вкладки або іншим пристроєм (`UX-09`: джерело —
 * сервер, тож індикатор переживає і вкладку, і рестарт). Зупинене опитування
 * означало б, що позначка з'явиться лише після наступної навігації.
 *
 * ⚠ 30 с — це той самий `staleTime` глобального клієнта запитів
 * (`app/queryClient.ts:52`), тобто в простої шапка не ходить на сервер
 * частіше, ніж будь-який інший запит застосунку вже вважає своє значення
 * застарілим.
 */
export const MyTasksIdlePollMs = 30_000;

/** Темп опитування шапки за переліком власних задач (P2-05: перерахунок формул його не прискорює). */
export function myTasksPollMs(jobs: readonly JobSummary[] | undefined): number {
  return pollingJobCount(jobs) > 0 ? MyTasksActivePollMs : MyTasksIdlePollMs;
}

/**
 * PERF-08: поки серед власних задач щось активне, але відповідь НЕ міняється (задача стоїть у черзі або крок
 * довгий) — шапка рідшає: 3 → 5 → 8 → 12 → 15 с. Щойно щось змінилось (новий рядок, стан, відсоток,
 * повідомлення) — знову 3 с, тож прогрес лишається живим.
 */
export const MyTasksBackoffSteps: readonly number[] = [
  MyTasksActivePollMs,
  5_000,
  8_000,
  12_000,
  15_000,
  15_000,
  15_000,
  15_000,
  // ✎ fx-live-b88-meds: «активна» задача, що довго стоїть без змін, фактично простій — далі темп простою (≥ 30 с).
  MyTasksIdlePollMs,
];

/** Підпис активних рядків: рівність двох підписів — «нічого не змінилось між двома відповідями». */
function activeSignature(jobs: readonly JobSummary[] | undefined): string | null {
  const active = (jobs ?? []).filter((job) => pollingJobCount([job]) > 0);

  return active.length === 0 ? null : JSON.stringify(active);
}

/**
 * `refetchInterval` шухляди: темп `myTasksPollMs` + відкладання на незмінній відповіді + розкид ±20 % (у простої — лише вгору: 30–36 с, ≤ 2 запити на хвилину).
 *
 * ⚠ Розкид потрібен і в простої (30 с): інакше тисяча вкладок, відкритих о 09:00, б'є на сервер в один момент.
 */
export function myTasksRefetchInterval(query: {
  readonly state: { readonly data: readonly JobSummary[] | undefined; readonly dataUpdatedAt: number };
}): number {
  const { data, dataUpdatedAt } = query.state;
  const signature = activeSignature(data);
  const streak = streakOf(query, dataUpdatedAt, signature);
  if (signature === null) return jitteredUp(myTasksPollMs(data), dataUpdatedAt);

  const step = stepOf(MyTasksBackoffSteps, streak);

  return step >= MyTasksIdlePollMs ? jitteredUp(step, dataUpdatedAt) : jittered(step, dataUpdatedAt);
}

/**
 * Власні фонові задачі для шухляди «My tasks» у шапці (`UI-07`, `BE-08`).
 *
 * ⛔ `mine=true` — НЕ клієнтський фільтр. Сервер бере власника з сеансу
 * (`JobsController.List`), і саме тому перелік власних задач доступний БЕЗ
 * права `System.ViewHealth` (`Q-156`). Фільтрування вже отриманого масиву за
 * `createdByUserId` не лише зайве — воно неможливе: без `mine` користувач без
 * права отримав би `403` ще до будь-якої фільтрації.
 *
 * ⚠ Ключ запиту — ВЛАСНИЙ (`['jobs', 'my-tasks']`), а не `['jobs', true]` екрана черги:
 * з F4-01 шапка питає сервер про ІНШЕ (`hideRoutine=true` — без успішних перерахунків
 * формул), і спільний ключ показував би одну відповідь під виглядом другої. Префікс
 * `['jobs']` той самий, тож інвалідації `['jobs']` (імпорт, повтор, скасування) зачіпають обидва.
 */
export function useMyTasks(): UseQueryResult<JobSummary[]> {
  return useQuery({
    queryKey: ['jobs', 'my-tasks'],
    queryFn: () => apiFetch<JobSummary[]>(myTasksUrl()),
    refetchInterval: (query) => myTasksRefetchInterval(query),
  });
}
