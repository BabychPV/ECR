import {
  keepPreviousData,
  useInfiniteQuery,
  useQuery,
  type InfiniteData,
  type UseInfiniteQueryResult,
  type UseQueryResult,
} from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { nextCursorOf } from '@/features/common/infiniteList/mergePages';

/**
 * Огляд кампанії звітності за період (`BE-22`).
 *
 * ⛔ Перелік НЕ звужується проєктами, на які в користувача є грант: доступ дає
 * окреме право `Report.ViewCampaign` (рішення людини `Q15-07`). Тому клієнт і
 * не передає жодного фільтра проєктів — його тут просто немає.
 *
 * ⚠ Тип — зі ЗГЕНЕРОВАНОЇ схеми, не рукописний: саме рукописні типи відповідей
 * і дали `A7-34`/`A7-35`/`A7-36`.
 */
export type CampaignSummary = components['schemas']['CampaignSummaryResponse'];

/** Рядок огляду: один проєкт і його лічильники. */
export type CampaignProject = components['schemas']['CampaignProjectSummary'];

/**
 * Підсумки кампанії по ВСІХ проєктах періоду, без стелі переліку.
 *
 * ⛔ Не сума `projects`: перелік обрізано стелею, і сума по ньому читалася б як
 * стан кампанії.
 */
export type CampaignTotals = components['schemas']['CampaignTotals'];

/**
 * «Хто затримує кампанію» — класифікація проєкту, яку рахує СЕРВЕР (одне
 * джерело правди для рядків і підсумків): `Done` — усе затверджено і є зріз;
 * `Overdue` — строк подання минув; `AtRisk` — до останнього дня ≤ N діб;
 * `InProgress` — решта.
 *
 * ⛔ R-1: у `CampaignProject.progress` і в лічильниках класів `totals` сервер віддає `null` читачу, що має
 * інструменти, які ховають аркуші: клас `Done` («усе затверджено») залежить від станів УСІХ аркушів. Тип самого
 * класу — без `null` (його додає генератор до переліку через nullable-поле).
 */
export type CampaignProgress = NonNullable<components['schemas']['CampaignProgress']>;

/**
 * Зведення кампанії за період.
 *
 * ⛔ Адреса записана ПОВНІСТЮ і поруч із `apiFetch`: сторож
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` шукає в коді клієнта саме
 * літерал `/api/v1/…` разом із функцією поруч, і винесений префікс зробив би
 * дію «недосяжною з інтерфейсу».
 */
export function campaignSummary(periodKey: number): Promise<CampaignSummary> {
  return apiFetch<CampaignSummary>(`/api/v1/campaign/summary?periodKey=${String(periodKey)}`);
}

/**
 * Огляд кампанії.
 *
 * ⚠ Без періоду запит НЕ йде: стан документа поза періодом не визначений
 * (`D-93`), і сервер відповів би `422`.
 */
export function useCampaignSummary(periodKey: number | null): UseQueryResult<CampaignSummary> {
  return useQuery({
    queryKey: ['campaign', 'summary', periodKey],
    queryFn: () => campaignSummary(periodKey ?? 0),
    enabled: periodKey !== null,
  });
}

/**
 * Чи бачить користувач кампанію цілком.
 *
 * ⛔ Відповідь сервера обрізана стелею переліку, і `totalProjects` — єдине, що
 * про це каже. Екран, який мовчки показує 200 рядків із 300, відповідає на
 * питання «хто затримує кампанію» неправдою: відстаючий може бути саме в тій
 * сотні, якої не видно.
 */
export function isCampaignTruncated(summary: CampaignSummary): boolean {
  return summary.totalProjects > summary.projects.length;
}

/*
 * ✎ campaign-attention (макет ★ `docs/design/hybrid/campaign`): кампанія ПО ДОКУМЕНТАХ — `GET /api/v1/campaign/documents`.
 *
 * ⛔ Та сама межа, що й вище: жодного фільтра грантів (`Q15-07`); `projectId` тут — лише вибір людини в шапці екрана,
 * а не звуження до «своїх». Підсумки (`totals`), класи (`attention`, `progress`), строки й «хто має діяти» рахує сервер.
 */

/** Відповідь: підсумки по ВСІХ документах періоду, проєкти, сторінка рядків. */
export type CampaignDocuments = components['schemas']['CampaignDocumentsResponse'];

/** Підсумки по всіх документах періоду; `null` у станозалежних — R-1. */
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
