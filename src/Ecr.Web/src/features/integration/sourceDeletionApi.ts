import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/*
 * ✎ integ-source-delete-cascade: видалення з'єднання, сутності збору й потоку — перегляд наслідків, м'яке видалення в
 * кошик (202 + задача стирання після утримання), відновлення, кошик.
 *
 * ⛔ Адреси записані повністю (не збираються з помічника): сторож `Кожна_дія_сервера_має_споживача_в_інтерфейсі` шукає
 * літерал `/api/v1/…` разом із методом поруч.
 */

export type SourceDeletionKind = components['schemas']['SourceDeletionKind'];
export type SourceDeleteImpact = components['schemas']['SourceDeleteImpactDto'];
export type SourceDeleteImpactGroup = components['schemas']['SourceDeleteImpactGroup'];
export type SourceDeleteImpactItem = components['schemas']['SourceDeleteImpactItem'];
export type SourceDeleteRequest = components['schemas']['SourceDeleteRequest'];
export type SourceDeleteAccepted = components['schemas']['SourceDeleteAccepted'];
export type SourceDeletion = components['schemas']['SourceDeletionView'];

/** Кошик — один кеш на всі екрани джерел (перелік, сторінка з'єднання). */
export const SourceDeletionsQueryKey = ['source-deletions'] as const;

/** Перегляд наслідків — ключ на об'єкт: відкритий діалог перечитує саме його. */
export const deleteImpactKey = (kind: SourceDeletionKind, id: number) => ['source-delete-impact', kind, id] as const;

export function fetchDeleteImpact(kind: SourceDeletionKind, id: number): Promise<SourceDeleteImpact> {
  switch (kind) {
    case 'DataSource':
      return apiFetch<SourceDeleteImpact>(`/api/v1/data-sources/${id}/delete-impact`);
    case 'SourceEntity':
      return apiFetch<SourceDeleteImpact>(`/api/v1/sources/${id}/delete-impact`);
    case 'CalcSubject':
      return apiFetch<SourceDeleteImpact>(`/api/v1/calc-subjects/${id}/delete-impact`);
  }
}

/**
 * М'яке видалення. ⛔ `If-Match` — версія з ТОГО перегляду, який людина бачила; `impactHash` — його ж хеш: змінився перелік
 * — `409 deleteImpactChanged`, діалог перечитує наслідки.
 */
export function deleteSourceObject(
  kind: SourceDeletionKind,
  id: number,
  version: string,
  body: SourceDeleteRequest,
): Promise<SourceDeleteAccepted> {
  const init = { headers: { 'If-Match': `"${version}"` }, body: JSON.stringify(body) };
  switch (kind) {
    case 'DataSource':
      return apiFetch<SourceDeleteAccepted>(`/api/v1/data-sources/${id}`, { method: 'DELETE', ...init });
    case 'SourceEntity':
      return apiFetch<SourceDeleteAccepted>(`/api/v1/sources/${id}`, { method: 'DELETE', ...init });
    case 'CalcSubject':
      return apiFetch<SourceDeleteAccepted>(`/api/v1/calc-subjects/${id}`, { method: 'DELETE', ...init });
  }
}

export function restoreSourceObject(kind: SourceDeletionKind, id: number): Promise<SourceDeletion> {
  switch (kind) {
    case 'DataSource':
      return apiFetch<SourceDeletion>(`/api/v1/data-sources/${id}/restore`, { method: 'POST' });
    case 'SourceEntity':
      return apiFetch<SourceDeletion>(`/api/v1/sources/${id}/restore`, { method: 'POST' });
    case 'CalcSubject':
      return apiFetch<SourceDeletion>(`/api/v1/calc-subjects/${id}/restore`, { method: 'POST' });
  }
}

export function listSourceDeletions(): Promise<SourceDeletion[]> {
  return apiFetch<SourceDeletion[]>('/api/v1/source-deletions');
}
