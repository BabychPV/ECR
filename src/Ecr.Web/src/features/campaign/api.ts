import {
  keepPreviousData,
  useInfiniteQuery,
  type InfiniteData,
  type UseInfiniteQueryResult,
} from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { nextCursorOf } from '@/features/common/infiniteList/mergePages';

/*
 * ✎ campaign-attention (макет ★ `docs/design/hybrid/campaign`): кампанія ПО ДОКУМЕНТАХ — `GET /api/v1/campaign/documents`.
 *
 * ⛔ Перелік НЕ звужується проєктами, на які в користувача є грант (`Q15-07`): доступ дає окреме право
 * `Report.ViewCampaign`. `projectId` тут — лише вибір людини в шапці екрана, а не звуження до «своїх».
 *
 * ⚠ Типи — зі ЗГЕНЕРОВАНОЇ схеми, не рукописні (`A7-34`/`A7-35`/`A7-36`). Старе зведення по проєктах
 * (`GET /api/v1/campaign/summary`) прибрано разом із сервером, щойно екран перейшов на цю адресу.
 *
 * ⛔ Підсумки (`totals`), класи (`attention`, `progress`), строки й «хто має діяти» рахує сервер.
 */

/** Відповідь: підсумки по документах обсягу (період ∩ проєкт ∩ пошук, F-6), усі проєкти періоду, сторінка рядків. */
export type CampaignDocuments = components['schemas']['CampaignDocumentsResponse'];

/**
 * Підсумки по документах ОБСЯГУ — період ∩ вибраний проєкт ∩ пошук (F-6); фільтр класу (чип) обсяг не звужує, тож
 * лічильник чипа — те, що покаже клік по ньому. `null` у станозалежних — R-1.
 */
export type CampaignDocumentTotals = components['schemas']['CampaignDocumentTotals'];

/** Рядок: один документ. */
export type CampaignDocumentRow = components['schemas']['CampaignDocumentRow'];

/** Проєкт кампанії (заголовок секції). */
export type CampaignProjectRow = components['schemas']['CampaignProjectRow'];

/** Клас уваги документа (сервер). */
export type CampaignAttention = NonNullable<components['schemas']['CampaignAttention']>;

/** Чип / етап смуги — серверний фільтр. */
export type CampaignDocumentFilter = NonNullable<components['schemas']['CampaignDocumentFilter']>;

/** Хто має діяти далі. */
export type CampaignActor = components['schemas']['CampaignActor'];

/** Що застосовано до переліку (без курсору). */
export interface CampaignDocumentsFilter {
  readonly periodKey: number;
  readonly filter: CampaignDocumentFilter;
  readonly projectId: number | null;
  readonly search: string;
}

/** Рядок запиту; порожні частини не передаються. */
export function campaignDocumentsQuery(filter: CampaignDocumentsFilter, cursor: string | null = null): string {
  const params = new URLSearchParams();
  params.set('periodKey', String(filter.periodKey));
  params.set('filter', filter.filter);
  if (filter.projectId !== null) params.set('projectId', String(filter.projectId));
  const search = filter.search.trim();
  if (search.length > 0) params.set('search', search);
  if (cursor !== null) params.set('cursor', cursor);

  return params.toString();
}

/**
 * Одна сторінка кампанії.
 *
 * ⛔ Адреса — літералом поруч із `apiFetch` (сторож `Кожна_дія_сервера_має_споживача_в_інтерфейсі`).
 */
export function campaignDocuments(filter: CampaignDocumentsFilter, cursor: string | null = null): Promise<CampaignDocuments> {
  return apiFetch<CampaignDocuments>(`/api/v1/campaign/documents?${campaignDocumentsQuery(filter, cursor)}`);
}

/**
 * Сторінки кампанії («Load more» — наступний курсор).
 *
 * ⚠ Без періоду запит не йде (`D-93`: стан документа поза періодом не визначений).
 * ⚠ `keepPreviousData`: зміна чипа не скидає екран у скелет — шапка з вердиктом лишається на місці.
 */
export function useCampaignDocuments(
  filter: CampaignDocumentsFilter | null,
): UseInfiniteQueryResult<InfiniteData<CampaignDocuments, string | null>> {
  return useInfiniteQuery({
    queryKey: ['campaign', 'documents', filter],
    queryFn: ({ pageParam }) => campaignDocuments(filter ?? EmptyFilter, pageParam),
    initialPageParam: null as string | null,
    getNextPageParam: (last, _pages, lastParam) => nextCursorOf(last, lastParam),
    enabled: filter !== null,
    placeholderData: keepPreviousData,
    refetchOnWindowFocus: false,
  });
}

const EmptyFilter: CampaignDocumentsFilter = { periodKey: 0, filter: 'Attention', projectId: null, search: '' };

/**
 * Сторінки → одна відповідь: шапка (підсумки, проєкти) — з ПЕРШОЇ сторінки, рядки — усіх, курсор — останньої.
 *
 * ⚠ Рядок, що вже прийшов, не дублюється (ключ — документ), навіть якщо між сторінками його клас змінився.
 */
export function mergeCampaignPages(pages: readonly CampaignDocuments[] | undefined): CampaignDocuments | undefined {
  const first = pages?.[0];
  const last = pages?.at(-1);
  if (pages === undefined || first === undefined || last === undefined) return undefined;

  const seen = new Set<number>();
  const items = pages
    .flatMap((page) => page.items)
    .filter((item) => {
      if (seen.has(item.documentId)) return false;
      seen.add(item.documentId);
      return true;
    });

  return { ...first, items, nextCursor: last.nextCursor };
}
