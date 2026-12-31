import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/** "Air Limits Import" permit card: sources (NAE) with substances and totals (`GET /permits/{id}/air-limits`). */
export type AirLimitsPermit = Schemas['AirLimitsPermitDto'];
export type AirSource = Schemas['AirSourceDto'];
export type AirSubstance = Schemas['AirSubstanceDto'];
export type AirTotal = Schemas['AirTotalDto'];
/** P1 07.11: a column added to the AIR_SOURCES / AIR_SOURCE_SUBSTANCES table ("Add as new column"). */
export type AirAddedColumn = Schemas['AirAddedColumnDto'];

/** Import profiles and their specification (`RegistryImportSpec`). */
export type ImportProfile = Schemas['ImportProfileDto'];
export type ImportProfileSummary = Schemas['ImportProfileSummaryDto'];
export type ImportSpec = Schemas['RegistryImportSpec'];
export type ImportFieldSpec = Schemas['ImportFieldSpec'];

/** Wizard responses. */
export type AirAnalysis = Schemas['AirLimitsAnalysisDto'];
export type AirPreview = Schemas['AirLimitsPreviewDto'];
export type AirImportResult = Schemas['AirLimitsImportResultDto'];
export type ImportIssue = Schemas['ImportIssue'];
export type MissingReference = Schemas['MissingReference'];
export type OwnerReplace = Schemas['OwnerReplace'];
/** D-569: one row of «what the new table replaces» (added / changed with field changes / removed). */
export type ImportRowChange = Schemas['ImportRowChange'];
export type ImportHeaderReport = Schemas['ImportHeaderReport'];
export type MappedColumn = Schemas['MappedColumn'];
export type UnmappedColumn = Schemas['UnmappedColumn'];

/** Decision about a NAE code that is not in the tree (part of `request` in multipart). */
export interface MissingResolutionRequest {
  readonly kind: string;
  readonly code: string;
  readonly action: 'skip' | 'create';
  /** Id of the NAE tree node under which to create (a string, as in the contract). */
  readonly createUnder?: string;
}

/**
 * JSON part `request` of the `analyse`/`preview`/`apply` calls (`AirLimitsImportOptions` on the server; it is not in the schema
 * — it is a form string, so the type is described here).
 */
export interface AirImportOptions {
  readonly profileCode?: string;
  readonly spec?: ImportSpec;
  readonly resolutions?: readonly MissingResolutionRequest[];
  /** `ownerKey` (permit id as text) of permits whose rows the person agreed to replace; `apply` only. */
  readonly confirmedOtherOwners?: readonly string[];
  readonly expectedFingerprint?: string;
  /** What the preview has seen (F418): rows changed since are named and nothing is written. */
  readonly baseVersion?: string;
  /** Permit type whose tables the analysis reads (preview and apply take the type of the permit). */
  readonly typeCode?: string;
}

/** Body of `PUT /air-limits/import-profiles/{code}`. */
export interface SaveImportProfileRequest {
  readonly nameL10n: Readonly<Record<string, string>>;
  readonly spec: ImportSpec;
  readonly rowVersion: string | null;
}

/** Node of the flat NAE tree (`GET /registries/NAE_TREE/tree`). */
export type AirScopeCodes = Schemas['AirScopeCodesDto'];
export type AirRegionCode = Schemas['AirRegionCodeDto'];
/** AIR-ON-AIR: REGION / AREA scope columns as configured on the AIR type (`GET /air-limits/scope-fields`). */
export type AirScopeFields = Schemas['AirScopeFieldsDto'];
export type AirScopeField = Schemas['AirScopeFieldDto'];
export type AirScopeEntry = Schemas['AirScopeEntryDto'];

export type NaeTreeNode = Schemas['RegistryTreeNodeDto'];
export type NaeTree = Schemas['RegistryTreeDto'];
