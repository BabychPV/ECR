import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Result of "refresh from permit" (`POST /api/v1/documents/{documentId}/permit-bindings/{code}/refresh`). */
export type PermitRefreshResult = components['schemas']['PermitRefreshResultDto'];

/*
 * ⛔ The address is written out in full (the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal `/api/v1/…` together with
 * the method next to it). The consumer is the "From permit" strip of the document page (Permits, PM-11).
 */

/**
 * Adds new permit rows to the document table and updates limits and reference values, without deleting rows. Rows that
 * are no longer in the permit stay and are returned in `removedFromPermit`. Right — as for adding a row to this table;
 * closed period, submitted or approved sheet — `403 ECR-ACCS-0403`; unknown binding — `404 ECR-PRM-0404`.
 */
export function refreshPermitBinding(documentId: number, code: string, periodKey: number): Promise<PermitRefreshResult> {
  return apiFetch<PermitRefreshResult>(
    `/api/v1/documents/${String(documentId)}/permit-bindings/${encodeURIComponent(code)}/refresh?periodKey=${String(periodKey)}`,
    { method: 'POST' },
  );
}
