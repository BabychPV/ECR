import { useInfiniteQuery, type UseInfiniteQueryResult, type InfiniteData } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

export type ProjectTasks = components['schemas']['ProjectTasksDto'];
export type ProjectTaskItem = components['schemas']['ProjectTaskItemDto'];

/** Розмір сторінки: шухляда показує початок переліку, решту - кнопкою «Показати ще». */
export const ProjectTasksPageSize = 50;

/** Опитування, поки шухляда відкрита. */
const OpenedPollMs = 60_000;

/**
 * Свіжість, поки шухляда закрита (лічильник кнопки): завдання проєктів міняються повільно (активація, кінець вікна,
 * запис джерела), а запит сервера важчий за сусідні - тому 5 хв, а не 60 с.
 */
const ClosedStaleMs = 300_000;

/**
 * ✎ project-window (етап 6, §9 п.5): «Завдання проєктів» - активувати чернетку наступного року, подати/погодити аркуші
 * для архівації, призначити джерело на рік (`GET /api/v1/me/project-tasks`).
 *
 * ⛔ Чиє завдання, вирішує сервер (отримувач переходу року з каналом «Мої завдання»; керівник проєкту); клієнт не
 * фільтрує. Завдання зникає саме, щойно умову виконано (живий запит).
 * ⚠ Ключ `['project-tasks', 'mine']` спільний для блоку шухляди й лічильника кнопки: один запит на обидва.
 */
export function useProjectTasks(opened: boolean): UseInfiniteQueryResult<InfiniteData<ProjectTasks, string | null>> {
  return useInfiniteQuery({
    queryKey: ['project-tasks', 'mine'],
    initialPageParam: null as string | null,
    queryFn: ({ pageParam }) =>
      apiFetch<ProjectTasks>(
        `/api/v1/me/project-tasks?limit=${String(ProjectTasksPageSize)}${
          pageParam === null ? '' : `&cursor=${encodeURIComponent(pageParam)}`
        }`,
      ),
    // ⚠ Кнопка - у шапці КОЖНОГО маршруту: зіпсована відповідь (не об'єкт сторінки) не має валити шапку.
    getNextPageParam: (last: ProjectTasks | null) => last?.nextCursor ?? undefined,
    refetchOnWindowFocus: true,
    refetchInterval: opened ? OpenedPollMs : false,
    staleTime: opened ? 0 : ClosedStaleMs,
  });
}

/** Усі завантажені рядки підряд (порядок сервера: вид за видом, у межах виду - за проєктом). */
export function projectTaskItems(data: InfiniteData<ProjectTasks, string | null> | undefined): readonly ProjectTaskItem[] {
  return data?.pages.flatMap((page: ProjectTasks | null) => (Array.isArray(page?.items) ? page.items : [])) ?? [];
}

/**
 * Куди веде завдання: активація й готовність року - вкладка «Lifecycle» проєкту (кнопка Activate і панель готовності
 * року); джерело на рік і проєкт-джерело без наступника (§7.7) - шторка потоку на «Зовнішніх розрахунках» (один потік) або сам перелік (кілька).
 */
export function projectTaskHref(item: Pick<ProjectTaskItem, 'kind' | 'projectId' | 'calcSubjectId'>): string {
  if (item.kind === 'AssignYearSource' || item.kind === 'SourceProjectNoSuccessor') {
    return item.calcSubjectId === null || item.calcSubjectId === undefined
      ? '/admin/external-calculations'
      : `/admin/external-calculations?panel=subject-${String(item.calcSubjectId)}`;
  }

  return `/projects/${String(item.projectId)}/lifecycle`;
}
