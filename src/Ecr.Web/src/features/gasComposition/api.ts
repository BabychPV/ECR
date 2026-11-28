import { apiEnqueue, apiFetch } from '@/api/client';
import { formatMonthYear } from '@/shared/format';
import type { components } from '@/api/schema';

/**
 * Склад газу (D-NEW, людина 24.11): потоки → кейси → версії складу, власник — ECR. Сервер —
 * `GasCompositionController` (`/api/v1/gas-composition/*`); правила шкали версій, Σ і замкнених періодів — там.
 */
export type GasStreamList = components['schemas']['GasStreamListDto'];
export type GasStreamListItem = components['schemas']['GasStreamListItemDto'];
export type GasStreamDetail = components['schemas']['GasStreamDetailDto'];
export type GasCase = components['schemas']['GasCaseDto'];
export type GasVersion = components['schemas']['GasVersionDto'];
export type GasComponent = components['schemas']['GasComponentDto'];
export type GasComponentValue = components['schemas']['GasComponentValue'];
export type GasChangeResult = components['schemas']['GasChangeResultDto'];
export type GasStreamRequest = components['schemas']['GasStreamRequest'];
export type GasVersionCreateRequest = components['schemas']['GasVersionCreateRequest'];
export type GasVersionUpdateRequest = components['schemas']['GasVersionUpdateRequest'];
export type GasImportRun = components['schemas']['FlertSyncRunDto'];

/*
 * ⛔ Адреса і метод — літералами поруч (`{ method: 'PUT', … }`): сторож `Кожна_дія_сервера_має_споживача_в_інтерфейсі`
 * шукає в коді клієнта літерал `/api/v1/…` разом із методом одразу після нього.
 */
const JsonHeaders = { 'Content-Type': 'application/json' };

export const listStreams = (): Promise<GasStreamList> => apiFetch<GasStreamList>('/api/v1/gas-composition/streams');

export const listComponents = (): Promise<GasComponent[]> => apiFetch<GasComponent[]>('/api/v1/gas-composition/components');

export const getStream = (id: number): Promise<GasStreamDetail> =>
  apiFetch<GasStreamDetail>(`/api/v1/gas-composition/streams/${String(id)}`);

export const createStream = (request: GasStreamRequest): Promise<GasChangeResult> =>
  apiFetch<GasChangeResult>('/api/v1/gas-composition/streams', { method: 'POST', headers: JsonHeaders, body: JSON.stringify(request) });

export const updateStream = (id: number, request: GasStreamRequest): Promise<GasChangeResult> =>
  apiFetch<GasChangeResult>(`/api/v1/gas-composition/streams/${String(id)}`, { method: 'PUT', headers: JsonHeaders, body: JSON.stringify(request) });

export const deleteStream = (id: number): Promise<GasChangeResult> =>
  apiFetch<GasChangeResult>(`/api/v1/gas-composition/streams/${String(id)}`, { method: 'DELETE' });

export const createVersion = (streamId: number, request: GasVersionCreateRequest): Promise<GasChangeResult> =>
  apiFetch<GasChangeResult>(`/api/v1/gas-composition/streams/${String(streamId)}/versions`, { method: 'POST', headers: JsonHeaders, body: JSON.stringify(request) });

export const renameCase = (streamId: number, from: string, to: string): Promise<GasChangeResult> =>
  apiFetch<GasChangeResult>(`/api/v1/gas-composition/streams/${String(streamId)}/cases`, { method: 'PUT', headers: JsonHeaders, body: JSON.stringify({ from, to }) });

export const updateVersion = (versionId: number, request: GasVersionUpdateRequest): Promise<GasChangeResult> =>
  apiFetch<GasChangeResult>(`/api/v1/gas-composition/versions/${String(versionId)}`, { method: 'PUT', headers: JsonHeaders, body: JSON.stringify(request) });

export const deleteVersion = (versionId: number): Promise<GasChangeResult> =>
  apiFetch<GasChangeResult>(`/api/v1/gas-composition/versions/${String(versionId)}`, { method: 'DELETE' });

/** Разовий імпорт із FLERT (лише в порожню базу): 202 з `jobId`. */
export const startImport = (): Promise<{ jobId: string }> => apiEnqueue('/api/v1/gas-composition/import');

/**
 * Σ мол.% для показу (індикатор, «Σ = 99.98 %»), з точністю до 1e-9. ⚠ Самі значення на дроті — рядки `decimal`
 * повної точності (`DecimalAsStringJsonConverter`); їх клієнт шле назад як є, а Σ, що вирішує, рахує сервер.
 */
/**
 * Номер потоку для показу: літерал «NULL» (так його лишив імпорт із FLERT) і порожній текст — це «номера немає».
 * ⚠ Захист на показі; джерело виправлено в імпортері (`FlertCompositionMapping.NullIfBlankOrNullLiteral`).
 */
export function streamNumber(value: string | null | undefined): string | null {
  const trimmed = value?.trim();
  return trimmed === undefined || trimmed.length === 0 || trimmed.toUpperCase() === 'NULL' ? null : trimmed;
}

export function sumOf(values: readonly { molPct: string | number }[]): number {
  return Math.round(values.reduce((total, value) => total + Number(value.molPct), 0) * 1e9) / 1e9;
}

/** Допуск Σ навколо 100 (той самий, що на сервері — `GasCompositionRules.SumTolerance`). */
export const SumTolerance = 0.5;

/** Чи Σ поза 100 ± 0.5 (порожній склад — теж). */
export function deviates(sum: number): boolean {
  return sum === 0 || Math.abs(sum - 100) > SumTolerance + 1e-12;
}

/** Місяць дії версії мовою інтерфейсу: `2026-03-01` → «March 2026». */
export function monthOf(date: string): string {
  const [year, month] = date.split('-').map(Number);
  return formatMonthYear(year ?? 0, month ?? 0);
}

/**
 * Останній місяць, коли версія ще діє: кінець вікна виключний (`validTo` — перший день наступної версії), тож показуємо
 * місяць ДО нього: `2026-03-01` → «February 2026».
 */
export function lastMonthOf(validTo: string): string {
  const [year, month] = validTo.split('-').map(Number);
  const y = year ?? 0;
  const m = month ?? 1;
  return m === 1 ? formatMonthYear(y - 1, 12) : formatMonthYear(y, m - 1);
}