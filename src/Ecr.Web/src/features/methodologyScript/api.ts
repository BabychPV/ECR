import { apiFetch } from '@/api/client';
import type {
  CatalogueDescriptionDto,
  CataloguePageDto,
  FormatConstResultDto,
  MethodologySubstancesDto,
  MethodologyScriptDto,
  PreviewScriptRequest,
  SaveScriptRequest,
  ScriptPreviewDto,
  ScriptTableDto,
  ScriptTextRequest,
  ScriptValidationDto,
} from './types';

/*
 * ⛔ The URL is written out in full in every function (including the method): the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks in the client for exactly the
 * `/api/v1/…` literals, not a prefix assembled by a helper.
 */

const JsonHeaders = { 'Content-Type': 'application/json' } as const;

/** Version script: text, diagnostics, schema. */
export function methodologyScript(
  methodologyId: number,
  versionId: number,
): Promise<MethodologyScriptDto> {
  return apiFetch<MethodologyScriptDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/script`,
  );
}

/**
 * Saves the text. Draft with the `Script` engine only; `expectedHash` catches an
 * edit from another tab (`409 ECR-CALC-0409.scriptChanged`).
 */
export function saveMethodologyScript(
  methodologyId: number,
  versionId: number,
  body: SaveScriptRequest,
): Promise<MethodologyScriptDto> {
  return apiFetch<MethodologyScriptDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/script`,
    { method: 'PUT', headers: JsonHeaders, body: JSON.stringify(body) },
  );
}

/** Checks the text without saving. */
export function validateMethodologyScript(
  methodologyId: number,
  versionId: number,
  body: ScriptTextRequest,
  signal?: AbortSignal,
): Promise<ScriptValidationDto> {
  return apiFetch<ScriptValidationDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/script/validate`,
    {
      method: 'POST',
      headers: JsonHeaders,
      body: JSON.stringify(body),
      ...(signal === undefined ? {} : { signal }),
    },
  );
}

/** Trial calculation on a document; writes nothing. */
export function previewMethodologyScript(
  methodologyId: number,
  versionId: number,
  body: PreviewScriptRequest,
): Promise<ScriptPreviewDto> {
  return apiFetch<ScriptPreviewDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/script/preview`,
    { method: 'POST', headers: JsonHeaders, body: JSON.stringify(body) },
  );
}

/** Canonical formatting of a `const` map literal by the server (`text = null` means unparsed). */
export function formatMethodologyScriptConst(
  methodologyId: number,
  versionId: number,
  body: ScriptTextRequest,
): Promise<FormatConstResultDto> {
  return apiFetch<FormatConstResultDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/script/format-const`,
    { method: 'POST', headers: JsonHeaders, body: JSON.stringify(body) },
  );
}

/** Substance composition of a version: substance code → reference record Id (for `OUT@<id>` in tests). */
export function methodologyScriptSubstances(
  methodologyId: number,
  versionId: number,
): Promise<MethodologySubstancesDto> {
  return apiFetch<MethodologySubstancesDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/substances`,
  );
}

/**
 * Live tables with columns by code (`Table` or `Template.Table`) for editor completion: one request instead of
 * reading the structures of all templates. A code without a live table is absent from the response.
 */
export function methodologyScriptTables(codes: readonly string[]): Promise<ScriptTableDto[]> {
  return apiFetch<ScriptTableDto[]>(
    `/api/v1/methodologies/script/tables?codes=${encodeURIComponent(codes.join(','))}`,
  );
}

/** A page of what the system has, by address; what the person may not see is not in it (F400). */
export function findInCatalogue(cursor: string | null, limit: number): Promise<CataloguePageDto> {
  return apiFetch<CataloguePageDto>(
    `/api/v1/catalogue?limit=${String(limit)}${cursor === null ? '' : `&cursor=${encodeURIComponent(cursor)}`}`,
  );
}

/** Fields of 1 to 50 things, in the order asked; changes nothing (F400). */
export function describeCatalogue(addresses: readonly string[]): Promise<CatalogueDescriptionDto[]> {
  return apiFetch<CatalogueDescriptionDto[]>('/api/v1/catalogue/describe', {
    method: 'POST',
    headers: JsonHeaders,
    body: JSON.stringify({ addresses }),
  });
}
