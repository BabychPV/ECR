import { apiFetch } from '@/api/client';
import type { CreateRowLocksRequest, RowLockDto } from './api';

/*
 * ✎ rowlock-split (бюджет PSS-20): створення блокувань — окремим модулем, який імпортує лише лінивий діалог
 * (`useCreateRowLocks`), а не сітка (`api.ts` читає сітка, тож він живе в її чанку).
 * ⛔ Адреса — ПОВНІСТЮ поруч із `apiFetch` (сторож `EndpointCoverageTests` шукає літерал `/api/v1/…`).
 */

/** `POST /api/v1/documents/{id}/row-locks` — блокує рядки таблиці (усе або нічого). */
export function postRowLocks(documentId: number, body: CreateRowLocksRequest): Promise<RowLockDto[]> {
  return apiFetch<RowLockDto[]>(`/api/v1/documents/${String(documentId)}/row-locks`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}
