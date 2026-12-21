import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Probe read by months (the "Add PI data" wizard, step 4). */
export type PiDryRunRequest = components['schemas']['SourceDryRunRequest'];
export type PiDryRun = components['schemas']['SourceDryRunDto'];
export type PiDryRunMonth = components['schemas']['SourceDryRunMonthDto'];
/** Calculation stream fields from the roles of the entity's columns (destination A). */
export type PiStreamFromRoles = components['schemas']['SourceStreamFromRolesDto'];
export type CalcSubjectStream = components['schemas']['CalcSubjectStreamDto'];

/*
 * ✎ integ-pi-source-wizard (lanes 4–5): the contract for the wizard's client lane (screens 4 and 7 of layout 11.12).
 * ⛔ Addresses are written out in full — the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal `/api/v1/…`
 * with the method next to it (the same technique as `piObjectsApi.ts`).
 */

/**
 * Probe read of an entity by months (`yyyy-MM`, no more than 12): events, sums of Value-role columns, unmapped values
 * of Dimension-role columns (for columns with a dictionary in the query). The month is by Start in the site time zone. Stores nothing.
 */
export function dryRunPiSource(sourceEntityId: number, request: PiDryRunRequest): Promise<PiDryRun> {
  return apiFetch<PiDryRun>(`/api/v1/sources/${sourceEntityId}/dry-run`, {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/** Stream fields from entity roles (Key → event ID and key, Start → range and date, ChangedAt → watermark). No write. */
export function fetchPiStreamFromRoles(sourceEntityId: number): Promise<PiStreamFromRoles> {
  return apiFetch<PiStreamFromRoles>(`/api/v1/sources/${sourceEntityId}/stream-config`);
}

/**
 * ✎ integ-pi-wizard-inline-create: "+ New stream" in step 3 — the same `POST …/streams` as the stream editor.
 * ⚠ Here, not an import from `features/calcSubjects/api`: otherwise the shared module would be pulled out as a separate chunk into the static graph
 * of the ExternalCalculationsPage route (budget D-132).
 */
export function createPiStream(body: CalcSubjectStream): Promise<CalcSubjectStream> {
  return apiFetch<CalcSubjectStream>('/api/v1/calc-subjects/streams', { method: 'POST', body: JSON.stringify(body) });
}

/** "Add input from PI": the entity becomes a stream input; the rest of the stream configuration is unchanged. */
export function addPiInputToStream(calcSubjectId: number, sourceEntityId: number): Promise<CalcSubjectStream> {
  return apiFetch<CalcSubjectStream>(`/api/v1/calc-subjects/${calcSubjectId}/inputs`, {
    method: 'POST',
    body: JSON.stringify({ sourceEntityId }),
  });
}
