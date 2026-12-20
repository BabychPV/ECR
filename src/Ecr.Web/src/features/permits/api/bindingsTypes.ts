import type { components } from '@/api/schema';

/** Bindings of a template version together with the version state (`GET …/permit-bindings`). */
export type PermitBindings = components['schemas']['PermitBindingsDto'];

/** Binding of a sheet table to a permit type table. */
export type PermitBinding = components['schemas']['PermitBindingDto'];

/** Mapped binding column in the response. */
export type PermitBindingColumn = components['schemas']['PermitBindingColumnDto'];

/** Request to create or replace a binding (`PUT …/permit-bindings/{code}`). */
export type SavePermitBindingRequest = components['schemas']['SavePermitBindingRequest'];

/** Mapped column in the request. */
export type PermitBindingColumnRequest = components['schemas']['PermitBindingColumnRequest'];

/** Sheet preview through the user's eyes (`GET …/permit-bindings/{code}/preview`). */
export type PermitBindingPreview = components['schemas']['PermitBindingPreviewDto'];

/** Permit chosen for the preview. */
export type PermitPreviewPermit = components['schemas']['PermitPreviewPermitDto'];

/** Sheet column in the preview with a role. */
export type PermitPreviewColumn = components['schemas']['PermitPreviewColumnDto'];

/** Sheet row in the preview. */
export type PermitPreviewRow = components['schemas']['PermitPreviewRowDto'];

/** Preview warning. */
export type PermitPreviewWarning = components['schemas']['PermitPreviewWarningDto'];

/**
 * Preview data source. Without `documentId`, `periodEnd` (otherwise today) and `facilityName` or
 * `permitEntryId` are needed depending on the rule; with `documentId` — also `periodKey` (`YYYYMM`).
 */
export interface PermitPreviewParams {
  documentId?: number;
  periodKey?: number;
  facilityName?: string;
  /** `yyyy-MM-dd`. */
  periodEnd?: string;
  permitEntryId?: number;
}
