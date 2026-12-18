import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Колонка вʼюхи RTQP / табличної функції з підказкою ролі (майстер «Add PI data», крок 2). */
export type PiObjectColumn = components['schemas']['SourceObjectColumnDto'];
/** Роль колонки в сутності збору (`SourceColumnRole`). */
export type PiColumnRole = components['schemas']['SourceColumnRole'];
export type PiObjectPreviewRequest = components['schemas']['SourceObjectPreviewRequest'];
export type PiObjectPreview = components['schemas']['SourceObjectPreviewDto'];
export type PiElementPaths = components['schemas']['SourceElementPathsDto'];

/** Вид об'єкта каталогу, що має колонки. */
export type PiObjectKind = 'TemplateView' | 'TableFunction';

/** Ключі кешу: колонки й перегляд — окремо, бо перегляд читає PI довше за метадані. */
export const piObjectKeys = {
  columns: (dataSourceId: number, kind: PiObjectKind, name: string) =>
    ['data-sources', dataSourceId, 'objects', 'columns', kind, name] as const,
  preview: (dataSourceId: number, request: PiObjectPreviewRequest) =>
    ['data-sources', dataSourceId, 'objects', 'preview', request] as const,
  elementPaths: (dataSourceId: number, elementId: string) =>
    ['data-sources', dataSourceId, 'objects', 'element-paths', elementId] as const,
};

/*
 * ✎ integ-pi-source-wizard (lane 1): контракт для клієнтської ланки майстра (екрани 2–3 макета 11.12).
 * ⛔ Адреси записані повністю — сторож `Кожна_дія_сервера_має_споживача_в_інтерфейсі` шукає літерал `/api/v1/…`
 * разом із методом поруч (той самий прийом, що `sourceEntityApi.ts`).
 */

/**
 * Колонки вʼюхи `[Master].[Category].[…]` чи табличної функції з типами й підказаними ролями
 * (ID → Key, StartTime → Start, Modified → ChangedAt). Вʼюхи немає в PI — `422` (`viewMissing`); PI мовчить — `503`.
 */
export function fetchPiObjectColumns(dataSourceId: number, kind: PiObjectKind, name: string): Promise<PiObjectColumn[]> {
  const query = new URLSearchParams({ kind, name });
  return apiFetch<PiObjectColumn[]>(`/api/v1/data-sources/${dataSourceId}/objects/columns?${query.toString()}`);
}

/**
 * Перші рядки вʼюхи (від найновішого) або власного запиту RTQP (лише один `SELECT`, межі — `@PeriodStart`/`@PeriodEnd`).
 * Нічого не зберігає.
 */
export function previewPiObject(dataSourceId: number, request: PiObjectPreviewRequest): Promise<PiObjectPreview> {
  return apiFetch<PiObjectPreview>(`/api/v1/data-sources/${dataSourceId}/objects/preview`, {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/**
 * ✎ all1217-pi-data-flow: повні шляхи ієрархії AF елемента (імена елементів повторюються — шлях їх розрізняє). Одне
 * звернення до PI на обраний елемент.
 */
export function fetchPiElementPaths(dataSourceId: number, elementId: string): Promise<PiElementPaths> {
  const query = new URLSearchParams({ elementId });
  return apiFetch<PiElementPaths>(`/api/v1/data-sources/${dataSourceId}/objects/element-paths?${query.toString()}`);
}
