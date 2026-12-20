import { apiFetch } from '@/api/client';
import type { CalcSubjectList, CalcSubjectPipeline, CalcSubjectStream, CalcSubjectSyncState } from '@/features/calcSubjects/api';

/**
 * Reading calculation streams for source screens (connection cards, entity page, PI wizard).
 *
 * ⚠ Route budget (D-132, 250 KB gzip): importing `@/features/calcSubjects/api` from the "Sources" route chunks pulled
 * the module (and `streamModel`) out of the "External calculations" route chunk into a shared one — +0.6 KB, over the limit. Here only
 * types (erased) and the same addresses and cache keys.
 *
 * ⛔ The keys must equal `streamKeys` (otherwise a cache reset after "Create" will not reach the stream screen) — the guard
 * `streamReads.test.ts` checks them and the addresses against `calcSubjects/api`.
 */
export const streamReadKeys = {
  stream: (id: number) => ['calcSubjects', 'subject', id, 'stream'] as const,
  pipeline: (id: number) => ['calcSubjects', 'subject', id, 'pipeline'] as const,
  syncState: (id: number) => ['calcSubjects', 'subject', id, 'sync-state'] as const,
};

export const listStreams = (): Promise<CalcSubjectList> => apiFetch<CalcSubjectList>('/api/v1/calc-subjects');

export const readStream = (id: number): Promise<CalcSubjectStream> =>
  apiFetch<CalcSubjectStream>(`/api/v1/calc-subjects/${String(id)}/stream`);

export const readPipeline = (id: number): Promise<CalcSubjectPipeline> =>
  apiFetch<CalcSubjectPipeline>(`/api/v1/calc-subjects/${String(id)}/pipeline`);

/** A chain with no steps — the stream is not configured yet (`/stream` then gives 404). Like `isEmptyChain` in `streamModel`. */
export function chainIsEmpty(pipeline: CalcSubjectPipeline | undefined): boolean {
  return pipeline !== undefined && pipeline.steps.length === 0;
}

export const readSyncState = (id: number): Promise<CalcSubjectSyncState> =>
  apiFetch<CalcSubjectSyncState>(`/api/v1/calc-subjects/${String(id)}/sync-state`);
