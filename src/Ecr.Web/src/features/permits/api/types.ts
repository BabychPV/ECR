import type { components } from '@/api/schema';

/** Permit type list row (`GET /api/v1/permit-types`). */
export type PermitTypeListItem = components['schemas']['PermitTypeListItemDto'];

/** Short description of a type table in the list. */
export type PermitTypeTableSummary = components['schemas']['PermitTypeTableSummaryDto'];

/** Full type definition: the draft if there is one, otherwise the published one. */
export type PermitType = components['schemas']['PermitTypeDto'];

/** Use of the type by data: how many permits and how many rows in each published table (`GET …/{code}/usage`). */
export type PermitTypeUsage = components['schemas']['PermitTypeUsageDto'];

/** Number of rows in a published type table, across all its permits. */
export type PermitTypeTableUsage = components['schemas']['PermitTypeTableUsageDto'];

/** Type table with all columns and checks. */
export type PermitTypeTable = components['schemas']['PermitTypeTableDto'];

/** Type table column (and header field). */
export type PermitTypeColumn = components['schemas']['PermitTypeColumnDto'];

/** A role the application or the reports look for in the permit header. */
export type PermitHeaderRole = components['schemas']['PermitHeaderRoleDto'];

/** Type or table check: expression, level `Warn`/`Block`. */
export type PermitTypeRule = components['schemas']['PermitTypeRuleDto'];

/** Request to create a type (as a draft; if needed — a copy of another type). */
export type CreatePermitTypeRequest = components['schemas']['CreatePermitTypeRequest'];

/** Request to replace the whole definition draft. */
export type ReplacePermitTypeRequest = components['schemas']['ReplacePermitTypeRequest'];

/** Request to publish a draft: reason ≥ 10 characters and the draft token. */
export type PublishPermitTypeRequest = components['schemas']['PublishPermitTypeRequest'];

/** Permit list row (`GET /api/v1/permits`). */
export type PermitListItem = components['schemas']['PermitListItemDto'];

/** Permit: header, state, tables with totals, sheets that read it (`GET /api/v1/permits/{id}`). */
export type Permit = components['schemas']['PermitDto'];

/** Permit table: code of the hidden registry `PRM_…`, row count, main total. */
export type PermitTable = components['schemas']['PermitTableDto'];

/** Sheet that reads the permit (from PM-09; empty before that). */
export type PermitBoundSheet = components['schemas']['PermitBoundSheetDto'];

/** Reporting form flags of the permit header. */
export type PermitReportingFlags = components['schemas']['PermitReportingFlags'];

/** Request to create a permit as a draft. */
export type CreatePermitRequest = components['schemas']['CreatePermitRequest'];

/** Request to change the permit header (with the `rowVersion` token). */
export type UpdatePermitRequest = components['schemas']['UpdatePermitRequest'];

/** Request for early termination of a valid permit. */
export type EndPermitRequest = components['schemas']['EndPermitRequest'];

/** Optional renewal parameters. */
export type RenewPermitRequest = components['schemas']['RenewPermitRequest'];

/** Permit state on a date. */
export type PermitStatus = 'Draft' | 'Active' | 'Expired';

/** Permit list filters. */
export interface PermitListParams {
  /** Type code. */
  type?: string;
  status?: PermitStatus;
  q?: string;
  /** Date for which the state is computed (`YYYY-MM-DD`); the server defaults to today (UTC). */
  asOf?: string;
  /** Page size 1..500; the server defaults to 500 (the screen computes totals from the full list). */
  limit?: number;
  /** Id of the last permit of the previous page. */
  cursor?: string;
}

/** Type list filters. */
export interface PermitTypeListParams {
  category?: string;
  status?: string;
  q?: string;
  /** Page size 1..500; the server defaults to 50. */
  limit?: number;
  /** Code of the last type of the previous page. */
  cursor?: string;
}
