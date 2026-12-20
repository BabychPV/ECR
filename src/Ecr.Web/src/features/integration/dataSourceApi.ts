import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** A data source — a connection from which collection entities are taken (FR-14.3). */
export type DataSource = components['schemas']['DataSourceView'];
export type SaveDataSourceBody = components['schemas']['SaveDataSourceRequest'];
export type DataSourceTestResult = components['schemas']['DataSourceTestResult'];

/*
 * ⛔ There is no secret field here — and not through forgetfulness: the human decision at
 * Q15-06 removed the secret store altogether (sources go under a service
 * account). The response has only `hasSecret`; the "replace secret" action
 * does not exist either here or on the server. `secretConfirmation` in the save body is
 * not a replacement but proof of knowing the secret when it would go to a new address (S3).
 *
 * ⛔ Addresses are written out in full, not assembled from a helper — the same technique
 * as in `scheduleApi.ts`: the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі`
 * looks for the literal `/api/v1/…` with the method next to it.
 */

/**
 * `If-Match` with the row version — the same contract as in `scheduleApi.ts`.
 *
 * ⛔ Mandatory for change and delete: without it the server answers `422`, and
 * if the connection was changed in the meantime — `409 ECR-JOB-0409`. Exactly the
 * `rowVersion` of the row that was SHOWN to the person must be passed, not one re-read before saving.
 */
function ifMatch(rowVersion: string): HeadersInit {
  return { 'If-Match': `"${rowVersion}"` };
}

export function listDataSources(): Promise<DataSource[]> {
  return apiFetch<DataSource[]>('/api/v1/data-sources');
}

export function createDataSource(body: SaveDataSourceBody): Promise<DataSource> {
  return apiFetch<DataSource>('/api/v1/data-sources', {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

/** Changes the source. The code does not change: collection entities rely on it. */
export function updateDataSource(
  id: number,
  body: SaveDataSourceBody,
  rowVersion: string,
): Promise<DataSource> {
  return apiFetch<DataSource>(`/api/v1/data-sources/${id}`, {
    method: 'PUT',
    headers: ifMatch(rowVersion),
    body: JSON.stringify(body),
  });
}

/**
 * Checks the connection to the source.
 *
 * ⚠ The body is empty: the reason is no longer entered (source-test-hang, 2026-12-09); the server writes the security log event itself.
 * A source refusal arrives as `{ ok: false, error, messageKey }` with status `200` — it is an answer, not a request
 * failure; `error` is a category, not the exception text (S3). On the server deadline — `messageKey: 'integration.test.timeout'`
 * and `timeoutSeconds`. `409` means a probe of this source is already running. `signal` — "Cancel" and the client
 * timeout (`sourceTest.tsx`).
 */
export function testDataSource(id: number, signal?: AbortSignal): Promise<DataSourceTestResult> {
  return apiFetch<DataSourceTestResult>(`/api/v1/data-sources/${id}/test`, {
    method: 'POST',
    body: JSON.stringify({}),
    ...(signal === undefined ? {} : { signal }),
  });
}

/**
 * Body of "Test connection" from an UNSAVED form (DESIGN-source-credentials §13.1).
 *
 * ⛔ `password` — only what the person entered in the form; the stored password is taken by the server by `sourceId` when the target is unchanged.
 */
export type TestConnectionBody = components['schemas']['TestDataSourceConnectionRequest'];

/**
 * Checks the connection by the form values, saving nothing. The response is the same as in `testDataSource`
 * (a refusal category, not the exception text). `429` — probe limit; a sign-in refusal from the body does not set "rejected".
 */
export function testConnectionFromBody(body: TestConnectionBody, signal?: AbortSignal): Promise<DataSourceTestResult> {
  return apiFetch<DataSourceTestResult>('/api/v1/data-sources/test-connection', {
    method: 'POST',
    body: JSON.stringify(body),
    ...(signal === undefined ? {} : { signal }),
  });
}
