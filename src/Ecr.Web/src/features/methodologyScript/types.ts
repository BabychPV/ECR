import type { components } from '@/api/schema';

/**
 * DTO of the methodology script (plan `METHODOLOGY-SCRIPT-PLAN.md`, sect. 5.4):
 * aliases of generated schemas, not a second copy of fields. The rest of the feature imports
 * types only from here.
 */
type Schemas = components['schemas'];

/** Methodology version engine. */
export type ScriptEngine = Schemas['MethodologyEngine'];

/** Diagnostic: line, column and length are 1-based. */
export type ScriptDiagnosticDto = Schemas['ScriptDiagnosticDto'];

/** Table mentioned in the script (`alias` only for `table Alias = …`). */
export type ScriptOutlineTableDto = Schemas['ScriptOutlineTableDto'];
export type ScriptOutlineInputDto = Schemas['ScriptOutlineInputDto'];
export type ScriptOutlineOutputDto = Schemas['ScriptOutlineOutputDto'];
export type ScriptOutlineConstantDto = Schemas['ScriptOutlineConstantDto'];
export type ScriptOutlineVariableDto = Schemas['ScriptOutlineVariableDto'];
export type ScriptOutlineFunctionDto = Schemas['ScriptOutlineFunctionDto'];
export type ScriptOutlineDto = Schemas['ScriptOutlineDto'];

/** What the system has (F400). */
export type CatalogueItemDto = Schemas['CatalogueItemDto'];
export type CataloguePageDto = Schemas['CataloguePageDto'];
export type CatalogueDescriptionDto = Schemas['CatalogueDescriptionDto'];

/** Substance composition of a version. */
export type MethodologySubstancesDto = Schemas['MethodologySubstancesDto'];

export type MethodologyScriptDto = Schemas['MethodologyScriptDto'];
export type SaveScriptRequest = Schemas['SaveMethodologyScriptRequest'];
/** Body of `validate` and `format-const`. */
export type ScriptTextRequest = Schemas['ScriptTextRequest'];
export type ScriptValidationDto = Schemas['ScriptValidationDto'];
export type PreviewScriptRequest = Schemas['PreviewMethodologyScriptRequest'];
export type ScriptPreviewDto = Schemas['ScriptPreviewDto'];
export type ScriptPreviewTableDto = Schemas['ScriptPreviewTable'];
export type ScriptPreviewRowDto = Schemas['ScriptPreviewRow'];
/** Live table with columns for completion: `GET /api/v1/methodologies/script/tables?codes=`. */
export type ScriptTableDto = Schemas['ScriptTableDto'];
export type ScriptPreviewValueDto = Schemas['ScriptPreviewValue'];
/** Input of the selected row: `{ name, value, text, unitId }`; the "from row" test is built from it. */
export type ScriptPreviewInputDto = Schemas['ScriptPreviewInput'];
/** `{ text | null, kind | null, diagnostics[] }`: `text = null` means the literal is not parsed. */
export type FormatConstResultDto = Schemas['FormatConstDto'];

/** Values of `ScriptPreviewRowDto.state` (lowercase, as the server returns it). */
export type ScriptPreviewRowState = 'selected' | 'inactive' | 'notSelected' | 'rejected';

/** Values of `ScriptPreviewRowDto.issue`. */
export type ScriptPreviewIssue = 'missingInputs' | 'stepError' | 'rejected';

/** Values of `ScriptOutlineConstantDto.kind`. */
export type ScriptConstantKind = 'scalar' | 'map';
