import { apiEnqueue, apiFetch } from '@/api/client';
import { formatMonthYear } from '@/shared/format';
import type { components } from '@/api/schema';

/**
 * Gas composition (D-610, human 24.11): streams → cases → composition versions, the owner is ECR. The server —
 * `GasCompositionController` (`/api/v1/gas-composition/*`); the rules of the version scale, Σ and closed periods are there.
 */
export type GasStreamList = components['schemas']['GasStreamListDto'];
export type GasStreamListItem = components['schemas']['GasStreamListItemDto'];
export type GasStreamDetail = components['schemas']['GasStreamDetailDto'];
export type GasCase = components['schemas']['GasCaseDto'];
export type GasSumCheck = components['schemas']['GasSumCheckDto'];
export type GasVersion = components['schemas']['GasVersionDto'];
export type GasComponent = components['schemas']['GasComponentDto'];
export type GasComponentValue = components['schemas']['GasComponentValue'];
export type GasChangeResult = components['schemas']['GasChangeResultDto'];
export type GasStreamRequest = components['schemas']['GasStreamRequest'];
export type GasVersionCreateRequest = components['schemas']['GasVersionCreateRequest'];
export type GasVersionUpdateRequest = components['schemas']['GasVersionUpdateRequest'];
export type GasImportRun = components['schemas']['FlertSyncRunDto'];

/*
 * ⛔ URL and method as literals side by side (`{ method: 'PUT', … }`): the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі`
 * looks in client code for a literal `/api/v1/…` with the method right after it.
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

/** `contentVersion` — the stream as it was opened: the server refuses to delete one that is different by now (F418). */
export const deleteStream = (id: number, contentVersion?: string | null): Promise<GasChangeResult> =>
  contentVersion === null || contentVersion === undefined
    ? apiFetch<GasChangeResult>(`/api/v1/gas-composition/streams/${String(id)}`, { method: 'DELETE' })
    : apiFetch<GasChangeResult>(`/api/v1/gas-composition/streams/${String(id)}?baseVersion=${encodeURIComponent(contentVersion)}`, { method: 'DELETE' });

export const createVersion = (streamId: number, request: GasVersionCreateRequest): Promise<GasChangeResult> =>
  apiFetch<GasChangeResult>(`/api/v1/gas-composition/streams/${String(streamId)}/versions`, { method: 'POST', headers: JsonHeaders, body: JSON.stringify(request) });

export const renameCase = (streamId: number, from: string, to: string, baseVersion?: string | null): Promise<GasChangeResult> =>
  apiFetch<GasChangeResult>(`/api/v1/gas-composition/streams/${String(streamId)}/cases`, { method: 'PUT', headers: JsonHeaders, body: JSON.stringify({ from, to, baseVersion: baseVersion ?? null }) });

export const updateVersion = (versionId: number, request: GasVersionUpdateRequest): Promise<GasChangeResult> =>
  apiFetch<GasChangeResult>(`/api/v1/gas-composition/versions/${String(versionId)}`, { method: 'PUT', headers: JsonHeaders, body: JSON.stringify(request) });

export const deleteVersion = (versionId: number, version?: string | null): Promise<GasChangeResult> =>
  version === null || version === undefined
    ? apiFetch<GasChangeResult>(`/api/v1/gas-composition/versions/${String(versionId)}`, { method: 'DELETE' })
    : apiFetch<GasChangeResult>(`/api/v1/gas-composition/versions/${String(versionId)}?baseVersion=${encodeURIComponent(version)}`, { method: 'DELETE' });

/** One-time import from FLERT (only into an empty database): 202 with `jobId`. */
export const startImport = (): Promise<{ jobId: string }> => apiEnqueue('/api/v1/gas-composition/import');

/**
 * Σ mol.% for display (indicator, "Σ = 99.98 %"), accurate to 1e-9. ⚠ The values themselves on the wire are full-precision `decimal`
 * strings (`DecimalAsStringJsonConverter`); the client sends them back as is, and the Σ that decides is computed by the server.
 */
/**
 * Stream number for display: the literal "NULL" (as the FLERT import left it) and empty text mean "no number".
 * ⚠ A display-side protection; the source is fixed in the importer (`FlertCompositionMapping.NullIfBlankOrNullLiteral`).
 */
export function streamNumber(value: string | null | undefined): string | null {
  const trimmed = value?.trim();
  return trimmed === undefined || trimmed.length === 0 || trimmed.toUpperCase() === 'NULL' ? null : trimmed;
}

export function sumOf(values: readonly { molPct: string | number }[]): number {
  return Math.round(values.reduce((total, value) => total + Number(value.molPct), 0) * 1e9) / 1e9;
}

/**
 * Whether Σ is a finding: there is no composition, or Σ is further from 100 than the rule of the registry allows (the same as on the server,
 * `GasCompositionRules.Deviates`). Without an active rule only an empty composition is one: no number is guessed here.
 */
export function deviates(sum: number, check: GasSumCheck | null): boolean {
  if (sum === 0) return true;
  const tolerance = check?.tolerance ?? null;
  return tolerance !== null && Math.abs(sum - 100) > Number(tolerance) + 1e-12;
}

/** Version effective month in the interface language: `2026-03-01` → "March 2026". */
export function monthOf(date: string): string {
  const [year, month] = date.split('-').map(Number);
  return formatMonthYear(year ?? 0, month ?? 0);
}

/**
 * The last month the version still applies: the end of the window is exclusive (`validTo` — the first day of the next version), so we show
 * the month BEFORE it: `2026-03-01` → "February 2026".
 */
export function lastMonthOf(validTo: string): string {
  const [year, month] = validTo.split('-').map(Number);
  const y = year ?? 0;
  const m = month ?? 1;
  return m === 1 ? formatMonthYear(y - 1, 12) : formatMonthYear(y, m - 1);
}