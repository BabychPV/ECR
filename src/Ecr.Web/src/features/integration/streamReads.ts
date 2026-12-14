import { apiFetch } from '@/api/client';
import type { CalcSubjectList, CalcSubjectPipeline, CalcSubjectStream, CalcSubjectSyncState } from '@/features/calcSubjects/api';

/**
 * Читання потоків розрахунку для екранів джерел (картки з'єднань, сторінка сутності, майстер PI).
 *
 * ⚠ Бюджет маршруту (D-132, 250 КБ gzip): імпорт `@/features/calcSubjects/api` з чанків маршруту «Джерела» виносив
 * модуль (і `streamModel`) з чанка маршруту «Зовнішні розрахунки» в спільний — +0,6 КБ, понад межу. Тут лише
 * типи (стираються) і ті самі адреси й ключі кешу.
 *
 * ⛔ Ключі мусять дорівнювати `streamKeys` (інакше скидання кешу після «Create» не дійде до екрана потоку) — сторож
 * `streamReads.test.ts` звіряє їх і адреси з `calcSubjects/api`.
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

/** Ланцюг без кроків — потік ще не налаштовано (`/stream` тоді дає 404). Як `isEmptyChain` у `streamModel`. */
export function chainIsEmpty(pipeline: CalcSubjectPipeline | undefined): boolean {
  return pipeline !== undefined && pipeline.steps.length === 0;
}

export const readSyncState = (id: number): Promise<CalcSubjectSyncState> =>
  apiFetch<CalcSubjectSyncState>(`/api/v1/calc-subjects/${String(id)}/sync-state`);
