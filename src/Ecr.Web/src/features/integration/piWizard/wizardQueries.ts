import { fetchSourceCatalog } from '@/features/mapping/piafCatalogApi';
import { fetchEventTemplates, probeSourceEvents } from '@/features/sources/sourceEventsApi';
import { fetchPiElementPaths, fetchPiObjectColumns, piObjectKeys, previewPiObject, type PiObjectPreviewRequest } from '../piObjectsApi';

/*
 * Запити майстра: кроки 1 і 2 читають ті самі ключі, тож перегляд і колонки, прочитані на кроці 1, крок 2 бере з кешу.
 * ⚠ `retry: false`: PI — інтерактивний вибір; 503 джерела показується одразу з «повторити», а не через ~20 с повторів.
 */

/** Перші 5 рядків вʼюхи (від найновішого). */
export function viewPreviewRequest(view: string): PiObjectPreviewRequest {
  return { view, sql: null, rows: 5, fromUtc: null, toUtc: null };
}

/** Перші 5 рядків власного запиту (вікно — останній 31 день, як на сервері за замовчуванням). */
export function sqlPreviewRequest(sql: string): PiObjectPreviewRequest {
  return { view: null, sql, rows: 5, fromUtc: null, toUtc: null };
}

export function previewQuery(dataSourceId: number, request: PiObjectPreviewRequest) {
  return {
    queryKey: piObjectKeys.preview(dataSourceId, request),
    queryFn: () => previewPiObject(dataSourceId, request),
    retry: false,
    staleTime: 60_000,
  } as const;
}

export function viewColumnsQuery(dataSourceId: number, view: string) {
  return {
    queryKey: piObjectKeys.columns(dataSourceId, 'TemplateView', view),
    queryFn: () => fetchPiObjectColumns(dataSourceId, 'TemplateView', view),
    retry: false,
    staleTime: 300_000,
  } as const;
}

export function eventTemplatesQuery(dataSourceId: number) {
  return {
    queryKey: ['data-sources', dataSourceId, 'event-templates'] as const,
    queryFn: () => fetchEventTemplates(dataSourceId),
    retry: false,
    staleTime: 300_000,
  } as const;
}

/** 5 останніх подій шаблону. */
export function latestEventsQuery(dataSourceId: number, template: string) {
  return {
    queryKey: ['data-sources', dataSourceId, 'probe-events', template, 5] as const,
    queryFn: () => probeSourceEvents(dataSourceId, { template, maxEvents: 5 }),
    retry: false,
    staleTime: 60_000,
  } as const;
}

/** Атрибути шаблону елементів — вузол каталогу `?template=<ім'я>`. */
export function templateNodeQuery(dataSourceId: number, template: string) {
  const path = `?template=${template}`;

  return {
    queryKey: ['piaf-catalog', dataSourceId, path, '', null] as const,
    queryFn: () => fetchSourceCatalog(dataSourceId, { path, search: '', cursor: null }),
    retry: false,
    staleTime: 300_000,
  } as const;
}

/** Скільки атрибутів шаблону показує перевірка на реальних значеннях (сервер приймає до 20). */
export const TemplatePreviewAttributes = 6;

/**
 * ✎ all1217-pi-data-flow: поточні значення атрибутів шаблону елементів — тим самим запитом за шаблоном, яким читатиме
 * збір. Обраний атрибут — першим; обраний елемент — лише його рядок.
 */
export function templatePreviewRequest(
  template: string,
  attributes: readonly string[],
  elementId: string | null,
): PiObjectPreviewRequest {
  return { view: null, sql: null, rows: 5, fromUtc: null, toUtc: null, template, attributes: [...attributes], elementId };
}

/** Шляхи ієрархії AF обраного елемента. */
export function elementPathsQuery(dataSourceId: number, elementId: string) {
  return {
    queryKey: piObjectKeys.elementPaths(dataSourceId, elementId),
    queryFn: () => fetchPiElementPaths(dataSourceId, elementId),
    retry: false,
    staleTime: 300_000,
  } as const;
}
